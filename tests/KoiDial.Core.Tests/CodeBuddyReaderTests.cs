using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public class CodeBuddyReaderTests
{
    private static readonly string[] CodeBuddyOnly = ["codebuddy"];
    private const string Relative = ".codebuddy/projects/-Users-dev-projects-nova/cb-session.jsonl";

    private static string Json(Dictionary<string, object?> value) => JsonSerializer.Serialize(value);

    private static string User(long ts) => Json(new()
    {
        ["id"] = "u1", ["timestamp"] = ts, ["type"] = "message", ["role"] = "user",
        ["sessionId"] = "cb-session", ["cwd"] = "/Users/dev/projects/nova",
        ["content"] = new[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = "hi" } }
    });

    private static Dictionary<string, object?> Provider(string messageId, long input, long output, long cached,
        long reasoning, bool withAttempts = true, string model = "glm-5.3")
    {
        var provider = new Dictionary<string, object?>
        {
            ["messageId"] = messageId,
            ["model"] = model,
            ["agent"] = "main",
            ["usage"] = new Dictionary<string, object?>
            {
                ["inputTokens"] = input, ["outputTokens"] = output,
                ["inputTokensDetails"] = new[] { new Dictionary<string, object?> { ["cached_tokens"] = cached } },
                ["outputTokensDetails"] = new[] { new Dictionary<string, object?> { ["reasoning_tokens"] = reasoning } }
            },
            ["rawUsage"] = new Dictionary<string, object?>
            {
                ["prompt_tokens"] = input, ["completion_tokens"] = output,
                ["prompt_tokens_details"] = new Dictionary<string, object?> { ["cached_tokens"] = cached },
                ["completion_tokens_details"] = new Dictionary<string, object?> { ["reasoning_tokens"] = reasoning }
            }
        };
        if (withAttempts)
        {
            ((Dictionary<string, object?>)provider["rawUsage"]!)["model_calls"] = new object?[]
            {
                new Dictionary<string, object?> { ["attempt_no"] = 1, ["duration_ms"] = 4800.0, ["result"] = "failed" },
                new Dictionary<string, object?>
                {
                    ["attempt_no"] = 2, ["duration_ms"] = 2500.0, ["result"] = "success",
                    ["time_to_first_token_ms"] = 900.0, ["finish_reason"] = "stop"
                }
            };
        }

        return provider;
    }

    private static string Assistant(long ts, string id, Dictionary<string, object?> provider) => Json(new()
    {
        ["id"] = id, ["timestamp"] = ts, ["type"] = "message", ["role"] = "assistant",
        ["sessionId"] = "cb-session", ["cwd"] = "/Users/dev/projects/nova", ["providerData"] = provider,
        ["content"] = new[] { new Dictionary<string, object?> { ["type"] = "output_text", ["text"] = "answer" } }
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
    public async Task CodeBuddy_measured_attempt_gives_start_first_content_and_normalized_tokens()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            User(t),
            Assistant(t + 5_000, "a1", Provider("cb-msg-1", 12_000, 400, 9_000, 100))
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, CodeBuddyOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal("codebuddy", response.SourceId);
        Assert.Equal("codebuddy:cb-msg-1", response.Key);
        Assert.Equal(t + 5_000 - 2_500, response.StartMs);
        Assert.Equal(t + 5_000, response.EndMs);
        Assert.Equal(t + 5_000 - 2_500 + 900, response.FirstContentMs);
        Assert.Equal(12_000, response.InputTokens);
        Assert.Equal(9_000, response.CachedInputTokens);
        Assert.Equal(400, response.OutputTokens);
        Assert.Equal(100, response.ReasoningTokens);
        Assert.True(response.Final);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("nova", agent.Project);
        Assert.Equal("glm-5.3", agent.Model);
        Assert.Equal("cb-session", agent.SessionId);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.Equal(1, result.Sources.Single(s => s.SourceId == "codebuddy").FileCount);
    }

    [Fact]
    public async Task CodeBuddy_without_measured_attempts_starts_at_the_latest_input_line()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        Write(home,
        [
            User(t),
            Assistant(t + 5_000, "a1", Provider("cb-msg-2", 100, 20, 0, 0, withAttempts: false))
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, CodeBuddyOnly);
        var response = Assert.Single(result.Responses);
        Assert.Equal(t, response.StartMs);
        Assert.Null(response.FirstContentMs);
        Assert.Equal(20, response.OutputTokens);
    }

    [Fact]
    public async Task CodeBuddy_function_call_and_result_drive_tools_then_generating()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var file = Write(home,
        [
            User(t),
            Assistant(t + 1_000, "a1", Provider("cb-msg-3", 100, 20, 0, 0)),
            Json(new()
            {
                ["id"] = "f1", ["timestamp"] = t + 2_000, ["type"] = "function_call", ["callId"] = "call_1",
                ["providerData"] = Provider("cb-msg-3", 100, 20, 0, 0), ["cwd"] = "/Users/dev/projects/nova"
            })
        ]);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, CodeBuddyOnly);
        Assert.Equal(LiveAgentPhase.Tools, Assert.Single(result.Agents).Phase);
        Assert.Single(result.Responses);

        await File.AppendAllLinesAsync(file,
        [
            Json(new()
            {
                ["id"] = "r1", ["timestamp"] = t + 3_000, ["type"] = "function_call_result", ["callId"] = "call_1",
                ["cwd"] = "/Users/dev/projects/nova"
            })
        ]);
        File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeMilliseconds(home.Now + 100).UtcDateTime);
        var second = await reader.ReadLiveAsync(home.Now + 200, CodeBuddyOnly);
        var agent = Assert.Single(second.Agents);
        Assert.Equal(LiveAgentPhase.Generating, agent.Phase);
        Assert.Equal(t + 3_000, agent.InFlightStartMs);
    }
}
