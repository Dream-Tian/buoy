using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public class PiFamilyReaderTests
{
    private static string Json(Dictionary<string, object?> value) => JsonSerializer.Serialize(value);
    private static readonly string[] PiOnly = ["pi"];
    private static readonly string[] OmpOnly = ["omp"];

    private static string Header(string id, long ts, string cwd, string kind = "session") =>
        Json(new() { ["type"] = kind, ["version"] = 3, ["id"] = id, ["timestamp"] = LiveTestHome.Iso(ts), ["cwd"] = cwd });

    private static string Message(string? id, long ts, object message, string? type = "message") => Json(new()
    {
        ["type"] = type, ["id"] = id, ["timestamp"] = LiveTestHome.Iso(ts), ["message"] = message
    });

    private static Dictionary<string, object?> Usage(long input, long output, long read = 0, long write = 0,
        long reasoning = 0) => new()
    {
        ["input"] = input, ["output"] = output, ["cacheRead"] = read, ["cacheWrite"] = write,
        ["reasoning"] = reasoning, ["reasoningTokens"] = reasoning, ["totalTokens"] = input + output + read + write
    };

    private static Dictionary<string, object?> Assistant(object content, long started, string stopReason,
        Dictionary<string, object?> usage, string model = "gpt-5.5", long? durationMs = null, long? duration = null,
        long? completedAt = null)
    {
        var message = new Dictionary<string, object?>
        {
            ["role"] = "assistant", ["content"] = content, ["api"] = "openai-responses", ["provider"] = "openai",
            ["model"] = model, ["usage"] = usage, ["stopReason"] = stopReason, ["timestamp"] = started
        };
        if (durationMs is not null) message["durationMs"] = durationMs;
        if (duration is not null) message["duration"] = duration;
        if (completedAt is not null) message["completedAt"] = completedAt;
        return message;
    }

    private static (Dictionary<string, object?> Message, long End) WritePi(LiveTestHome home, long t, long durationMs)
    {
        var path = Path.Combine(home.Root,
            ".pi/agent/sessions/--Users-dev-projects-ember--/2026-10-20T12-10-00-000Z_01a15937.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var content = new object?[] { new Dictionary<string, object?> { ["type"] = "toolCall", ["id"] = "call_e1", ["name"] = "edit" } };
        var assistant = Assistant(content, t + 2_000, "toolUse", Usage(5200, 900, reasoning: 300),
            durationMs: durationMs, model: "gpt-5.5");
        var lines = new[]
        {
            Header("pi-session", t, "/Users/dev/projects/ember"),
            Message("u1", t + 100, new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hi", ["timestamp"] = t + 100 }),
            Message("a1", t + 8_000, assistant),
            Message("r1", t + 8_030, new Dictionary<string, object?>
            {
                ["role"] = "toolResult", ["toolCallId"] = "call_e1", ["toolName"] = "edit", ["isError"] = false,
                ["content"] = Array.Empty<object>(), ["timestamp"] = t + 8_030
            }),
            Message("a2", t + 12_000, Assistant("done", t + 8_436, "stop",
                Usage(300, 410, read: 5100), durationMs: 3_000, model: "gpt-5.5"))
        };
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);
        return (assistant, t + 8_000);
    }

    [Fact]
    public async Task Pi_assistant_uses_durationMs_for_its_interval_and_keeps_tool_phase()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        WritePi(home, t, 6_395);

        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome, userHome: home.Root);
        var result = await reader.ReadLiveAsync(home.Now, PiOnly);
        var responses = result.Responses.OrderBy(r => r.EndMs).ToArray();
        Assert.Equal(2, responses.Length);
        var first = responses[0];
        Assert.Equal("pi", first.SourceId);
        Assert.Equal("pi:a1:" + (t + 2_000), first.Key);
        Assert.Equal(t + 2_000, first.StartMs);
        Assert.Equal(t + 2_000 + 6_395, first.EndMs);
        Assert.Equal(5_200, first.InputTokens);
        Assert.Equal(900, first.OutputTokens);
        Assert.Equal(300, first.ReasoningTokens);
        Assert.Equal("pi", result.Sources.Single(s => s.SourceId == "pi").SourceId);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("ember", agent.Project);
        Assert.Equal("pi-session", agent.SessionId);
        Assert.Equal("gpt-5.5", agent.Model);
    }

    [Fact]
    public async Task Pi_phase_moves_from_tools_to_generating_after_the_tool_result_and_then_idle()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = Path.Combine(home.Root,
            ".pi/agent/sessions/--Users-dev-projects-ember--/2026-10-20T12-10-00-000Z_01a15937.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            Header("pi-session", t, "/Users/dev/projects/ember"),
            Message("a1", t + 2_000, Assistant(
                new object?[] { new Dictionary<string, object?> { ["type"] = "toolCall", ["id"] = "call_e1" } },
                t + 1_000, "toolUse", Usage(10, 20))),
            Message("r1", t + 3_000, new Dictionary<string, object?>
            {
                ["role"] = "toolResult", ["toolCallId"] = "call_e1", ["toolName"] = "edit", ["isError"] = false,
                ["timestamp"] = t + 3_000
            })
        ]);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);

        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome, userHome: home.Root);
        var afterTools = await reader.ReadLiveAsync(home.Now, PiOnly);
        var agent = Assert.Single(afterTools.Agents);
        Assert.Equal(LiveAgentPhase.Generating, agent.Phase);
        Assert.Equal(t + 3_000, agent.InFlightStartMs);
    }

    [Fact]
    public async Task Omp_uses_duration_completedAt_fallback_and_counts_side_model_usage()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = Path.Combine(home.Root,
            ".omp/agent/sessions/-projects-nova/2026-10-20T11-20-00-000Z_01a1590a.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            Json(new() { ["type"] = "title", ["title"] = "ignored" }),
            Header("omp-session", t, "/Users/dev/projects/nova"),
            Message("u1", t + 100, new Dictionary<string, object?>
            {
                ["role"] = "user", ["content"] = "hi", ["timestamp"] = t + 100
            }),
            Message("a1", t + 2_000, Assistant(
                "answer", t + 1_000, "stop", Usage(100, 50, read: 20, write: 5, reasoning: 10),
                model: "claude-opus-5-5", duration: 1_234, completedAt: t + 2_000)),
            Json(new()
            {
                ["type"] = "model_usage", ["id"] = "mu1", ["timestamp"] = LiveTestHome.Iso(t + 3_000),
                ["model"] = "gpt-5.5", ["provider"] = "openai", ["api"] = "openai-responses",
                ["usage"] = Usage(7, 3)
            })
        ]);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);

        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome, userHome: home.Root);
        var result = await reader.ReadLiveAsync(home.Now, OmpOnly);
        Assert.Equal(2, result.Responses.Count);
        var main = result.Responses.Single(r => r.Key == "omp:a1:" + (t + 1_000));
        Assert.Equal(t + 1_000, main.StartMs);
        Assert.Equal(t + 1_000 + 1_234, main.EndMs);
        Assert.Equal(125, main.InputTokens);
        Assert.Equal(20, main.CachedInputTokens);
        Assert.Equal(5, main.CacheWriteInputTokens);
        Assert.Equal(50, main.OutputTokens);
        Assert.Equal(10, main.ReasoningTokens);
        var side = result.Responses.Single(r => r.Key == "omp:mu1:" + (t + 3_000));
        Assert.Null(side.StartMs);
        Assert.Equal(t + 3_000, side.EndMs);
        Assert.Equal(7, side.InputTokens);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("nova", agent.Project);
        Assert.Equal("claude-opus-5-5", agent.Model);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.False(agent.IsSubagent);
    }

    [Fact]
    public async Task Omp_nested_artifact_folder_is_marked_as_a_subagent()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = Path.Combine(home.Root,
            ".omp/agent/sessions/-projects-pulsar/2026-10-20T10-50-00-000Z_session/ScanCallSites.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            Header("omp-sub", t, "/Users/dev/projects/pulsar"),
            Message("a1", t + 1_000, Assistant("answer", t + 100, "stop", Usage(1, 2)))
        ]);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);

        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome, userHome: home.Root);
        var result = await reader.ReadLiveAsync(home.Now, OmpOnly);
        Assert.True(Assert.Single(result.Agents).IsSubagent);
    }

    [Fact]
    public async Task Copied_history_before_the_header_is_ignored()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = Path.Combine(home.Root, ".omp/agent/sessions/-projects-nova/today.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var old = Assistant("copied", t - 60_000, "stop", Usage(10, 20));
        File.WriteAllLines(path,
        [
            Message("old1", t - 59_000, old),
            Header("omp-session", t, "/Users/dev/projects/nova"),
            Message("a1", t + 1_000, Assistant("fresh", t + 500, "stop", Usage(5, 6)))
        ]);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);

        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome, userHome: home.Root);
        var result = await reader.ReadLiveAsync(home.Now, OmpOnly);
        Assert.Single(result.Responses);
        Assert.Equal(6, result.Responses[0].OutputTokens);
    }
}
