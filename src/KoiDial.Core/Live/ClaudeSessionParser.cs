using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// Claude Code / Claude Desktop（以及 Qoder CLI 的 Claude 格式抄本）的会话状态机。
/// 参考 Agent Speed METRICS 4.1 / 4.19 的 KoiDial 子集：输入行 / api-request 决定请求起点，
/// 同一条 message.id 的多行 assistant 快照按字段取最大值合并（upsert），stop_reason 决定阶段与是否收尾。
/// </summary>
internal sealed class ClaudeSessionParser : ILiveSessionParser
{
    private const int MergeCapacity = 64;
    private readonly string _agentId;
    private readonly bool _pathIsSubagent;
    private readonly bool _qoder;

    private long? _pendingStartMs;
    private bool _preciseStart;
    private long? _turnEndMs;
    private long? _lastLineMs;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private string? _model;
    private string? _project;
    private string? _sessionId;
    private bool _isSubagent;

    // 同一 key 的较早行（包括断点恢复前的）要能合并；只留最近 MergeCapacity 条，控制检查点大小。
    private readonly List<LiveResponse> _recent = new();
    private readonly Dictionary<string, LiveResponse> _recentByKey = new(StringComparer.Ordinal);

    // Qoder CLI 会把一次调用拆成多行同 message.id；没有 usage 的行先占住起点，留给带 usage 的那一行。
    private readonly Dictionary<string, long> _claimedStarts = new(StringComparer.Ordinal);
    private readonly Queue<string> _claimedOrder = new();

    public ClaudeSessionParser(string agentId, Func<string, bool> claimKey, bool qoder = false)
    {
        _agentId = agentId;
        _qoder = qoder;
        _pathIsSubagent = LiveJson.HasDirectoryComponent(agentId, "subagents");
        _isSubagent = _pathIsSubagent;
        Reset();
    }

    public long MalformedLines { get; private set; }
    public bool UpsertsResponses => true;
    internal string? Project => _project;
    internal string? SessionId => _sessionId;

    public void Reset()
    {
        _pendingStartMs = null;
        _preciseStart = false;
        _turnEndMs = null;
        _lastLineMs = null;
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _model = null;
        _project = null;
        _sessionId = null;
        _isSubagent = _pathIsSubagent;
        _recent.Clear();
        _recentByKey.Clear();
        _claimedStarts.Clear();
        _claimedOrder.Clear();
        MalformedLines = 0;
    }

    private sealed record State(
        long? PendingStartMs,
        bool PreciseStart,
        long? TurnEndMs,
        long? LastLineMs,
        LiveAgentPhase Phase,
        long? InFlightStartMs,
        string? Model,
        string? Project,
        string? SessionId,
        bool IsSubagent,
        LiveResponse[] Recent,
        KeyValuePair<string, long>[] ClaimedStarts,
        long MalformedLines);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _pendingStartMs, _preciseStart, _turnEndMs, _lastLineMs, _phase, _inFlightStartMs, _model,
        _project, _sessionId, _isSubagent, _recent.ToArray(),
        _claimedStarts.ToArray(), MalformedLines));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _pendingStartMs = state.PendingStartMs;
        _preciseStart = state.PreciseStart;
        _turnEndMs = state.TurnEndMs;
        _lastLineMs = state.LastLineMs;
        _phase = state.Phase;
        _inFlightStartMs = state.InFlightStartMs;
        _model = state.Model;
        _project = state.Project;
        _sessionId = state.SessionId;
        _isSubagent = state.IsSubagent;
        _recent.Clear();
        _recentByKey.Clear();
        foreach (var item in state.Recent ?? [])
        {
            _recent.Add(item);
            _recentByKey[item.Key] = item;
        }

        _claimedStarts.Clear();
        _claimedOrder.Clear();
        foreach (var pair in state.ClaimedStarts ?? [])
        {
            _claimedStarts[pair.Key] = pair.Value;
            _claimedOrder.Enqueue(pair.Key);
        }

        MalformedLines = state.MalformedLines;
    }

    public LiveAgent Snapshot() => new(
        _agentId,
        _qoder ? LiveSources.Qoder : LiveSources.Claude,
        _sessionId,
        _model,
        _phase,
        _inFlightStartMs,
        _lastLineMs,
        _project,
        _isSubagent);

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
        if (!root.TryGetProperty("timestamp", out var timestampValue)
            || !LiveJson.TryTimestamp(timestampValue, out var ts))
        {
            return;
        }

        var type = LiveJson.String(root, "type");
        var cwd = LiveJson.String(root, "cwd");
        if (cwd is not null) _project = LiveJson.ProjectName(cwd);
        if (root.TryGetProperty("sessionId", out var sessionValue) && LiveJson.StringValue(sessionValue) is { } session)
        {
            _sessionId = session;
        }

        if (root.TryGetProperty("isSidechain", out var sidechain) && sidechain.ValueKind == JsonValueKind.True)
        {
            _isSubagent = true;
        }

        if (_qoder && type is "api-request")
        {
            // Qoder CLI 不写 api-request；即使出现也按「其它行」处理，只更新时间。
            Touch(ts);
            return;
        }

        Touch(ts);
        switch (type)
        {
            case "api-request":
                _pendingStartMs = ts;
                _preciseStart = true;
                SetPhase(LiveAgentPhase.Generating, ts, ts);
                break;
            case "user":
                ApplyUser(root, ts);
                break;
            case "assistant":
                ApplyAssistant(root, ts, emit);
                break;
            case "system":
                if (string.Equals(LiveJson.String(root, "subtype"), "api_error", StringComparison.Ordinal)
                    && _phase == LiveAgentPhase.Generating)
                {
                    SetPhase(LiveAgentPhase.Generating, ts, null);
                }

                break;
            case "attachment":
            default:
                break;
        }
    }

    private void ApplyUser(JsonElement root, long ts)
    {
        var toolEndsTurn = root.TryGetProperty("toolEndsTurn", out var ends) && ends.ValueKind == JsonValueKind.True;
        var content = LiveJson.TryObject(root, "message", out var message)
            && message.TryGetProperty("content", out var blocks)
                ? blocks
                : default;

        if (toolEndsTurn || StartsWithInterrupt(content))
        {
            EndTurn(ts);
            return;
        }

        if (!_preciseStart)
        {
            _pendingStartMs = ts;
        }

        SetPhase(LiveAgentPhase.Generating, ts, _pendingStartMs ?? ts);
    }

    private static bool StartsWithInterrupt(JsonElement content)
    {
        const string marker = "[Request interrupted by user";
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString()?.StartsWith(marker, StringComparison.Ordinal) == true;
        }

        if (content.ValueKind != JsonValueKind.Array) return false;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && string.Equals(LiveJson.String(block, "type"), "text", StringComparison.Ordinal)
                && LiveJson.String(block, "text") is { } text
                && text.StartsWith(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyAssistant(JsonElement root, long ts, Action<LiveResponse> emit)
    {
        if (!LiveJson.TryObject(root, "message", out var message)) return;

        var model = LiveJson.String(message, "model");
        if (string.Equals(model, "<synthetic>", StringComparison.Ordinal))
        {
            // 合成行不产生回应；带 isApiErrorMessage 的那条表示 Claude Code 放弃了这个请求，回合结束。
            if (root.TryGetProperty("isApiErrorMessage", out var apiError) && apiError.ValueKind == JsonValueKind.True)
            {
                EndTurn(ts);
            }

            return;
        }

        string? baseKey;
        if (_qoder)
        {
            baseKey = LiveJson.String(message, "id") ?? LiveJson.String(root, "uuid");
        }
        else
        {
            baseKey = LiveJson.String(message, "id")
                ?? LiveJson.String(root, "requestId")
                ?? LiveJson.String(root, "uuid");
        }

        if (baseKey is null) return;
        var key = _qoder ? "qodercli:" + baseKey : "claude:" + baseKey;

        var usage = ReadUsage(message, _qoder);
        var stopReason = message.TryGetProperty("stop_reason", out var stopValue)
            ? LiveJson.StringValue(stopValue)
            : null;
        var final = stopReason is not null;
        var hasToolUse = HasToolUse(message);
        var sessionId = _sessionId ?? LiveJson.String(root, "sessionId");
        _recentByKey.TryGetValue(key, out var previous);

        if (_qoder)
        {
            ApplyQoderAssistant(key, message, model, usage, stopReason, final, hasToolUse, sessionId, ts, previous, emit);
            return;
        }

        var replay = previous is { } old
            && ts <= old.EndMs
            && (old.Final || (_turnEndMs is { } turnEnd && old.EndMs <= turnEnd));
        var response = previous is null
            ? new LiveResponse(key, LiveSources.Claude, _agentId, sessionId, model, _pendingStartMs,
                ts, usage.Input, usage.Cached, usage.CacheWrite, usage.Output, usage.Reasoning, ts, final)
            : previous with
            {
                EndMs = Math.Max(previous.EndMs, ts),
                FirstContentMs = previous.FirstContentMs is { } first ? Math.Min(first, ts) : ts,
                InputTokens = Math.Max(previous.InputTokens, usage.Input),
                CachedInputTokens = Math.Max(previous.CachedInputTokens, usage.Cached),
                CacheWriteInputTokens = Math.Max(previous.CacheWriteInputTokens, usage.CacheWrite),
                OutputTokens = Math.Max(previous.OutputTokens, usage.Output),
                ReasoningTokens = Math.Max(previous.ReasoningTokens, usage.Reasoning),
                Model = model ?? previous.Model,
                Final = previous.Final || final
            };

        if (previous is null)
        {
            _pendingStartMs = null;
            _preciseStart = false;
            Remember(response);
        }
        else
        {
            _recentByKey[key] = response;
        }

        UpdateModel(response.Model);
        if (previous is null || response != previous) emit(response);
        if (replay) return;
        ApplyPhase(stopReason, hasToolUse, ts, response.StartMs ?? ts);
    }

    private void ApplyQoderAssistant(string key, JsonElement message, string? model, Usage usage, string? stopReason,
        bool final, bool hasToolUse, string? sessionId, long ts, LiveResponse? previous, Action<LiveResponse> emit)
    {
        var start = _claimedStarts.TryGetValue(key, out var claimed) ? claimed : _pendingStartMs;

        if (usage.Input == 0 && usage.Output == 0)
        {
            // Qoder 自己的模型默认不带 usage：这一行只消耗起点、更新模型与阶段，不产生回应。
            if (previous is { Final: false })
            {
                var closed = previous with { EndMs = Math.Max(previous.EndMs, ts), Final = final || previous.Final };
                _recentByKey[key] = closed;
                if (closed != previous) emit(closed);
            }
            else
            {
                RememberClaimed(key, start);
            }

            _pendingStartMs = null;
            _preciseStart = false;
            UpdateModel(model);
            var phaseStart = previous?.StartMs
                ?? (_claimedStarts.TryGetValue(key, out var kept) ? kept : start ?? ts);
            ApplyPhase(stopReason, hasToolUse, ts, phaseStart);
            return;
        }

        var response = previous is null
            ? new LiveResponse(key, LiveSources.Qoder, _agentId, sessionId, model, start, ts,
                usage.Input, usage.Cached, usage.CacheWrite, usage.Output, usage.Reasoning, null, final)
            : previous with
            {
                EndMs = Math.Max(previous.EndMs, ts),
                InputTokens = Math.Max(previous.InputTokens, usage.Input),
                CachedInputTokens = Math.Max(previous.CachedInputTokens, usage.Cached),
                CacheWriteInputTokens = Math.Max(previous.CacheWriteInputTokens, usage.CacheWrite),
                OutputTokens = Math.Max(previous.OutputTokens, usage.Output),
                ReasoningTokens = Math.Max(previous.ReasoningTokens, usage.Reasoning),
                Model = model ?? previous.Model,
                Final = previous.Final || final
            };

        _claimedStarts.Remove(key);
        _pendingStartMs = null;
        _preciseStart = false;
        if (previous is null) Remember(response);
        else _recentByKey[key] = response;
        UpdateModel(response.Model);
        if (previous is null || response != previous) emit(response);
        ApplyPhase(stopReason, hasToolUse, ts, response.StartMs ?? ts);
    }

    private void ApplyPhase(string? stopReason, bool hasToolUse, long ts, long startMs)
    {
        if (string.Equals(stopReason, "tool_use", StringComparison.Ordinal))
        {
            SetPhase(LiveAgentPhase.Tools, ts, null);
        }
        else if (stopReason is null)
        {
            if (hasToolUse) SetPhase(LiveAgentPhase.Tools, ts, null);
            else SetPhase(LiveAgentPhase.Generating, ts, startMs);
        }
        else if (string.Equals(stopReason, "pause_turn", StringComparison.Ordinal))
        {
            SetPhase(LiveAgentPhase.Generating, ts, startMs);
        }
        else
        {
            SetPhase(LiveAgentPhase.Idle, ts, null);
        }
    }

    private void UpdateModel(string? model)
    {
        if (model is not null) _model = model;
    }

    private void RememberClaimed(string key, long? start)
    {
        if (_claimedStarts.ContainsKey(key)) return;
        if (start is { } value) _claimedStarts[key] = value;
        _claimedOrder.Enqueue(key);
        while (_claimedOrder.Count > MergeCapacity)
        {
            var old = _claimedOrder.Dequeue();
            _claimedStarts.Remove(old);
        }
    }

    private void Remember(LiveResponse response)
    {
        if (_recentByKey.ContainsKey(response.Key))
        {
            _recentByKey[response.Key] = response;
            return;
        }

        _recent.Add(response);
        _recentByKey[response.Key] = response;
        while (_recent.Count > MergeCapacity)
        {
            var old = _recent[0];
            _recent.RemoveAt(0);
            _recentByKey.Remove(old.Key);
        }
    }

    private void EndTurn(long ts)
    {
        _pendingStartMs = null;
        _preciseStart = false;
        _turnEndMs = ts;
        SetPhase(LiveAgentPhase.Idle, ts, null);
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

    private static bool HasToolUse(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && string.Equals(LiveJson.String(block, "type"), "tool_use", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct Usage(long Input, long Cached, long CacheWrite, long Output, long Reasoning);

    private static Usage ReadUsage(JsonElement message, bool qoder)
    {
        if (!LiveJson.TryObject(message, "usage", out var usage)) return default;
        var rawInput = LiveJson.Count(usage, "input_tokens");
        var cached = LiveJson.Count(usage, "cache_read_input_tokens");
        var cacheWrite = LiveJson.Count(usage, "cache_creation_input_tokens");
        var input = qoder
            ? (rawInput >= cached + cacheWrite ? rawInput : LiveJson.AddSaturating(LiveJson.AddSaturating(rawInput, cached), cacheWrite))
            : LiveJson.AddSaturating(LiveJson.AddSaturating(rawInput, cached), cacheWrite);
        var reasoning = 0L;
        if (LiveJson.TryObject(usage, "output_tokens_details", out var details))
        {
            reasoning = LiveJson.Count(details, "thinking_tokens");
        }

        return new Usage(input, Math.Min(input, cached), Math.Min(input, cacheWrite),
            LiveJson.Count(usage, "output_tokens"), Math.Min(LiveJson.Count(usage, "output_tokens"), reasoning));
    }
}
