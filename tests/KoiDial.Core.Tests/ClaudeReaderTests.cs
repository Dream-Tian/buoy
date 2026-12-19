using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public class ClaudeReaderTests
{
    private static string UserLine(long ts, string text = "hi", string cwd = "/Users/test/project") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "user",
            ["timestamp"] = LiveTestHome.Iso(ts),
            ["cwd"] = cwd,
            ["sessionId"] = "s-claude",
            ["isSidechain"] = false,
            ["message"] = new Dictionary<string, object?>
            {
                ["role"] = "user",
                ["content"] = text
            }
        });

    private static string ApiRequestLine(long ts) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "api-request",
            ["timestamp"] = LiveTestHome.Iso(ts),
            ["sessionId"] = "s-claude"
        });

    private static string AssistantLine(
        long ts, string messageId, string? stopReason, long output, long input = 2, long cacheRead = 20000,
        long cacheCreate = 1000, long thinking = 60, string model = "claude-opus-5-5",
        bool toolUse = false, bool sidechain = false, string cwd = "/Users/test/project",
        string? uuid = null, string? text = "hello")
    {
        var content = new List<object?> { new Dictionary<string, object?> { ["type"] = "text", ["text"] = text } };
        if (toolUse)
        {
            content.Add(new Dictionary<string, object?> { ["type"] = "tool_use", ["id"] = "t1", ["name"] = "Bash" });
        }

        var message = new Dictionary<string, object?>
        {
            ["id"] = messageId,
            ["type"] = "message",
            ["role"] = "assistant",
            ["model"] = model,
            ["content"] = content,
            ["stop_reason"] = stopReason,
            ["usage"] = new Dictionary<string, object?>
            {
                ["input_tokens"] = input,
                ["cache_creation_input_tokens"] = cacheCreate,
                ["cache_read_input_tokens"] = cacheRead,
                ["output_tokens"] = output,
                ["output_tokens_details"] = new Dictionary<string, object?> { ["thinking_tokens"] = thinking }
            }
        };
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "assistant",
            ["timestamp"] = LiveTestHome.Iso(ts),
            ["cwd"] = cwd,
            ["sessionId"] = "s-claude",
            ["isSidechain"] = sidechain,
            ["uuid"] = uuid ?? "uuid-" + messageId + "-" + ts,
            ["requestId"] = "req-" + messageId,
            ["message"] = message
        });
    }

    private static string Write(string home, string relative, IEnumerable<string> lines, long mtime)
    {
        var path = System.IO.Path.Combine(home, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(mtime).UtcDateTime);
        return path;
    }

    private static HistoryLogReader Reader(LiveTestHome home) =>
        new(home.CodexHome, home.DshHome, userHome: home.Root);

    private static readonly string[] ClaudeOnly = ["claude"];

    [Fact]
    public async Task Assistant_snapshots_merge_and_history_counts_the_final_values_once()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var file = Write(home.Root, ".claude/projects/-Users-test-project/session.jsonl",
        [
            UserLine(t),
            ApiRequestLine(t + 50),
            AssistantLine(t + 4_000, "msg_A", null, 150)
        ], home.Now);

        var store = System.IO.Path.Combine(home.Root, "usage-history.json");
        using var reader = Reader(home);

        var first = await reader.ReadLiveAsync(home.Now, ClaudeOnly);
        var partial = Assert.Single(first.Responses);
        Assert.Equal("claude:msg_A", partial.Key);
        Assert.Equal("claude", partial.SourceId);
        Assert.Equal(t + 50, partial.StartMs);
        Assert.Equal(t + 4_000, partial.EndMs);
        Assert.Equal(2 + 1000 + 20000, partial.InputTokens);
        Assert.Equal(20000, partial.CachedInputTokens);
        Assert.Equal(1000, partial.CacheWriteInputTokens);
        Assert.Equal(150, partial.OutputTokens);
        Assert.Equal(60, partial.ReasoningTokens);
        Assert.Equal(t + 4_000, partial.FirstContentMs);
        Assert.False(partial.Final);

        var agent = Assert.Single(first.Agents);
        Assert.Equal(LiveAgentPhase.Generating, agent.Phase);
        Assert.Equal("claude-opus-5-5", agent.Model);
        Assert.Equal("project", agent.Project);
        Assert.Equal("s-claude", agent.SessionId);
        Assert.False(agent.IsSubagent);
        var claudeStatus = first.Sources.Single(s => s.SourceId == "claude");
        Assert.True(claudeStatus.Enabled);
        Assert.True(claudeStatus.RootExists);
        Assert.Equal(1, claudeStatus.FileCount);
        Assert.Equal(1, claudeStatus.ResponseCount);
        Assert.Equal(1, claudeStatus.AgentCount);

        // 绑定磁盘索引后 Key 会变成摘要；先用内存索引断言原始 key。
        var history = new KoiDial.History.DailyUsageHistory(store, reader, nowMs: () => home.Now);

        // 追加这一条消息的最后一块（usage 变大、带 stop_reason=tool_use）：同一 key 应更新而不是新增。
        await File.AppendAllLinesAsync(file,
        [
            AssistantLine(t + 6_000, "msg_A", "tool_use", 300, toolUse: true)
        ]);
        File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeMilliseconds(home.Now + 100).UtcDateTime);

        var second = await reader.ReadLiveAsync(home.Now + 500, ClaudeOnly);
        var final = Assert.Single(second.Responses);
        Assert.Equal(t + 4_000, final.FirstContentMs);
        Assert.Equal(t + 6_000, final.EndMs);
        Assert.Equal(300, final.OutputTokens);
        Assert.True(final.Final);
        Assert.Equal(LiveAgentPhase.Tools, Assert.Single(second.Agents).Phase);

        // 历史按最终值只算一次（150 的中间快照不能和 300 相加）。
        var result = await history.RefreshAsync(ClaudeOnly, retentionDays: 0);
        var row = Assert.Single(result.Rows);
        Assert.Equal("claude", row.SourceId);
        Assert.Equal(1, row.Requests);
        Assert.Equal(300, row.OutputTokens);
        Assert.Equal(300, row.MeasuredOutputTokens);
        Assert.Equal(t + 6_000 - (t + 50), row.MeasuredMs);
    }

    [Fact]
    public async Task Copied_message_in_another_file_is_counted_once()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home.Root, ".claude/projects/-proj/a.jsonl",
        [
            UserLine(t),
            AssistantLine(t + 1_000, "msg_dup", "end_turn", 100)
        ], home.Now - 2_000);
        Write(home.Root, ".claude/projects/-proj/b.jsonl",
        [
            UserLine(t),
            AssistantLine(t + 1_000, "msg_dup", "end_turn", 100, uuid: "copy-uuid"),
            UserLine(t + 10_000),
            AssistantLine(t + 12_000, "msg_new", "end_turn", 40, cacheRead: 0, cacheCreate: 0, thinking: 0)
        ], home.Now);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now + 1_000, ClaudeOnly);
        Assert.Equal(2, result.Responses.Count);
        var duplicated = result.Responses.Single(r => r.Key == "claude:msg_dup");
        Assert.Equal(100, duplicated.OutputTokens);
        Assert.Equal(40, result.Responses.Single(r => r.Key == "claude:msg_new").OutputTokens);
    }

    [Fact]
    public async Task Subagent_directory_and_sidechain_lines_are_flagged()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home.Root, ".claude/projects/-proj/session/subagents/agent-1.jsonl",
        [
            AssistantLine(t, "sub-1", "end_turn", 10, sidechain: true)
        ], home.Now);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, ClaudeOnly);
        var agent = Assert.Single(result.Agents);
        Assert.True(agent.IsSubagent);
        Assert.Equal(10, Assert.Single(result.Responses).OutputTokens);
    }

    [Fact]
    public async Task Synthetic_line_does_not_create_a_response_and_api_error_ends_the_turn()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home.Root, ".claude/projects/-proj/s.jsonl",
        [
            UserLine(t),
            AssistantLine(t + 1_000, "msg_syn", "stop_sequence", 0, model: "<synthetic>"),
            UserLine(t + 5_000),
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["type"] = "assistant",
                ["timestamp"] = LiveTestHome.Iso(t + 6_000),
                ["isApiErrorMessage"] = true,
                ["message"] = new Dictionary<string, object?>
                {
                    ["id"] = "api_err",
                    ["model"] = "<synthetic>",
                    ["stop_reason"] = "stop_sequence",
                    ["usage"] = new Dictionary<string, object?> { ["input_tokens"] = 0, ["output_tokens"] = 0 }
                }
            })
        ], home.Now);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, ClaudeOnly);
        Assert.Empty(result.Responses);
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single(result.Agents).Phase);
    }

    private static readonly string[] QoderOnly = ["qoder"];

    [Fact]
    public async Task Qoder_cli_line_without_usage_keeps_the_start_for_the_line_that_has_usage()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home.Root, ".qoder/projects/-proj/q.jsonl",
        [
            UserLine(t),
            QoderAssistant(t + 200, "q-msg", stopReason: null, usage: null, contentHasToolUse: true),
            QoderAssistant(t + 5_000, "q-msg", stopReason: "end_turn", usage: (1000, 100, 0, 50), contentHasToolUse: false)
        ], home.Now);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, QoderOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal("qoder", response.SourceId);
        Assert.Equal("qodercli:q-msg", response.Key);
        Assert.Equal(t, response.StartMs);
        Assert.Equal(t + 5_000, response.EndMs);
        Assert.Equal(1000, response.InputTokens); // Qoder 的 input_tokens 已含缓存，不能再加一遍
        Assert.Equal(100, response.CachedInputTokens);
        Assert.Equal(50, response.OutputTokens);
        Assert.Null(response.FirstContentMs);
        Assert.Equal("qoder", Assert.Single(result.Agents).SourceId);
    }

    private static string QoderAssistant(long ts, string messageId, string? stopReason,
        (long Input, long Cached, long Write, long Output)? usage, bool contentHasToolUse)
    {
        var content = new List<object?> { new Dictionary<string, object?> { ["type"] = "text", ["text"] = "x" } };
        if (contentHasToolUse)
        {
            content.Add(new Dictionary<string, object?> { ["type"] = "tool_use", ["id"] = "t" });
        }

        var message = new Dictionary<string, object?>
        {
            ["id"] = messageId,
            ["role"] = "assistant",
            ["model"] = "auto",
            ["content"] = content,
            ["stop_reason"] = stopReason
        };
        if (usage is { } u)
        {
            message["usage"] = new Dictionary<string, object?>
            {
                ["input_tokens"] = u.Input,
                ["cache_read_input_tokens"] = u.Cached,
                ["cache_creation_input_tokens"] = u.Write,
                ["output_tokens"] = u.Output
            };
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "assistant",
            ["timestamp"] = LiveTestHome.Iso(ts),
            ["cwd"] = "/Users/test/qoder-project",
            ["sessionId"] = "q-session",
            ["message"] = message
        });
    }
}
