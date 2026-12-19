using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public class GeminiReaderTests
{
    private static readonly string[] GeminiOnly = ["gemini"];
    private const string ProjectPath = ".gemini/tmp/orbit/chats/session-2026-10-20T10-30-abcd1234.jsonl";

    private static string Header(long ts, string kind = "main") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["sessionId"] = "gem-session",
            ["projectHash"] = "hash",
            ["startTime"] = LiveTestHome.Iso(ts),
            ["lastUpdated"] = LiveTestHome.Iso(ts),
            ["kind"] = kind
        });

    private static string User(long ts, string? text = "do it") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = "u-" + ts,
            ["timestamp"] = LiveTestHome.Iso(ts),
            ["type"] = "user",
            ["content"] = new[] { new Dictionary<string, object?> { ["text"] = text } }
        });

    private static string Geminiline(long ts, string id, string content, long input, long output,
        long cached = 0, long thoughts = 0, long tool = 0, string model = "gemini-3-pro-preview",
        IEnumerable<object?>? toolCalls = null)
    {
        var record = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["timestamp"] = LiveTestHome.Iso(ts),
            ["type"] = "gemini",
            ["content"] = content,
            ["thoughts"] = Array.Empty<object>(),
            ["model"] = model,
            ["tokens"] = new Dictionary<string, object?>
            {
                ["input"] = input,
                ["output"] = output,
                ["cached"] = cached,
                ["thoughts"] = thoughts,
                ["tool"] = tool,
                ["total"] = input + output + tool
            }
        };
        if (toolCalls is not null) record["toolCalls"] = toolCalls;
        return JsonSerializer.Serialize(record);
    }

    private static string Write(LiveTestHome home, IEnumerable<string> lines, string? projectRoot = "/Users/dev/projects/orbit")
    {
        var path = Path.Combine(home.Root, ProjectPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (projectRoot is not null)
        {
            File.WriteAllText(Path.Combine(home.Root, ".gemini/tmp/orbit/.project_root"), projectRoot);
        }

        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);
        return path;
    }

    private static HistoryLogReader Reader(LiveTestHome home) =>
        new(home.CodexHome, home.DshHome, userHome: home.Root);

    [Fact]
    public async Task User_and_gemini_records_produce_one_response_with_gemini_token_rules()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Header(t - 100),
            User(t),
            Geminiline(t + 5_000, "g1", "the answer", 15_000, 90, cached: 12_288, thoughts: 410)
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, GeminiOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal("gemini", response.SourceId);
        Assert.Equal("gemini:g1", response.Key);
        Assert.Equal(t, response.StartMs);
        Assert.Equal(t + 5_000, response.EndMs);
        Assert.Equal(15_000, response.InputTokens);
        Assert.Equal(12_288, response.CachedInputTokens);
        Assert.Equal(500, response.OutputTokens); // output 90 + thoughts 410
        Assert.Equal(410, response.ReasoningTokens);
        Assert.True(response.Final);
        Assert.Null(response.FirstContentMs);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("gem-session", agent.SessionId);
        Assert.Equal("gemini-3-pro-preview", agent.Model);
        Assert.Equal("orbit", agent.Project);
        Assert.False(agent.IsSubagent);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        var status = result.Sources.Single(s => s.SourceId == "gemini");
        Assert.True(status.RootExists);
        Assert.Equal(1, status.FileCount);
    }

    [Fact]
    public async Task Tool_calls_leave_the_session_generating_and_a_rewind_ends_it()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var toolCalls = new object?[]
        {
            new Dictionary<string, object?>
            {
                ["id"] = "call-1", ["name"] = "read_file", ["status"] = "success",
                ["timestamp"] = LiveTestHome.Iso(t + 4_998)
            }
        };
        var file = Write(home,
        [
            Header(t - 100),
            User(t),
            Geminiline(t + 5_000, "g1", "", 100, 10, toolCalls: toolCalls)
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, GeminiOnly);
        var agent = Assert.Single(result.Agents);
        Assert.Equal(LiveAgentPhase.Generating, agent.Phase);
        Assert.Equal(t + 4_998, agent.InFlightStartMs);

        await File.AppendAllLinesAsync(file,
        [
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["$rewindTo"] = "u-" + t })
        ]);
        File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeMilliseconds(home.Now + 100).UtcDateTime);

        var rewound = await reader.ReadLiveAsync(home.Now + 500, GeminiOnly);
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single(rewound.Agents).Phase);
        Assert.Single(rewound.Responses);
    }

    [Fact]
    public async Task Checkpoint_replaces_known_tokens_and_rolls_back_a_request_missing_from_it()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Header(t - 100),
            User(t),
            Geminiline(t + 1_000, "g1", "first", 10, 5),
            User(t + 2_000),
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["$set"] = new Dictionary<string, object?>
                {
                    ["messages"] = new object?[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["id"] = "u-" + t, ["timestamp"] = LiveTestHome.Iso(t), ["type"] = "user"
                        },
                        new Dictionary<string, object?>
                        {
                            ["id"] = "g1", ["timestamp"] = LiveTestHome.Iso(t + 1_000), ["type"] = "gemini",
                            ["content"] = "first", ["model"] = "gemini-3-pro-preview",
                            ["tokens"] = new Dictionary<string, object?> { ["input"] = 12, ["output"] = 7 }
                        }
                    }
                }
            })
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, GeminiOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal(12, response.InputTokens);
        Assert.Equal(7, response.OutputTokens);
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single(result.Agents).Phase);
    }
}
