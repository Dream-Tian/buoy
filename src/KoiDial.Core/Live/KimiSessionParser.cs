using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// Kimi Code CLI（TypeScript v2 的 wire.jsonl）状态机，参考 Agent Speed METRICS 4.11 的 KoiDial 子集。
/// 每次调用的 usage 可能出现在 context.append_message、agent.message.appended 或 step.end 事件里，
/// 同一个消息 key 的镜像只更新一条回应（upsert）。
/// </summary>
internal sealed class KimiSessionParser : ILiveSessionParser
{
    private const int RecentCapacity = 64;

    private readonly string _agentId;
    private readonly string _localAgent;
    private readonly string _sessionFolder;

    private long? _requestStart;
    private string? _requestId;
    private string? _model;
    private string? _project;
    private string? _sessionId;
    private bool _isSubagent;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private long? _lastLineMs;

    private readonly List<LiveResponse> _recent = new();
    private readonly Dictionary<string, LiveResponse> _recentByKey = new(StringComparer.Ordinal);

    public KimiSessionParser(string agentId, Func<string, bool> claimKey)
    {
        _agentId = agentId;
        var agentFolder = Path.GetDirectoryName(agentId) ?? string.Empty;
        _localAgent = Path.GetFileName(agentFolder);
        _sessionFolder = Path.GetDirectoryName(Path.GetDirectoryName(agentFolder)) ?? string.Empty;
        _sessionId = Path.GetFileName(_sessionFolder);
        _isSubagent = !string.Equals(_localAgent, "main", StringComparison.Ordinal);
        _project = ReadStateProject();
    }

    public long MalformedLines { get; private set; }
    public bool UpsertsResponses => true;

    private string? ReadStateProject()
    {
        try
        {
            var path = Path.Combine(_sessionFolder, "state.json");
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > 512 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? LiveJson.ProjectName(LiveJson.String(document.RootElement, "cwd"))
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Reset()
    {
        _requestStart = null;
        _requestId = null;
        _model = null;
        _project = ReadStateProject();
        _sessionId = Path.GetFileName(_sessionFolder);
        _isSubagent = _localAgent != "main";
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _lastLineMs = null;
        _recent.Clear();
        _recentByKey.Clear();
        MalformedLines = 0;
    }

    private sealed record State(
        long? RequestStart,
        string? RequestId,
        string? Model,
        string? Project,
        string? SessionId,
        bool IsSubagent,
        LiveAgentPhase Phase,
        long? InFlightStartMs,
        long? LastLineMs,
        LiveResponse[] Recent,
        long MalformedLines);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _requestStart, _requestId, _model, _project, _sessionId, _isSubagent, _phase, _inFlightStartMs, _lastLineMs,
        _recent.ToArray(), MalformedLines));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _requestStart = state.RequestStart;
        _requestId = state.RequestId;
        _model = state.Model;
        _project = state.Project;
        _sessionId = state.SessionId;
        _isSubagent = state.IsSubagent;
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
        _agentId, LiveSources.Kimi, _sessionId, _model, _phase, _inFlightStartMs, _lastLineMs, _project, _isSubagent);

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
        var agent = LiveJson.String(root, "agentId");
        if (agent is not null && agent != _localAgent) return;

        var cwd = LiveJson.NestedString(root, "environmentDisclosure", "cwd");
        if (cwd is not null) _project = LiveJson.ProjectName(cwd);

        if (ParseTime(root, "time", out var time) || ParseTime(root, "timestamp", out time))
        {
            Touch(time);
            ApplyEvent(root, time, emit);
        }

        var model = LiveJson.String(root, "modelAlias") ?? LiveJson.String(root, "model");
        if (model is not null) _model = model;
    }

    private static bool ParseTime(JsonElement root, string name, out long ms)
    {
        ms = 0;
        if (!root.TryGetProperty(name, out var value)) return false;
        return LiveJson.TryNumberMs(value, out ms) || LiveJson.TryTimestamp(value, out ms);
    }

    private void ApplyEvent(JsonElement root, long time, Action<LiveResponse> emit)
    {
        var type = LiveJson.String(root, "type");
        if (type is "context.append_loop_event")
        {
            if (!LiveJson.TryObject(root, "event", out var ev)) return;
            var evType = LiveJson.String(ev, "type");
            switch (evType)
            {
                case "step.end":
                    var finish = LiveJson.String(ev, "finishReason");
                    Complete(ev, evType, ev, time, emit,
                        toolCalls: finish is "tool_use" or "tool_calls");
                    return;
                case "step.begin":
                case "turn.step.started":
                    _requestStart ??= time;
                    SetPhase(LiveAgentPhase.Generating, time, _requestStart);
                    return;
                case "tool.call":
                    SetPhase(LiveAgentPhase.Tools, time, null);
                    return;
                case "tool.result":
                    SetPhase(LiveAgentPhase.Generating, time, null);
                    return;
                default:
                    return;
            }
        }

        if (type is "context.append_message" or "agent.message.appended" or "human.agent.message.appended")
        {
            ApplyMessageLine(root, time, emit);
            return;
        }

        switch (type)
        {
            case "llm.request":
                _requestStart = time;
                _requestId = null;
                SetPhase(LiveAgentPhase.Generating, time, time);
                break;
            case "step.begin":
            case "turn.step.started":
                _requestStart ??= time;
                SetPhase(LiveAgentPhase.Generating, time, _requestStart);
                break;
            case "turn.prompt":
            case "turn.started":
                SetPhase(LiveAgentPhase.Generating, time, time);
                break;
            case "tool.call":
                SetPhase(LiveAgentPhase.Tools, time, null);
                break;
            case "tool.result":
                SetPhase(LiveAgentPhase.Generating, time, null);
                break;
            case "turn.ended":
            case "turn.cancel":
                _requestStart = null;
                SetPhase(LiveAgentPhase.Idle, time, null);
                break;
            case "step.end":
                Complete(root, type, root, time, emit,
                    toolCalls: LiveJson.String(root, "finishReason") is "tool_use" or "tool_calls");
                break;
        }
    }

    private void ApplyMessageLine(JsonElement root, long time, Action<LiveResponse> emit)
    {
        if (!LiveJson.TryObject(root, "message", out var wrapper)) return;
        var meta = LiveJson.TryObject(wrapper, "meta", out var metaElement) ? metaElement : default;
        var message = LiveJson.TryObject(wrapper, "message", out var nested) ? nested : wrapper;
        var role = LiveJson.String(message, "role");

        var metaModel = LiveJson.TryObject(meta, "model", out var modelObject) ? modelObject : default;
        var model = LiveJson.String(metaModel, "model")
            ?? LiveJson.String(message, "model")
            ?? LiveJson.String(root, "modelAlias")
            ?? LiveJson.String(root, "model");
        if (model is not null) _model = model;

        var partial = message.TryGetProperty("partial", out var partialValue)
            && partialValue.ValueKind == JsonValueKind.True;
        var messageId = LiveJson.String(message, "providerMessageId")
            ?? LiveJson.String(message, "id")
            ?? LiveJson.String(meta, "messageId");

        if (string.Equals(role, "assistant", StringComparison.Ordinal))
        {
            if (partial)
            {
                SetPhase(LiveAgentPhase.Generating, time, _requestStart);
                return;
            }

            Complete(wrapper, "assistant", message, time, emit, messageId,
                meta, HasToolCalls(message));
            return;
        }

        if (string.Equals(role, "user", StringComparison.Ordinal))
        {
            SetPhase(LiveAgentPhase.Generating, time, time);
        }
        else if (role is "tool" or "tool_result")
        {
            SetPhase(LiveAgentPhase.Generating, time, null);
        }
    }

    private static bool HasToolCalls(JsonElement message)
    {
        return message.TryGetProperty("toolCalls", out var calls)
            && calls.ValueKind == JsonValueKind.Array
            && calls.GetArrayLength() > 0;
    }

    /// <summary>
    /// 一次完成的调用（step.end 的 event 或 role=assistant 的 message 包装）。
    /// <paramref name="carrier"/> 是含 usage / timing 的对象；<paramref name="source"/> 为外层记录或 event。
    /// </summary>
    private void Complete(JsonElement source, string type, JsonElement carrier, long time,
        Action<LiveResponse> emit, string? explicitMessageId = null, JsonElement meta = default, bool? toolCalls = null)
    {
        if (!LiveJson.TryObject(carrier, "usage", out var usageElement)
            && !LiveJson.TryObject(meta, "usage", out usageElement))
        {
            _requestStart = null;
            SetPhase(toolCalls == true ? LiveAgentPhase.Tools : LiveAgentPhase.Idle, time, null);
            return;
        }

        var usage = ReadUsage(usageElement);
        if (usage.Input == 0 && usage.Output == 0)
        {
            _requestStart = null;
            SetPhase(toolCalls == true ? LiveAgentPhase.Tools : LiveAgentPhase.Idle, time, null);
            return;
        }

        var id = explicitMessageId
            ?? LiveJson.String(source, "messageId")
            ?? (type == "step.end" ? _requestId : null)
            ?? $"{_sessionId}:{_localAgent}:{time}";
        _requestId = id;
        var key = "kimi:" + id;

        var timing = LiveJson.TryObject(carrier, "llmTiming", out var t) ? t : default;
        if (timing.ValueKind != JsonValueKind.Object && LiveJson.TryObject(meta, "llmTiming", out var metaTiming))
        {
            timing = metaTiming;
        }

        var first = Milliseconds(timing, "llmFirstTokenLatencyMs");
        var stream = Milliseconds(timing, "llmStreamDurationMs");
        long? duration = first is { } f && stream is { } s && f <= long.MaxValue - s
            ? f + s
            : Milliseconds(carrier, "durationMs") ?? Milliseconds(meta, "durationMs");

        _recentByKey.TryGetValue(key, out var timed);
        var end = timed?.EndMs ?? time;
        var start = timed?.StartMs ?? _requestStart;
        if (start is null && duration is { } d && d >= 0 && d <= end) start = end - d;

        var response = new LiveResponse(key, LiveSources.Kimi, _agentId, _sessionId, _model, start, end,
            usage.Input, usage.Cached, usage.Write, usage.Output, usage.Reasoning, null, true);

        if (timed is null || timed != response)
        {
            Remember(response);
            emit(response);
        }

        _requestStart = null;
        var hasTools = toolCalls ?? (LiveJson.TryArray(source, "toolCalls", out var calls) && calls.GetArrayLength() > 0);
        SetPhase(hasTools ? LiveAgentPhase.Tools : LiveAgentPhase.Idle, time, null);
    }

    private static long? Milliseconds(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            && double.IsFinite(number) && number >= 0 && number < long.MaxValue)
        {
            return (long)number;
        }

        return LiveJson.TryTimestamp(value, out var ms) ? ms : null;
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

    private readonly record struct Usage(long Input, long Cached, long Write, long Output, long Reasoning);

    private static Usage ReadUsage(JsonElement usage)
    {
        var cache = LiveJson.Count(usage, "inputCacheRead");
        var write = LiveJson.Count(usage, "inputCacheCreation");
        var input = LiveJson.AddSaturating(LiveJson.Count(usage, "inputOther"),
            LiveJson.AddSaturating(cache, write));
        var output = LiveJson.Count(usage, "output");
        var raw = LiveJson.TryObject(usage, "raw", out var rawUsage) ? rawUsage : default;
        var reasoning = LiveJson.Count(raw, "reasoning_tokens");
        if (reasoning == 0 && LiveJson.TryObject(raw, "completion_tokens_details", out var details))
        {
            reasoning = LiveJson.Count(details, "reasoning_tokens");
        }

        return new Usage(input, Math.Min(input, cache), Math.Min(input, write),
            output, Math.Min(output, reasoning));
    }
}
