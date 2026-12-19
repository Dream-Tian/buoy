using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// Grok Build 的 updates.jsonl 状态机（Agent Speed METRICS 4.12 的 KoiDial 子集）。
/// 只有 turn_completed 的 usage 才是用量来源；modelUsage 里的每个模型桶是一条回应，
/// 用 apiDurationMs 反推请求起点。子 agent 的用量已计入父会话，因此只保留活动状态、不再重复计 token。
/// </summary>
internal sealed class GrokSessionParser : ILiveSessionParser
{
    private const int RecentCapacity = 64;

    private readonly string _agentId;
    private readonly string _sessionFolder;
    private readonly Func<string, bool> _claim;

    private string? _sessionId;
    private string? _model;
    private string? _project;
    private bool _metadataLoaded;
    private bool _isSubagent;
    private bool _suppressUsage;
    private LiveAgentPhase _phase = LiveAgentPhase.Idle;
    private long? _inFlightStartMs;
    private long? _lastLineMs;
    private readonly List<LiveResponse> _recent = new();
    private readonly Dictionary<string, LiveResponse> _recentByKey = new(StringComparer.Ordinal);

    public GrokSessionParser(string agentId, Func<string, bool> claimKey)
    {
        _agentId = agentId;
        _claim = claimKey;
        _sessionFolder = Path.GetDirectoryName(agentId) ?? string.Empty;
        _sessionId = Path.GetFileName(_sessionFolder);
        LoadMetadata();
    }

    public long MalformedLines { get; private set; }
    public bool UpsertsResponses => true;

    private void LoadMetadata()
    {
        if (_metadataLoaded) return;
        try
        {
            var path = Path.Combine(_sessionFolder, "summary.json");
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if (info.Length > 1024 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            _metadataLoaded = true;
            var session = LiveJson.TryObject(root, "info", out var infoElement) ? infoElement : default;
            var id = LiveJson.String(session, "id");
            if (id is not null) _sessionId = id;
            _project = LiveJson.ProjectName(LiveJson.String(session, "cwd"));
            _model = LiveJson.String(root, "current_model_id") ?? _model;
            var parent = LiveJson.String(root, "parent_session_id");
            var kind = LiveJson.String(root, "session_kind");
            _isSubagent = !string.IsNullOrEmpty(parent) && kind is "subagent" or "subagent_fork";
            _suppressUsage = _isSubagent && !string.IsNullOrEmpty(parent);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // summary.json 还没写好时下一次读行会再试。
        }
    }

    public void Reset()
    {
        _sessionId = Path.GetFileName(_sessionFolder);
        _model = null;
        _project = null;
        _metadataLoaded = false;
        _isSubagent = false;
        _suppressUsage = false;
        _phase = LiveAgentPhase.Idle;
        _inFlightStartMs = null;
        _lastLineMs = null;
        _recent.Clear();
        _recentByKey.Clear();
        MalformedLines = 0;
        LoadMetadata();
    }

    private sealed record State(
        bool MetadataLoaded, string? SessionId, string? Model, string? Project, bool IsSubagent,
        bool SuppressUsage, LiveAgentPhase Phase, long? InFlightStartMs, long? LastLineMs,
        LiveResponse[] Recent, long MalformedLines);

    public string SaveState() => JsonSerializer.Serialize(new State(
        _metadataLoaded, _sessionId, _model, _project, _isSubagent, _suppressUsage, _phase, _inFlightStartMs,
        _lastLineMs, _recent.ToArray(), MalformedLines));

    public void RestoreState(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json) ?? throw new InvalidDataException();
        _metadataLoaded = state.MetadataLoaded;
        _sessionId = state.SessionId;
        _model = state.Model;
        _project = state.Project;
        _isSubagent = state.IsSubagent;
        _suppressUsage = state.SuppressUsage;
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
        _agentId, LiveSources.Grok, _sessionId, _model, _phase, _inFlightStartMs, _lastLineMs, _project, _isSubagent);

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
        var method = LiveJson.String(root, "method");
        if (method is not ("session/update" or "_x.ai/session/update")) return;
        if (!LiveJson.TryObject(root, "params", out var parameters)) return;

        var meta = LiveJson.TryObject(parameters, "_meta", out var metaElement) ? metaElement : default;
        if (!ReadTime(root, meta, out var time)) return;
        if (!_metadataLoaded) LoadMetadata();

        if (!LiveJson.TryObject(parameters, "update", out var update)) return;

        var type = LiveJson.String(update, "sessionUpdate");
        var model = LiveJson.String(update, "model_id")
            ?? (LiveJson.TryObject(update, "_meta", out var updateMeta) ? LiveJson.String(updateMeta, "modelId") : null);
        if (model is not null) _model = model;

        var sessionId = LiveJson.String(parameters, "sessionId");
        if (sessionId is not null && _sessionId is null) _sessionId = sessionId;

        Touch(time);
        switch (type)
        {
            case "user_message_chunk":
            case "agent_message_chunk":
            case "agent_thought_chunk":
            case "response_started":
                _inFlightStartMs ??= time;
                SetPhase(LiveAgentPhase.Generating, time, _inFlightStartMs);
                break;
            case "turn_cancelled":
            case "turn_failed":
            case "turn_completed":
                if (type == "turn_completed") EmitUsage(update, meta, time, emit);
                SetPhase(LiveAgentPhase.Idle, time, null);
                break;
            case "tool_call":
            case "tool_call_update":
                var status = LiveJson.String(update, "status");
                if (status is "completed" or "failed")
                {
                    SetPhase(LiveAgentPhase.Generating, time, time);
                }
                else
                {
                    SetPhase(LiveAgentPhase.Tools, time, null);
                }

                break;
        }
    }

    private void EmitUsage(JsonElement update, JsonElement meta, long time, Action<LiveResponse> emit)
    {
        if (_suppressUsage) return;
        if (!LiveJson.TryObject(update, "usage", out var usage)) return;

        var prompt = LiveJson.String(update, "prompt_id")
            ?? LiveJson.String(meta, "promptId")
            ?? LiveJson.String(meta, "eventId")
            ?? $"{_sessionId ?? "unknown"}:{time}";

        var buckets = new List<(string? Model, Usage Tokens, long DurationMs)>();
        if (LiveJson.TryObject(usage, "modelUsage", out var modelUsage)
            && modelUsage.EnumerateObject().Any())
        {
            foreach (var bucket in modelUsage.EnumerateObject())
            {
                if (bucket.Value.ValueKind == JsonValueKind.Object)
                {
                    buckets.Add((bucket.Name, ReadUsage(bucket.Value), LiveJson.Count(bucket.Value, "apiDurationMs")));
                }
            }
        }
        else
        {
            var totals = LiveJson.TryObject(usage, "totals", out var totalsObject) ? totalsObject : usage;
            buckets.Add((LiveJson.String(update, "model_id"), ReadUsage(totals), LiveJson.Count(totals, "apiDurationMs")));
        }

        foreach (var (bucketModel, tokens, duration) in buckets)
        {
            var model = bucketModel ?? _model;
            var key = "grok:" + prompt + ":" + (model ?? "unknown");
            long? start = duration is > 0 and <= LiveSpeedEngine.MaxIntervalMs && duration <= time
                ? time - duration
                : null;
            var response = new LiveResponse(key, LiveSources.Grok, _agentId, _sessionId, model, start, time,
                tokens.Input, tokens.Cached, tokens.Write, tokens.Output, tokens.Reasoning, null, true);

            _recentByKey.TryGetValue(key, out var previous);
            if (previous is not null && previous == response) continue;
            Remember(response);
            emit(response);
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

    private static bool ReadTime(JsonElement root, JsonElement meta, out long ms)
    {
        ms = 0;
        if (meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("agentTimestampMs", out var agent)
            && LiveJson.TryNumberMs(agent, out ms)
            && ms >= -62_135_596_800_000 && ms <= 253_402_300_799_999)
        {
            return true;
        }

        if (root.TryGetProperty("timestamp", out var timestamp))
        {
            if (timestamp.ValueKind == JsonValueKind.Number
                && timestamp.TryGetDouble(out var seconds) && double.IsFinite(seconds)
                && seconds <= long.MaxValue / 1000.0)
            {
                ms = (long)seconds * 1000;
                return ms is >= -62_135_596_800_000 and <= 253_402_300_799_999;
            }

            if (LiveJson.TryTimestamp(timestamp, out ms)) return true;
        }

        return false;
    }

    private void SetPhase(LiveAgentPhase phase, long ts, long? inFlight)
    {
        _phase = phase;
        _inFlightStartMs = inFlight;
        if (ts > (_lastLineMs ?? long.MinValue)) _lastLineMs = ts;
    }

    private void Touch(long ts)
    {
        if (_lastLineMs is null || ts > _lastLineMs.Value) _lastLineMs = ts;
    }

    private readonly record struct Usage(long Input, long Cached, long Write, long Output, long Reasoning);

    private static Usage ReadUsage(JsonElement usage)
    {
        var input = LiveJson.Count(usage, "inputTokens");
        var cached = Math.Min(input, LiveJson.Count(usage, "cachedReadTokens"));
        var write = Math.Min(input, LiveJson.Count(usage, "cacheCreationTokens"));
        var reportedOutput = LiveJson.Count(usage, "outputTokens");
        var reasoning = LiveJson.Count(usage, "reasoningTokens");
        var output = reasoning > reportedOutput
            ? LiveJson.AddSaturating(reportedOutput, reasoning)
            : reportedOutput;
        return new Usage(input, cached, write, output, Math.Min(output, reasoning));
    }
}
