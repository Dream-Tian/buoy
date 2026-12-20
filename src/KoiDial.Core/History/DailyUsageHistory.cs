using KoiDial.Live;
using KoiDial.Pricing;

namespace KoiDial.History;

/// <summary>协调 SQLite 事件索引和兼容的每日汇总 JSON。UI 与后台回填共用一个实例。</summary>
public sealed class DailyUsageHistory
{
    private readonly DailyUsageStore _store;
    private readonly HistoryLogReader _reader;
    private readonly PriceTable _priceTable;
    private readonly Func<long> _nowMs;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DailyUsageSnapshot? _snapshot;

    public DailyUsageHistory(
        string storePath,
        HistoryLogReader reader,
        PriceTable? priceTable = null,
        Func<long>? nowMs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
        ArgumentNullException.ThrowIfNull(reader);
        _store = new DailyUsageStore(storePath);
        _reader = reader;
        _reader.Attach(_store);
        _priceTable = priceTable ?? PriceTable.Bundled;
        _nowMs = nowMs ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>汇总文件的完整路径（默认 <c>数据目录/usage-history.json</c>）。</summary>
    public string StorePath => _store.Path;
    public string IndexPath => Path.ChangeExtension(_store.Path, ".sqlite3");

    /// <summary>最近一次 Load / Refresh 之后内存里的快照；还没加载过时为 null。</summary>
    public DailyUsageSnapshot? CurrentSnapshot => Volatile.Read(ref _snapshot);

    /// <summary>只读已落盘的历史（第一次调用会把文件读进内存）；空快照表示没有历史或文件不可用。</summary>
    public async Task<DailyUsageSnapshot> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EnsureLoadedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 用本地会话日志刷新每日汇总并落盘。文件游标和保留期限都没变时直接复用已存日报表
    /// （<see cref="DailyUsageRefreshResult.ScannedLogs"/> 为 false），不做全量重读。
    /// </summary>
    /// <param name="codexEnabled">是否读取 Codex；关闭时不会扫描它的日志，但已存的 Codex 日行仍保留。</param>
    /// <param name="dshEnabled">是否读取 DSH；同上。</param>
    /// <param name="retentionDays">0 = 永久；正数 = 只保留最近 N 个本地日（含今天）。</param>
    /// <param name="force">强制重读已启用来源，常规刷新或调整保留期限不需要传 true。</param>
    public async Task<DailyUsageRefreshResult> RefreshAsync(
        bool codexEnabled,
        bool dshEnabled,
        int retentionDays,
        bool force = false,
        CancellationToken ct = default) =>
        await RefreshAsync(LiveSources.LegacySelection(codexEnabled, dshEnabled), retentionDays, force, ct)
            .ConfigureAwait(false);

    /// <param name="enabledSources">要扫描的实时来源 id（<see cref="LiveSources.All"/> 的子集）。</param>
    /// <inheritdoc cref="RefreshAsync(bool,bool,int,bool,CancellationToken)"/>
    public async Task<DailyUsageRefreshResult> RefreshAsync(
        IReadOnlyCollection<string> enabledSources,
        int retentionDays,
        bool force = false,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RefreshLockedAsync(
                enabledSources,
                DailyUsageRetention.Normalize(retentionDays),
                force,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 删掉已落盘的日报表并清空内存快照；源日志不动。紧接着 <see cref="RefreshAsync"/> 会按
    /// 现有日志全量回填 —— 已删除日志的日子无法恢复。
    /// </summary>
    public async Task<DailyUsageSnapshot> ClearAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ClearLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 在同一个 gate 里完成「清空 → 按现有日志全量回填」。设置页的「确认清空并回填」用这个，
    /// 避免 Clear 和下一次 Refresh 之间被定时器 / 历史窗口的刷新插进来，导致回填被当成
    /// 「文件没变化」或界面短暂看到空历史。
    /// </summary>
    public async Task<DailyUsageRefreshResult> ClearAndRefreshAsync(
        bool codexEnabled,
        bool dshEnabled,
        int retentionDays,
        CancellationToken ct = default) =>
        await ClearAndRefreshAsync(
            LiveSources.LegacySelection(codexEnabled, dshEnabled), retentionDays, ct).ConfigureAwait(false);

    /// <param name="enabledSources">要扫描的实时来源 id（<see cref="LiveSources.All"/> 的子集）。</param>
    /// <inheritdoc cref="ClearAndRefreshAsync(bool,bool,int,CancellationToken)"/>
    public async Task<DailyUsageRefreshResult> ClearAndRefreshAsync(
        IReadOnlyCollection<string> enabledSources,
        int retentionDays,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RefreshLockedAsync(
                enabledSources,
                DailyUsageRetention.Normalize(retentionDays),
                force: true,
                ct, clear: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DailyUsageSnapshot> ClearLockedAsync(CancellationToken ct)
    {
        await _reader.ClearHistoryAsync(ct).ConfigureAwait(false);
        await Task.Run(_store.Delete, ct).ConfigureAwait(false);
        var previous = Volatile.Read(ref _snapshot);
        var empty = DailyUsageSnapshot.Empty(previous?.RetentionDays ?? 0, _nowMs());
        Volatile.Write(ref _snapshot, empty);
        return empty;
    }

    private async Task<DailyUsageRefreshResult> RefreshLockedAsync(
        IReadOnlyCollection<string> enabledSources,
        int normalizedRetention,
        bool force,
        CancellationToken ct,
        bool clear = false)
    {
        var previous = await EnsureLoadedAsync(ct).ConfigureAwait(false);
        var result = await _reader.RefreshHistoryAsync(enabledSources, normalizedRetention,
            force, _nowMs(), _priceTable, clear, ct).ConfigureAwait(false);

        // JSON 是可重建的兼容副本。事务后崩溃或导出失败时，下次刷新从 SQLite 补齐。
        var changed = !ReferenceEquals(previous, result.Snapshot)
            && (previous.UpdatedAtMs != result.Snapshot.UpdatedAtMs
                || !previous.Rows.SequenceEqual(result.Rows) || !previous.Files.SequenceEqual(result.Snapshot.Files));
        if (result.ScannedLogs || !_store.Exists || changed)
            await Task.Run(() => _store.Save(result.Snapshot), ct).ConfigureAwait(false);
        Volatile.Write(ref _snapshot, result.Snapshot);
        return result;
    }

    private async Task<DailyUsageSnapshot> EnsureLoadedAsync(CancellationToken ct)
    {
        var current = Volatile.Read(ref _snapshot);
        if (current is not null)
        {
            return current;
        }

        var loaded = await Task.Run(_store.Load, ct).ConfigureAwait(false);
        Volatile.Write(ref _snapshot, loaded);
        return loaded;
    }
}
