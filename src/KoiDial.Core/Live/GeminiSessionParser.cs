using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// Gemini CLI（v0.39+ 的 JSONL 抄本）状态机。参考 Agent Speed METRICS 4.6 的 KoiDial 子集：
/// user 行是请求起点，gemini 行的 tokens 是 usage；同一 id 的后续记录更新上一条；
/// $rewindTo / $patch.removeIds / error / Request cancelled 会把进行中的请求结束掉。
/// 旧版整份重写的 session-*.json 不在这个解析器里。
/// </summary>
internal sealed class GeminiSessionParser : ILiveSessionParser
{
    private const int RecentCapacity = 64;
    private const int SeenToolCallCapacity = 512;

    private readonly string _agentId;
    private readonly bool _pathIsSubagent;
    private readonly string? _project;

    private string? _sessionId;
    private bool _isSubagent;
    private string? _model;
    private long? _pendingStartMs;
    private string? _pendingMarker;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private long? _lastLineMs;

    private readonly List<LiveResponse> _recent = new();
    private readonly Dictionary<string, LiveResponse> _recentByKey = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenToolCalls = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();

    public GeminiSessionParser(string agentId, Func<string, bool> claimKey)
    {
        _agentId = agentId;
        _pathIsSubagent = IsSubagentPath(agentId);
        _project = ReadProject(agentId);
        _isSubagent = _pathIsSubagent;
    }

    public long MalformedLines { get; private set; }
    public bool UpsertsResponses => true;

    private static bool IsSubagentPath(string path)
    {
        // <projectDir>/chats/<file> 是主会话；<projectDir>/chats/<parentSessionId>/<file> 是子 agent。
        var directory = Path.GetDirectoryName(path);
        if (directory is null) return false;
        var parent = Path.GetFileName(directory);
        if (string.Equals(parent, "chats", StringComparison.Ordinal)) return false;
        var grand = Path.GetDirectoryName(directory);
        return grand is not null && string.Equals(Path.GetFileName(grand), "chats", StringComparison.Ordinal);
    }

    private static string? ReadProject(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (directory is null) return null;
            if (!string.Equals(Path.GetFileName(directory), "chats", StringComparison.Ordinal))
            {
                directory = Path.GetDirectoryName(directory);
            }

            var projectFolder = directory is null ? null : Path.GetDirectoryName(directory);
            if (projectFolder is null) return null;
            var marker = Path.Combine(projectFolder, ".project_root");
            if (!File.Exists(marker)) return null;
            var info = new FileInfo(marker);
            if (info.Length > 64 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return LiveJson.ProjectName(File.ReadAllText(marker).Trim());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public void Reset()
    {
        _sessionId = null;
        _isSubagent = _pathIsSubagent;
        _model = null;
        _pendingStartMs = null;
        _pendingMarker = null;
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _lastLineMs = null;
        _recent.Clear();
        _recentByKey.Clear();
        _seenToolCalls.Clear();
        _seenOrder.Clear();
        MalformedLines = 0;
    }

    private sealed record State(
        string? SessionId,
        bool IsSubagent,
        string? Model,
        long? PendingStartMs,
        string? PendingMarker,
        LiveAgentPhase Phase,
        long? InFlightStartMs,
        long? LastLineMs,
        LiveResponse[] Recent,
        string[] SeenToolCalls,
        long MalformedLines);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _sessionId, _isSubagent, _model, _pendingStartMs, _pendingMarker, _phase, _inFlightStartMs, _lastLineMs,
        _recent.ToArray(), _seenToolCalls.ToArray(), MalformedLines));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _sessionId = state.SessionId;
        _isSubagent = state.IsSubagent;
        _model = state.Model;
        _pendingStartMs = state.PendingStartMs;
        _pendingMarker = state.PendingMarker;
        _phase = state.Phase;
        _inFlightStartMs = state.InFlightStartMs;
        _lastLineMs = state.LastLineMs;
        _recent.Clear();
        _recentByKey.Clear();
        foreach (var item in state.Recent ?? [])
        {
            _recent.Add(item);
            _recentByKey[item.Key] = item;
        }

        _seenToolCalls.Clear();
        _seenOrder.Clear();
        foreach (var id in state.SeenToolCalls ?? [])
        {
            if (_seenToolCalls.Add(id)) _seenOrder.Enqueue(id);
        }

        MalformedLines = state.MalformedLines;
    }

    public LiveAgent Snapshot() => new(
        _agentId, LiveSources.Gemini, _sessionId, _model, _phase, _inFlightStartMs, _lastLineMs, _project, _isSubagent);

    public void ApplyLine(ReadOnlySpan<byte> line, Action<LiveResponse> emit)
    {
        if (LiveJson.IsBlank(line)) return;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray(), new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException)
        {
            MalformedLines++;
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                MalformedLines++;
                return;
            }

            try
            {
                ApplyRoot(root, emit);
            }
            catch (InvalidOperationException)
            {
                MalformedLines++;
            }
        }
    }

    private void ApplyRoot(JsonElement root, Action<LiveResponse> emit)
    {
        // 分类顺序与 Gemini 自己的 loader 一致：$rewindTo → $patch → id → $set → header。
        if (root.TryGetProperty("$rewindTo", out var rewind) && rewind.ValueKind == JsonValueKind.String)
        {
            Idle();
            return;
        }

        if (LiveJson.TryObject(root, "$patch", out var patch))
        {
            ApplyPatch(patch);
            return;
        }

        if (root.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String)
        {
            ApplyMessage(root, emit);
            return;
        }

        if (LiveJson.TryObject(root, "$set", out var set))
        {
            ApplySet(set, emit);
            return;
        }

        if (root.TryGetProperty("sessionId", out var session)
            && session.ValueKind == JsonValueKind.String
            && root.TryGetProperty("projectHash", out var hash)
            && hash.ValueKind == JsonValueKind.String)
        {
            ApplyHeader(root, emit);
        }
    }

    private void ApplyHeader(JsonElement header, Action<LiveResponse> emit)
    {
        var sessionId = LiveJson.String(header, "sessionId");
        if (sessionId is not null) _sessionId = sessionId;
        if (string.Equals(LiveJson.String(header, "kind"), "subagent", StringComparison.Ordinal))
        {
            _isSubagent = true;
        }

        Touch(header, "startTime");
        Touch(header, "lastUpdated");
        if (LiveJson.TryArray(header, "messages", out var messages))
        {
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind == JsonValueKind.Object) ApplyMessage(message, emit);
            }
        }
    }

    private void ApplySet(JsonElement set, Action<LiveResponse> emit)
    {
        Touch(set, "lastUpdated");
        if (string.Equals(LiveJson.String(set, "kind"), "subagent", StringComparison.Ordinal))
        {
            _isSubagent = true;
        }

        if (LiveJson.String(set, "sessionId") is { } sessionId) _sessionId = sessionId;

        if (LiveJson.TryArray(set, "messages", out var checkpoint))
        {
            ApplyCheckpoint(checkpoint, emit);
        }

        if (LiveJson.String(set, "summary") is not null)
        {
            Idle();
        }
    }

    private void ApplyCheckpoint(JsonElement messages, Action<LiveResponse> emit)
    {
        var markerPresent = false;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object) continue;
            var id = LiveJson.String(message, "id");
            if (id == _pendingMarker) markerPresent = true;
            if (string.Equals(LiveJson.String(message, "type"), "gemini", StringComparison.Ordinal)
                && id is not null)
            {
                ApplyGemini(message, id, emit, fromCheckpoint: true);
            }
        }

        if (_phase == LiveAgentPhase.Generating && !markerPresent)
        {
            Idle();
        }
    }

    private void ApplyPatch(JsonElement patch)
    {
        if (_phase != LiveAgentPhase.Generating || _pendingMarker is null) return;
        if (!LiveJson.TryArray(patch, "removeIds", out var removed)) return;
        foreach (var item in removed.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() == _pendingMarker)
            {
                Idle();
                return;
            }
        }
    }

    private void ApplyMessage(JsonElement message, Action<LiveResponse> emit)
    {
        var id = LiveJson.String(message, "id");
        if (id is null) return;
        if (!message.TryGetProperty("timestamp", out var stamp) || !LiveJson.TryTimestamp(stamp, out var ts)) return;

        Touch(ts);
        if (LiveJson.TryArray(message, "thoughts", out var thoughts))
        {
            TouchItems(thoughts);
        }

        if (LiveJson.TryArray(message, "toolCalls", out var calls))
        {
            TouchItems(calls);
        }

        switch (LiveJson.String(message, "type"))
        {
            case "user":
                _pendingStartMs = ts;
                _pendingMarker = id;
                SetPhase(LiveAgentPhase.Generating, ts, ts);
                break;
            case "error":
                Idle();
                break;
            case "info":
                if (message.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.String
                    && content.GetString() == "Request cancelled.")
                {
                    Idle();
                }

                break;
            case "gemini":
                ApplyGemini(message, id, emit, fromCheckpoint: false);
                break;
        }
    }

    private void ApplyGemini(JsonElement record, string id, Action<LiveResponse> emit, bool fromCheckpoint)
    {
        var ts = 0L;
        var hasTimestamp = record.TryGetProperty("timestamp", out var stamp)
            && LiveJson.TryTimestamp(stamp, out ts);
        if (!hasTimestamp) return;

        var key = "gemini:" + id;
        var hasTokens = LiveJson.TryObject(record, "tokens", out var tokens);
        var model = LiveJson.String(record, "model");
        _recentByKey.TryGetValue(key, out var previous);

        if (hasTokens)
        {
            var usage = ReadUsage(tokens);
            if (previous is null)
            {
                var start = fromCheckpoint ? null : _pendingStartMs;
                var response = new LiveResponse(key, LiveSources.Gemini, _agentId, _sessionId, model, start, ts,
                    usage.Input, usage.Cached, 0, usage.Output, usage.Reasoning, null, true);
                emit(response);
                Remember(response);
                if (model is not null) _model = model;
                if (!fromCheckpoint)
                {
                    _pendingStartMs = null;
                    _pendingMarker = null;
                }

                var content = record.TryGetProperty("content", out var c) ? c : default;
                var idle = HasVisibleText(content) && !HasFunctionCall(content);
                if (idle) SetPhase(LiveAgentPhase.Idle, ts, null);
                else SetPhase(LiveAgentPhase.Tools, ts, null);
            }
            else
            {
                var updated = previous with
                {
                    EndMs = Math.Max(previous.EndMs, ts),
                    InputTokens = usage.Input,
                    CachedInputTokens = usage.Cached,
                    OutputTokens = usage.Output,
                    ReasoningTokens = usage.Reasoning,
                    Model = model ?? previous.Model
                };
                if (updated != previous)
                {
                    Remember(updated);
                    emit(updated);
                }

                if (updated.Model is not null) _model = updated.Model;
            }
        }

        if (fromCheckpoint) return;

        if (LiveJson.TryArray(record, "toolCalls", out var toolCalls))
        {
            var newCalls = new List<(string Id, string? Name, string? Status, long? Time)>();
            foreach (var call in toolCalls.EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.Object) continue;
                var callId = LiveJson.String(call, "id");
                if (callId is null || _seenToolCalls.Contains(callId)) continue;
                RecordSeen(callId);
                long? callTime = call.TryGetProperty("timestamp", out var callStamp)
                    && LiveJson.TryTimestamp(callStamp, out var parsed)
                    ? parsed
                    : null;
                newCalls.Add((callId, LiveJson.String(call, "name"), LiveJson.String(call, "status"), callTime));
            }

            if (newCalls.Count > 0)
            {
                var complete = newCalls.Any(call =>
                    string.Equals(call.Name, "complete_task", StringComparison.Ordinal)
                    && string.Equals(call.Status, "success", StringComparison.Ordinal));
                var allCancelled = newCalls.All(call =>
                    string.Equals(call.Status, "cancelled", StringComparison.Ordinal));
                if (complete || allCancelled)
                {
                    Idle();
                }
                else
                {
                    var latest = newCalls.Max(call => call.Time ?? ts);
                    _pendingStartMs = latest;
                    _pendingMarker = id;
                    SetPhase(LiveAgentPhase.Generating, ts, latest);
                }
            }
        }
    }

    private static bool HasVisibleText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return !string.IsNullOrWhiteSpace(content.GetString());
        }

        if (content.ValueKind != JsonValueKind.Array) return false;
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            var type = LiveJson.String(part, "type");
            if (type is "thought") continue;
            if (part.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(text.GetString()))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasFunctionCall(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Array) return false;
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            if (part.TryGetProperty("functionCall", out _)
                || string.Equals(LiveJson.String(part, "type"), "functionCall", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void RecordSeen(string callId)
    {
        if (!_seenToolCalls.Add(callId)) return;
        _seenOrder.Enqueue(callId);
        while (_seenOrder.Count > SeenToolCallCapacity)
        {
            _seenToolCalls.Remove(_seenOrder.Dequeue());
        }
    }

    private void Remember(LiveResponse response)
    {
        if (!_recentByKey.ContainsKey(response.Key))
        {
            _recent.Add(response);
            if (_recent.Count > RecentCapacity)
            {
                var old = _recent[0];
                _recent.RemoveAt(0);
                _recentByKey.Remove(old.Key);
            }
        }

        _recentByKey[response.Key] = response;
    }

    private void Idle()
    {
        _pendingStartMs = null;
        _pendingMarker = null;
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
    }

    private void SetPhase(LiveAgentPhase phase, long ts, long? inFlightStartMs)
    {
        _phase = phase;
        _inFlightStartMs = inFlightStartMs;
        if (ts > (_lastLineMs ?? long.MinValue)) _lastLineMs = ts;
    }

    private void Touch(long ts)
    {
        if (_lastLineMs is null || ts > _lastLineMs.Value) _lastLineMs = ts;
    }

    private void Touch(JsonElement parent, string name)
    {
        if (parent.TryGetProperty(name, out var value) && LiveJson.TryTimestamp(value, out var ts)) Touch(ts);
    }

    private void TouchItems(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object) Touch(item, "timestamp");
        }
    }

    private readonly record struct Usage(long Input, long Cached, long Output, long Reasoning);

    private static Usage ReadUsage(JsonElement tokens)
    {
        var input = LiveJson.AddSaturating(LiveJson.Count(tokens, "input"), LiveJson.Count(tokens, "tool"));
        var output = LiveJson.AddSaturating(LiveJson.Count(tokens, "output"), LiveJson.Count(tokens, "thoughts"));
        var cached = Math.Min(input, LiveJson.Count(tokens, "cached"));
        var reasoning = Math.Min(output, LiveJson.Count(tokens, "thoughts"));
        return new Usage(input, cached, output, reasoning);
    }
}
