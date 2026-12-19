using System.Globalization;
using System.Text;
using System.Text.Json;
using KoiDial.Live;
using ZstdSharp;

namespace KoiDial.Core.Tests;

/// <summary>每个测试一个临时 Codex/DSH home；真实目录永远不参与测试。</summary>
internal sealed class LiveTestHome : IDisposable
{
    public LiveTestHome()
    {
        Root = Path.Combine(Path.GetTempPath(), "koidial-live-tests", Guid.NewGuid().ToString("N"));
        CodexHome = Path.Combine(Root, "codex-home");
        DshHome = Path.Combine(Root, "dsh-home");
        Directory.CreateDirectory(Path.Combine(CodexHome, "sessions"));
        Directory.CreateDirectory(Path.Combine(DshHome, "sessions"));

        // Anchor 的本地日界线；测试里的所有事件都发生在 Day 内。
        Day = LiveTime.LocalDayStartMs(Anchor);
        Now = Day + 12 * 3_600_000;   // 本地日的中午，远离日界线
        T0 = Day + 3_600_000;          // 本地凌晨 1 点，供合成事件作起点
    }

    public const long Anchor = 1_800_000_000_000;
    public string Root { get; }
    public string CodexHome { get; }
    public string DshHome { get; }
    public long Day { get; }
    public long Now { get; }
    public long T0 { get; }

    public LiveSessionReader Reader() => new(CodexHome, DshHome);

    public string CodexFile(string relativePath) => Path.GetFullPath(Path.Combine(CodexHome, relativePath));

    public string DshFile(string relativePath) => Path.GetFullPath(Path.Combine(DshHome, relativePath));

    public string WriteCodex(string relativePath, IEnumerable<string> lines, long? mtimeMs = null)
    {
        var path = CodexFile(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
        SetMtime(path, mtimeMs ?? Now);
        return path;
    }

    public string WriteDsh(string relativePath, IEnumerable<string> lines, long? mtimeMs = null)
    {
        var path = DshFile(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
        SetMtime(path, mtimeMs ?? Now);
        return path;
    }

    public void AppendLines(string path, IEnumerable<string> lines, long mtimeMs)
    {
        File.AppendAllLines(path, lines, new UTF8Encoding(false));
        SetMtime(path, mtimeMs);
    }

    public void SetMtime(string path, long milliseconds)
    {
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime);
    }

    public static void WriteBytes(string path, byte[] bytes, long mtimeMs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(mtimeMs).UtcDateTime);
    }

    public static void AppendBytes(string path, byte[] bytes, long mtimeMs)
    {
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            stream.Write(bytes);
        }

        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(mtimeMs).UtcDateTime);
    }

    public static byte[] ZstdFrame(string json)
    {
        using var compressor = new Compressor();
        // DSH 的压缩帧是 JSONL 的流式分片；每帧末尾带换行（真实文件也是这个形状）。
        return compressor.Wrap(Encoding.UTF8.GetBytes(json + "\n")).ToArray();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // 临时目录清不掉不影响测试结论。
        }
    }

    public static string Json(Dictionary<string, object?> value) => JsonSerializer.Serialize(value);

    public static string Iso(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static Dictionary<string, object?> Usage(
        long input, long output, long cached = 0, long cacheWrite = 0, long reasoning = 0, long total = 0)
    {
        return new Dictionary<string, object?>
        {
            ["input_tokens"] = input,
            ["cached_input_tokens"] = cached,
            ["cache_write_input_tokens"] = cacheWrite,
            ["output_tokens"] = output,
            ["reasoning_output_tokens"] = reasoning,
            ["total_tokens"] = total == 0 ? input + output : total
        };
    }

    public static string CodexEnvelope(long ts, string type, Dictionary<string, object?> payload, int? ordinal = null)
    {
        var root = new Dictionary<string, object?>
        {
            ["timestamp"] = Iso(ts),
            ["type"] = type,
            ["payload"] = payload
        };
        if (ordinal is { } value)
        {
            root["ordinal"] = value;
        }

        return Json(root);
    }

    public static string CodexMeta(long ts, string id, string? cwd = null, string? threadSource = null,
        bool sourceSubagent = false, int? startOrdinal = null, int? ordinal = 0)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["cwd"] = cwd ?? "/Users/test/project",
            ["thread_source"] = threadSource ?? "user"
        };
        if (sourceSubagent)
        {
            payload["source"] = new Dictionary<string, object?> { ["subagent"] = new Dictionary<string, object?>() };
        }

        if (startOrdinal is { } start)
        {
            payload["subagent_history_start_ordinal"] = start;
        }

        return CodexEnvelope(ts, "session_meta", payload, ordinal);
    }

    public static string CodexTurnContext(long ts, string model, int? ordinal = null) =>
        CodexEnvelope(ts, "turn_context", new Dictionary<string, object?>
        {
            ["model"] = model,
            ["cwd"] = "/Users/test/project"
        }, ordinal);

    public static string CodexTaskStarted(long ts, int? ordinal = null) =>
        CodexEnvelope(ts, "event_msg", new Dictionary<string, object?> { ["type"] = "task_started" }, ordinal);

    public static string CodexTaskComplete(long ts, int? ordinal = null) =>
        CodexEnvelope(ts, "event_msg", new Dictionary<string, object?> { ["type"] = "task_complete" }, ordinal);

    public static string CodexUserMessageEvent(long ts, int? ordinal = null) =>
        CodexEnvelope(ts, "event_msg", new Dictionary<string, object?> { ["type"] = "user_message" }, ordinal);

    public static string CodexReasoning(long ts, int? ordinal = null) =>
        CodexEnvelope(ts, "response_item", new Dictionary<string, object?> { ["type"] = "reasoning" }, ordinal);

    public static string CodexToolCallOutput(long ts, string type = "custom_tool_call_output", int? ordinal = null) =>
        CodexEnvelope(ts, "response_item", new Dictionary<string, object?> { ["type"] = type }, ordinal);

    public static string CodexMessage(long ts, string role, int? ordinal = null) =>
        CodexEnvelope(ts, "response_item", new Dictionary<string, object?>
        {
            ["type"] = "message",
            ["role"] = role,
            ["content"] = Array.Empty<object>()
        }, ordinal);

    public static string CodexModernUsage(
        long ts, string responseId, string threadId, string model,
        long input, long output, long cached = 0, long cacheWrite = 0, long reasoning = 0, int? ordinal = null)
    {
        return CodexEnvelope(ts, "token_usage_record", new Dictionary<string, object?>
        {
            ["thread_id"] = threadId,
            ["response_id"] = responseId,
            ["model"] = model,
            ["usage"] = Usage(input, output, cached, cacheWrite, reasoning)
        }, ordinal);
    }

    public static string CodexLegacyTokenCount(
        long ts, Dictionary<string, object?> total, Dictionary<string, object?>? last = null, int? ordinal = null)
    {
        var info = new Dictionary<string, object?> { ["total_token_usage"] = total };
        if (last is not null)
        {
            info["last_token_usage"] = last;
        }

        return CodexEnvelope(ts, "event_msg", new Dictionary<string, object?>
        {
            ["type"] = "token_count",
            ["info"] = info
        }, ordinal);
    }

    public static string DshEvent(string type, long? time, Dictionary<string, object?>? data = null,
        long? seq = null, string? wrapper = null)
    {
        var e = new Dictionary<string, object?> { ["type"] = type };
        if (seq is { } s) e["seq"] = s;
        if (time is { } t) e["time"] = t;
        if (data is not null) e["data"] = data;
        if (wrapper == "event")
        {
            return Json(new Dictionary<string, object?> { ["type"] = "event", ["event"] = e });
        }

        return Json(e);
    }

    public static string DshHeader(long createdAt, string id, string? cwd = "/Users/test/dsh-project",
        string? origin = null, long? delegationDepth = 0, string? parentSession = null)
    {
        var e = new Dictionary<string, object?>
        {
            ["type"] = "session",
            ["version"] = 4,
            ["id"] = id,
            ["createdAt"] = createdAt,
            ["cwd"] = cwd ?? "/Users/test/dsh-project",
            ["delegationDepth"] = delegationDepth ?? 0
        };
        if (origin is not null) e["origin"] = origin;
        if (parentSession is not null) e["parentSession"] = parentSession;
        return Json(e);
    }

    public static string DshRequestHeader(long ts, string model, long seq = 0) =>
        DshEvent("request/header", ts, new Dictionary<string, object?>
        {
            ["header"] = new Dictionary<string, object?>
            {
                ["config"] = new Dictionary<string, object?> { ["model"] = model }
            }
        }, seq);

    public static string DshStepStart(long ts, long seq) =>
        DshEvent("step/start", ts, new Dictionary<string, object?> { ["turn"] = 1, ["step"] = 1 }, seq);

    public static string DshTurnEnd(long ts, long seq) =>
        DshEvent("turn/end", ts, new Dictionary<string, object?> { ["turn"] = 1 }, seq);

    public static string DshAssistantMessage(long ts, long seq, string? id, string? model,
        long input, long output, long cacheRead = 0, long cacheWrite = 0, bool toolCall = false)
    {
        var content = new List<object> { new Dictionary<string, object?> { ["type"] = "text" } };
        if (toolCall)
        {
            content.Add(new Dictionary<string, object?> { ["type"] = "tool-call" });
        }

        var message = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["content"] = content
        };
        if (model is not null)
        {
            message["source"] = new Dictionary<string, object?> { ["model"] = model };
        }

        return DshEvent("assistant/message", ts, new Dictionary<string, object?>
        {
            ["message"] = message,
            ["usage"] = new Dictionary<string, object?>
            {
                ["inputTokens"] = input,
                ["outputTokens"] = output,
                ["cacheReadTokens"] = cacheRead,
                ["cacheWriteTokens"] = cacheWrite
            }
        }, seq);
    }
}
