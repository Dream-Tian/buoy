using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public class GrokReaderTests
{
    private static readonly string[] GrokOnly = ["grok"];
    private const string Folder = ".grok/sessions/%2Fprojects%2Fcomet/g-main";

    private static string Json(Dictionary<string, object?> value) => JsonSerializer.Serialize(value);

    private static string Update(long ts, string type, Dictionary<string, object?>? update = null, string? promptId = "g-p1") =>
        Json(new()
        {
            ["timestamp"] = ts / 1000,
            ["method"] = "session/update",
            ["params"] = new Dictionary<string, object?>
            {
                ["sessionId"] = "g-main",
                ["update"] = new Dictionary<string, object?>(update ?? new())
                {
                    ["sessionUpdate"] = type,
                    ["prompt_id"] = promptId
                },
                ["_meta"] = new Dictionary<string, object?>
                {
                    ["eventId"] = "g-main:" + ts,
                    ["agentTimestampMs"] = ts
                }
            }
        });

    private static string TurnCompleted(long ts, string promptId, Dictionary<string, object?> usage, string? model = null)
    {
        var update = new Dictionary<string, object?> { ["usage"] = usage };
        if (model is not null) update["model_id"] = model;
        return Update(ts, "turn_completed", update, promptId);
    }

    private static Dictionary<string, object?> Usage(long input, long output, long cached = 0, long reasoning = 0,
        long seconds = 6, long calls = 1) => new()
    {
        ["inputTokens"] = input, ["outputTokens"] = output, ["cachedReadTokens"] = cached,
        ["cacheCreationTokens"] = 0, ["reasoningTokens"] = reasoning, ["modelCalls"] = calls,
        ["apiDurationMs"] = seconds * 1000
    };

    private static void Write(LiveTestHome home, IEnumerable<string> lines, bool subagent = false,
        string? parent = null, string model = "grok-4.5")
    {
        var directory = Path.Combine(home.Root, Folder);
        Directory.CreateDirectory(directory);
        File.WriteAllLines(Path.Combine(directory, "updates.jsonl"), lines);
        File.SetLastWriteTimeUtc(Path.Combine(directory, "updates.jsonl"),
            DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);
        File.WriteAllText(Path.Combine(directory, "summary.json"), Json(new()
        {
            ["info"] = new Dictionary<string, object?> { ["id"] = "g-main", ["cwd"] = "/Users/dev/projects/comet" },
            ["current_model_id"] = model,
            ["session_kind"] = subagent ? "subagent" : "main",
            ["parent_session_id"] = parent
        }));
    }

    private static HistoryLogReader Reader(LiveTestHome home) =>
        new(home.CodexHome, home.DshHome, userHome: home.Root);

    [Fact]
    public async Task Turn_completion_uses_the_model_bucket_usage_and_api_duration()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Update(t, "user_message_chunk", new() { ["content"] = new Dictionary<string, object?> { ["text"] = "hi" } }),
            TurnCompleted(t + 6_000, "g-p1", new Dictionary<string, object?>
            {
                ["inputTokens"] = 1_500, ["outputTokens"] = 300, ["cachedReadTokens"] = 400,
                ["cacheCreationTokens"] = 0, ["reasoningTokens"] = 30, ["modelCalls"] = 2, ["apiDurationMs"] = 6_000,
                ["modelUsage"] = new Dictionary<string, object?>
                {
                    ["grok-4.5"] = Usage(1_500, 300, 400, 30, 6, 2)
                }
            })
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, GrokOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal("grok", response.SourceId);
        Assert.Equal("grok:g-p1:grok-4.5", response.Key);
        Assert.Equal(t, response.StartMs);
        Assert.Equal(t + 6_000, response.EndMs);
        Assert.Equal(1_500, response.InputTokens);
        Assert.Equal(400, response.CachedInputTokens);
        Assert.Equal(300, response.OutputTokens);
        Assert.Equal(30, response.ReasoningTokens);
        Assert.True(response.Final);
        Assert.Null(response.FirstContentMs);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("comet", agent.Project);
        Assert.Equal("grok-4.5", agent.Model);
        Assert.Equal("g-main", agent.SessionId);
        Assert.False(agent.IsSubagent);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.True(result.Sources.Single(s => s.SourceId == "grok").RootExists);
    }

    [Fact]
    public async Task Model_usage_buckets_each_become_a_response_and_reasoning_apart_is_added()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            TurnCompleted(t + 5_000, "g-p2", new Dictionary<string, object?>
            {
                ["modelUsage"] = new Dictionary<string, object?>
                {
                    ["grok-4.5"] = Usage(1_200, 250, 300, 25, 3),
                    ["grok-4.6"] = Usage(800, 150, 0, 600, 2)
                }
            })
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, GrokOnly);
        Assert.Equal(2, result.Responses.Count);
        var second = result.Responses.Single(r => r.Key == "grok:g-p2:grok-4.6");
        Assert.Equal(150 + 600, second.OutputTokens); // reasoningTokens > outputTokens：provider 分开计数
        Assert.Equal(600, second.ReasoningTokens);
        Assert.Equal(t + 5_000 - 2_000, second.StartMs);
        Assert.Equal(2, result.Sources.Single(s => s.SourceId == "grok").ResponseCount);
    }

    [Fact]
    public async Task Tool_updates_and_chunk_events_move_the_phase()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Update(t, "user_message_chunk"),
            Update(t + 500, "tool_call", new() { ["status"] = "in_progress" })
        ]);

        using var reader = Reader(home);
        var first = await reader.ReadLiveAsync(home.Now, GrokOnly);
        Assert.Equal(LiveAgentPhase.Tools, Assert.Single(first.Agents).Phase);

        var file = Path.Combine(home.Root, Folder, "updates.jsonl");
        File.AppendAllText(file, Update(t + 1_000, "tool_call_update", new() { ["status"] = "completed" }) + "\n");
        File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeMilliseconds(home.Now + 100).UtcDateTime);
        var second = await reader.ReadLiveAsync(home.Now + 500, GrokOnly);
        var agent = Assert.Single(second.Agents);
        Assert.Equal(LiveAgentPhase.Generating, agent.Phase);
        Assert.Equal(t + 1_000, agent.InFlightStartMs);
    }

    [Fact]
    public async Task Subagent_session_keeps_activity_but_folds_usage_into_its_parent()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Update(t, "agent_message_chunk"),
            TurnCompleted(t + 2_000, "g-p3", new Dictionary<string, object?> { ["modelUsage"] = new Dictionary<string, object?> { ["grok-4.5"] = Usage(100, 50) } })
        ], subagent: true, parent: "g-main");

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, GrokOnly);
        Assert.Empty(result.Responses);
        var agent = Assert.Single(result.Agents);
        Assert.True(agent.IsSubagent);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
    }
}
