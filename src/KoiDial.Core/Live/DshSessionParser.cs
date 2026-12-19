using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// DeepSeek Harness 会话的状态机（METRICS 4.3 的 KoiDial 子集）：顶层事件、
/// <c>{"type":"event","event":{...}}</c> 包装与 snapshot/records 包装都支持。
/// </summary>
internal sealed class DshSessionParser : ILiveSessionParser
{
    private const long InheritedHistoryToleranceMs = 2000;

    private readonly string _agentId;
    private readonly Func<string, bool> _claim;

    private long? _createdMs;
    private string? _sessionId;
    private string? _parentSessionId;
    private bool _isSubagent;
    private string? _project;
    private string? _model;
    private long? _pendingStartMs;
    private long? _inFlightStartMs;
    private long? _lastLineMs;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;

    public DshSessionParser(string agentId, Func<string, bool> claimKey)
    {
        _agentId = agentId;
        _claim = claimKey;
        Reset();
    }

    public long MalformedLines { get; private set; }

    public void Reset()
    {
        _createdMs = null;
        _sessionId = null;
        _parentSessionId = null;
        _isSubagent = false;
        _project = null;
        _model = null;
        _pendingStartMs = null;
        _inFlightStartMs = null;
        _lastLineMs = null;
        _phase = LiveAgentPhase.Idle;
        MalformedLines = 0;
    }

    // 断点只含解析下一行所需的结构字段，绝不序列化原始行或解析缓冲区。
    private sealed record State(
        long? CreatedMs,
        string? SessionId,
        bool IsSubagent,
        string? Project,
        string? Model,
        long? PendingStartMs,
        long? InFlightStartMs,
        long? LastLineMs,
        LiveAgentPhase Phase,
        long MalformedLines,
        string? ParentSessionId);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _createdMs,
        _sessionId,
        _isSubagent,
        _project,
        _model,
        _pendingStartMs,
        _inFlightStartMs,
        _lastLineMs,
        _phase,
        MalformedLines,
        _parentSessionId));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _createdMs = state.CreatedMs;
        _sessionId = state.SessionId;
        _parentSessionId = state.ParentSessionId;
        _isSubagent = state.IsSubagent;
        _project = state.Project;
        _model = state.Model;
        _pendingStartMs = state.PendingStartMs;
        _inFlightStartMs = state.InFlightStartMs;
        _lastLineMs = state.LastLineMs;
        _phase = state.Phase;
        MalformedLines = state.MalformedLines;
    }

    public LiveAgent Snapshot()
    {
        return new LiveAgent(
            _agentId,
            LiveSources.Dsh,
            _sessionId,
            _model,
            _phase,
            _inFlightStartMs,
            _lastLineMs,
            _project,
            _isSubagent) { ParentSessionId = _parentSessionId };
    }

    public void ApplyLine(ReadOnlyMemory<byte> line, Action<LiveResponse> emit)
    {
        if (LiveJson.IsBlank(line.Span))
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 256 });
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
                ApplyWrapped(root, emit);
            }
            catch (InvalidOperationException)
            {
                MalformedLines++;
            }
        }
    }

    private void ApplyWrapped(JsonElement element, Action<LiveResponse> emit)
    {
        var type = LiveJson.String(element, "type");
        switch (type)
        {
            case "event":
                if (element.TryGetProperty("event", out var inner) && inner.ValueKind == JsonValueKind.Object)
                {
                    ApplyWrapped(inner, emit);
                }

                return;
            case "snapshot":
                if (element.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object)
                {
                    ApplyHeader(header);
                }

                if (element.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array)
                {
                    foreach (var record in records.EnumerateArray())
                    {
                        if (record.ValueKind == JsonValueKind.Object)
                        {
                            ApplyWrapped(record, emit);
                        }
                    }
                }

                return;
            default:
                ApplyEvent(element, type, emit);
                return;
        }
    }

    private void ApplyEvent(JsonElement element, string? type, Action<LiveResponse> emit)
    {
        if (string.Equals(type, "session", StringComparison.Ordinal))
        {
            ApplyHeader(element);
            return;
        }

        if (!element.TryGetProperty("time", out var timeValue) || !LiveJson.TryNumberMs(timeValue, out var ts))
        {
            return;
        }

        if (_createdMs is { } created && ts < created - InheritedHistoryToleranceMs)
        {
            return;
        }

        Touch(ts);

        switch (type)
        {
            case "request/header":
                var model = ReadRequestHeaderModel(element);
                if (model is not null)
                {
                    _model = model;
                }

                break;
            case "step/start":
                _pendingStartMs = ts;
                _phase = LiveAgentPhase.Generating;
                _inFlightStartMs = ts;
                break;
            case "turn/end":
                _pendingStartMs = null;
                _phase = LiveAgentPhase.Idle;
                _inFlightStartMs = null;
                break;
            case "assistant/message":
                ApplyAssistantMessage(element, ts, emit);
                break;
        }
    }

    private void ApplyHeader(JsonElement header)
    {
        if (_createdMs is not null)
        {
            return;
        }

        var created = 0L;
        if (header.TryGetProperty("createdAt", out var createdValue)
            && LiveJson.TryNumberMs(createdValue, out var createdMs))
        {
            created = createdMs;
        }

        _createdMs = created;
        _sessionId = LiveJson.String(header, "id");
        _project = LiveJson.ProjectName(LiveJson.String(header, "cwd"));

        var originSubagent = string.Equals(LiveJson.String(header, "origin"), "subagent", StringComparison.Ordinal);
        var delegated = header.TryGetProperty("delegationDepth", out var depthValue)
                        && depthValue.ValueKind == JsonValueKind.Number
                        && depthValue.TryGetInt64(out var depth) && depth > 0;
        _parentSessionId = LiveJson.String(header, "parentSession");
        _isSubagent = originSubagent || delegated || _parentSessionId is not null;
    }

    private void ApplyAssistantMessage(JsonElement element, long ts, Action<LiveResponse> emit)
    {
        if (!LiveJson.TryObject(element, "data", out var data))
        {
            return;
        }

        var hasMessage = LiveJson.TryObject(data, "message", out var message);
        var messageId = hasMessage ? LiveJson.String(message, "id") : null;
        var seqText = element.TryGetProperty("seq", out var seqValue)
            ? seqValue.ValueKind == JsonValueKind.Number ? seqValue.GetRawText() : LiveJson.StringValue(seqValue)
            : null;
        var key = messageId ?? $"dsh:{_sessionId ?? "None"}:{seqText ?? "None"}";

        if (!_claim(key))
        {
            return;
        }

        if (LiveJson.TryObject(data, "usage", out var usage))
        {
            var baseInput = LiveJson.Count(usage, "inputTokens");
            var output = LiveJson.Count(usage, "outputTokens");
            var cacheRead = LiveJson.Count(usage, "cacheReadTokens");
            var cacheWrite = LiveJson.Count(usage, "cacheWriteTokens");
            var input = LiveJson.AddSaturating(LiveJson.AddSaturating(baseInput, cacheRead), cacheWrite);

            var sourceModel = hasMessage ? LiveJson.NestedString(message, "source", "model") : null;
            var model = sourceModel ?? _model;

            emit(new LiveResponse(
                key,
                LiveSources.Dsh,
                _agentId,
                _sessionId,
                model,
                _pendingStartMs,
                ts,
                input,
                cacheRead,
                cacheWrite,
                output,
                0,
                null,
                true));

            if (model is not null)
            {
                _model = model;
            }
        }

        _pendingStartMs = null;
        _phase = hasMessage && HasToolCall(message) ? LiveAgentPhase.Tools : LiveAgentPhase.Idle;
        _inFlightStartMs = null;
    }

    private static bool HasToolCall(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && string.Equals(LiveJson.String(block, "type"), "tool-call", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadRequestHeaderModel(JsonElement element)
    {
        if (!LiveJson.TryObject(element, "data", out var data)
            || !LiveJson.TryObject(data, "header", out var header)
            || !LiveJson.TryObject(header, "config", out var config))
        {
            return null;
        }

        return LiveJson.String(config, "model");
    }

    private void Touch(long ts)
    {
        if (_lastLineMs is null || ts > _lastLineMs.Value)
        {
            _lastLineMs = ts;
        }
    }
}
