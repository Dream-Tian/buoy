using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// Command Code（format 3）的 JSONL 状态机，参考 Agent Speed METRICS 4.22 的 KoiDial 子集。
/// user 的 message.meta.createdAt 或上一轮 tool_result 行是请求起点；assistant 的 message.meta.createdAt 是结束点。
/// 没有 version 3 的 session 头（format 1/2）整份文件不计。
/// </summary>
internal sealed class CommandCodeSessionParser : ILiveSessionParser
{
    private const int RecentCapacity = 64;
    private readonly string _agentId;

    private bool _headerSeen;
    private bool _rejected;
    private long? _headerMs;
    private long? _pendingStartMs;
    private string? _model;
    private string? _project;
    private string? _sessionId;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private long? _lastLineMs;
    private readonly List<LiveResponse> _recent = new();
    private readonly Dictionary<string, LiveResponse> _recentByKey = new(StringComparer.Ordinal);

    public CommandCodeSessionParser(string agentId, Func<string, bool> claimKey) => _agentId = agentId;

    public long MalformedLines { get; private set; }
    public bool UpsertsResponses => true;

    public void Reset()
    {
        _headerSeen = false;
        _rejected = false;
        _headerMs = null;
        _pendingStartMs = null;
        _model = null;
        _project = null;
        _sessionId = null;
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _lastLineMs = null;
        _recent.Clear();
        _recentByKey.Clear();
        MalformedLines = 0;
    }

    private sealed record State(
        bool HeaderSeen, bool Rejected, long? HeaderMs, long? PendingStartMs, string? Model, string? Project,
        string? SessionId, LiveAgentPhase Phase, long? InFlightStartMs, long? LastLineMs,
        LiveResponse[] Recent, long MalformedLines);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _headerSeen, _rejected, _headerMs, _pendingStartMs, _model, _project, _sessionId, _phase, _inFlightStartMs,
        _lastLineMs, _recent.ToArray(), MalformedLines));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _headerSeen = state.HeaderSeen;
        _rejected = state.Rejected;
        _headerMs = state.HeaderMs;
        _pendingStartMs = state.PendingStartMs;
        _model = state.Model;
        _project = state.Project;
        _sessionId = state.SessionId;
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

        MalformedLines = state.MalformedLines;
    }

    public LiveAgent Snapshot() => new(
        _agentId, LiveSources.CommandCode, _sessionId, _model, _phase, _inFlightStartMs, _lastLineMs, _project, false);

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
        var type = LiveJson.String(root, "type");
        if (type == "session")
        {
            if (_headerSeen || _rejected) return;
            var version = root.TryGetProperty("version", out var versionValue)
                && versionValue.ValueKind == JsonValueKind.Number && versionValue.TryGetInt32(out var v)
                    ? v
                    : 0;
            if (version != 3)
            {
                _rejected = true;
                return;
            }

            _headerSeen = true;
            _headerMs = Timestamp(root);
            _project = LiveJson.ProjectName(LiveJson.String(root, "cwd"));
            _sessionId = LiveJson.String(root, "id");
            if (_headerMs is { } header) Touch(header);
            return;
        }

        if (!_headerSeen || _rejected) return;

        if (!(root.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String))
        {
            return;
        }

        var id = idValue.GetString();
        var ts = Timestamp(root);
        if (string.IsNullOrEmpty(id) || ts is not { } time) return;
        if (_headerMs is { } headerMs && time < headerMs - 2_000) return;

        Touch(time);

        if (type == "message")
        {
            if (!LiveJson.TryObject(root, "message", out var message)) return;
            var role = LiveJson.String(message, "role");
            if (role == "user") ApplyUser(message, time);
            else if (role == "assistant") ApplyAssistant(root, message, id, time, emit);
        }
        else if (type is "model_change" or "effort_change")
        {
            // 这两个只影响执行模式（KoiDial 不展示）；仍算 lastLine 已在上方 Touch。
        }
    }

    private void ApplyUser(JsonElement message, long ts)
    {
        var hasToolResult = false;
        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object
                    && string.Equals(LiveJson.String(block, "type"), "tool_result", StringComparison.Ordinal))
                {
                    hasToolResult = true;
                    break;
                }
            }
        }

        if (hasToolResult)
        {
            _pendingStartMs = ts;
            SetPhase(LiveAgentPhase.Generating, ts, ts);
            return;
        }

        var createdAt = LiveJson.TryObject(message, "meta", out var meta)
            ? PositiveNumber(meta, "createdAt")
            : null;
        _pendingStartMs = createdAt;
        if (createdAt is null)
        {
            SetPhase(LiveAgentPhase.Idle, ts, null);
        }
    }

    private void ApplyAssistant(JsonElement root, JsonElement message, string id, long ts, Action<LiveResponse> emit)
    {
        var key = "commandcode:" + id + ":" + ts;
        var start = _pendingStartMs;
        _pendingStartMs = null;

        if (LiveJson.TryObject(root, "usage", out var usage))
        {
            var inputRaw = LiveJson.Count(usage, "inputTokens");
            var cacheRead = LiveJson.Count(usage, "cacheReadTokens");
            var cacheWrite = LiveJson.Count(usage, "cacheWriteTokens");
            var output = LiveJson.Count(usage, "outputTokens");
            if (inputRaw > 0 || cacheRead > 0 || cacheWrite > 0 || output > 0)
            {
                var input = Math.Max(inputRaw, LiveJson.AddSaturating(cacheRead, cacheWrite));
                var model = LiveJson.String(root, "model");
                var createdAt = LiveJson.TryObject(message, "meta", out var meta)
                    ? PositiveNumber(meta, "createdAt")
                    : null;
                var end = createdAt ?? ts;

                _recentByKey.TryGetValue(key, out var previous);
                var response = previous is null
                    ? new LiveResponse(key, LiveSources.CommandCode, _agentId, _sessionId, model, start, end,
                        input, Math.Min(input, cacheRead), Math.Min(input, cacheWrite), output, 0, null, true)
                    : previous with
                    {
                        EndMs = Math.Max(previous.EndMs, end),
                        InputTokens = Math.Max(previous.InputTokens, input),
                        CachedInputTokens = Math.Max(previous.CachedInputTokens, Math.Min(input, cacheRead)),
                        CacheWriteInputTokens = Math.Max(previous.CacheWriteInputTokens, Math.Min(input, cacheWrite)),
                        OutputTokens = Math.Max(previous.OutputTokens, output),
                        Model = model ?? previous.Model,
                        Final = true
                    };
                if (response.Model is not null) _model = response.Model;
                if (previous is null)
                {
                    _recent.Add(response);
                    if (_recent.Count > RecentCapacity)
                    {
                        var old = _recent[0];
                        _recent.RemoveAt(0);
                        _recentByKey.Remove(old.Key);
                    }
                }

                _recentByKey[key] = response;
                if (previous is null || response != previous) emit(response);
            }
        }

        var hasToolUse = false;
        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object
                    && string.Equals(LiveJson.String(block, "type"), "tool_use", StringComparison.Ordinal))
                {
                    hasToolUse = true;
                    break;
                }
            }
        }

        SetPhase(hasToolUse ? LiveAgentPhase.Tools : LiveAgentPhase.Idle, ts, null);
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

    private static long? Timestamp(JsonElement root) =>
        root.TryGetProperty("timestamp", out var value) && LiveJson.TryTimestamp(value, out var ms) ? ms : null;

    private static long? PositiveNumber(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number)
            || !double.IsFinite(number) || number <= 0) return null;
        return number >= long.MaxValue ? long.MaxValue : (long)Math.Truncate(number);
    }
}
