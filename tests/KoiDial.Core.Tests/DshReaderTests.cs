using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public sealed class DshReaderTests
{
    [Fact]
    public async Task Top_level_events_produce_usage_with_cache_input_and_phase_transitions()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteDsh("sessions/--proj--/session-top/session.v4.jsonl", new[]
        {
            LiveTestHome.DshHeader(t, "s-top", "/Users/test/dsh-project"),
            "{ broken json line",
            LiveTestHome.DshRequestHeader(t + 1_000, "dsh-model-a", seq: 1),
            LiveTestHome.DshStepStart(t + 2_000, seq: 2),
            LiveTestHome.DshAssistantMessage(t + 5_000, seq: 3, id: "m1", model: null,
                input: 100, output: 20, cacheRead: 30, cacheWrite: 5),
            LiveTestHome.DshTurnEnd(t + 6_000, seq: 4)
        });

        var reader = home.Reader();
        var result = await reader.RefreshAsync(home.Now, codexEnabled: false, dshEnabled: true);

        var response = Assert.Single(result.Responses);
        Assert.Equal("m1", response.Key);
        Assert.Equal("dsh", response.SourceId);
        Assert.Equal(path, response.AgentId);
        Assert.Equal("s-top", response.SessionId);
        Assert.Equal("dsh-model-a", response.Model); // message.source.model 缺失时回退 request/header
        Assert.Equal(t + 2_000, response.StartMs);
        Assert.Equal(t + 5_000, response.EndMs);
        Assert.Equal(135, response.InputTokens); // 100 + cacheRead 30 + cacheWrite 5
        Assert.Equal(30, response.CachedInputTokens);
        Assert.Equal(5, response.CacheWriteInputTokens);
        Assert.Equal(20, response.OutputTokens);
        Assert.Equal(0, response.ReasoningTokens);
        Assert.Null(response.FirstContentMs);
        Assert.True(response.Final);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("s-top", agent.SessionId);
        Assert.Equal("dsh-model-a", agent.Model);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.Equal("dsh-project", agent.Project);
        Assert.Equal(t + 6_000, agent.LastLineMs);
        Assert.False(agent.IsSubagent);

        var status = result.Sources.Single(s => s.SourceId == "dsh");
        Assert.Equal(1, status.FileCount);
        Assert.Equal(1, status.ResponseCount);
        Assert.Equal(1, status.AgentCount);
        Assert.Equal(1, status.MalformedLines);

        // 第二个 step：content 里有 tool-call → Tools；assistant message 用 source.model 覆盖当前模型。
        home.AppendLines(path, new[]
        {
            LiveTestHome.DshStepStart(t + 7_000, seq: 5),
            LiveTestHome.DshAssistantMessage(t + 9_000, seq: 6, id: "m2", model: "dsh-model-b",
                input: 50, output: 10, toolCall: true)
        }, home.Now + 100);

        var second = await reader.RefreshAsync(home.Now + 100, codexEnabled: false, dshEnabled: true);
        Assert.Equal(2, second.Responses.Count);
        Assert.Equal("dsh-model-b", second.Responses[1].Model);
        Assert.Equal(t + 7_000, second.Responses[1].StartMs);
        Assert.Equal(50, second.Responses[1].InputTokens);
        var toolsAgent = Assert.Single(second.Agents);
        Assert.Equal(LiveAgentPhase.Tools, toolsAgent.Phase);
        Assert.Null(toolsAgent.InFlightStartMs);

        home.AppendLines(path, new[] { LiveTestHome.DshTurnEnd(t + 10_000, seq: 7) }, home.Now + 200);
        var third = await reader.RefreshAsync(home.Now + 200, codexEnabled: false, dshEnabled: true);
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single(third.Agents).Phase);
        Assert.Equal(2, third.Responses.Count); // 没有重复计数
    }

    [Fact]
    public async Task Snapshot_wrapper_and_event_wrapper_are_both_supported()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var header = new Dictionary<string, object?>
        {
            ["id"] = "s-snap",
            ["createdAt"] = t,
            ["cwd"] = "/Users/test/snap-project",
            ["origin"] = "subagent",
            ["delegationDepth"] = 2,
            ["parentSession"] = "parent-session"
        };
        var records = string.Join(",", new[]
        {
            LiveTestHome.DshEvent("request/header", t + 500, new Dictionary<string, object?>
            {
                ["header"] = new Dictionary<string, object?>
                {
                    ["config"] = new Dictionary<string, object?> { ["model"] = "snap-model" }
                }
            }, seq: 1, wrapper: "event"),
            LiveTestHome.DshStepStart(t + 1_000, seq: 2),
            LiveTestHome.DshEvent("assistant/message", t + 5_000, new Dictionary<string, object?>
            {
                ["message"] = new Dictionary<string, object?>
                {
                    ["id"] = "snap-m1",
                    ["content"] = new[] { new Dictionary<string, object?> { ["type"] = "tool-call" } }
                },
                ["usage"] = new Dictionary<string, object?>
                {
                    ["inputTokens"] = 10,
                    ["outputTokens"] = 20,
                    ["cacheReadTokens"] = 4,
                    ["cacheWriteTokens"] = 2
                }
            }, seq: 3, wrapper: "event")
        });
        var snapshotLine = "{\"type\":\"snapshot\",\"header\":" + JsonSerializer.Serialize(header)
                           + ",\"records\":[" + records + "]}";
        home.WriteDsh("sessions/--snap--/session-snap/session.v4.jsonl", new[] { snapshotLine });

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: false, dshEnabled: true);
        var response = Assert.Single(result.Responses);
        Assert.Equal("snap-m1", response.Key);
        Assert.Equal("s-snap", response.SessionId);
        Assert.Equal("snap-model", response.Model);
        Assert.Equal(t + 1_000, response.StartMs);
        Assert.Equal(t + 5_000, response.EndMs);
        Assert.Equal(16, response.InputTokens);
        Assert.Equal(4, response.CachedInputTokens);
        Assert.Equal(2, response.CacheWriteInputTokens);
        Assert.Equal(20, response.OutputTokens);
        Assert.Null(response.FirstContentMs);

        var agent = Assert.Single(result.Agents);
        Assert.True(agent.IsSubagent);
        Assert.Equal("parent-session", agent.ParentSessionId);
        Assert.Equal("snap-project", agent.Project);
        Assert.Equal(LiveAgentPhase.Tools, agent.Phase);
    }

    [Fact]
    public async Task Fork_inherited_history_before_createdAt_is_ignored()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var created = t + 100_000;
        home.WriteDsh("sessions/--fork--/session-fork/session.v4.jsonl", new[]
        {
            LiveTestHome.DshHeader(created, "s-fork", "/Users/test/fork-project"),
            LiveTestHome.DshStepStart(t + 1_000, seq: 1),
            LiveTestHome.DshAssistantMessage(t + 2_000, seq: 2, id: "inherited", model: "m", input: 999, output: 999),
            LiveTestHome.DshStepStart(t + 100_000, seq: 3),
            LiveTestHome.DshAssistantMessage(t + 103_000, seq: 4, id: "fresh", model: "m", input: 10, output: 20)
        });

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: false, dshEnabled: true);
        var response = Assert.Single(result.Responses);
        Assert.Equal("fresh", response.Key);
        Assert.Equal(t + 100_000, response.StartMs);
        Assert.Equal(t + 103_000, response.EndMs);
        Assert.Equal(10, response.InputTokens);
        Assert.Equal(20, response.OutputTokens);
    }

    [Fact]
    public async Task Dsh_files_are_sequence_of_independent_zstd_frames_and_tail_incrementally()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.DshFile("sessions/--zstd--/session-z/session.v4.jsonl.zstd");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var initial = Concat(
            LiveTestHome.ZstdFrame(LiveTestHome.DshHeader(t, "s-zstd", "/Users/test/zstd-project")),
            LiveTestHome.ZstdFrame(LiveTestHome.DshRequestHeader(t + 1_000, "zstd-model")),
            LiveTestHome.ZstdFrame(LiveTestHome.DshStepStart(t + 2_000, seq: 2)));
        LiveTestHome.WriteBytes(path, initial, home.Now);

        var reader = home.Reader();
        var first = await reader.RefreshAsync(home.Now, codexEnabled: false, dshEnabled: true);
        Assert.Empty(first.Responses);
        var generating = Assert.Single(first.Agents);
        Assert.Equal(LiveAgentPhase.Generating, generating.Phase);
        Assert.Equal(t + 2_000, generating.InFlightStartMs);

        // 追加一个完整帧：应有第一条 response。
        LiveTestHome.AppendBytes(path,
            LiveTestHome.ZstdFrame(LiveTestHome.DshAssistantMessage(t + 5_000, seq: 3, id: "z1", model: "zstd-model",
                input: 10, output: 20)), home.Now + 100);
        var second = await reader.RefreshAsync(home.Now + 100, codexEnabled: false, dshEnabled: true);
        var response = Assert.Single(second.Responses);
        Assert.Equal("z1", response.Key);
        Assert.Equal(t + 2_000, response.StartMs);
        Assert.Equal(t + 5_000, response.EndMs);

        // 新一帧的前半截先到的：等待，不报错、不吐半条 response。
        var nextStep = LiveTestHome.ZstdFrame(LiveTestHome.DshStepStart(t + 6_000, seq: 4));
        var assistantFrame = LiveTestHome.ZstdFrame(LiveTestHome.DshAssistantMessage(t + 9_000, seq: 5, id: "z2",
            model: "zstd-model", input: 50, output: 10));
        LiveTestHome.AppendBytes(path, Concat(nextStep, assistantFrame[..(assistantFrame.Length / 2)]), home.Now + 200);
        var partial = await reader.RefreshAsync(home.Now + 200, codexEnabled: false, dshEnabled: true);
        Assert.Single(partial.Responses);
        Assert.Equal(LiveAgentPhase.Generating, Assert.Single(partial.Agents).Phase);

        // 补上剩余字节：帧完整后出现第二条 response。
        LiveTestHome.AppendBytes(path, assistantFrame[(assistantFrame.Length / 2)..], home.Now + 300);
        var complete = await reader.RefreshAsync(home.Now + 300, codexEnabled: false, dshEnabled: true);
        Assert.Equal(2, complete.Responses.Count);
        Assert.Equal("z2", complete.Responses[1].Key);
        Assert.Equal(t + 6_000, complete.Responses[1].StartMs);
        Assert.Equal(t + 9_000, complete.Responses[1].EndMs);
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single(complete.Agents).Phase);
        Assert.Equal(0, complete.Sources.Single(s => s.SourceId == "dsh").MalformedLines);
    }

    [Fact]
    public async Task Cross_file_dsh_dedupe_keeps_the_first_file_by_mtime_then_path()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteDsh("sessions/--a--/session-a/session.v4.jsonl", new[]
        {
            LiveTestHome.DshHeader(t, "sa"),
            LiveTestHome.DshStepStart(t + 1_000, 1),
            LiveTestHome.DshAssistantMessage(t + 5_000, 2, "shared-dsh", "m", 10, 10)
        }, home.Now - 1_000);
        home.WriteDsh("sessions/--b--/session-b/session.v4.jsonl", new[]
        {
            LiveTestHome.DshHeader(t, "sb"),
            LiveTestHome.DshStepStart(t + 1_000, 1),
            LiveTestHome.DshAssistantMessage(t + 6_000, 2, "shared-dsh", "m", 99, 99)
        }, home.Now);

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: false, dshEnabled: true);
        var response = Assert.Single(result.Responses);
        Assert.Equal(10, response.OutputTokens);
        Assert.Equal(10, response.InputTokens);
        Assert.Equal("sa", response.SessionId);
    }

    [Fact]
    public async Task Missing_message_id_falls_back_to_dsh_session_and_seq()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteDsh("sessions/--seq--/session-seq/session.v4.jsonl", new[]
        {
            LiveTestHome.DshHeader(t, "s-seq"),
            LiveTestHome.DshStepStart(t + 1_000, 1),
            LiveTestHome.DshAssistantMessage(t + 2_000, 42, null, "m", 10, 20)
        });

        var result = await home.Reader().RefreshAsync(home.Now, codexEnabled: false, dshEnabled: true);
        Assert.Equal("dsh:s-seq:42", Assert.Single(result.Responses).Key);
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var length = parts.Sum(p => p.Length);
        var result = new byte[length];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }
}
