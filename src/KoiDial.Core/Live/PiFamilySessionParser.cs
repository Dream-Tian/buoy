using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// Pi（Pi Coding Agent）与 omp（oh-my-pi）共用的 JSONL 会话状态机，参考 Agent Speed METRICS 4.7 / 4.13 的
/// KoiDial 子集：assistant 的 <c>message.timestamp</c> 是请求起点，duration / durationMs 是实测时长；
/// omp 的 model_usage 与 Pi 的 usage 条目、compaction 等是只计入总量的旁路调用。
/// </summary>
internal sealed class PiFamilySessionParser : ILiveSessionParser
{
    private const long CopiedHistoryMs = 2_000;

    private readonly string _agentId;
    private readonly bool _omp;
    private readonly HashSet<string> _pendingToolCalls = new(StringComparer.Ordinal);

    private bool _headerSeen;
    private long? _headerMs;
    private string? _sessionId;
    private string? _model;
    private string? _project;
    private bool _isSubagent;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private long? _lastLineMs;

    public PiFamilySessionParser(string agentId, Func<string, bool> claimKey, bool omp)
    {
        _agentId = agentId;
        _omp = omp;
        _isSubagent = omp ? IsOmpSubagentPath(agentId) : IsPiSubagentPath(agentId);
    }

    public long MalformedLines { get; private set; }
    public bool UpsertsResponses => true;

    private static bool IsOmpSubagentPath(string path)
    {
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var sessionRoot = Array.LastIndexOf(parts, "sessions");
        return sessionRoot >= 0 && parts.Length - sessionRoot - 1 >= 3;
    }

    private static bool IsPiSubagentPath(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            return directory is not null && File.Exists(directory + ".jsonl");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public void Reset()
    {
        _pendingToolCalls.Clear();
        _headerSeen = false;
        _headerMs = null;
        _sessionId = null;
        _model = null;
        _project = null;
        _isSubagent = _omp ? IsOmpSubagentPath(_agentId) : IsPiSubagentPath(_agentId);
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _lastLineMs = null;
        MalformedLines = 0;
    }

    private sealed record State(
        bool HeaderSeen, long? HeaderMs, string? SessionId, string? Model, string? Project, bool IsSubagent,
        LiveAgentPhase Phase, long? InFlightStartMs, long? LastLineMs, string[] PendingToolCalls,
        long MalformedLines);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _headerSeen, _headerMs, _sessionId, _model, _project, _isSubagent, _phase, _inFlightStartMs, _lastLineMs,
        _pendingToolCalls.ToArray(), MalformedLines));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _headerSeen = state.HeaderSeen;
        _headerMs = state.HeaderMs;
        _sessionId = state.SessionId;
        _model = state.Model;
        _project = state.Project;
        _isSubagent = state.IsSubagent;
        _phase = state.Phase;
        _inFlightStartMs = state.InFlightStartMs;
        _lastLineMs = state.LastLineMs;
        _pendingToolCalls.Clear();
        foreach (var id in state.PendingToolCalls ?? []) _pendingToolCalls.Add(id);
        MalformedLines = state.MalformedLines;
    }

    public LiveAgent Snapshot() => new(
        _agentId, _omp ? LiveSources.Omp : LiveSources.Pi, _sessionId, _model, _phase, _inFlightStartMs,
        _lastLineMs, _project, _isSubagent);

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
        if (type == "title") return;

        if (type == "session")
        {
            if (_headerSeen) return;
            _headerSeen = true;
            _headerMs = Timestamp(root, "timestamp");
            _sessionId = LiveJson.String(root, "id") ?? ((_omp ? "omp:" : "pi:") + Path.GetFileNameWithoutExtension(_agentId));
            _project = LiveJson.ProjectName(LiveJson.String(root, "cwd"));
            if (_headerMs is { } header) Touch(header);
            return;
        }

        if (!_headerSeen) return;
        if (!root.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String) return;
        var id = idValue.GetString();
        var ts = Timestamp(root, "timestamp");
        if (string.IsNullOrEmpty(id) || ts is not { } time) return;
        if (_headerMs is { } headerMs && time < headerMs - CopiedHistoryMs) return;

        Touch(time);
        switch (type)
        {
            case "message":
                ApplyMessage(root, id, time, emit);
                break;
            case "model_usage" when _omp:
                ApplyOmpSideCall(root, id, time, emit);
                break;
            case "usage" when !_omp:
                ApplyPiSideCall(root, id, time, emit, hasModel: true);
                break;
            case "compaction":
            case "branch_summary":
                if (!_omp) ApplyPiSideCall(root, id, time, emit, hasModel: false);
                break;
            case "custom":
                if (_omp && string.Equals(LiveJson.String(root, "customType"), "session_exit", StringComparison.Ordinal))
                {
                    _pendingToolCalls.Clear();
                    SetPhase(LiveAgentPhase.Idle, time, null);
                }

                break;
        }
    }

    private void ApplyMessage(JsonElement root, string id, long time, Action<LiveResponse> emit)
    {
        if (!LiveJson.TryObject(root, "message", out var message)) return;
        var role = LiveJson.String(message, "role");

        if (role is "user" or "developer")
        {
            _pendingToolCalls.Clear();
            SetPhase(LiveAgentPhase.Generating, time, time);
            return;
        }

        if (role == "toolResult")
        {
            if (!_omp)
            {
                // Pi 把工具自己的模型调用记在 toolResult 的 usage 上；它没有独立的时间区间。
                ApplyPiSideTokens(id, time, message, emit);
            }

            var callId = LiveJson.String(message, "toolCallId");
            if (callId is not null) _pendingToolCalls.Remove(callId);
            if (_omp && string.Equals(LiveJson.String(message, "toolName"), "yield", StringComparison.Ordinal)
                && !(message.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True))
            {
                SetPhase(LiveAgentPhase.Idle, time, null);
            }
            else if (_phase == LiveAgentPhase.Tools && _pendingToolCalls.Count == 0)
            {
                SetPhase(LiveAgentPhase.Generating, time, time);
            }

            return;
        }

        if (role == "assistant") ApplyAssistant(message, id, time, emit);
    }

    private void ApplyAssistant(JsonElement message, string id, long time, Action<LiveResponse> emit)
    {
        // omp 的统计和自己的 guard 一致：model / provider / api 都是字符串、usage 是对象，才计入。
        if (!(message.TryGetProperty("model", out var modelValue) && modelValue.ValueKind == JsonValueKind.String)
            || !(message.TryGetProperty("provider", out var providerValue) && providerValue.ValueKind == JsonValueKind.String)
            || !(message.TryGetProperty("api", out var apiValue) && apiValue.ValueKind == JsonValueKind.String)
            || !LiveJson.TryObject(message, "usage", out var usage))
        {
            return;
        }

        var model = modelValue.GetString();
        var started = PositiveNumber(message, "timestamp");
        var stamp = started ?? time;
        var key = (_omp ? "omp:" : "pi:") + id + ":" + stamp;

        var duration = _omp ? NonNegativeNumber(message, "duration") : NonNegativeNumber(message, "durationMs");
        var completedAt = _omp ? PositiveNumber(message, "completedAt") : null;
        var end = started is { } s && duration is { } d
            ? (d > long.MaxValue - s ? long.MaxValue : s + d)
            : completedAt ?? time;

        var stopReason = message.TryGetProperty("stopReason", out var stopValue) && stopValue.ValueKind == JsonValueKind.String
            ? stopValue.GetString()
            : "aborted";
        var failed = stopReason is "error" or "aborted"
            || (!_omp && stopReason is "pending" or "deferred");
        var tokens = ReadUsage(usage, _omp);
        var hasUsage = tokens.HasAny;
        var content = message.TryGetProperty("content", out var contentValue) ? contentValue : default;
        var toolIds = ToolCallIds(content);

        if (hasUsage)
        {
            var response = new LiveResponse(key, _omp ? LiveSources.Omp : LiveSources.Pi, _agentId, _sessionId,
                model, failed ? null : started, end, tokens.Input, tokens.Cached, tokens.Write, tokens.Output,
                tokens.Reasoning, null, true);
            emit(response);
            if (model is not null) _model = model;
        }

        if (failed)
        {
            _pendingToolCalls.Clear();
            SetPhase(LiveAgentPhase.Idle, time, null);
        }
        else if (toolIds.Count > 0 && stopReason is "toolUse" or "stop" or "length")
        {
            _pendingToolCalls.Clear();
            foreach (var callId in toolIds) _pendingToolCalls.Add(callId);
            SetPhase(LiveAgentPhase.Tools, time, null);
        }
        else if (_omp && stopReason == "stop" && Paused(message))
        {
            SetPhase(LiveAgentPhase.Generating, time, end);
        }
        else
        {
            SetPhase(LiveAgentPhase.Idle, time, null);
        }
    }

    private static bool Paused(JsonElement message)
    {
        return LiveJson.TryObject(message, "stopDetails", out var details)
            && string.Equals(LiveJson.String(details, "type"), "pause_turn", StringComparison.Ordinal);
    }

    private static List<string> ToolCallIds(JsonElement content)
    {
        var ids = new List<string>();
        if (content.ValueKind != JsonValueKind.Array) return ids;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && string.Equals(LiveJson.String(block, "type"), "toolCall", StringComparison.Ordinal)
                && LiveJson.String(block, "id") is { } id
                && !ids.Contains(id, StringComparer.Ordinal))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private void ApplyOmpSideCall(JsonElement root, string id, long time, Action<LiveResponse> emit)
    {
        if (!(root.TryGetProperty("model", out var modelValue) && modelValue.ValueKind == JsonValueKind.String)
            || !(root.TryGetProperty("provider", out var providerValue) && providerValue.ValueKind == JsonValueKind.String)
            || !(root.TryGetProperty("api", out var apiValue) && apiValue.ValueKind == JsonValueKind.String)
            || !LiveJson.TryObject(root, "usage", out var usage))
        {
            return;
        }

        var tokens = ReadUsage(usage, omp: true);
        if (!tokens.HasAny) return;
        emit(new LiveResponse("omp:" + id + ":" + time, LiveSources.Omp, _agentId, _sessionId, modelValue.GetString(),
            null, time, tokens.Input, tokens.Cached, tokens.Write, tokens.Output, tokens.Reasoning, null, true));
    }

    private void ApplyPiSideCall(JsonElement root, string id, long time, Action<LiveResponse> emit, bool hasModel)
    {
        if (!LiveJson.TryObject(root, "usage", out var usage)) return;
        if (hasModel)
        {
            if (!(root.TryGetProperty("model", out var modelValue) && modelValue.ValueKind == JsonValueKind.String)
                || !(root.TryGetProperty("provider", out var providerValue) && providerValue.ValueKind == JsonValueKind.String))
            {
                return;
            }

            var tokens = ReadUsage(usage, omp: false);
            if (!tokens.HasAny) return;
            emit(new LiveResponse("pi:" + id + ":" + time, LiveSources.Pi, _agentId, _sessionId,
                modelValue.GetString(), null, time, tokens.Input, tokens.Cached, tokens.Write, tokens.Output,
                tokens.Reasoning, null, true));
            return;
        }

        ApplyPiSideTokens(id, time, root, emit);
    }

    private void ApplyPiSideTokens(string id, long time, JsonElement holder, Action<LiveResponse> emit)
    {
        if (!LiveJson.TryObject(holder, "usage", out var usage)) return;
        var tokens = ReadUsage(usage, omp: false);
        if (!tokens.HasAny) return;
        emit(new LiveResponse("pi:" + id + ":" + time, LiveSources.Pi, _agentId, _sessionId, null, null, time,
            tokens.Input, tokens.Cached, tokens.Write, tokens.Output, tokens.Reasoning, null, true));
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

    private static long? Timestamp(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && LiveJson.TryTimestamp(value, out var ms) ? ms : null;

    private static long? PositiveNumber(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var number) || !double.IsFinite(number) || number <= 0) return null;
        return number >= long.MaxValue ? long.MaxValue : (long)Math.Truncate(number);
    }

    private static long? NonNegativeNumber(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var number) || !double.IsFinite(number) || number < 0) return null;
        return number >= long.MaxValue ? long.MaxValue : (long)Math.Truncate(number);
    }

    private readonly record struct Usage(
        long Input, long Cached, long Write, long Output, long Reasoning, bool HasAny);

    private static Usage ReadUsage(JsonElement usage, bool omp)
    {
        var inputRaw = LiveJson.Count(usage, "input");
        var cacheRead = LiveJson.Count(usage, "cacheRead");
        var cacheWrite = LiveJson.Count(usage, "cacheWrite");
        var output = LiveJson.Count(usage, "output");
        var input = LiveJson.AddSaturating(inputRaw, LiveJson.AddSaturating(cacheRead, cacheWrite));
        var reasoning = Math.Min(output, LiveJson.Count(usage, omp ? "reasoningTokens" : "reasoning"));
        var hasAny = inputRaw > 0 || output > 0 || cacheRead > 0 || cacheWrite > 0;
        return new Usage(input, Math.Min(input, cacheRead), Math.Min(input, cacheWrite), output, reasoning, hasAny);
    }
}
