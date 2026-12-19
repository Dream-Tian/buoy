using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// WorkBuddy、WorkBuddy AI 和 CodeBuddy Code 共用的会话状态机。
/// usage 在 providerData.usage / rawUsage 里；新版 rawUsage.model_calls 的最后一次尝试给出实测起点。
/// 同一 messageId 的输出项与 model-usage 行按字段取最大值合并成一条回应。
/// </summary>
internal sealed class WorkBuddySessionParser : ILiveSessionParser
{
    private const int RecentCapacity = 64;

    private readonly string _agentId;
    private readonly string _sourceId;
    private readonly bool _pathIsSubagent;
    private readonly Dictionary<string, string> _openCalls = new(StringComparer.Ordinal);
    private readonly List<LiveResponse> _recent = new();
    private readonly Dictionary<string, LiveResponse> _recentByKey = new(StringComparer.Ordinal);
    private readonly HashSet<string> _measured = new(StringComparer.Ordinal);

    private long? _pendingStartMs;
    private string? _model;
    private string? _project;
    private string? _sessionId;
    private bool _isSubagent;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private long? _lastLineMs;

    public WorkBuddySessionParser(string agentId, string sourceId)
    {
        _agentId = agentId;
        _sourceId = sourceId;
        _pathIsSubagent = LiveJson.HasDirectoryComponent(agentId, "subagents");
        _isSubagent = _pathIsSubagent;
    }

    public long MalformedLines { get; private set; }
    public bool UpsertsResponses => true;
    public Action<JsonElement>? OnUsage { get; init; }

    public void Reset()
    {
        _openCalls.Clear();
        _recent.Clear();
        _recentByKey.Clear();
        _measured.Clear();
        _pendingStartMs = null;
        _model = null;
        _project = null;
        _sessionId = null;
        _isSubagent = _pathIsSubagent;
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _lastLineMs = null;
        MalformedLines = 0;
    }

    private sealed record State(
        long? PendingStartMs, string? Model, string? Project, string? SessionId, bool IsSubagent,
        LiveAgentPhase Phase, long? InFlightStartMs, long? LastLineMs, KeyValuePair<string, string>[] OpenCalls,
        LiveResponse[] Recent, string[] Measured, long MalformedLines);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _pendingStartMs, _model, _project, _sessionId, _isSubagent, _phase, _inFlightStartMs, _lastLineMs,
        _openCalls.ToArray(), _recent.ToArray(), _measured.ToArray(), MalformedLines));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _pendingStartMs = state.PendingStartMs;
        _model = state.Model;
        _project = state.Project;
        _sessionId = state.SessionId;
        _isSubagent = state.IsSubagent;
        _phase = state.Phase;
        _inFlightStartMs = state.InFlightStartMs;
        _lastLineMs = state.LastLineMs;
        _openCalls.Clear();
        foreach (var pair in state.OpenCalls ?? []) _openCalls[pair.Key] = pair.Value;
        _recent.Clear();
        _recentByKey.Clear();
        foreach (var item in state.Recent ?? [])
        {
            _recent.Add(item);
            _recentByKey[item.Key] = item;
        }

        _measured.Clear();
        foreach (var key in state.Measured ?? []) _measured.Add(key);
        MalformedLines = state.MalformedLines;
    }

    public LiveAgent Snapshot() => new(
        _agentId, _sourceId, _sessionId, _model, _phase, _inFlightStartMs, _lastLineMs, _project, _isSubagent);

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
                OnUsage?.Invoke(root);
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
        if (!TryTimestamp(root, out var ts)) return;

        Touch(ts);
        var cwd = LiveJson.String(root, "cwd");
        if (cwd is not null) _project = LiveJson.ProjectName(cwd);
        var sessionId = LiveJson.String(root, "sessionId");
        if (sessionId is not null) _sessionId = sessionId;

        var type = LiveJson.String(root, "type");
        var role = LiveJson.String(root, "role");
        var provider = LiveJson.TryObject(root, "providerData", out var providerData) ? providerData : default;
        var skipRun = provider.ValueKind == JsonValueKind.Object
            && provider.TryGetProperty("skipRun", out var skipValue) && skipValue.ValueKind == JsonValueKind.True;

        if (type == "message" && role == "user")
        {
            if (skipRun) return;
            _openCalls.Clear();
            _pendingStartMs = ts;
            SetPhase(LiveAgentPhase.Generating, ts, ts);
            return;
        }

        if (type == "function_call_result")
        {
            var callId = LiveJson.String(root, "callId");
            if (callId is not null) _openCalls.Remove(callId);
            if (skipRun)
            {
                if (_openCalls.Count == 0) Idle(ts);
                return;
            }

            _pendingStartMs = ts;
            if (_openCalls.Count == 0) SetPhase(LiveAgentPhase.Generating, ts, ts);
            return;
        }

        if (type == "message" && role == "assistant" && skipRun)
        {
            var incomplete = string.Equals(LiveJson.String(root, "status"), "incomplete", StringComparison.Ordinal);
            var hasError = provider.ValueKind == JsonValueKind.Object
                && provider.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object;
            if (incomplete || hasError) Idle(ts);
            return;
        }

        if ((type == "message" && role == "assistant") || type is "function_call" or "reasoning" or "model-usage")
        {
            ApplyOutput(root, type, provider, ts, emit);
        }
    }

    private void ApplyOutput(JsonElement root, string type, JsonElement provider, long ts, Action<LiveResponse> emit)
    {
        var partialAborted = provider.ValueKind == JsonValueKind.Object
            && provider.TryGetProperty("isPartialAborted", out var aborted) && aborted.ValueKind == JsonValueKind.True;
        if (partialAborted) return;

        var messageId = provider.ValueKind == JsonValueKind.Object ? LiveJson.String(provider, "messageId") : null;
        var fallbackId = LiveJson.String(root, "id");
        if (messageId is null && fallbackId is null) return;
        var key = _sourceId + ":" + (messageId ?? fallbackId);

        var model = ResolveModel(provider);
        var tokens = ReadTokens(provider);
        var (measuredStart, measuredFirst) = ReadAttempt(provider, ts);

        if ((tokens.Input > 0 || tokens.Output > 0) && provider.ValueKind == JsonValueKind.Object)
        {
            Upsert(key, model, tokens, measuredStart, measuredFirst, ts, emit);
        }

        if (type == "model-usage")
        {
            Idle(ts);
            return;
        }

        DropCallsOfOtherKeys(key);

        if (type == "function_call")
        {
            var callId = LiveJson.String(root, "callId");
            if (callId is not null) _openCalls[callId] = key;
            SetPhase(LiveAgentPhase.Tools, ts, null);
        }
        else if (type == "message" && string.Equals(LiveJson.String(root, "role"), "assistant", StringComparison.Ordinal)
                 && _openCalls.Count == 0)
        {
            if (string.Equals(LiveJson.String(provider, "agent"), "compact", StringComparison.Ordinal))
            {
                _pendingStartMs = ts;
                SetPhase(LiveAgentPhase.Generating, ts, ts);
            }
            else
            {
                SetPhase(LiveAgentPhase.Idle, ts, null);
            }
        }
    }

    private void Upsert(string key, string? model, Tokens tokens, long? measuredStart, long? measuredFirst, long ts,
        Action<LiveResponse> emit)
    {
        _recentByKey.TryGetValue(key, out var previous);
        LiveResponse response;
        if (previous is not null)
        {
            response = previous with
            {
                EndMs = Math.Max(previous.EndMs, ts),
                InputTokens = Math.Max(previous.InputTokens, tokens.Input),
                CachedInputTokens = Math.Max(previous.CachedInputTokens, tokens.Cached),
                CacheWriteInputTokens = Math.Max(previous.CacheWriteInputTokens, tokens.Write),
                OutputTokens = Math.Max(previous.OutputTokens, tokens.Output),
                ReasoningTokens = Math.Max(previous.ReasoningTokens, tokens.Reasoning),
                Model = model ?? previous.Model
            };
            if (measuredStart is not null && _measured.Add(key))
            {
                response = response with { StartMs = measuredStart, FirstContentMs = measuredFirst };
            }
        }
        else
        {
            response = new LiveResponse(key, _sourceId, _agentId, _sessionId, model,
                measuredStart ?? _pendingStartMs, ts, tokens.Input, tokens.Cached, tokens.Write, tokens.Output,
                tokens.Reasoning, measuredFirst, true);
            if (measuredStart is not null) _measured.Add(key);
            _pendingStartMs = null;
        }

        if (response.Model is not null) _model = response.Model;
        if (previous is not null && response == previous) return;
        Remember(response);
        emit(response);
    }

    private void DropCallsOfOtherKeys(string key)
    {
        var stale = _openCalls.Where(pair => pair.Value != key).Select(pair => pair.Key).ToArray();
        foreach (var callId in stale) _openCalls.Remove(callId);
    }

    private void Idle(long ts)
    {
        _openCalls.Clear();
        _pendingStartMs = null;
        SetPhase(LiveAgentPhase.Idle, ts, null);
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
                _measured.Remove(old.Key);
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

    private static bool TryTimestamp(JsonElement root, out long ts)
    {
        ts = 0;
        if (!root.TryGetProperty("timestamp", out var value)) return false;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetDouble(out var number) || !double.IsFinite(number) || number <= 0) return false;
            ts = number >= long.MaxValue ? long.MaxValue : (long)Math.Truncate(number);
            return true;
        }

        return value.ValueKind == JsonValueKind.String && LiveJson.TryTimestamp(value, out ts);
    }

    // custom: / custom-local: 是用户自己的模型 id；去掉前缀后才是真实模型名。
    private static string? ResolveModel(JsonElement provider)
    {
        if (provider.ValueKind != JsonValueKind.Object) return null;
        var model = LiveJson.String(provider, "model") ?? LiveJson.String(provider, "requestModelId");
        if (model is null) return null;
        foreach (var prefix in new[] { "custom:", "custom-local:" })
        {
            if (model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = model[prefix.Length..].Trim();
                return rest.Length > 0 ? rest : null;
            }
        }

        return model;
    }

    private static long? FirstPositive(JsonElement parent, params string[] names)
    {
        foreach (var name in names)
        {
            if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value)
                || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number)
                || !double.IsFinite(number) || number <= 0) continue;
            return number >= LiveJson.MaxTokens ? LiveJson.MaxTokens : (long)Math.Truncate(number);
        }

        return null;
    }

    private static long SumArray(JsonElement parent, string arrayName, string field)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(arrayName, out var value)) return 0;
        long sum = 0;
        if (value.ValueKind == JsonValueKind.Object)
        {
            return Math.Min(LiveJson.MaxTokens, LiveJson.Count(value, field));
        }

        if (value.ValueKind != JsonValueKind.Array) return 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                sum = LiveJson.AddSaturating(sum, LiveJson.Count(item, field));
            }
        }

        return sum;
    }

    private readonly record struct Tokens(long Input, long Cached, long Write, long Output, long Reasoning);

    private static Tokens ReadTokens(JsonElement provider)
    {
        if (provider.ValueKind != JsonValueKind.Object) return default;
        var usage = LiveJson.TryObject(provider, "usage", out var usageObject) ? usageObject : default;
        var raw = LiveJson.TryObject(provider, "rawUsage", out var rawObject) ? rawObject : default;
        var cachedDetails = SumArray(usage, "inputTokensDetails", "cached_tokens");
        long? cachedRaw = FirstPositive(raw, "cache_read_input_tokens");
        if (cachedRaw is null && LiveJson.TryObject(raw, "prompt_tokens_details", out var promptDetails))
        {
            cachedRaw = FirstPositive(promptDetails, "cached_tokens");
        }

        cachedRaw ??= FirstPositive(raw, "prompt_cache_hit_tokens");
        var cached = Math.Max(cachedDetails, cachedRaw ?? 0);
        var write = FirstPositive(raw, "cache_creation_input_tokens") ?? FirstPositive(raw, "prompt_cache_write_tokens") ?? 0;
        var input = Math.Max(LiveJson.Count(usage, "inputTokens"), LiveJson.Count(raw, "prompt_tokens"));
        input = Math.Max(input, LiveJson.AddSaturating(cached, write));
        var output = Math.Max(LiveJson.Count(usage, "outputTokens"), LiveJson.Count(raw, "completion_tokens"));
        var reasoningDetails = SumArray(usage, "outputTokensDetails", "reasoning_tokens");
        var reasoningRaw = 0L;
        if (LiveJson.TryObject(raw, "completion_tokens_details", out var completionDetails))
        {
            reasoningRaw = LiveJson.Count(completionDetails, "reasoning_tokens");
        }

        var reasoning = Math.Max(reasoningDetails, reasoningRaw);
        return new Tokens(Math.Min(LiveJson.MaxTokens, input), Math.Min(input, cached), Math.Min(input, write),
            Math.Min(LiveJson.MaxTokens, output), Math.Min(output, reasoning));
    }

    private static (long? Start, long? First) ReadAttempt(JsonElement provider, long ts)
    {
        if (provider.ValueKind != JsonValueKind.Object
            || !LiveJson.TryObject(provider, "rawUsage", out var raw)
            || !LiveJson.TryArray(raw, "model_calls", out var calls)
            || calls.GetArrayLength() == 0)
        {
            return (null, null);
        }

        var last = calls[calls.GetArrayLength() - 1];
        if (last.ValueKind != JsonValueKind.Object
            || !last.TryGetProperty("duration_ms", out var durationValue)
            || durationValue.ValueKind != JsonValueKind.Number
            || !durationValue.TryGetDouble(out var duration) || !double.IsFinite(duration) || duration <= 0)
        {
            return (null, null);
        }

        var d = duration >= long.MaxValue ? long.MaxValue : (long)Math.Truncate(duration);
        if (d <= 0) return (null, null);
        var start = ts <= long.MinValue + d ? long.MinValue : ts - d;
        long? first = null;
        if (last.TryGetProperty("time_to_first_token_ms", out var ttftValue)
            && ttftValue.ValueKind == JsonValueKind.Number
            && ttftValue.TryGetDouble(out var ttft) && double.IsFinite(ttft) && ttft > 0)
        {
            var t = (long)Math.Truncate(ttft);
            if (t > 0 && t <= d) first = start + t;
        }

        return (start, first);
    }
}
