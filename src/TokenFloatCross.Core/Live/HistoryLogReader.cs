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
    private SessionIndex Index => _index ??= new SessionIndex(_store);
    private sealed record LiveCache(string[] Sources, long Cutoff, long Expires, LiveReadResult Result);
    private sealed record Batch(HistoryFileCursor[] Files, LogCheckpoint[] States, int Candidates)
    {
        public long Malformed => States.Sum(s => s.MalformedFrames + s.MalformedLines);
    }

    public LogReadMetrics LastRead { get; private set; } = new(0, 0, 0, 0, 0);
    public event Action? LogsChanged;

    public HistoryLogReader(string? codexHome = null, string? dshHome = null, bool watch = false,
        string? userHome = null)
    {
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Home(string? path, string variable, string fallback)
        {
            if (string.IsNullOrWhiteSpace(path)) path = Environment.GetEnvironmentVariable(variable);
            return Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? Path.Combine(userHome, fallback) : path);
        }

        var codex = Home(codexHome, "CODEX_HOME", ".codex");
        var dsh = Home(dshHome, "DSH_HOME", ".dsh");
        Action? notify = watch ? () => LogsChanged?.Invoke() : null;
        _directories[LiveSources.Codex] = new(LiveSources.Codex,
            [Path.Combine(codex, "sessions"), Path.Combine(codex, "archived_sessions")], notify);
        _directories[LiveSources.Dsh] = new(LiveSources.Dsh, [Path.Combine(dsh, "sessions")], notify);
        foreach (var item in new[] { WorkBuddyUsageReader.International, WorkBuddyUsageReader.Domestic })
            _directories[item.HomeFolder] = new(item.HomeFolder,
                [Path.Combine(userHome, item.HomeFolder, "projects")], notify);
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

    private static string[] Sources(bool codex, bool dsh) =>
        LiveSources.All.Where(s => s == LiveSources.Codex ? codex : dsh).ToArray();

    private static string[] WorkSources(bool international, bool domestic) =>
        new[] { WorkBuddyUsageReader.International, WorkBuddyUsageReader.Domestic }
            .Where(s => s == WorkBuddyUsageReader.International ? international : domestic)
            .Select(s => s.HomeFolder).ToArray();

    private LogFile[] Discover(string[] sources, bool force, long sinceTicks, CancellationToken ct) =>
        sources.SelectMany(s => _directories[s].Collect(force, ct))
            .Where(item => item.Cursor.MtimeTicks >= sinceTicks)
            .OrderBy(item => item.Cursor.MtimeTicks)
            .ThenBy(item => item.Cursor.Path, StringComparer.Ordinal).ToArray();

    public Task<IReadOnlyList<HistoryFileCursor>> ListFilesAsync(bool codexEnabled = true,
        bool dshEnabled = true, CancellationToken ct = default) => Run<IReadOnlyList<HistoryFileCursor>>(
            () => Discover(Sources(codexEnabled, dshEnabled), true, 0, ct).Select(f => f.Cursor).ToArray(), ct);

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
        return new Batch(states.Select(x => x.File).ToArray(), states.ToArray(), candidates.Length);
    }

    private Batch Update(string[] sources, CancellationToken ct, long sinceTicks = 0)
    {
        _live = null;
        Batch batch = null!;
        Index.Write(() => batch = Sync(sources, false, ct, sinceTicks), ct);
        return batch;
    }

    public Task<HistoryReadResult> ReadAllAsync(bool codexEnabled = true, bool dshEnabled = true,
        CancellationToken ct = default) => ReadAsync(long.MinValue, long.MaxValue, codexEnabled, dshEnabled, ct);

    public Task<HistoryReadResult> ReadAsync(long fromMs, long toMs, bool codexEnabled = true,
        bool dshEnabled = true, CancellationToken ct = default) => Run(() =>
    {
        if (toMs <= fromMs) return new HistoryReadResult([], [], 0, 0, []);
        var batch = Update(Sources(codexEnabled, dshEnabled), ct);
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
        var batch = Update(WorkSources(international, domestic), ct);
        return Index.Read<TokenUsageEvent>(2, new DateTimeOffset(since).ToUnixTimeMilliseconds(),
            long.MaxValue, batch.Files);
    }, ct);

    /// <summary>后台合并收到的变更。禁用的目录不参与读取。</summary>
    public Task ProcessChangesAsync(bool codex, bool dsh, bool international, bool domestic,
        CancellationToken ct = default) => Run(() =>
    {
        var sources = Sources(codex, dsh).Concat(WorkSources(international, domestic))
            .Where(s => _directories[s].IsDirty).ToArray();
        if (sources.Length > 0) Update(sources, ct);
        return true;
    }, ct);

    public Task<LiveReadResult> ReadLiveAsync(long nowMs, bool codexEnabled, bool dshEnabled,
        CancellationToken ct = default) => Run(() =>
    {
        const long window = 2 * 86_400_000L;
        var sources = Sources(codexEnabled, dshEnabled);
        var cutoff = Math.Min(LiveTime.LocalDayStartMs(nowMs), nowMs - LiveSpeedEngine.FallbackWindowMs);
        if (_live is { } cache && cache.Sources.SequenceEqual(sources) && nowMs < cache.Expires
            && cutoff >= cache.Cutoff && sources.All(s => !_directories[s].NeedsCheck))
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
        var agents = batch.States.Select(s => s.Agent!).OrderBy(a => a.SourceId, StringComparer.Ordinal)
            .ThenBy(a => a.Id, StringComparer.Ordinal).ToArray();
        var status = LiveSources.All.Select(id => new LiveSourceStatus(id, sources.Contains(id),
            _directories[id].Exists, batch.Files.Count(f => f.SourceId == id),
            responses.Count(r => r.SourceId == id), agents.Count(a => a.SourceId == id),
            batch.States.Where(s => s.File.SourceId == id).Sum(s => s.MalformedFrames + s.MalformedLines))).ToArray();
        var result = new LiveReadResult(responses, agents, status);
        var expires = batch.Files.Length == 0 ? long.MaxValue :
            new DateTimeOffset(batch.Files[0].MtimeTicks, TimeSpan.Zero).ToUnixTimeMilliseconds() + window + 1;
        if (batch.Candidates == batch.Files.Length) _live = new LiveCache(sources, cutoff, expires, result);
        return result;
    }, ct);

    internal Task<DailyUsageRefreshResult> RefreshHistoryAsync(bool codex, bool dsh, int retention,
        bool force, long now, PriceTable prices, bool clear, CancellationToken ct) => Run(() =>
    {
        _live = null;
        DailyUsageRefreshResult result = null!;
        Index.Write(() =>
        {
            if (clear) Index.ClearHistory();
            var pruning = Index.ApplyRetention(retention, now);
            var batch = Sync(Sources(codex, dsh), true, ct, rebuild: force);
            result = Index.Summarize(batch.Files, batch.Candidates, batch.Malformed, prices, retention, now,
                force || pruning || LastRead.RebuiltFiles > 0 || LastRead.ResumedFiles > 0, ct);
        }, ct);
        return result;
    }, ct);

    internal Task ClearHistoryAsync(CancellationToken ct) => Run(() =>
    {
        _live = null;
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
