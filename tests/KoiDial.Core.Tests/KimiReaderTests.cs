using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public class KimiReaderTests
{
    private static readonly string[] KimiOnly = ["kimi"];
    private const string MainPath = ".kimi-code/sessions/wd_nova/sess-kimi/agents/main/wire.jsonl";

    private static string Json(Dictionary<string, object?> value) => JsonSerializer.Serialize(value);

    private static string LlmRequest(long ts, string model = "kimi-k2.5") => Json(new()
    {
        ["type"] = "llm.request", ["time"] = ts, ["agentId"] = "main", ["provider"] = "moonshot",
        ["model"] = model, ["kind"] = "loop"
    });

    private static Dictionary<string, object?> Usage(long inputOther, long output, long read, long write) => new()
    {
        ["inputOther"] = inputOther, ["output"] = output, ["inputCacheRead"] = read, ["inputCacheCreation"] = write
    };

    private static string AssistantMessage(long ts, string id, long inputOther, long output, long read, long write,
        bool toolCalls = false, bool nested = false)
    {
        var message = new Dictionary<string, object?>
        {
            ["role"] = "assistant", ["id"] = id, ["content"] = Array.Empty<object>(),
            ["toolCalls"] = toolCalls ? new object?[] { new Dictionary<string, object?> { ["id"] = "t1" } } : Array.Empty<object>(),
            ["usage"] = Usage(inputOther, output, read, write),
            ["llmTiming"] = new Dictionary<string, object?>
            {
                ["llmFirstTokenLatencyMs"] = 500, ["llmStreamDurationMs"] = 3500
            }
        };
        if (!nested)
        {
            return Json(new() { ["type"] = "context.append_message", ["time"] = ts, ["agentId"] = "main", ["message"] = message });
        }

        return Json(new()
        {
            ["type"] = "human.agent.message.appended", ["time"] = ts, ["agentId"] = "main",
            ["message"] = new Dictionary<string, object?>
            {
                ["message"] = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = Array.Empty<object>() },
                ["meta"] = new Dictionary<string, object?>
                {
                    ["messageId"] = id,
                    ["usage"] = Usage(inputOther, output, read, write),
                    ["model"] = new Dictionary<string, object?> { ["provider"] = "moonshot", ["model"] = "kimi-k2.5" }
                }
            }
        });
    }

    private static string Write(LiveTestHome home, IEnumerable<string> lines, string relative = MainPath,
        string? cwd = "/projects/nova")
    {
        var path = Path.Combine(home.Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);
        var state = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(path)!)!)!, "state.json");
        if (cwd is not null)
        {
            File.WriteAllText(state, Json(new() { ["cwd"] = cwd, ["createdAt"] = home.T0 }));
        }

        return path;
    }

    private static HistoryLogReader Reader(LiveTestHome home) =>
        new(home.CodexHome, home.DshHome, userHome: home.Root);

    [Fact]
    public async Task Llm_request_starts_the_response_and_assistant_message_supplies_kimi_usage()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Json(new() { ["type"] = "metadata", ["created_at"] = t }),
            LlmRequest(t + 1_000),
            AssistantMessage(t + 4_000, "k-m1", 100, 80, 20, 10)
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, KimiOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal("kimi", response.SourceId);
        Assert.Equal("kimi:k-m1", response.Key);
        Assert.Equal(t + 1_000, response.StartMs);
        Assert.Equal(t + 4_000, response.EndMs);
        Assert.Equal(130, response.InputTokens);
        Assert.Equal(20, response.CachedInputTokens);
        Assert.Equal(10, response.CacheWriteInputTokens);
        Assert.Equal(80, response.OutputTokens);
        Assert.True(response.Final);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("kimi-k2.5", agent.Model);
        Assert.Equal("nova", agent.Project);
        Assert.Equal("sess-kimi", agent.SessionId);
        Assert.False(agent.IsSubagent);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.Equal(1, result.Sources.Single(s => s.SourceId == "kimi").FileCount);
    }

    [Fact]
    public async Task Step_end_and_message_mirror_produce_one_response_and_tool_finish_is_tools()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Json(new() { ["type"] = "config.update", ["time"] = t, ["environmentDisclosure"] = new Dictionary<string, object?> { ["cwd"] = "/projects/nova" } }),
            LlmRequest(t + 1_000),
            Json(new()
            {
                ["type"] = "context.append_loop_event", ["time"] = t + 6_000, ["agentId"] = "main",
                ["event"] = new Dictionary<string, object?>
                {
                    ["type"] = "step.end", ["uuid"] = "step-1", ["messageId"] = "k-m2", ["finishReason"] = "tool_calls",
                    ["usage"] = Usage(200, 120, 80, 20), ["llmFirstTokenLatencyMs"] = 700, ["llmStreamDurationMs"] = 2500
                }
            }),
            AssistantMessage(t + 6_000, "k-m2", 200, 120, 80, 20, toolCalls: true)
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, KimiOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal("kimi:k-m2", response.Key);
        Assert.Equal(t + 1_000, response.StartMs);
        Assert.Equal(t + 6_000, response.EndMs);
        Assert.Equal(300, response.InputTokens);
        Assert.Equal(120, response.OutputTokens);
        Assert.Equal(LiveAgentPhase.Tools, Assert.Single(result.Agents).Phase);
    }

    [Fact]
    public async Task Human_message_appended_uses_the_nested_meta_usage_and_other_agents_are_ignored()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            LlmRequest(t),
            AssistantMessage(t + 4_000, "k-m3", 50, 60, 10, 0, nested: true),
            Json(new()
            {
                ["type"] = "context.append_message", ["time"] = t + 5_000, ["agentId"] = "agent-other",
                ["message"] = new Dictionary<string, object?>
                {
                    ["role"] = "assistant", ["id"] = "other",
                    ["usage"] = Usage(1, 1, 0, 0)
                }
            })
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, KimiOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal("kimi:k-m3", response.Key);
        Assert.Equal(60, response.OutputTokens);
        Assert.Equal(60, response.InputTokens + 0);
    }

    [Fact]
    public async Task Agent_folder_other_than_main_is_a_subagent()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var relative = ".kimi-code/sessions/wd_nova/sess-kimi/agents/agent-0/wire.jsonl";
        Write(home, [LlmRequest(t), AssistantMessage(t + 1_000, "sub-1", 0, 5, 0, 0)], relative);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, KimiOnly);
        Assert.True(Assert.Single(result.Agents).IsSubagent);
    }
}
