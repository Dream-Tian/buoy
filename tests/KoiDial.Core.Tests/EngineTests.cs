using KoiDial.Live;

namespace KoiDial.Core.Tests;

public sealed class EngineTests
{
    private const long Today = 1_700_000_000_000; // 整秒
    private const long Now = Today + 600_000;     // 今日 10 分钟处，也是整秒

    private static LiveResponse Response(
        string key = "r1",
        long? start = null,
        long? end = null,
        long output = 100,
        string source = "codex",
        string agent = "agent-a",
        string? model = "model-a",
        long input = 0,
        long cached = 0,
        long cacheWrite = 0,
        long reasoning = 0,
        long? firstContent = null,
        bool final = true,
        string? session = "s1")
    {
        return new LiveResponse(
            key, source, agent, session, model, start, end ?? Now,
            input, cached, cacheWrite, output, reasoning, firstContent, final);
    }

    private static LiveAgent Agent(
        string id = "agent-a",
        string source = "codex",
        LiveAgentPhase phase = LiveAgentPhase.Generating,
        long? inFlightStart = null,
        long? lastLine = null,
        string? model = "model-a")
    {
        return new LiveAgent(id, source, "s1", model, phase, inFlightStart, lastLine ?? Now, "proj", false);
    }

    private static void Close(double expected, double actual, double eps = 1e-9)
    {
        Assert.InRange(actual, expected - eps, expected + eps);
    }

    [Fact]
    public void Conversations_combine_related_agents_but_measure_each_response_only_once()
    {
        var parent = Agent(phase: LiveAgentPhase.Idle) with { SessionTitle = "同名" };
        var child = parent with { Id = "child", SessionId = "s2", IsSubagent = true, ParentSessionId = "s1" };
        var nested = child with { Id = "nested", SessionId = "s3", ParentSessionId = "s2", Phase = LiveAgentPhase.Tools };
        var other = parent with { Id = "other", SessionId = "s4" };
        var responses = new[]
        {
            Response(start: Now - 12_000, end: Now - 9_000, output: 300, input: 60, cached: 10),
            Response("r2", Now - 3_000, output: 90, input: 30, cached: 30, agent: "child", session: "s2"),
            Response("r3", Now - 1_000, output: 90, input: 10, cached: 10, agent: "nested", session: "s3"),
            Response("r4", Now - 1_000, output: 200, agent: "other", session: "s4"),
            Response("r2", Now - 3_000, output: 90, agent: "child", session: "s2")
        };
        var engine = new LiveSpeedEngine();
        var frame = engine.Compute(responses, [nested, other, child, parent], Now, Today);
        var source = frame.Sources[0];
        Assert.Equal(4, source.Sessions.Count);
        Assert.Equal(2, source.Conversations.Count);
        var group = Assert.Single(source.Conversations, row => row.Agent == parent);
        Assert.Equal(3, group.Members.Count);
        Assert.All(group.Members, member => Assert.Empty(member.Members));
        Assert.Equal(3, group.RequestsToday);
        Assert.Equal(1, group.ToolAgents);
        Assert.Equal(100, group.InputTokensLastMinute);
        Assert.Equal(480, group.OutputTokensToday);
        Close(0.5, group.CacheHitRateToday!.Value);
        Close(60, group.OutputSpeed);
        Close(480d / 7, group.AverageToday!.Value);
        Close(100, group.PeakToday!.Value);
        Close(480, group.MeasuredOutputBuckets.Sum());
        Assert.Equal(680, source.Conversations.Sum(row => row.OutputTokensToday));
        Assert.Equal(680, frame.OutputTokensToday);
        Assert.Equal(4, frame.RequestsToday);

        // 只改父 ID，不改请求，聚合缓存也要更新，不能污染前一帧。
        var moved = engine.Compute(responses, [nested, other, child with { ParentSessionId = "s4" }, parent],
            Now + 1, Today);
        Assert.Equal(380, moved.Sources[0].Conversations.Single(row => row.Agent == other).OutputTokensToday);
        Assert.Equal(480, group.OutputTokensToday);
    }

    [Fact]
    public void Orphans_ambiguous_parents_and_cycles_do_not_merge_or_hide_agents()
    {
        var parent = Agent();
        var duplicate = parent with { Id = "duplicate" };
        var a = Agent("a") with { SessionId = "a", ParentSessionId = "b", IsSubagent = true };
        var b = a with { Id = "b", SessionId = "b", ParentSessionId = "a" };
        var orphan = a with { Id = "orphan", SessionId = "c", ParentSessionId = "unknown" };
        var other = parent with { SourceId = "dsh", SessionId = "unknown" };
        var ambiguous = a with { Id = "ambiguous", SessionId = "d", ParentSessionId = "s1" };
        var frame = new LiveSpeedEngine().Compute([], [parent, duplicate, a, b, orphan, other, ambiguous], Now, Today);
        Assert.Equal(7, frame.GeneratingAgents);
        Assert.Equal(6, frame.Sources[0].Conversations.Count);
        Assert.Single(frame.Sources[1].Conversations);
        Assert.All(frame.Sources.SelectMany(s => s.Conversations), row => Assert.Empty(row.Members));
    }

    [Fact]
    public void Idle_parent_names_an_active_child_without_adding_a_request_or_borrowing_speed()
    {
        var root = Agent(phase: LiveAgentPhase.Idle) with { SessionTitle = "项目检查" };
        var child = Agent("child", inFlightStart: Now - 1_000) with
            { SessionId = "s2", ParentSessionId = "s1", IsSubagent = true };
        var frame = new LiveSpeedEngine().Compute([], [root, child], Now, Today);
        var group = Assert.Single(frame.Sources[0].Conversations);
        Assert.Equal("项目检查", group.Agent.SessionTitle);
        Assert.Equal(child, Assert.Single(group.Members).Agent);
        Assert.True(group.IsGenerating);
        Assert.Equal(0, group.RequestsToday);
        Assert.Equal(0, group.OutputSpeed);
    }

    private static void Close(double? expected, double? actual, double eps = 1e-9)
    {
        Assert.True(expected.HasValue == actual.HasValue, $"nullability differs: {expected} vs {actual}");
        if (expected.HasValue)
        {
            Close(expected.Value, actual!.Value, eps);
        }
    }

    [Fact]
    public void Measured_response_is_distributed_over_the_three_second_window()
    {
        var engine = new LiveSpeedEngine();
        var response = Response(start: Now - 3_000, end: Now, output: 300);
        var frame = engine.Compute(new[] { response }, Array.Empty<LiveAgent>(), Now, Today);

        Close(100, frame.OutputSpeed);
        Close(0, frame.EstimatedShare);
        Close(100, frame.AverageToday);
        Close(300, frame.OutputTokensToday);
        Close(1, frame.RequestsToday);
        Assert.Equal(300, frame.MeasuredOutputBuckets.Count);
        Assert.Equal(300, frame.EstimatedOutputBuckets.Count);
        Close(300, frame.MeasuredOutputBuckets.Sum());
        Close(0, frame.EstimatedOutputBuckets.Sum());
        Assert.Equal((Now / 1000 - 299) * 1000, frame.BucketStartMs);
        Assert.Equal(Now / 1000 * 1000, frame.BucketStartMs + 299_000);
        Assert.Equal("codex", frame.Sources[0].SourceId);
        Assert.Equal("dsh", frame.Sources[1].SourceId);
        Close(100, frame.Sources[0].OutputSpeed);
        Close(0, frame.Sources[1].OutputSpeed);
        Assert.Null(frame.Sources[1].AverageToday);
        Assert.Null(frame.Sources[1].PeakToday);
    }

    [Fact]
    public void Sub_second_interval_uses_the_500ms_floor()
    {
        var engine = new LiveSpeedEngine();
        var end = Now;
        var response = Response(start: end - 100, end: end, output: 20);
        Assert.True(LiveSpeedEngine.TryGetSpeedInterval(response, out var effectiveStart, out var duration));
        Assert.Equal(end - 500, effectiveStart);
        Assert.Equal(500, duration);

        var frame = engine.Compute(new[] { response }, Array.Empty<LiveAgent>(), Now, Today);
        Close(20.0 / 3.0, frame.OutputSpeed); // 20 tokens over 500ms，全部在窗口内，除以 3 秒
        Close(40, frame.AverageToday);         // 20 / 0.5s
        Close(20, frame.MeasuredOutputBuckets.Sum());
    }

    [Fact]
    public void Interval_boundaries_and_missing_start_are_validated()
    {
        var end = Now;
        var fifteenMinutes = 15 * 60_000;
        Assert.True(LiveSpeedEngine.TryGetSpeedInterval(
            Response(start: end - fifteenMinutes, end: end), out _, out var validDuration));
        Assert.Equal(fifteenMinutes, validDuration);

        Assert.False(LiveSpeedEngine.TryGetSpeedInterval(
            Response(start: end - fifteenMinutes - 1, end: end), out _, out _));
        Assert.False(LiveSpeedEngine.TryGetSpeedInterval(
            Response(start: end + 1, end: end), out _, out _));
        Assert.False(LiveSpeedEngine.TryGetSpeedInterval(
            Response(start: null, end: end), out _, out _));

        // 无有效区间的回应仍计入今日用量/请求，但不产生速度、平均或峰值。
        var frame = new LiveSpeedEngine().Compute(
            new[] { Response(key: "invalid", start: null, end: end, output: 123) },
            Array.Empty<LiveAgent>(), Now, Today);
        Assert.Equal(123, frame.OutputTokensToday);
        Assert.Equal(1, frame.RequestsToday);
        Close(0, frame.OutputSpeed);
        Assert.Null(frame.AverageToday);
        Assert.Null(frame.PeakToday);
        Assert.Null(frame.PeakAtMs);
        Assert.All(frame.MeasuredOutputBuckets, value => Assert.Equal(0, value));
    }

    [Fact]
    public void Recent_reference_speed_uses_three_newest_measured_responses_pooled()
    {
        var engine = new LiveSpeedEngine();
        var responses = new[]
        {
            Response("r1", Now - 31_000, Now - 30_000, 10, model: "model-a"),
            Response("r2", Now - 21_000, Now - 20_000, 20, model: "model-a"),
            Response("r3", Now - 11_000, Now - 10_000, 30, model: "model-a"),
            Response("r4", Now - 6_000, Now - 5_000, 40, model: "model-a")
        };
        // 最近 3 条是 r4+r3+r2：Σoutput=90，Σduration=3s → 30 tok/s，而不是 (40+30+20)/3 的平均速度。
        var agents = new[]
        {
            Agent(phase: LiveAgentPhase.Generating, inFlightStart: Now - 1_000, lastLine: Now, model: "model-a")
        };

        var frame = engine.Compute(responses, agents, Now, Today);
        Close(10, frame.OutputSpeed);       // 30 tok/s × 1s ÷ 3s 窗口
        Close(1, frame.EstimatedShare);
        Close(25, frame.AverageToday);     // 今日四条全部实测：100 tokens / 4s
        // 3 秒窗口内没有已结束的回应；300 秒历史桶里仍有今天这四条实测（Σ=100）。
        Close(100, frame.MeasuredOutputBuckets.Sum());
    }

    [Theory]
    [InlineData("codex", "other", "s1", "model-a")]
    [InlineData("codex", "other", "s1", "other-model")]
    [InlineData("codex", "agent-a", "other", "model-a")]
    [InlineData("dsh", "agent-a", "s1", "model-a")]
    [InlineData("codex", "agent-a", "s1", "model-b")]
    [InlineData("codex", "agent-a", "s1", null)]
    public void Estimates_do_not_borrow_other_agents_sessions_sources_or_models(
        string source, string agent, string session, string? model)
    {
        var responses = Enumerable.Range(0, 11).Select(i =>
        {
            var end = Now - 30_000 + i * 1_000;
            return Response($"r{i}", end - 1_000, end, i + 1, source, agent, model, session: session);
        }).ToArray();
        var frame = new LiveSpeedEngine().Compute(responses, [Agent(inFlightStart: Now - 3_000)], Now, Today);
        Close(0, frame.OutputSpeed);
        Close(0, frame.EstimatedShare);
        Close(0, frame.EstimatedOutputBuckets.Sum());
        Close(66, frame.MeasuredOutputBuckets.Sum());
        Assert.True(frame.IsGenerating);
    }

    [Fact]
    public void References_skip_newer_samples_from_a_different_model_and_expire_after_ten_minutes()
    {
        var engine = new LiveSpeedEngine();
        var responses = new[]
        {
            Response("r1", Now - 601_000, Now - 600_000, 60),
            Response("r2", Now - 11_000, Now - 10_000, 500, model: "model-b")
        };
        var agent = Agent(inFlightStart: Now - 3_000);
        Close(60, engine.Compute(responses, [agent], Now, Today).OutputSpeed);
        Close(0, engine.Compute(responses, [agent], Now + 1, Today).OutputSpeed);
    }

    [Fact]
    public void In_flight_sessions_with_the_same_id_in_different_sources_use_only_their_own_references()
    {
        var a = Response("a", Now - 12_000, Now - 10_000, 120);
        var b = a with { SourceId = "dsh", OutputTokens = 80 };
        var codex = Agent(inFlightStart: Now - 4_000);
        var dsh = codex with { SourceId = "dsh" };
        var engine = new LiveSpeedEngine();
        var frame = engine.Compute([a, b], [codex, codex, dsh], Now, Today);
        Assert.Equal(2, frame.GeneratingAgents);
        Close(60, frame.Sources[0].OutputSpeed);
        Close(40, frame.Sources[1].OutputSpeed);
        Close(100, frame.OutputSpeed);
        Close(200.0 / 3, frame.PeakToday);
        var stalled = engine.Compute([a, b], [codex, dsh with { LastLineMs = Now + 30_000 }], Now + 30_000, Today);
        Close(40, stalled.OutputSpeed);
        Close(0, stalled.Sources[0].EstimatedOutputBuckets.Sum());
        Assert.Equal(1, stalled.WaitingAgents);
        Assert.Equal(1, stalled.GeneratingAgents);
    }

    [Fact]
    public void An_unknown_model_cannot_supply_a_reference_even_to_the_same_session()
    {
        var sample = Response("sample", Now - 6_000, Now - 4_000, 120, model: null);
        var partial = Response("partial", Now - 2_000, Now - 1_000, 1000, model: null, final: false);
        var frame = new LiveSpeedEngine().Compute([sample, partial], [Agent(inFlightStart: Now - 1_000, model: null)], Now, Today);
        Close(0, frame.OutputSpeed);
        Close(0, frame.EstimatedOutputBuckets.Sum());
        Close(60, frame.AverageToday);
        Close(40, frame.PeakToday);
        Assert.Equal(1120, frame.OutputTokensToday);
    }

    [Fact]
    public void Parallel_sources_sessions_and_subagents_have_independent_meters()
    {
        var a = Response("same", Now - 3_000, Now, 180, input: 1200);
        var b = a with { Key = "b", AgentId = "child", OutputTokens = 120, InputTokens = 800 };
        var c = a with { SourceId = "dsh", OutputTokens = 30, InputTokens = 450 };
        var parent = Agent(phase: LiveAgentPhase.Idle);
        var child = Agent("child", phase: LiveAgentPhase.Idle) with { IsSubagent = true };
        var frame = new LiveSpeedEngine().Compute([b, c, a, b], [parent, child, child], Now, Today);
        Close(110, frame.OutputSpeed);
        Close(110, frame.PeakToday);
        Close(330.0 / 9.0, frame.AverageToday);
        Assert.Equal(2450, frame.InputTokensLastMinute);
        var codex = frame.Sources[0];
        Close(100, codex.OutputSpeed);
        Close(50, codex.AverageToday);
        Assert.Equal(2000, codex.InputTokensLastMinute);
        Assert.Equal(2, codex.Sessions.Count);
        var sub = codex.Sessions.Single(s => s.Agent.IsSubagent);
        Close(40, sub.OutputSpeed);
        Close(40, sub.PeakToday);
        Close(120, sub.MeasuredOutputBuckets.Sum());
        Assert.Equal(800, sub.InputTokensLastMinute);
        Close(60, codex.Sessions.Single(s => !s.Agent.IsSubagent).OutputSpeed);
        Close(10, Assert.Single(frame.Sources[1].Sessions).OutputSpeed);
    }

    [Fact]
    public void Input_TPM_is_a_rolling_minute_of_usage_not_an_output_or_daily_total()
    {
        var engine = new LiveSpeedEngine();
        var now = Today + 10_000;
        var recent = Response("recent", end: now, input: 500, cached: 400);
        var responses = new[]
        {
            Response("old", end: now - 60_000, input: 999),
            Response("previousDay", end: now - 59_999, input: 100),
            recent, recent, Response("future", end: now + 1, input: 50)
        };
        var frame = engine.Compute(responses, [], now, Today);
        Assert.Equal(600, frame.InputTokensLastMinute);
        Assert.Equal(500, frame.InputTokensToday);
        Close(0, frame.OutputSpeed);
        Assert.Equal(550, engine.Compute(responses, [], now + 1, Today).InputTokensLastMinute);
        Assert.Equal(0, engine.Compute(responses, [], now + 60_001, Today).InputTokensLastMinute);
    }

    [Fact]
    public void Today_cache_hit_rate_aggregates_cached_input_tokens_at_every_scope()
    {
        var responses = new[]
        {
            Response("codex:parent", Now - 2_000, Now, 100, input: 1_000, cached: 800),
            Response("codex:child", Now - 2_000, Now, 50, agent: "child", input: 500, cached: 100),
            Response("dsh:one", Now - 2_000, Now, 25, source: "dsh", agent: "dsh-agent", input: 400, cached: 300)
        };

        var frame = new LiveSpeedEngine().Compute(responses, [], Now, Today);

        Assert.Equal(1_900, frame.InputTokensToday);
        Assert.Equal(1_200, frame.CachedInputTokensToday);
        Close(1_200.0 / 1_900.0, frame.CacheHitRateToday!.Value);
        var codex = frame.Sources.Single(source => source.SourceId == "codex");
        Assert.Equal(1_500, codex.InputTokensToday);
        Assert.Equal(900, codex.CachedInputTokensToday);
        Close(0.6, codex.CacheHitRateToday!.Value);
        Assert.Equal(800, Assert.Single(codex.Sessions.Where(session => session.Agent.Id == "agent-a")).CachedInputTokensToday);
        Assert.Equal(100, Assert.Single(codex.Sessions.Where(session => session.Agent.Id == "child")).CachedInputTokensToday);
        Close(0.2, Assert.Single(codex.Sessions.Where(session => session.Agent.Id == "child")).CacheHitRateToday!.Value);
        var dsh = frame.Sources.Single(source => source.SourceId == "dsh");
        Assert.Equal(300, dsh.CachedInputTokensToday);
        Close(0.75, dsh.CacheHitRateToday!.Value);
    }

    [Fact]
    public void Cache_hit_rate_today_is_null_without_input_and_ignores_previous_days()
    {
        var engine = new LiveSpeedEngine();
        Assert.Null(engine.Compute([], [], Now, Today).CacheHitRateToday);

        var yesterday = Response("yesterday", Today - 2_000, Today - 1, input: 10_000, cached: 9_000);
        var noCache = Response("no-cache", Now - 2_000, Now, input: 100, cached: 0, cacheWrite: 25);
        var zeroCache = engine.Compute([yesterday, noCache], [], Now, Today);
        Assert.Equal(100, zeroCache.InputTokensToday);
        Assert.Equal(0, zeroCache.CachedInputTokensToday);
        Close(0, zeroCache.CacheHitRateToday!.Value);

        var withCache = Response("with-cache", Now - 2_000, Now, input: 100, cached: 75, cacheWrite: 25);
        Close(0.75, engine.Compute([withCache], [], Now, Today).CacheHitRateToday!.Value);

        // 对异常日志也保持 0–100%，不把超过输入总量的缓存读取算成命中。
        var clamped = engine.Compute(
            [Response("clamped", Now - 2_000, Now, input: 100, cached: 1_000)], [], Now, Today);
        Assert.Equal(100, clamped.CachedInputTokensToday);
        Close(1, clamped.CacheHitRateToday!.Value);
    }

    [Fact]
    public void Silent_agent_estimates_fade_then_wait_and_never_raise_the_measured_peak()
    {
        var engine = new LiveSpeedEngine();
        var response = Response(start: Now - 11_000, end: Now - 10_000, output: 60);
        var agent = Agent(inFlightStart: Now - 8_000);
        foreach (var (seconds, expected) in new[] { (0, 60), (10, 60), (20, 30), (30, 0), (120, 0), (301, 0) })
        {
            var frame = engine.Compute([response], [agent], Now + seconds * 1000, Today);
            Close(expected, frame.OutputSpeed);
            Close(20, frame.PeakToday);
            Close(20, frame.Sources[0].PeakToday);
            Close(20, Assert.Single(frame.Sources[0].Sessions).PeakToday);
            Assert.Equal(seconds < 30, frame.IsGenerating);
            Assert.Equal(seconds is >= 30 and <= 300 ? 1 : 0, frame.WaitingAgents);
            if (seconds >= 30) Close(0, frame.EstimatedOutputBuckets.Sum());
        }
        var completed = Response("done", Now - 8_000, Now + 120_000, 1280);
        var done = engine.Compute([response, completed], [], Now + 120_000, Today);
        Close(10, done.OutputSpeed);
        Close(0, done.EstimatedShare);
        Close(20, done.PeakToday);
        Close(new LiveSpeedEngine().Compute([response, completed], [], Now + 120_000, Today).PeakToday, done.PeakToday);
    }

    [Fact]
    public void Generation_average_uses_only_plausible_first_content_times_and_weights_by_duration()
    {
        var engine = new LiveSpeedEngine();
        var r = Response(start: Now - 10_000, output: 200, firstContent: Now - 2_000);
        var frame = engine.Compute([r], [], Now, Today);
        Close(20, frame.AverageToday);
        Close(100, frame.GenerationAverageToday);
        var next = engine.Compute([r, r with { Key = "b", FirstContentMs = Now - 1000, OutputTokens = 40 },
            r with { Key = "c", FirstContentMs = null }, r with { Key = "d", FirstContentMs = Now - 11_000 },
            r with { Key = "e", FirstContentMs = Now - 100 }, r with { Key = "f", Final = false },
            r with { Key = "g", FirstContentMs = Now + 1 }], [], Now, Today);
        Assert.Equal(2, next.GenerationSamplesToday);
        Close(80, next.GenerationAverageToday);
        Close(80, next.Sources[0].GenerationAverageToday);
        Close(80, Assert.Single(next.Sources[0].Sessions).GenerationAverageToday);
        Assert.Null(engine.Compute([r with { FirstContentMs = Now }], [], Now, Today).GenerationAverageToday);
    }

    [Fact]
    public void Peak_uses_precise_window_edges_and_overlapping_measurements()
    {
        var a = Response("a", Now - 3_500, Now - 500, 300);
        var b = Response("b", Now - 1_500, Now - 500, 90, source: "dsh");
        var frame = new LiveSpeedEngine().Compute([a, b], [], Now, Today);
        Close(130, frame.PeakToday);
        Assert.Equal(Now - 500, frame.PeakAtMs);
        Close(100, frame.Sources[0].PeakToday);
        Close(30, frame.Sources[1].PeakToday);
    }

    [Fact]
    public void Midnight_clips_the_peak_but_keeps_the_full_live_window_and_request_average()
    {
        var r = Response("r", Today - 2_000, Today + 1_000, 300);
        var frame = new LiveSpeedEngine().Compute([r], [], Today + 1_000, Today);
        Close(100, frame.OutputSpeed);
        Close(100, frame.AverageToday);
        Close(100.0 / 3, frame.PeakToday);
        Assert.Equal(Today + 1_000, frame.PeakAtMs);
        Assert.Equal(300, frame.OutputTokensToday);
    }

    [Fact]
    public void In_flight_estimate_starts_after_the_agents_latest_end_to_avoid_double_count()
    {
        var engine = new LiveSpeedEngine();
        var measured = Response(start: Now - 2_000, end: Now - 500, output: 30);
        var agent = Agent(inFlightStart: Now - 2_000, lastLine: Now);

        var frame = engine.Compute(new[] { measured }, new[] { agent }, Now, Today);

        Close(30.0 / 1.5, frame.AverageToday);      // 实测：30 / 1.5s = 20 tok/s
        Close(40.0 / 3.0, frame.OutputSpeed);      // 窗口内实测 30 token + 0.5s×20 = 10 token
        Close(0.25, frame.EstimatedShare);         // 10 / (30 + 10)
        Close(10, frame.EstimatedOutputBuckets.Sum());
        Close(30, frame.MeasuredOutputBuckets.Sum());
    }

    [Fact]
    public void Estimated_share_is_half_when_measured_and_estimate_are_equal()
    {
        var engine = new LiveSpeedEngine();
        // 实测 30 token / 1.5s = 20 tok/s；从 end 起估算 1.5s 也是 30 token。
        var measured = Response(start: Now - 3_000, end: Now - 1_500, output: 30);
        var agent = Agent(inFlightStart: Now - 1_500, lastLine: Now);

        var frame = engine.Compute(new[] { measured }, new[] { agent }, Now, Today);
        Close(20, frame.OutputSpeed);
        Close(0.5, frame.EstimatedShare);
        Close(30, frame.MeasuredOutputBuckets.Sum());
        Close(30, frame.EstimatedOutputBuckets.Sum());
    }

    [Fact]
    public void Unfinalized_usage_is_estimated_but_never_counted_as_measured()
    {
        var engine = new LiveSpeedEngine();
        var measuredRef = Response("ref", Now - 21_000, Now - 20_000, 40, agent: "other", model: "m", final: true);
        var unfinalized = Response("partial", Now - 2_000, Now - 1_000, 999, agent: "other", model: "m", final: false);

        var frame = engine.Compute(new[] { measuredRef, unfinalized }, Array.Empty<LiveAgent>(), Now, Today);

        // 只有 ref 是 measured：平均 40；partial 按近期 40 tok/s 估 1s → 40 token，占窗口中全部速度。
        Close(40, frame.AverageToday);
        Close(40.0 / 3.0, frame.OutputSpeed);
        Close(1, frame.EstimatedShare);
        Close(40, frame.MeasuredOutputBuckets.Sum());
        Close(40, frame.EstimatedOutputBuckets.Sum());
        Assert.Equal(1039, frame.OutputTokensToday);
        Assert.Equal(2, frame.RequestsToday);
    }

    [Fact]
    public void Computes_today_peak_as_the_best_trailing_three_second_average()
    {
        var engine = new LiveSpeedEngine();
        var responses = new[]
        {
            Response("a", Today + 9_000, Today + 10_000, 300),
            Response("b", Today + 20_000, Today + 21_000, 600),
            Response("c", Today + 30_000, Today + 31_000, 300),
            Response("d", Today + 31_000, Today + 32_000, 600),
            Response("e", Today + 32_000, Today + 33_000, 300)
        };

        var frame = engine.Compute(responses, Array.Empty<LiveAgent>(), Today + 60_000, Today);
        Close(400, frame.PeakToday); // 30–33s 的三桶：(300+600+300)/3
        Assert.Equal(Today + 33_000, frame.PeakAtMs);
        Close(420, frame.AverageToday); // 2100 tokens / 5s
    }

    [Fact]
    public void No_measured_responses_means_null_average_and_peak_even_with_other_usage()
    {
        var engine = new LiveSpeedEngine();
        var frame = engine.Compute(
            new[] { Response(start: null, end: Now, output: 0) }, Array.Empty<LiveAgent>(), Now, Today);

        Assert.Null(frame.AverageToday);
        Assert.Null(frame.PeakToday);
        Assert.Null(frame.PeakAtMs);
        Close(0, frame.OutputSpeed);
        Close(0, frame.EstimatedShare);
        Assert.Null(frame.Sources[0].AverageToday);
        Assert.Null(frame.Sources[0].PeakToday);
    }

    [Fact]
    public void Counts_only_live_agents_and_treats_stale_generating_as_idle()
    {
        var engine = new LiveSpeedEngine();
        var agents = new[]
        {
            new LiveAgent("g", "codex", "s1", "m", LiveAgentPhase.Generating, Now - 1_000, Now, "p", false),
            new LiveAgent("t", "codex", "s2", "m", LiveAgentPhase.Tools, null, Now - 1_000, "p", false),
            new LiveAgent("i", "dsh", "s3", "m", LiveAgentPhase.Idle, null, Now - 1_000, "p", false),
            new LiveAgent("stale", "dsh", "s4", "m", LiveAgentPhase.Generating, Now - 1_000, Now - 300_001, "p", false)
        };

        var frame = engine.Compute(Array.Empty<LiveResponse>(), agents, Now, Today);
        Assert.Equal(1, frame.GeneratingAgents);
        Assert.Equal(1, frame.ToolAgents);
        Assert.True(frame.IsGenerating);
        var codex = frame.Sources.Single(s => s.SourceId == "codex");
        var dsh = frame.Sources.Single(s => s.SourceId == "dsh");
        Assert.Equal(1, codex.GeneratingAgents);
        Assert.Equal(1, codex.ToolAgents);
        Assert.Equal(0, dsh.GeneratingAgents);
        Assert.Equal(0, dsh.ToolAgents);
        Assert.False(dsh.IsGenerating);
    }

    [Fact]
    public void Engine_deduplicates_by_key_first_wins()
    {
        var engine = new LiveSpeedEngine();
        var first = Response("dup", Now - 2_000, Now, 100);
        var second = Response("dup", Now - 2_000, Now, 900);
        var frame = engine.Compute(new[] { first, second }, Array.Empty<LiveAgent>(), Now, Today);

        Close(100.0 / 3.0, frame.OutputSpeed);
        Close(100, frame.OutputTokensToday);
        Assert.Equal(1, frame.RequestsToday);
        Close(50, frame.AverageToday);
    }

    [Fact]
    public void Day_cache_tracks_corrections_removed_sources_and_day_boundaries()
    {
        var engine = new LiveSpeedEngine();
        var response = Response(start: Now - 3_000, end: Now, output: 300);
        var first = engine.Compute(new[] { response }, Array.Empty<LiveAgent>(), Now, Today);
        Close(100, first.PeakToday);

        var snapshot = new[] { response };
        var sameDay = engine.Compute(snapshot, [], Now + 1_000, Today);
        Close(100, sameDay.PeakToday);
        snapshot[0] = response with { OutputTokens = 45 };
        Close(15, engine.Compute(snapshot, [], Now + 2_000, Today).PeakToday);
        Assert.Null(engine.Compute([], [], Now + 3_000, Today).PeakToday);
        Close(15, engine.Compute(snapshot, [], Now + 4_000, Today).PeakToday);

        // 新日界线开始：旧日期的峰值不应泄漏。
        var nextDayStart = Today + 24 * 60 * 60_000;
        var nextDay = engine.Compute(snapshot, [], nextDayStart + 1_000, nextDayStart);
        Assert.Null(nextDay.AverageToday);
        Assert.Null(nextDay.PeakToday);
        Assert.Null(nextDay.PeakAtMs);
    }
}

public sealed class EngineBucketAndWindowTests
{
    private const long Today = 1_700_000_000_000;

    private static LiveResponse Response(string key, long? start, long end, long output,
        string agent = "agent-a", string model = "m") =>
        new(key, "codex", agent, "s", model, start, end, 0, 0, 0, output, 0, null, true);

    [Fact]
    public void History_buckets_are_oldest_to_newest_and_use_floor_of_now()
    {
        var now = Today + 600_000; // 整秒：lastSecond=600 秒
        var response = Response("r", now - 2_000, now, 200);
        var frame = new LiveSpeedEngine().Compute(new[] { response }, Array.Empty<LiveAgent>(), now, Today);

        Assert.Equal(300, frame.MeasuredOutputBuckets.Count);
        Assert.Equal((now / 1000 - 299) * 1000, frame.BucketStartMs);
        Assert.Equal(now - 299_000, frame.BucketStartMs);
        // 回应覆盖 [now-2s, now)：对应下标 297、298；最新的一桶（299）是空的。
        Assert.Equal(0, frame.MeasuredOutputBuckets[0]);
        Assert.Equal(100, frame.MeasuredOutputBuckets[297], 9);
        Assert.Equal(100, frame.MeasuredOutputBuckets[298], 9);
        Assert.Equal(0, frame.MeasuredOutputBuckets[299]);
        Assert.Equal(0, frame.EstimatedOutputBuckets.Sum());
    }

    [Fact]
    public void Recent_reference_speed_excludes_measurements_older_than_ten_minutes()
    {
        var now = Today + 3_600_000;
        var old = Response("old", now - 600_001 - 1_000, now - 600_001, 1_000, model: "m");
        var recent = Response("new", now - 20_000, now - 19_000, 30, model: "m");
        var agent = new LiveAgent("agent-a", "codex", "s", "m", LiveAgentPhase.Generating,
            now - 1_000, now, "p", false);

        var frame = new LiveSpeedEngine().Compute(new[] { old, recent }, new[] { agent }, now, Today);

        // 只有 recent 参与近期速度：30 token / 1s = 30 tok/s；从 now-1s 估 1s → 30 token → 30/3=10 tok/s。
        // 如果错误地纳入 10 分钟之前的 old（1000 tok/s），结果会大得多。
        Assert.InRange(frame.OutputSpeed, 10 - 1e-9, 10 + 1e-9);
        Assert.InRange(frame.EstimatedShare, 1 - 1e-9, 1 + 1e-9);
    }

    [Fact]
    public void IsActive_and_EffectivePhase_use_the_300_second_stale_boundary()
    {
        var now = Today + 600_000;
        var atBoundary = new LiveAgent("a", "codex", "s", "m", LiveAgentPhase.Generating,
            now - 1_000, now - LiveAgent.StaleMs, "p", false);
        var stale = atBoundary with { Id = "b", LastLineMs = now - LiveAgent.StaleMs - 1 };

        Assert.True(atBoundary.IsActive(now));
        Assert.Equal(LiveAgentPhase.Generating, atBoundary.EffectivePhase(now));
        Assert.False(stale.IsActive(now));
        Assert.Equal(LiveAgentPhase.Idle, stale.EffectivePhase(now));
        Assert.False((atBoundary with { Phase = LiveAgentPhase.Idle }).IsActive(now));
    }
}
