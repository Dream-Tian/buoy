using KoiDial.Live;

namespace KoiDial.Core.Tests;

public sealed class CodexReaderTests
{
    [Fact]
    public async Task Modern_token_usage_record_round_trips_all_fields_and_increments_agent_phase()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-modern.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-m", "/Users/test/project"),
            "{ this is not json and must be skipped",
            LiveTestHome.CodexTurnContext(t + 1_000, "gpt-test"),
            LiveTestHome.CodexTaskStarted(t + 2_000),
            LiveTestHome.CodexReasoning(t + 3_000),
            LiveTestHome.CodexModernUsage(t + 10_000, "resp-1", "thread-m", "gpt-test",
                1_000, 100, cached: 200, cacheWrite: 5, reasoning: 10),
            // 同一回合的旧式 token_count 不能在见过 modern usage 后再次产出响应。
            LiveTestHome.CodexLegacyTokenCount(t + 10_100,
                LiveTestHome.Usage(1_000, 100, 200, 5, 10),
                LiveTestHome.Usage(1_000, 100, 200, 5, 10))
        });

        var reader = home.Reader();
        var result = await reader.RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);

        var response = Assert.Single(result.Responses);
        Assert.Equal("resp-1", response.Key);
        Assert.Equal("codex", response.SourceId);
        Assert.Equal(path, response.AgentId);
        Assert.Equal("thread-m", response.SessionId);
        Assert.Equal("gpt-test", response.Model);
        Assert.Equal(t + 2_000, response.StartMs);
        Assert.Equal(t + 10_000, response.EndMs);
        Assert.Equal(1_000, response.InputTokens);
        Assert.Equal(200, response.CachedInputTokens);
        Assert.Equal(5, response.CacheWriteInputTokens);
        Assert.Equal(100, response.OutputTokens);
        Assert.Equal(10, response.ReasoningTokens);
        Assert.Equal(t + 3_000, response.FirstContentMs);
        Assert.True(response.Final);

        var agent = Assert.Single(result.Agents);
        Assert.Equal(path, agent.Id);
        Assert.Equal("codex", agent.SourceId);
        Assert.Equal("thread-m", agent.SessionId);
        Assert.Equal("gpt-test", agent.Model);
        Assert.Equal(LiveAgentPhase.Tools, agent.Phase);
        Assert.Null(agent.InFlightStartMs);
        Assert.Equal(t + 10_100, agent.LastLineMs);
        Assert.Equal("project", agent.Project);
        Assert.False(agent.IsSubagent);

        var codexStatus = result.Sources.Single(s => s.SourceId == "codex");
        Assert.True(codexStatus.Enabled);
        Assert.True(codexStatus.RootExists);
        Assert.Equal(1, codexStatus.FileCount);
        Assert.Equal(1, codexStatus.ResponseCount);
        Assert.Equal(1, codexStatus.AgentCount);
        Assert.Equal(1, codexStatus.MalformedLines);
        var dshStatus = result.Sources.Single(s => s.SourceId == "dsh");
        Assert.False(dshStatus.Enabled);
        Assert.Equal(0, dshStatus.FileCount);

        // 文件没变：再次读取不会重复产出。
        var again = await reader.RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        Assert.Single(again.Responses);

        // 追加一条工具输出：进入 Generating，pendingStart 由该输入行决定。
        home.AppendLines(path, new[] { LiveTestHome.CodexToolCallOutput(t + 12_000) }, home.Now + 500);
        var generating = await reader.RefreshAsync(home.Now + 500, codexEnabled: true, dshEnabled: false);
        var genAgent = Assert.Single(generating.Agents);
        Assert.Equal(LiveAgentPhase.Generating, genAgent.Phase);
        Assert.Equal(t + 12_000, genAgent.InFlightStartMs);
        Assert.Equal(t + 12_000, genAgent.LastLineMs);
        Assert.Single(generating.Responses);

        // task_complete → idle。
        home.AppendLines(path, new[] { LiveTestHome.CodexTaskComplete(t + 13_000) }, home.Now + 1_000);
        var idle = await reader.RefreshAsync(home.Now + 1_000, codexEnabled: true, dshEnabled: false);
        var idleAgent = Assert.Single(idle.Agents);
        Assert.Equal(LiveAgentPhase.Idle, idleAgent.Phase);
        Assert.Null(idleAgent.InFlightStartMs);
        Assert.Equal(t + 13_000, idleAgent.LastLineMs);
    }

    [Fact]
    public async Task Legacy_token_count_uses_total_delta_and_ignores_duplicate_events()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-legacy.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-l"),
            LiveTestHome.CodexTurnContext(t + 1_000, "legacy-model"),
            LiveTestHome.CodexTaskStarted(t + 2_000),
            LiveTestHome.CodexReasoning(t + 3_000),
            LiveTestHome.CodexLegacyTokenCount(t + 5_000,
                LiveTestHome.Usage(100, 30, total: 130),
                LiveTestHome.Usage(100, 30, total: 130)),
            LiveTestHome.CodexTaskStarted(t + 6_000),
            LiveTestHome.CodexReasoning(t + 7_000),
            LiveTestHome.CodexLegacyTokenCount(t + 10_000,
                LiveTestHome.Usage(200, 50, total: 250),
                LiveTestHome.Usage(120, 20, total: 140)),
            // 与上一条完全相同：delta.total_tokens == 0 → 忽略。
            LiveTestHome.CodexLegacyTokenCount(t + 11_000,
                LiveTestHome.Usage(200, 50, total: 250),
                LiveTestHome.Usage(120, 20, total: 140)),
            LiveTestHome.CodexEnvelope(t + 12_000, "event_msg",
                new Dictionary<string, object?> { ["type"] = "turn_aborted" })
        });

        var reader = home.Reader();
        var result = await reader.RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);

        Assert.Equal(2, result.Responses.Count);
        var first = result.Responses[0];
        Assert.Equal("codex-legacy:thread-l:130", first.Key);
        Assert.Equal(t + 2_000, first.StartMs);
        Assert.Equal(t + 5_000, first.EndMs);
        Assert.Equal(t + 3_000, first.FirstContentMs);
        Assert.Equal(100, first.InputTokens);
        Assert.Equal(30, first.OutputTokens);
        Assert.Equal("legacy-model", first.Model);

        var second = result.Responses[1];
        Assert.Equal("codex-legacy:thread-l:250", second.Key);
        Assert.Equal(t + 6_000, second.StartMs);
        Assert.Equal(t + 10_000, second.EndMs);
        Assert.Equal(t + 7_000, second.FirstContentMs);
        Assert.Equal(100, second.InputTokens); // delta.input = 200 - 100
        Assert.Equal(20, second.OutputTokens); // delta.output = 50 - 30
        Assert.True(second.Final);

        var agent = Assert.Single(result.Agents);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.Equal(t + 12_000, agent.LastLineMs);
    }

    [Fact]
    public async Task Input_lines_from_messages_and_call_output_control_start_phase_and_first_content()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-inputs.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-i"),
            LiveTestHome.CodexTurnContext(t + 500, "input-model"),
            LiveTestHome.CodexMessage(t + 1_000, "user"),
            LiveTestHome.CodexMessage(t + 2_000, "assistant"),
            LiveTestHome.CodexModernUsage(t + 5_000, "msg-1", "thread-i", "input-model", 10, 20),
            LiveTestHome.CodexUserMessageEvent(t + 6_000),
            LiveTestHome.CodexEnvelope(t + 7_000, "response_item", new Dictionary<string, object?>
            {
                ["type"] = "function_call"
            }),
            LiveTestHome.CodexModernUsage(t + 9_000, "msg-2", "thread-i", "input-model", 11, 22)
        });

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        Assert.Equal(2, result.Responses.Count);

        Assert.Equal(t + 1_000, result.Responses[0].StartMs);
        Assert.Equal(t + 2_000, result.Responses[0].FirstContentMs);
        Assert.Equal(t + 5_000, result.Responses[0].EndMs);

        Assert.Equal(t + 6_000, result.Responses[1].StartMs);
        Assert.Equal(t + 7_000, result.Responses[1].FirstContentMs);
        Assert.Equal(t +9_000, result.Responses[1].EndMs);

        var agent = Assert.Single(result.Agents);
        Assert.Equal(LiveAgentPhase.Tools, agent.Phase);
    }

    [Fact]
    public async Task Copied_history_before_file_creation_is_ignored()
    {
        using var home = new LiveTestHome();
        var t = home.T0 + 20_000;
        home.WriteCodex("sessions/2026/12/17/rollout-copied.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-copy"),
            LiveTestHome.CodexTaskStarted(t - 5_000),
            LiveTestHome.CodexReasoning(t - 4_000),
            LiveTestHome.CodexModernUsage(t - 3_000, "copied", "thread-copy", "m", 10, 10),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 3_000, "fresh", "thread-copy", "m", 10, 20)
        });

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        var response = Assert.Single(result.Responses);
        Assert.Equal("fresh", response.Key);
        Assert.Equal(t + 1_000, response.StartMs);
        Assert.Equal(t + 3_000, response.EndMs);
    }

    [Fact]
    public async Task Subagent_history_ordinal_skips_inherited_records_and_marks_agent_as_subagent()
    {
        using var home = new LiveTestHome();
        var t = home.T0 + 20_000;
        home.WriteCodex("sessions/2026/12/17/subagents/rollout-ordinal.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-sub", threadSource: "subagent", startOrdinal: 5, ordinal: 0),
            LiveTestHome.CodexTaskStarted(t + 1_000, ordinal: 2),
            LiveTestHome.CodexModernUsage(t + 2_000, "inherited", "thread-sub", "m", 10, 10, ordinal: 3),
            LiveTestHome.CodexTaskStarted(t + 3_000, ordinal: 5),
            LiveTestHome.CodexReasoning(t + 3_500, ordinal: 6),
            LiveTestHome.CodexModernUsage(t + 5_000, "kept", "thread-sub", "m", 10, 20, ordinal: 7)
        });

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        var response = Assert.Single(result.Responses);
        Assert.Equal("kept", response.Key);
        Assert.Equal(t + 3_000, response.StartMs);
        Assert.Equal(t + 3_500, response.FirstContentMs);
        Assert.Equal(t + 5_000, response.EndMs);
        Assert.True(Assert.Single(result.Agents).IsSubagent);
    }

    [Fact]
    public async Task First_file_to_emit_a_key_keeps_it_across_files()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        // A 的 mtime 更早，按 mtime 升序先读 → A 拥有这个 key。
        home.WriteCodex("sessions/2026/12/17/a.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-a"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexModernUsage(t + 5_000, "same-key", "thread-a", "m", 10, 10)
        }, home.Now - 1_000);
        home.WriteCodex("sessions/2026/12/17/b.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-b"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexModernUsage(t + 6_000, "same-key", "thread-b", "m", 99, 99)
        }, home.Now);

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        var response = Assert.Single(result.Responses);
        Assert.Equal(10, response.OutputTokens);
        Assert.Equal(10, response.InputTokens);
        Assert.Equal("thread-a", response.SessionId);
    }

    [Fact]
    public async Task Files_older_than_two_days_are_not_discovered_or_read()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/01/old.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-old"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexModernUsage(t + 5_000, "old-key", "thread-old", "m", 10, 10)
        }, home.Now - 3L * 24 * 60 * 60 * 1000);

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        Assert.Empty(result.Responses);
        Assert.Empty(result.Agents);
        Assert.Equal(0, result.Sources.Single(s => s.SourceId == "codex").FileCount);
        Assert.True(result.Sources.Single(s => s.SourceId == "codex").RootExists);
    }
}

public sealed class CodexArchiveAndSubagentTests
{
    [Fact]
    public async Task Compressed_jsonl_zst_archive_is_decompressed_as_a_whole_file()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var text = string.Join("\n", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-z"),
            LiveTestHome.CodexTurnContext(t + 500, "zip-model"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 5_000, "zip-key", "thread-z", "zip-model", 123, 45, 7, 3, 9)
        }) + "\n";
        var compressed = LiveTestHome.ZstdFrame(text);
        var path = home.CodexFile("sessions/2026/12/17/rollout-zip.jsonl.zst");
        LiveTestHome.WriteBytes(path, compressed, home.Now);

        var reader = home.Reader();
        var result = await reader.RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        var response = Assert.Single(result.Responses);
        Assert.Equal("zip-key", response.Key);
        Assert.Equal(123, response.InputTokens);
        Assert.Equal(45, response.OutputTokens);
        Assert.Equal(7, response.CachedInputTokens);
        Assert.Equal(3, response.CacheWriteInputTokens);
        Assert.Equal(9, response.ReasoningTokens);
        Assert.Equal(t + 1_000, response.StartMs);
        Assert.Equal(t + 1_500, response.FirstContentMs);
        Assert.Equal(t + 5_000, response.EndMs);
        Assert.Equal(LiveAgentPhase.Tools, Assert.Single(result.Agents).Phase);
        Assert.Equal("zip-model", Assert.Single(result.Agents).Model);

        // 未变化的压缩文件复用状态，不重复产出。
        var again = await reader.RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        Assert.Single(again.Responses);
        Assert.Equal("zip-key", again.Responses[0].Key);
    }

    [Fact]
    public async Task Parent_and_subagent_responses_count_independently_without_inherited_duplicates()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-parent.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-parent", ordinal: 0),
            LiveTestHome.CodexTaskStarted(t + 1_000, ordinal: 1),
            LiveTestHome.CodexReasoning(t + 1_500, ordinal: 2),
            LiveTestHome.CodexModernUsage(t + 5_000, "parent-key", "thread-parent", "m", 10, 20, ordinal: 3)
        }, home.Now - 1_000);
        home.WriteCodex("sessions/2026/12/17/subagents/rollout-child.jsonl", new[]
        {
            LiveTestHome.CodexEnvelope(t, "session_meta", new()
            {
                ["id"] = "thread-child",
                ["subagent_history_start_ordinal"] = 6,
                ["source"] = new { subagent = new { thread_spawn = new { parent_thread_id = "thread-parent" } } }
            }, ordinal: 0),
            // 复制的父会话历史（ordinal 低于 6）在去重前就被丢弃，不影响子 agent 的 pending 状态。
            LiveTestHome.CodexTaskStarted(t + 1_000, ordinal: 1),
            LiveTestHome.CodexReasoning(t + 1_500, ordinal: 2),
            LiveTestHome.CodexModernUsage(t + 5_000, "parent-key", "thread-child", "m", 10, 20, ordinal: 3),
            // 子 agent 自己的请求。
            LiveTestHome.CodexTaskStarted(t + 6_000, ordinal: 6),
            LiveTestHome.CodexReasoning(t + 6_500, ordinal: 7),
            LiveTestHome.CodexModernUsage(t + 9_000, "child-key", "thread-child", "m", 30, 40, ordinal: 8)
        }, home.Now);

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: true, dshEnabled: false);
        Assert.Equal(2, result.Responses.Count);
        Assert.Equal(new[] { "parent-key", "child-key" }, result.Responses.Select(r => r.Key).ToArray());
        var child = result.Responses.Single(r => r.Key == "child-key");
        Assert.Equal(t + 6_000, child.StartMs);
        Assert.Equal(t + 6_500, child.FirstContentMs);
        Assert.Equal(40, child.OutputTokens);
        Assert.Equal(2, result.Agents.Count);
        Assert.Equal("thread-parent", Assert.Single(result.Agents, a => a.IsSubagent).ParentSessionId);
        Assert.Single(result.Agents, a => !a.IsSubagent);
        var frame = new LiveSpeedEngine().Compute(result.Responses, result.Agents, home.Now, home.Day);
        var group = Assert.Single(frame.Sources[0].Conversations);
        Assert.Equal(2, group.Members.Count);
        Assert.Equal(60, group.OutputTokensToday);
    }
}
