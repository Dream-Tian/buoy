using Buoy.History;
using Buoy.Pricing;
using Buoy.Usage;

namespace Buoy.Live;

public sealed record LogReadMetrics(long ContentBytes, long VerificationBytes, int RebuiltFiles,
    int ResumedFiles, int DirectoryScans);

/// <summary>
/// 所有本机会话的唯一读取入口。绑定 DailyUsageHistory 后使用磁盘 SQLite，独立调用默认使用内存索引。
/// 发现、增量解析、保存断点与查询在同一个后台队列中执行。
/// </summary>
public sealed class HistoryLogReader : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, LogDirectory> _directories = new();
    private DailyUsageStore? _store;
    private SessionIndex? _index;
    private bool _disposed;
    private LiveCache? _live;
    private readonly string _openCodeDbPath;
    private string? _openCodeSignature;
    private HistoryFileCursor[] _openCodeFiles = [];
    private LiveAgent[] _openCodeAgents = [];
    private readonly string _zcodeDbPath;
    private string? _zcodeSignature;
    private HistoryFileCursor[] _zcodeFiles = [];
    private LiveAgent[] _zcodeAgents = [];
    private SessionIndex Index => _index ??= new SessionIndex(_store);
    private sealed record LiveCache(string[] Sources, long Cutoff, long Expires, LiveReadResult Result,
        string? OpenCodeSignature = null, string? ZCodeSignature = null);
    private sealed record Batch(HistoryFileCursor[] Files, LogCheckpoint[] States, int Candidates,
        LiveAgent[]? ExtraAgents = null)
    {
        public long Malformed => States.Sum(s => s.MalformedFrames + s.MalformedLines);
    }

    public LogReadMetrics LastRead { get; private set; } = new(0, 0, 0, 0, 0);
    public event Action? LogsChanged;

    public HistoryLogReader(string? codexHome = null, string? dshHome = null, bool watch = false,
        string? userHome = null)
    {
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        userHome = Path.GetFullPath(userHome);
        _openCodeDbPath = OpenCodeReader.DefaultDatabasePath(userHome);
        _zcodeDbPath = ZCodeReader.DefaultDatabasePath(userHome);
        string Home(string? path, string variable, string fallback)
        {
            if (string.IsNullOrWhiteSpace(path)) path = Environment.GetEnvironmentVariable(variable);
            return Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? Path.Combine(userHome, fallback) : path);
        }

        string EnvOr(string variable, string fallback)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            return Path.GetFullPath(string.IsNullOrWhiteSpace(value) ? fallback : value);
        }

        string Under(params string[] parts) => Path.GetFullPath(Path.Combine([userHome, .. parts]));

        var codex = Home(codexHome, "CODEX_HOME", ".codex");
        var dsh = Home(dshHome, "DSH_HOME", ".dsh");
        Action? notify = watch ? () => LogsChanged?.Invoke() : null;
        _directories[LiveSources.Codex] = new(LiveSources.Codex,
            [Path.Combine(codex, "sessions"), Path.Combine(codex, "archived_sessions")], notify);
        _directories[LiveSources.Dsh] = new(LiveSources.Dsh, [Path.Combine(dsh, "sessions")], notify);

        // Claude Code 和 Claude Desktop（Code 会话）写同一个 projects 目录，靠 entrypoint 字段区分，这里合并成一个来源。
        var claudeConfig = EnvOr("CLAUDE_CONFIG_DIR", Under(".claude"));
        _directories[LiveSources.Claude] = new(LiveSources.Claude,
            [Path.Combine(claudeConfig, "projects")], notify, IsAnyJsonl);

        var geminiHome = Environment.GetEnvironmentVariable("GEMINI_CLI_HOME");
        var geminiRoot = string.IsNullOrWhiteSpace(geminiHome)
            ? Under(".gemini", "tmp")
            : Path.Combine(Path.GetFullPath(geminiHome), ".gemini", "tmp");
        _directories[LiveSources.Gemini] = new(LiveSources.Gemini, [geminiRoot], notify, IsGeminiTranscript);

        var kimiHome = EnvOr("KIMI_CODE_HOME", Under(".kimi-code"));
        _directories[LiveSources.Kimi] = new(LiveSources.Kimi,
            [Path.Combine(kimiHome, "sessions")], notify, IsKimiTranscript);

        var grokHome = EnvOr("GROK_HOME", Under(".grok"));
        _directories[LiveSources.Grok] = new(LiveSources.Grok,
            [Path.Combine(grokHome, "sessions")], notify, IsGrokTranscript);

        var piAgent = EnvOr("PI_CODING_AGENT_DIR", Under(".pi", "agent"));
        var piRoots = new List<string> { Path.Combine(piAgent, "sessions") };
        var piCustom = Environment.GetEnvironmentVariable("PI_CODING_AGENT_SESSION_DIR");
        if (string.IsNullOrWhiteSpace(piCustom))
        {
            piCustom = ReadJsonString(Path.Combine(piAgent, "settings.json"), "sessionDir");
        }

        if (!string.IsNullOrWhiteSpace(piCustom))
        {
            if (piCustom.StartsWith('~'))
            {
                piCustom = Path.Combine(userHome, piCustom.TrimStart('~', '/', '\\'));
            }

            try
            {
                piRoots.Add(Path.GetFullPath(piCustom));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 无效的自定义目录不应影响其它来源。
            }
        }

        _directories[LiveSources.Pi] = new(LiveSources.Pi, piRoots.Distinct(StringComparer.Ordinal).ToArray(),
            notify, IsPiTranscript);

        var ompRoots = new List<string> { Under(".omp", "agent", "sessions") };
        AddProfileRoots(ompRoots, Under(".omp", "profiles"), ["agent", "sessions"]);
        if (OperatingSystem.IsMacOS() &&
            Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdgData)
        {
            AddProfileRoots(ompRoots, Path.Combine(Path.GetFullPath(xdgData), "omp", "profiles"), ["sessions"]);
        }

        _directories[LiveSources.Omp] = new(LiveSources.Omp, ompRoots.Distinct(StringComparer.Ordinal).ToArray(),
            notify, IsOmpTranscript);

        var codeBuddy = EnvOr("CODEBUDDY_CONFIG_DIR", Under(".codebuddy"));
        _directories[LiveSources.CodeBuddy] = new(LiveSources.CodeBuddy,
            [Path.Combine(codeBuddy, "projects")], notify, IsAnyJsonl);

        var qoder = EnvOr("QODER_CONFIG_DIR", Under(".qoder"));
        var qoderCn = EnvOr("QODERCN_CONFIG_DIR", Under(".qoder-cn"));
        _directories[LiveSources.Qoder] = new(LiveSources.Qoder,
            [Path.Combine(qoder, "projects"), Path.Combine(qoderCn, "projects")], notify, IsAnyJsonl);

        _directories[LiveSources.CommandCode] = new(LiveSources.CommandCode,
            [Under(".commandcode", "projects")], notify, IsCommandCodeTranscript);

        _directories[LiveSources.WorkBuddy] = new(LiveSources.WorkBuddy,
            [Under(WorkBuddyUsageReader.Domestic.HomeFolder, "projects")], notify, IsWorkBuddyTranscript);
        _directories[LiveSources.WorkBuddyAi] = new(LiveSources.WorkBuddyAi,
            [Under(WorkBuddyUsageReader.International.HomeFolder, "projects")], notify, IsWorkBuddyTranscript);
        _directories[LiveSources.Antigravity] = new(LiveSources.Antigravity,
            [Under(".gemini", "antigravity", "conversations"), Under(".gemini", "antigravity-ide", "conversations"),
             Under(".gemini", "antigravity-cli", "conversations")], notify);
    }

    private static string? ReadJsonString(string path, string property)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > 1024 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty(property, out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void AddProfileRoots(List<string> roots, string profiles, string[] tail)
    {
        try
        {
            if (!Directory.Exists(profiles)) return;
            foreach (var directory in Directory.EnumerateDirectories(profiles))
            {
                roots.Add(Path.Combine([directory, .. tail]));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
        }
    }

    private static string[] RelativeParts(string root, string path) =>
        Path.GetRelativePath(root, path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    private static bool IsAnyJsonl(string root, string path) => true;

    private static bool IsWorkBuddyTranscript(string root, string path)
    {
        var parts = RelativeParts(root, path);
        // 兼容旧版平铺文件，只取主会话和子代理，排除云端镜像、工作流和工具日志。
        return parts[0] != "cloud" && !parts.Any(part => part.StartsWith('.'))
            && (parts.Length is 1 or 2 || parts.Length == 4 && parts[2] == "subagents");
    }

    private static bool IsGeminiTranscript(string root, string path)
    {
        // <root>/<projectDir>/chats/<file> 或 <root>/<projectDir>/chats/<parent>/<file>
        var parts = RelativeParts(root, path);
        return parts.Length is 3 or 4 && parts[1] == "chats";
    }

    private static bool IsKimiTranscript(string root, string path)
    {
        var parts = RelativeParts(root, path);
        return parts.Length == 5 && parts[2] == "agents"
            && string.Equals(parts[4], "wire.jsonl", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGrokTranscript(string root, string path)
    {
        var parts = RelativeParts(root, path);
        return parts.Length == 3
            && string.Equals(parts[2], "updates.jsonl", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPiTranscript(string root, string path) => RelativeParts(root, path).Length >= 1;

    private static bool IsOmpTranscript(string root, string path) => RelativeParts(root, path).Length >= 2;

    private static bool IsCommandCodeTranscript(string root, string path)
    {
        var parts = RelativeParts(root, path);
        return parts.Length == 2 && parts[1].Count(c => c == '.') == 1;
    }

    internal void Attach(DailyUsageStore store)
    {
        _gate.Wait();
        try
        {
            if (_store?.Path == store.Path) return;
            if (_store != null) throw new InvalidOperationException("日志读取器已绑定其它数据目录");
            _index?.Dispose();
            _index = null;
            _live = null;
            _openCodeSignature = null;
            _zcodeSignature = null;
            _zcodeFiles = [];
            _zcodeAgents = [];
            _store = store;
        }
        finally { _gate.Release(); }
    }

    private async Task<T> Run<T>(Func<T> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(action, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static string[] SelectSources(IReadOnlyCollection<string>? enabled)
    {
        if (enabled is not { Count: > 0 }) return [];
        var set = enabled as ISet<string> ?? new HashSet<string>(enabled, StringComparer.OrdinalIgnoreCase);
        return LiveSources.All.Where(set.Contains).ToArray();
    }

    private static IEnumerable<string> WorkSources(bool international, bool domestic)
    {
        if (international) yield return LiveSources.WorkBuddyAi;
        if (domestic) yield return LiveSources.WorkBuddy;
    }

    private LogFile[] Discover(string[] sources, bool force, long sinceTicks, CancellationToken ct) =>
        sources.SelectMany(s => _directories.TryGetValue(s, out var directory)
                ? directory.Collect(force, ct) : [])
            .Where(item => item.Cursor.MtimeTicks >= sinceTicks)
            .OrderBy(item => item.Cursor.MtimeTicks)
            .ThenBy(item => item.Cursor.Path, StringComparer.Ordinal).ToArray();

    public Task<IReadOnlyList<HistoryFileCursor>> ListFilesAsync(bool codexEnabled = true,
        bool dshEnabled = true, CancellationToken ct = default) =>
        ListFilesAsync(LiveSources.LegacySelection(codexEnabled, dshEnabled), ct);

    public Task<IReadOnlyList<HistoryFileCursor>> ListFilesAsync(IReadOnlyCollection<string> enabledSources,
        CancellationToken ct = default) => Run<IReadOnlyList<HistoryFileCursor>>(
            () => Discover(SelectSources(enabledSources), true, 0, ct).Select(f => f.Cursor).ToArray(), ct);

    private Batch Sync(string[] sources, bool fullCheck, CancellationToken ct, long sinceTicks = 0, bool rebuild = false)
    {
        var before = _directories.Values.Sum(s => s.Scans);
        var candidates = Discover(sources, fullCheck, sinceTicks, ct);
        var known = Index.Checkpoints();
        var reader = new LogFileReader();
        var states = new List<LogCheckpoint>();
        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var file = item.Cursor;
            known.TryGetValue(file.Path, out var state);
            if (rebuild || state?.File != file || state.CreatedTicks != item.CreatedTicks)
                state = Index.IndexFile(file, item.CreatedTicks, rebuild ? null : state, reader, ct);
            if (state != null) states.Add(state);
        }

        LastRead = new LogReadMetrics(reader.BytesRead, reader.VerificationBytes, reader.Rebuilt, reader.Resumed,
            _directories.Values.Sum(s => s.Scans) - before);
        var files = states.Select(x => x.File).ToList();
        LiveAgent[] extraAgents = [];
        var candidateCount = candidates.Length;
        if (sources.Contains(LiveSources.OpenCode))
        {
            SyncOpenCode(rebuild);
            files.AddRange(_openCodeFiles);
            candidateCount += _openCodeFiles.Length;
            extraAgents = _openCodeAgents;
        }

        if (sources.Contains(LiveSources.ZCode))
        {
            SyncZCode(rebuild, ct);
            files.AddRange(_zcodeFiles);
            candidateCount += _zcodeFiles.Length;
            extraAgents = [.. extraAgents, .. _zcodeAgents];
        }

        return new Batch(files.ToArray(), states.ToArray(), candidateCount, extraAgents);
    }

    /// <summary>
    /// OpenCode 的数据库快照和磁盘文件不同：每次变化都按当前 session_v2 / session_message 重放，
    /// 再整体替换索引里的旧事件。签名没变时（DB/WAL 的长度 + mtime）直接复用上一次的结果。
    /// </summary>
    private void SyncOpenCode(bool rebuild)
    {
        var signature = OpenCodeSignature(_openCodeDbPath);
        if (!rebuild && signature is not null && signature == _openCodeSignature)
        {
            return;
        }

        var read = signature is null
            ? new OpenCodeReadResult([], [])
            : OpenCodeReader.Read(_openCodeDbPath);
        Index.ReplaceSourceEvents(_openCodeDbPath + "#", read.Responses);
        _openCodeSignature = signature;
        var mtimeTicks = 0L;
        try
        {
            if (File.Exists(_openCodeDbPath)) mtimeTicks = File.GetLastWriteTimeUtc(_openCodeDbPath).Ticks;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }

        _openCodeFiles = read.Agents
            .Select(agent => new HistoryFileCursor(agent.Id, LiveSources.OpenCode, 0, mtimeTicks))
            .ToArray();
        _openCodeAgents = read.Agents.ToArray();
    }

    private static string? OpenCodeSignature(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var parts = new List<string>();
            foreach (var suffix in new[] { "", "-wal" })
            {
                var info = new FileInfo(path + suffix);
                parts.Add(info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-");
            }

            return string.Join('|', parts);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// ZCode 一个数据库里包含所有会话：签名变化时按当前快照整体替换事件。完整的数据库只读
    /// 快照会把从早到晚的全部行写回索引，历史不依赖上次读取位置。数据库消失后保留已生成
    /// 的日报，恢复后再按新快照替换。
    /// </summary>
    private void SyncZCode(bool rebuild, CancellationToken ct)
    {
        var current = ZCodeStamp(_zcodeDbPath);
        if (!rebuild && current is not null && current.Value.Signature == _zcodeSignature)
        {
            return;
        }

        if (current is null)
        {
            _zcodeSignature = null;
            _zcodeFiles = [];
            _zcodeAgents = [];
            return;
        }

        var read = ZCodeReader.Read(_zcodeDbPath, ct);
        if (!read.Readable) return;
        _zcodeSignature = current.Value.Signature;
        if (!read.Supported)
        {
            _zcodeFiles = [];
            _zcodeAgents = [];
            return;
        }

        var stamp = current.Value;
        var cursor = new HistoryFileCursor(_zcodeDbPath, LiveSources.ZCode, stamp.Length, stamp.MtimeTicks);
        Index.RemoveFile(_zcodeDbPath);
        using (var writer = Index.CreateWriter(cursor, false))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var response in read.Responses)
            {
                if (seen.Add(response.Key)) writer.AddResponse(response, stamp.Length);
            }
        }

        Index.SaveCheckpoint(cursor, new LogCheckpoint(cursor, 0, "", 0, 0, 0, null, null, 0, 0));
        _zcodeFiles = [cursor];
        _zcodeAgents = read.Agents.ToArray();
    }

    private static (string Signature, long Length, long MtimeTicks)? ZCodeStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            var length = info.Length;
            var modified = info.LastWriteTimeUtc.Ticks;
            var parts = new List<string> { $"{length}:{modified}" };
            foreach (var suffix in new[] { "-wal" })
            {
                var extra = new FileInfo(path + suffix);
                if (extra.Exists)
                {
                    parts.Add($"{extra.Length}:{extra.LastWriteTimeUtc.Ticks}");
                    length += extra.Length;
                    modified = Math.Max(modified, extra.LastWriteTimeUtc.Ticks);
                }
                else parts.Add("-");
            }

            return (string.Join('|', parts), length, modified);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private Batch Update(string[] sources, CancellationToken ct, long sinceTicks = 0)
    {
        _live = null;
        Batch batch = null!;
        Index.Write(() => batch = Sync(sources, false, ct, sinceTicks), ct);
        return batch;
    }

    public Task<HistoryReadResult> ReadAllAsync(bool codexEnabled = true, bool dshEnabled = true,
        CancellationToken ct = default) =>
        ReadAsync(long.MinValue, long.MaxValue, LiveSources.LegacySelection(codexEnabled, dshEnabled), ct);

    public Task<HistoryReadResult> ReadAllAsync(IReadOnlyCollection<string> enabledSources,
        CancellationToken ct = default) =>
        ReadAsync(long.MinValue, long.MaxValue, enabledSources, ct);

    public Task<HistoryReadResult> ReadAsync(long fromMs, long toMs, bool codexEnabled = true,
        bool dshEnabled = true, CancellationToken ct = default) =>
        ReadAsync(fromMs, toMs, LiveSources.LegacySelection(codexEnabled, dshEnabled), ct);

    public Task<HistoryReadResult> ReadAsync(long fromMs, long toMs, IReadOnlyCollection<string> enabledSources,
        CancellationToken ct = default) => Run(() =>
    {
        if (toMs <= fromMs) return new HistoryReadResult([], [], 0, 0, []);
        var batch = Update(SelectSources(enabledSources), ct);
        var responses = Responses(batch, fromMs, toMs);
        var observations = Index.Read<LiveQuotaObservation>(1, fromMs, toMs, batch.Files)
            .OrderBy(o => o.ObservedMs).ThenBy(o => o.SourceId, StringComparer.Ordinal)
            .ThenBy(o => o.WindowMinutes).ThenBy(o => o.UsedPercent).ToArray();
        return new HistoryReadResult(responses, observations, batch.Candidates, batch.Malformed, batch.Files);
    }, ct);

    private LiveResponse[] Responses(Batch batch, long from, long to) =>
        Index.Read<LiveResponse>(0, from, to, batch.Files)
            .OrderBy(r => r.EndMs).ThenBy(r => r.Key, StringComparer.Ordinal).ToArray();

    public Task<IReadOnlyList<TokenUsageEvent>> ReadWorkBuddyAsync(DateTime since, bool international,
        bool domestic, CancellationToken ct = default) => Run(() =>
    {
        var batch = Update(WorkSources(international, domestic).ToArray(), ct);
        return Index.Read<TokenUsageEvent>(2, new DateTimeOffset(since).ToUnixTimeMilliseconds(),
            long.MaxValue, batch.Files);
    }, ct);

    /// <summary>后台合并收到的变更。禁用的目录不参与读取。</summary>
    public Task ProcessChangesAsync(bool codex, bool dsh, bool international, bool domestic,
        CancellationToken ct = default) =>
        ProcessChangesAsync(LiveSources.LegacySelection(codex, dsh), international, domestic, ct);

    public Task ProcessChangesAsync(IReadOnlyCollection<string> enabledSources, bool international, bool domestic,
        CancellationToken ct = default) => Run(() =>
    {
        var sources = SelectSources(enabledSources).Union(WorkSources(international, domestic))
            .Where(s => _directories.TryGetValue(s, out var directory) && directory.IsDirty).ToArray();
        if (sources.Length > 0) Update(sources, ct);
        return true;
    }, ct);

    public Task<LiveReadResult> ReadLiveAsync(long nowMs, bool codexEnabled, bool dshEnabled,
        CancellationToken ct = default) =>
        ReadLiveAsync(nowMs, LiveSources.LegacySelection(codexEnabled, dshEnabled), ct);

    public Task<LiveReadResult> ReadLiveAsync(long nowMs, IReadOnlyCollection<string> enabledSources,
        CancellationToken ct = default) => Run(() =>
    {
        const long window = 2 * 86_400_000L;
        var sources = SelectSources(enabledSources);
        var cutoff = Math.Min(LiveTime.LocalDayStartMs(nowMs), nowMs - LiveSpeedEngine.FallbackWindowMs);
        var openCodeSignature = sources.Contains(LiveSources.OpenCode) ? OpenCodeSignature(_openCodeDbPath) : null;
        var zCodeSignature = sources.Contains(LiveSources.ZCode) ? ZCodeStamp(_zcodeDbPath)?.Signature : null;
        if (_live is { } cache && cache.Sources.SequenceEqual(sources) && nowMs < cache.Expires
            && cutoff >= cache.Cutoff
            && cache.OpenCodeSignature == openCodeSignature
            && cache.ZCodeSignature == zCodeSignature
            && sources.All(s => !_directories.TryGetValue(s, out var directory) || !directory.NeedsCheck))
        {
            LastRead = new(0, 0, 0, 0, 0);
            // 午夜后的前 30 分钟，时间窗口每帧向前滑动。只在有响应过期时裁剪内存快照。
            var cached = cache.Result;
            if (cached.Responses.Count == 0 || cached.Responses[0].EndMs >= cutoff) return cached;
            var retained = cached.Responses.Where(r => r.EndMs >= cutoff).ToArray();
            var trimmed = cached with
            {
                Responses = retained,
                Sources = cached.Sources.Select(s => s with
                    { ResponseCount = retained.Count(r => r.SourceId == s.SourceId) }).ToArray()
            };
            _live = cache with { Cutoff = cutoff, Result = trimmed };
            return trimmed;
        }

        var since = DateTimeOffset.FromUnixTimeMilliseconds(nowMs - window).UtcTicks;
        var batch = Update(sources, ct, since);
        var responses = Responses(batch, cutoff, long.MaxValue);
        var agents = batch.States.Select(s => s.Agent!).Concat(batch.ExtraAgents ?? [])
            .OrderBy(a => a.SourceId, StringComparer.Ordinal)
            .ThenBy(a => a.Id, StringComparer.Ordinal).ToArray();
        var status = LiveSources.All.Select(id => new LiveSourceStatus(id, sources.Contains(id),
            SourceRootExists(id), batch.Files.Count(f => f.SourceId == id),
            responses.Count(r => r.SourceId == id), agents.Count(a => a.SourceId == id),
            batch.States.Where(s => s.File.SourceId == id).Sum(s => s.MalformedFrames + s.MalformedLines))).ToArray();
        var result = new LiveReadResult(responses, agents, status);
        var expires = batch.Files.Length == 0 ? long.MaxValue :
            new DateTimeOffset(batch.Files[0].MtimeTicks, TimeSpan.Zero).ToUnixTimeMilliseconds() + window + 1;
        if (batch.Candidates == batch.Files.Length)
        {
            // OpenCode / ZCode 没有目录监听：把 DB / WAL 的签名也放进缓存条件，变了就重读。
            _live = new LiveCache(sources, cutoff, expires, result,
                sources.Contains(LiveSources.OpenCode) ? _openCodeSignature : null,
                sources.Contains(LiveSources.ZCode) ? _zcodeSignature : null);
        }
        return result;
    }, ct);

    private bool SourceRootExists(string id) =>
        _directories.TryGetValue(id, out var directory)
            ? directory.Exists
            : id == LiveSources.OpenCode ? File.Exists(_openCodeDbPath)
            : id == LiveSources.ZCode && File.Exists(_zcodeDbPath);

    internal Task<DailyUsageRefreshResult> RefreshHistoryAsync(bool codex, bool dsh, int retention,
        bool force, long now, PriceTable prices, bool clear, CancellationToken ct) =>
        RefreshHistoryAsync(LiveSources.LegacySelection(codex, dsh), retention, force, now, prices, clear, ct);

    internal Task<DailyUsageRefreshResult> RefreshHistoryAsync(IReadOnlyCollection<string> enabledSources, int retention,
        bool force, long now, PriceTable prices, bool clear, CancellationToken ct) => Run(() =>
    {
        var sources = SelectSources(enabledSources);
        _live = null;
        DailyUsageRefreshResult result = null!;
        Index.Write(() =>
        {
            if (clear) Index.ClearHistory();
            var pruning = Index.ApplyRetention(retention, now);
            if (clear || pruning || force) _openCodeSignature = null;
            if (clear || pruning || force) _zcodeSignature = null;
            var batch = Sync(sources, true, ct, rebuild: force);
            result = Index.Summarize(batch.Files, batch.Candidates, batch.Malformed, prices, retention, now,
                force || pruning || LastRead.RebuiltFiles > 0 || LastRead.ResumedFiles > 0, ct);
        }, ct);
        return result;
    }, ct);

    internal Task ClearHistoryAsync(CancellationToken ct) => Run(() =>
    {
        _live = null;
        _openCodeSignature = null;
        _zcodeSignature = null;
        _zcodeFiles = [];
        _zcodeAgents = [];
        Index.Write(Index.ClearHistory, ct);
        return true;
    }, ct);

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var directory in _directories.Values) directory.Dispose();
            _index?.Dispose();
        }
        finally { _gate.Release(); }
    }
}
