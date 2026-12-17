using Buoy.Live;
using Buoy.Pricing;

namespace Buoy.History;

/// <summary>
/// 每日汇总的「扫描 + 合并 + 落盘」协调器。UI 和设置页共用一个实例：
/// <list type="number">
/// <item><see cref="LoadAsync"/> 只读 <c>usage-history.json</c>；没有文件就是空历史。</item>
/// <item><see cref="RefreshAsync"/> 先列会话文件（只取路径 / 长度 / mtime）和上次扫描的游标比较，
///       一致就完全不读盘（只按保留期限裁剪），不一致才读全部历史并和旧日报表合并。
///       这样第一次打开会用现有本地日志回填，之后内容没变时不重复扫盘。</item>
/// <item>扫描结果先从 <see cref="HistoryLogReader.ReadAllAsync"/> 取得（已按 Key 跨文件去重），
///       再交给 <see cref="DailyUsageAggregator"/> 聚合，最后由 <see cref="DailyUsageMerger"/>
///       按 (day, source, model) 合并。源日志被删后旧行原样保留。</item>
/// <item><see cref="ClearAsync"/> 只删汇总文件；之后按现有日志重新 Refresh 就是参考实现意义上的
///       「清空并回填」，Codex / DSH 的源日志不受影响。</item>
/// </list>
/// 所有读写都经同一把信号量串行化，可在后台线程随意调用。
/// </summary>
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
        _priceTable = priceTable ?? PriceTable.Bundled;
        _nowMs = nowMs ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>汇总文件的完整路径（默认 <c>数据目录/usage-history.json</c>）。</summary>
    public string StorePath => _store.Path;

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
    /// <param name="force">忽略文件游标强制重扫；保留期限变化时调用方不需要手动传 true，服务会自己重扫。</param>
    public async Task<DailyUsageRefreshResult> RefreshAsync(
        bool codexEnabled,
        bool dshEnabled,
        int retentionDays,
        bool force = false,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RefreshLockedAsync(
                codexEnabled,
                dshEnabled,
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
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ClearLockedAsync(ct).ConfigureAwait(false);
            return await RefreshLockedAsync(
                codexEnabled,
                dshEnabled,
                DailyUsageRetention.Normalize(retentionDays),
                force: true,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DailyUsageSnapshot> ClearLockedAsync(CancellationToken ct)
    {
        await Task.Run(_store.Delete, ct).ConfigureAwait(false);
        var previous = Volatile.Read(ref _snapshot);
        var empty = DailyUsageSnapshot.Empty(previous?.RetentionDays ?? 0, _nowMs());
        Volatile.Write(ref _snapshot, empty);
        return empty;
    }

    private async Task<DailyUsageRefreshResult> RefreshLockedAsync(
        bool codexEnabled,
        bool dshEnabled,
        int normalizedRetention,
        bool force,
        CancellationToken ct)
    {
        var snapshot = await EnsureLoadedAsync(ct).ConfigureAwait(false);
        var files = await _reader.ListFilesAsync(codexEnabled, dshEnabled, ct).ConfigureAwait(false);
        var filesUnchanged = SameFiles(snapshot.Files, files)
                             && snapshot.RetentionDays == normalizedRetention;

        if (!force && filesUnchanged)
        {
            var pruned = DailyUsageRetention.Prune(snapshot.Rows, normalizedRetention, _nowMs());
            if (!ReferenceEquals(pruned, snapshot.Rows))
            {
                snapshot = snapshot with { Rows = pruned, UpdatedAtMs = _nowMs() };
                _store.Save(snapshot);
                Volatile.Write(ref _snapshot, snapshot);
            }

            return new DailyUsageRefreshResult(false, 0, 0, snapshot);
        }

        var read = await _reader.ReadAllAsync(codexEnabled, dshEnabled, ct).ConfigureAwait(false);
        var fresh = DailyUsageAggregator.Aggregate(read.Responses, _priceTable);
        var merged = DailyUsageMerger.Merge(snapshot.Rows, fresh);
        var retained = DailyUsageRetention.Prune(merged, normalizedRetention, _nowMs());
        var updated = snapshot with
        {
            SchemaVersion = DailyUsageStore.SchemaVersion,
            UpdatedAtMs = _nowMs(),
            RetentionDays = normalizedRetention,
            Rows = retained,
            Files = read.Files
        };
        _store.Save(updated);
        Volatile.Write(ref _snapshot, updated);
        return new DailyUsageRefreshResult(true, read.FilesScanned, read.MalformedLines, updated);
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

    private static bool SameFiles(IReadOnlyList<HistoryFileCursor> left, IReadOnlyList<HistoryFileCursor> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        var byPath = new Dictionary<string, HistoryFileCursor>(left.Count, StringComparer.Ordinal);
        foreach (var file in left)
        {
            byPath[file.Path] = file;
        }

        foreach (var file in right)
        {
            if (!byPath.TryGetValue(file.Path, out var old)
                || old.Length != file.Length
                || old.MtimeTicks != file.MtimeTicks
                || !string.Equals(old.SourceId, file.SourceId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
