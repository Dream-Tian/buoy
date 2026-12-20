using KoiDial.Live;

namespace KoiDial.Core.Tests;

public sealed class HistoryReaderTests
{
    [Fact]
    public async Task Quota_history_reuses_results_only_until_a_response_or_observation_enters_or_leaves_the_window()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        const long window = 30L * 86_400_000;
        var path = home.WriteCodex("sessions/quota.jsonl", [
            LiveTestHome.CodexMeta(t, "quota"),
            LiveTestHome.CodexModernUsage(t + 1000, "one", "quota", "m", 100, 20),
            QuotaTokenCount(t + 2000, Slot(10, 300, (t + 1_000_000) / 1000))
        ]);
        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var initial = await reader.ReadCodexQuotaHistoryAsync(t);
        Assert.Empty(initial.Responses);
        Assert.Same(initial, await reader.ReadCodexQuotaHistoryAsync(t + 999));
        var one = await reader.ReadCodexQuotaHistoryAsync(t + 1000);
        Assert.Single(one.Responses);
        Assert.Empty(one.QuotaObservations);
        var both = await reader.ReadCodexQuotaHistoryAsync(t + 2000);
        Assert.Single(both.QuotaObservations);
        Assert.Same(both, await reader.ReadCodexQuotaHistoryAsync(t + 1000 + window));
        var expired = await reader.ReadCodexQuotaHistoryAsync(t + 1001 + window);
        Assert.Empty(expired.Responses);
        Assert.Single(expired.QuotaObservations);
        Assert.Empty((await reader.ReadCodexQuotaHistoryAsync(t + 2001 + window)).QuotaObservations);
        Assert.Single((await reader.ReadCodexQuotaHistoryAsync(t + 3000)).Responses);
        File.AppendAllText(path, "\n" + LiveTestHome.CodexModernUsage(t + 3000, "two", "quota", "m", 100, 30) + "\n");
        Assert.Equal(2, (await reader.ReadCodexQuotaHistoryAsync(t + 4000)).Responses.Count);
        File.Delete(path);
        var removed = await reader.ReadCodexQuotaHistoryAsync(t + 4001);
        Assert.Empty(removed.Responses);
        Assert.Empty(removed.QuotaObservations);
    }

    [Fact]
    public async Task Reads_codex_history_beyond_the_live_recent_window_and_filters_by_end_time()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var oldPath = home.WriteCodex("sessions/2026/01/01/rollout-old.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-old"),
            LiveTestHome.CodexTurnContext(t + 500, "old-model"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "old-resp", "thread-old", "old-model", 100, 20)
        }, mtimeMs: home.Now - 30L * 24 * 3_600_000);

        var recentPath = home.WriteCodex("sessions/2026/12/17/rollout-new.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t + 10_000, "thread-new"),
            LiveTestHome.CodexTurnContext(t + 10_500, "new-model"),
            LiveTestHome.CodexTaskStarted(t + 11_000),
            LiveTestHome.CodexReasoning(t + 11_500),
            LiveTestHome.CodexModernUsage(t + 12_000, "new-resp", "thread-new", "new-model", 200, 40),
            "{ this is a malformed line",
        });

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);

        // 旧文件（mtime 在 30 天前）也必须被读到；过滤用的是响应结束时间，不是文件 mtime。
        var all = await reader.ReadAsync(t, t + 30_000, codexEnabled: true, dshEnabled: false);
        Assert.Equal(2, all.FilesScanned);
        Assert.Equal(1, all.MalformedLines);
        Assert.Equal(2, all.Responses.Count);
        Assert.Equal(new[] { "old-resp", "new-resp" }, all.Responses.Select(r => r.Key).ToArray());
        Assert.Equal(oldPath, all.Responses[0].AgentId);
        Assert.Equal(20, all.Responses[0].OutputTokens);
        Assert.Equal(40, all.Responses[1].OutputTokens);
        Assert.Equal(recentPath, all.Responses[1].AgentId);

        // [from, to) 是半开区间：结束时间正好等于 to 的响应不在结果里。
        var narrow = await reader.ReadAsync(t + 1_500, t + 12_000, codexEnabled: true, dshEnabled: false);
        var onlyOld = Assert.Single(narrow.Responses);
        Assert.Equal("old-resp", onlyOld.Key);

        var boundary = await reader.ReadAsync(t + 11_500, t + 12_000, codexEnabled: true, dshEnabled: false);
        Assert.Empty(boundary.Responses);
    }

    [Fact]
    public async Task Reads_dsh_history_from_zstd_frames()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var lines = new[]
        {
            LiveTestHome.DshHeader(t, "s-history", "/Users/test/dsh-project"),
            LiveTestHome.DshRequestHeader(t + 1_000, "dsh-model", seq: 1),
            LiveTestHome.DshStepStart(t + 2_000, seq: 2),
            LiveTestHome.DshAssistantMessage(t + 5_000, seq: 3, id: "dsh-m1", model: null,
                input: 100, output: 20, cacheRead: 30, cacheWrite: 5),
            LiveTestHome.DshTurnEnd(t + 6_000, seq: 4),
            LiveTestHome.DshStepStart(t + 7_000, seq: 5),
            LiveTestHome.DshAssistantMessage(t + 9_000, seq: 6, id: "dsh-m2", model: "dsh-model-b",
                input: 50, output: 10)
        };
        var bytes = lines.SelectMany(line => LiveTestHome.ZstdFrame(line)).ToArray();
        var path = home.DshFile("sessions/--project--/session-history/session.v4.jsonl.zstd");
        LiveTestHome.WriteBytes(path, bytes, home.Now);

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var result = await reader.ReadAsync(t, t + 20_000, codexEnabled: false, dshEnabled: true);

        Assert.Equal(1, result.FilesScanned);
        Assert.Equal(0, result.MalformedLines);
        Assert.Empty(result.QuotaObservations);
        Assert.Equal(2, result.Responses.Count);
        Assert.Equal("dsh-m1", result.Responses[0].Key);
        Assert.Equal(path, result.Responses[0].AgentId);
        Assert.Equal("dsh", result.Responses[0].SourceId);
        Assert.Equal("s-history", result.Responses[0].SessionId);
        Assert.Equal("dsh-model", result.Responses[0].Model);
        Assert.Equal(135, result.Responses[0].InputTokens); // 100 + cacheRead 30 + cacheWrite 5
        Assert.Equal(30, result.Responses[0].CachedInputTokens);
        Assert.Equal(5, result.Responses[0].CacheWriteInputTokens);
        Assert.Equal(20, result.Responses[0].OutputTokens);
        Assert.Equal(t + 2_000, result.Responses[0].StartMs);
        Assert.Equal(t + 5_000, result.Responses[0].EndMs);
        Assert.Equal("dsh-model-b", result.Responses[1].Model);

        // 只返回结束时间落在范围内的响应。
        var narrow = await reader.ReadAsync(t + 7_500, t + 20_000, codexEnabled: false, dshEnabled: true);
        var second = Assert.Single(narrow.Responses);
        Assert.Equal("dsh-m2", second.Key);
    }

    [Fact]
    public async Task Extracts_codex_5h_and_7d_quota_observations_with_reset_and_plan()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var reset5h = (t + 3_600_000) / 1000;
        var reset7d = (t + 6 * 86_400_000) / 1000;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-quota.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-quota"),
            QuotaTokenCount(t + 1_000,
                primary: Slot(23, 300, resetsAtSeconds: reset5h),
                secondary: Slot(34, 10080, resetsAtSeconds: reset7d),
                plan: "plus"),
            // 另一个 limit 桶（premium）不参与额度观测。
            QuotaTokenCount(t + 2_000,
                primary: Slot(99, 300, resetsAtSeconds: reset5h),
                secondary: null,
                plan: "plus",
                limitId: "premium")
        });

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var result = await reader.ReadAsync(t, t + 30_000, codexEnabled: true, dshEnabled: false);

        Assert.Equal(2, result.QuotaObservations.Count);
        var fiveHour = result.QuotaObservations[0];
        Assert.Equal("codex", fiveHour.SourceId);
        Assert.Equal(300, fiveHour.WindowMinutes);
        Assert.Equal(23d, fiveHour.UsedPercent);
        Assert.Equal(reset5h * 1000, fiveHour.ResetAtMs);
        Assert.Equal(t + 1_000, fiveHour.ObservedMs);
        Assert.Equal("plus", fiveHour.Plan);

        var week = result.QuotaObservations[1];
        Assert.Equal(10080, week.WindowMinutes);
        Assert.Equal(34d, week.UsedPercent);
        Assert.Equal(reset7d * 1000, week.ResetAtMs);
        Assert.Equal(t + 1_000, week.ObservedMs);
        Assert.Equal("plus", week.Plan);
        Assert.Empty(result.Responses); // token_count 行没有 info，不产生用量响应。
        Assert.Equal(1, result.FilesScanned);
    }

    [Fact]
    public async Task Quota_observation_uses_resets_in_seconds_fallback_and_skips_duplicate_window_kinds()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-quota-old-shape.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-old-shape"),
            QuotaTokenCount(t + 1_000,
                primary: Slot(10, 299, resetsInSeconds: 1_200),
                secondary: Slot(20, 300, resetsAtSeconds: (t + 5_000_000) / 1000),
                plan: "free"),
            QuotaTokenCount(t + 2_000,
                primary: Slot(30, 10080, resetsInSeconds: 86_400),
                secondary: null,
                plan: null)
        });

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var result = await reader.ReadAsync(t, t + 10_000, codexEnabled: true, dshEnabled: false);

        Assert.Equal(2, result.QuotaObservations.Count);
        var first = result.QuotaObservations[0];
        Assert.Equal(299, first.WindowMinutes);      // 保留原始分钟数
        Assert.Equal(10d, first.UsedPercent);
        Assert.Equal(t + 1_000 + 1_200_000, first.ResetAtMs);
        Assert.Equal("free", first.Plan);

        // 同一行里的 secondary 也是 5h 类窗口（300 分钟）：只保留 primary。
        var second = result.QuotaObservations[1];
        Assert.Equal(10080, second.WindowMinutes);
        Assert.Equal(30d, second.UsedPercent);
        Assert.Equal(t + 2_000 + 86_400_000, second.ResetAtMs);
        Assert.Null(second.Plan);
    }

    [Fact]
    public async Task Quota_observations_respect_the_time_range_and_copied_history_filter()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-copies.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-copies", startOrdinal: 10),
            QuotaTokenCount(t - 5_000, primary: Slot(1, 300, resetsAtSeconds: (t + 1_000_000) / 1000), plan: "plus"),
            // ordinal 低于 subagent_history_start_ordinal：继承来的历史，忽略。
            QuotaTokenCount(t + 1_000, primary: Slot(2, 300, resetsAtSeconds: (t + 1_000_000) / 1000), plan: "plus", ordinal: 3),
            QuotaTokenCount(t + 2_000, primary: Slot(3, 300, resetsAtSeconds: (t + 1_000_000) / 1000), plan: "plus", ordinal: 10),
            QuotaTokenCount(t + 3_000, primary: Slot(4, 300, resetsAtSeconds: (t + 1_000_000) / 1000), plan: "plus", ordinal: 10),
            QuotaTokenCount(t + 25_000, primary: Slot(5, 300, resetsAtSeconds: (t + 1_000_000) / 1000), plan: "plus", ordinal: 10)
        });

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var all = await reader.ReadAsync(t, t + 30_000, codexEnabled: true, dshEnabled: false);
        Assert.Equal(new[] { 3d, 4d, 5d }, all.QuotaObservations.Select(o => o.UsedPercent).ToArray());

        var middle = await reader.ReadAsync(t + 2_500, t + 4_000, codexEnabled: true, dshEnabled: false);
        Assert.Equal(new[] { 4d }, middle.QuotaObservations.Select(o => o.UsedPercent).ToArray());
    }

    [Fact]
    public async Task Reuses_unchanged_files_and_rereads_after_append()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-cache.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-cache"),
            LiveTestHome.CodexTurnContext(t + 500, "cache-model"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "cache-resp-1", "thread-cache", "cache-model", 100, 20)
        });

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var first = await reader.ReadAsync(t, t + 10_000, codexEnabled: true, dshEnabled: false);
        Assert.Equal("cache-resp-1", Assert.Single(first.Responses).Key);

        home.AppendLines(path, new[]
        {
            LiveTestHome.CodexTaskStarted(t + 11_000),
            LiveTestHome.CodexReasoning(t + 11_500),
            LiveTestHome.CodexModernUsage(t + 12_000, "cache-resp-2", "thread-cache", "cache-model", 200, 30)
        }, home.Now + 1_000);

        var second = await reader.ReadAsync(t, t + 20_000, codexEnabled: true, dshEnabled: false);
        Assert.Equal(new[] { "cache-resp-1", "cache-resp-2" }, second.Responses.Select(r => r.Key).ToArray());
        Assert.Equal(30, second.Responses[1].OutputTokens);

        var beforeSecond = await reader.ReadAsync(t, t + 11_000, codexEnabled: true, dshEnabled: false);
        Assert.Equal("cache-resp-1", Assert.Single(beforeSecond.Responses).Key);
    }

    [Fact]
    public async Task A_response_key_copied_into_another_file_is_counted_once_and_first_file_wins()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var original = home.WriteCodex("sessions/2026/12/17/a-original.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-shared"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "shared-resp", "thread-shared", "shared-model", 100, 20)
        }, mtimeMs: home.Now);
        home.WriteCodex("sessions/2026/12/17/z-copy.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-shared-copy"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "shared-resp", "thread-shared-copy", "shared-model", 999, 999)
        }, mtimeMs: home.Now);

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var result = await reader.ReadAsync(t, t + 10_000, codexEnabled: true, dshEnabled: false);

        var response = Assert.Single(result.Responses);
        Assert.Equal("shared-resp", response.Key);
        Assert.Equal(original, response.AgentId);
        Assert.Equal(20, response.OutputTokens);
    }

    [Fact]
    public async Task Empty_or_disabled_ranges_do_not_read_sources()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-x.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-x"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "x-resp", "thread-x", "x-model", 10, 5)
        });

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var empty = await reader.ReadAsync(t + 5_000, t + 5_000);
        Assert.Empty(empty.Responses);
        Assert.Equal(0, empty.FilesScanned);

        var disabled = await reader.ReadAsync(t, t + 10_000, codexEnabled: false, dshEnabled: false);
        Assert.Empty(disabled.Responses);
        Assert.Equal(0, disabled.FilesScanned);
    }

    private static Dictionary<string, object?> Slot(
        double usedPercent,
        int windowMinutes,
        long? resetsAtSeconds = null,
        long? resetsInSeconds = null)
    {
        var slot = new Dictionary<string, object?>
        {
            ["used_percent"] = usedPercent,
            ["window_minutes"] = windowMinutes
        };
        if (resetsAtSeconds is { } at)
        {
            slot["resets_at"] = at;
        }

        if (resetsInSeconds is { } within)
        {
            slot["resets_in_seconds"] = within;
        }

        return slot;
    }

    private static string QuotaTokenCount(
        long ts,
        Dictionary<string, object?>? primary = null,
        Dictionary<string, object?>? secondary = null,
        string? plan = "plus",
        string? limitId = "codex",
        int? ordinal = null)
    {
        var limits = new Dictionary<string, object?>
        {
            ["plan_type"] = plan,
            ["primary"] = primary,
            ["secondary"] = secondary
        };
        if (limitId is not null)
        {
            limits["limit_id"] = limitId;
        }

        return LiveTestHome.CodexEnvelope(ts, "event_msg", new Dictionary<string, object?>
        {
            ["type"] = "token_count",
            ["rate_limits"] = limits
        }, ordinal);
    }
}
