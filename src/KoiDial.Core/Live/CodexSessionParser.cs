using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// Codex rollout 文件的状态机（METRICS 4.2 的 KoiDial 子集）：现代 token_usage_record、旧式 token_count 增量、
/// 输入/输出行、task_complete/turn_aborted，以及 fork/子 agent 的复制历史过滤。
/// </summary>
internal sealed class CodexSessionParser : ILiveSessionParser
{
    private const long CopiedHistoryToleranceMs = 2000;
    private const string RootAgentPath = "/root";

    private readonly string _agentId;
    private readonly Func<string, bool> _claim;
    private readonly bool _pathIsSubagent;

    private long? _fileCreatedMs;
    private long? _subagentStartOrdinal;
    private string _myAgentPath = RootAgentPath;
    private string? _metaThreadId;
    private string? _parentSessionId;
    private string? _model;
    private string? _project;
    private long? _pendingStartMs;
    private bool _streaming;
    private long? _firstOutputMs;
    private bool _sawModernUsage;
    private LegacyTotals? _previousLegacyTotals;
    private bool _isSubagent;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private long? _lastLineMs;

    public CodexSessionParser(string agentId, Func<string, bool> claimKey)
    {
        _agentId = agentId;
        _claim = claimKey;
        _pathIsSubagent = LiveJson.HasDirectoryComponent(agentId, "subagents");
        Reset();
    }

    public long MalformedLines { get; private set; }

    public void Reset()
    {
        _fileCreatedMs = null;
        _subagentStartOrdinal = null;
        _myAgentPath = RootAgentPath;
        _metaThreadId = null;
        _parentSessionId = null;
        _model = null;
        _project = null;
        _pendingStartMs = null;
        _streaming = false;
        _firstOutputMs = null;
        _sawModernUsage = false;
        _previousLegacyTotals = null;
        _isSubagent = _pathIsSubagent;
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _lastLineMs = null;
        MalformedLines = 0;
    }

    internal long? FileCreatedMs => _fileCreatedMs;
    internal long? SubagentStartOrdinal => _subagentStartOrdinal;

    // 断点只含解析下一行所需的结构字段，绝不序列化原始行或解析缓冲区。
    private sealed record State(
        long? FileCreatedMs,
        long? SubagentStartOrdinal,
        string MyAgentPath,
        string? MetaThreadId,
        string? Model,
        string? Project,
        long? PendingStartMs,
        bool Streaming,
        long? FirstOutputMs,
        bool SawModernUsage,
        LegacyTotals? PreviousLegacyTotals,
        bool IsSubagent,
        LiveAgentPhase Phase,
        long? InFlightStartMs,
        long? LastLineMs,
        long MalformedLines,
        string? ParentSessionId);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _fileCreatedMs,
        _subagentStartOrdinal,
        _myAgentPath,
        _metaThreadId,
        _model,
        _project,
        _pendingStartMs,
        _streaming,
        _firstOutputMs,
        _sawModernUsage,
        _previousLegacyTotals,
        _isSubagent,
        _phase,
        _inFlightStartMs,
        _lastLineMs,
        MalformedLines,
        _parentSessionId));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _fileCreatedMs = state.FileCreatedMs;
        _subagentStartOrdinal = state.SubagentStartOrdinal;
        _myAgentPath = state.MyAgentPath;
        _metaThreadId = state.MetaThreadId;
        _parentSessionId = state.ParentSessionId;
        _model = state.Model;
        _project = state.Project;
        _pendingStartMs = state.PendingStartMs;
        _streaming = state.Streaming;
        _firstOutputMs = state.FirstOutputMs;
        _sawModernUsage = state.SawModernUsage;
        _previousLegacyTotals = state.PreviousLegacyTotals;
        _isSubagent = state.IsSubagent;
        _phase = state.Phase;
        _inFlightStartMs = state.InFlightStartMs;
        _lastLineMs = state.LastLineMs;
        MalformedLines = state.MalformedLines;
    }

    public LiveAgent Snapshot()
    {
        return new LiveAgent(
            _agentId,
            LiveSources.Codex,
            _metaThreadId,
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
                ApplyRoot(root, emit);
            }
            catch (InvalidOperationException)
            {
                // 字段类型异常只丢这一行；解析状态保持上次的已提交状态。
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
        if (string.Equals(type, "session_meta", StringComparison.Ordinal))
        {
            ApplySessionMeta(root, ts);
            return;
        }

        if (_fileCreatedMs is { } created && ts < created - CopiedHistoryToleranceMs)
        {
            return;
        }

        if (_subagentStartOrdinal is { } start && LiveJson.Ordinal(root) is { } ordinal && ordinal < start)
        {
            return;
        }

        Touch(ts);

        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        switch (type)
        {
            case "turn_context":
                ApplyTurnContext(payload);
                break;
            case "response_item":
                ApplyResponseItem(payload, ts);
                break;
            case "event_msg":
                ApplyEventMsg(payload, ts, emit);
                break;
            case "token_usage_record":
                ApplyModernUsage(root, payload, ts, emit);
                break;
        }
    }

    private void ApplySessionMeta(JsonElement root, long ts)
    {
        if (_fileCreatedMs is not null)
        {
            return;
        }

        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        _fileCreatedMs = ts;
        if (payload.TryGetProperty("subagent_history_start_ordinal", out var startOrdinal))
        {
            _subagentStartOrdinal = LiveJson.OrdinalValue(startOrdinal);
        }

        var cwd = LiveJson.String(payload, "cwd");
        if (cwd is not null)
        {
            _project = LiveJson.ProjectName(cwd);
        }

        _myAgentPath = LiveJson.String(payload, "agent_path") ?? RootAgentPath;
        _metaThreadId = LiveJson.String(payload, "id");

        var sourceHasSubagent = payload.TryGetProperty("source", out var source)
                                && source.ValueKind == JsonValueKind.Object
                                && source.TryGetProperty("subagent", out _);
        var threadSourceIsSubagent = string.Equals(
            LiveJson.String(payload, "thread_source"), "subagent", StringComparison.Ordinal);
        _isSubagent = _pathIsSubagent || sourceHasSubagent || threadSourceIsSubagent;
        if (_isSubagent)
            _parentSessionId = LiveJson.NestedString(source, "subagent", "thread_spawn", "parent_thread_id");

        Touch(ts);
    }

    private void ApplyTurnContext(JsonElement payload)
    {
        var model = LiveJson.String(payload, "model");
        if (model is not null)
        {
            _model = model;
        }

        var cwd = LiveJson.String(payload, "cwd");
        if (cwd is not null)
        {
            _project = LiveJson.ProjectName(cwd);
        }
    }

    private void ApplyResponseItem(JsonElement payload, long ts)
    {
        var type = LiveJson.String(payload, "type");
        var role = LiveJson.String(payload, "role");

        if (string.Equals(type, "reasoning", StringComparison.Ordinal)
            || (type is not null && type.EndsWith("_call", StringComparison.Ordinal))
            || (string.Equals(type, "message", StringComparison.Ordinal)
                && string.Equals(role, "assistant", StringComparison.Ordinal)))
        {
            if (!_streaming)
            {
                _firstOutputMs = ts;
            }

            _streaming = true;
            _phase = LiveAgentPhase.Generating;
            _inFlightStartMs = _pendingStartMs ?? ts;
            return;
        }

        if ((type is not null && type.EndsWith("_output", StringComparison.Ordinal))
            || (string.Equals(type, "message", StringComparison.Ordinal)
                && (role is "user" or "developer" or "system")))
        {
            OnInput(ts);
            return;
        }

        if (string.Equals(type, "agent_message", StringComparison.Ordinal)
            && string.Equals(LiveJson.String(payload, "recipient"), _myAgentPath, StringComparison.Ordinal))
        {
            if (!_streaming)
            {
                _pendingStartMs = ts;
            }
        }
    }

    private void ApplyEventMsg(JsonElement payload, long ts, Action<LiveResponse> emit)
    {
        var type = LiveJson.String(payload, "type");

        switch (type)
        {
            case "task_started":
            case "user_message":
                OnInput(ts);
                return;
            case "token_count":
                if (_sawModernUsage && _streaming)
                {
                    AfterUsage(ts);
                }
                else
                {
                    ApplyLegacyUsage(payload, ts, emit);
                }

                return;
            case "task_complete":
            case "turn_aborted":
                _pendingStartMs = null;
                _streaming = false;
                _phase = LiveAgentPhase.Idle;
                _inFlightStartMs = null;
                return;
        }
    }

    private void OnInput(long ts)
    {
        if (_streaming)
        {
            return;
        }

        _pendingStartMs = ts;
        _phase = LiveAgentPhase.Generating;
        _inFlightStartMs = ts;
    }

    private void AfterUsage(long ts)
    {
        _pendingStartMs = ts;
        _streaming = false;
        _phase = LiveAgentPhase.Tools;
        _inFlightStartMs = null;
    }

    private void Touch(long ts)
    {
        if (_lastLineMs is null || ts > _lastLineMs.Value)
        {
            _lastLineMs = ts;
        }
    }

    private void ApplyModernUsage(JsonElement root, JsonElement payload, long ts, Action<LiveResponse> emit)
    {
        _sawModernUsage = true;

        var threadId = LiveJson.String(payload, "thread_id") ?? _metaThreadId ?? _agentId;
        var key = LiveJson.String(payload, "response_id") ?? $"codex:{threadId}:{ts}";
        if (!_claim(key))
        {
            return;
        }

        var usage = LiveJson.TryObject(payload, "usage", out var usageObject)
            ? ReadUsage(usageObject)
            : default;
        var model = LiveJson.String(payload, "model") ?? _model;
        if (model is not null)
        {
            _model = model;
        }

        emit(new LiveResponse(
            key,
            LiveSources.Codex,
            _agentId,
            _metaThreadId ?? threadId,
            model,
            _pendingStartMs,
            ts,
            usage.Input,
            usage.CachedInput,
            usage.CacheWriteInput,
            usage.Output,
            usage.Reasoning,
            _streaming ? _firstOutputMs : null,
            true));

        AfterUsage(ts);
    }

    private void ApplyLegacyUsage(JsonElement payload, long ts, Action<LiveResponse> emit)
    {
        if (_sawModernUsage || !LiveJson.TryObject(payload, "info", out var info)
            || !LiveJson.TryObject(info, "total_token_usage", out var totalObject))
        {
            return;
        }

        var hasLast = LiveJson.TryObject(info, "last_token_usage", out var lastObject);
        var last = hasLast ? ReadLegacy(lastObject) : default;
        var total = ReadLegacy(totalObject);

        LegacyTotals tokens;
        if (_previousLegacyTotals is not { } previous)
        {
            tokens = hasLast ? last : total;
        }
        else
        {
            var delta = total.Minus(previous);
            if (delta.TotalTokens == 0)
            {
                return;
            }

            tokens = delta.AnyNegative ? last : delta;
        }

        _previousLegacyTotals = total;

        var threadId = _metaThreadId ?? _agentId;
        var key = $"codex-legacy:{threadId}:{total.TotalTokens}";
        if (!_claim(key))
        {
            return;
        }

        emit(new LiveResponse(
            key,
            LiveSources.Codex,
            _agentId,
            _metaThreadId,
            _model,
            _pendingStartMs,
            ts,
            tokens.Usage.Input,
            tokens.Usage.CachedInput,
            tokens.Usage.CacheWriteInput,
            tokens.Usage.Output,
            tokens.Usage.Reasoning,
            _streaming ? _firstOutputMs : null,
            true));

        AfterUsage(ts);
    }

    private static TokenUsage ReadUsage(JsonElement usage)
    {
        return new TokenUsage(
            LiveJson.Count(usage, "input_tokens"),
            LiveJson.Count(usage, "cached_input_tokens"),
            LiveJson.Count(usage, "cache_write_input_tokens"),
            LiveJson.Count(usage, "output_tokens"),
            LiveJson.Count(usage, "reasoning_output_tokens"));
    }

    private static LegacyTotals ReadLegacy(JsonElement usage)
    {
        return new LegacyTotals(ReadUsage(usage), LiveJson.Count(usage, "total_tokens"));
    }

    private readonly record struct TokenUsage(long Input, long CachedInput, long CacheWriteInput, long Output, long Reasoning)
    {
        public TokenUsage Minus(TokenUsage other) => new(
            Input - other.Input,
            CachedInput - other.CachedInput,
            CacheWriteInput - other.CacheWriteInput,
            Output - other.Output,
            Reasoning - other.Reasoning);

        public bool AnyNegative => Input < 0 || CachedInput < 0 || CacheWriteInput < 0 || Output < 0 || Reasoning < 0;
    }

    private readonly record struct LegacyTotals(TokenUsage Usage, long TotalTokens)
    {
        public LegacyTotals Minus(LegacyTotals other) => new(Usage.Minus(other.Usage), TotalTokens - other.TotalTokens);

        public bool AnyNegative => Usage.AnyNegative || TotalTokens < 0;
    }
}
