using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public class CommandCodeReaderTests
{
    private static readonly string[] Only = ["commandcode"];
    private const string Relative = ".commandcode/projects/lumen/session-1.jsonl";
    private static string Json(Dictionary<string, object?> value) => JsonSerializer.Serialize(value);

    private static string Header(long ts, int version = 3) => Json(new()
    {
        ["type"] = "session", ["version"] = version, ["id"] = "session-1",
        ["timestamp"] = LiveTestHome.Iso(ts), ["cwd"] = "/Users/dev/projects/lumen"
    });

    private static string User(long ts, long? createdAt, bool toolResult = false) => Json(new()
    {
        ["type"] = "message", ["id"] = "u-" + ts, ["timestamp"] = LiveTestHome.Iso(ts),
        ["message"] = new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["content"] = new object?[]
            {
                toolResult
                    ? new Dictionary<string, object?> { ["type"] = "tool_result", ["tool_use_id"] = "tool-1" }
                    : new Dictionary<string, object?> { ["type"] = "text", ["text"] = "hi" }
            },
            ["meta"] = createdAt is null
                ? new Dictionary<string, object?> { ["source"] = "note" }
                : new Dictionary<string, object?> { ["source"] = "user", ["createdAt"] = createdAt }
        }
    });

    private static string Assistant(long ts, string id, long createdAt, long input, long output, long cacheRead,
        long cacheWrite, bool toolUse = false, string model = "claude-sonnet-5-5") => Json(new()
    {
        ["type"] = "message", ["id"] = id, ["timestamp"] = LiveTestHome.Iso(ts),
        ["message"] = new Dictionary<string, object?>
        {
            ["role"] = "assistant",
            ["content"] = toolUse
                ? new object?[]
                {
                    new Dictionary<string, object?> { ["type"] = "text", ["text"] = "x" },
                    new Dictionary<string, object?> { ["type"] = "tool_use", ["id"] = "tool-1" }
                }
                : new object?[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = "x" } },
            ["meta"] = new Dictionary<string, object?> { ["source"] = "model", ["createdAt"] = createdAt }
        },
        ["usage"] = new Dictionary<string, object?>
        {
            ["inputTokens"] = input, ["outputTokens"] = output, ["cacheReadTokens"] = cacheRead,
            ["cacheWriteTokens"] = cacheWrite
        },
        ["model"] = model
    });

    private static string Write(LiveTestHome home, IEnumerable<string> lines)
    {
        var path = Path.Combine(home.Root, Relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);
        return path;
    }

    private static HistoryLogReader Reader(LiveTestHome home) =>
        new(home.CodexHome, home.DshHome, userHome: home.Root);

    [Fact]
    public async Task CommandCode_createdAt_is_the_request_interval_and_usage_uses_the_max_input_rule()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Header(t),
            User(t + 1_000, t + 500),
            Assistant(t + 2_000, "a1", t + 1_800, 12_000, 420, 0, 11_800)
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, Only);
        var response = Assert.Single(result.Responses);
        Assert.Equal("commandcode", response.SourceId);
        Assert.Equal("commandcode:a1:" + (t + 2_000), response.Key);
        Assert.Equal(t + 500, response.StartMs);
        Assert.Equal(t + 1_800, response.EndMs);
        Assert.Equal(12_000, response.InputTokens);
        Assert.Equal(11_800, response.CacheWriteInputTokens);
        Assert.Equal(420, response.OutputTokens);
        Assert.Equal("claude-sonnet-5-5", response.Model);
        Assert.True(response.Final);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("lumen", agent.Project);
        Assert.Equal("session-1", agent.SessionId);
        Assert.Equal("claude-sonnet-5-5", agent.Model);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
    }

    [Fact]
    public async Task CommandCode_tool_result_starts_the_next_request_and_tool_use_sets_tools()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Header(t),
            User(t + 1_000, t + 500),
            Assistant(t + 2_000, "a1", t + 1_800, 100, 10, 0, 0),
            User(t + 3_000, null, toolResult: true),
            Assistant(t + 4_000, "a2", t + 3_900, 200, 20, 0, 0, toolUse: true),
            User(t + 5_000, null, toolResult: true)
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, Only);
        var second = result.Responses.Single(r => r.Key == "commandcode:a2:" + (t + 4_000));
        Assert.Equal(t + 3_000, second.StartMs);
        Assert.Equal(t + 3_900, second.EndMs);
        var agent = Assert.Single(result.Agents);
        Assert.Equal(LiveAgentPhase.Generating, agent.Phase);
        Assert.Equal(t + 5_000, agent.InFlightStartMs);
    }

    [Fact]
    public async Task CommandCode_format_1_or_2_files_without_a_version_3_header_are_ignored()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            Header(t, version: 2),
            User(t + 1_000, t + 500),
            Assistant(t + 2_000, "a1", t + 1_800, 100, 10, 0, 0)
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, Only);
        Assert.Empty(result.Responses);
        Assert.Equal(0, result.Sources.Single(s => s.SourceId == "commandcode").ResponseCount);
    }
}
