using KoiDial.Live;

namespace KoiDial.History;

/// <summary>历史页底部明细表的聚合维度。</summary>
public enum UsageBreakdownDimension
{
    Provider,
    Model
}

/// <summary>可排序的列；成功率与首字耗时未进入日汇总，不在此列。</summary>
public enum UsageBreakdownSortColumn
{
    Requests,
    Cost,
    Tokens,
    CacheHitRate,
    Speed,
    FastestSpeed
}

/// <summary>所选日期范围内的一行供应商或模型汇总。数值口径与日汇总及 CSV 相同。</summary>
public sealed record UsageBreakdownRow(string Key, string Name, DailyUsageTotals Totals, double? PeakSpeed = null)
{
    public long TotalTokens => Totals.TotalTokens;

    /// <summary>缓存读取输入占全部输入的比例；没有输入时为 null，表示没有可计算的样本。</summary>
    public double? CacheHitRate => Totals.InputTokens > 0
        ? Math.Clamp(Totals.CachedInputTokens * 100d / Totals.InputTokens, 0, 100)
        : null;

    public double? AverageSpeed => Totals.AverageSpeed;
}

/// <summary>
/// 把筛选后的日汇总按供应商或模型重新聚合。供应商按来源 id 合并，模型按模型名合并；
/// 两个维度都保留费用、缓存命中和测速所需的全部计数，不重新读取原始会话日志。
/// </summary>
public static class UsageBreakdowns
{
    public static IReadOnlyList<UsageBreakdownRow> Build(
        IReadOnlyList<DailyUsageRow> rows,
        DateOnly from,
        DateOnly toInclusive,
        string? sourceId,
        UsageBreakdownDimension dimension)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (toInclusive < from)
        {
            return Array.Empty<UsageBreakdownRow>();
        }

        var filter = string.IsNullOrWhiteSpace(sourceId)
            || string.Equals(sourceId.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : sourceId.Trim();
        var groups = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row is null || row.Requests <= 0 || !DailyUsageTime.TryParseDay(row.Day, out var day)
                || day < from || day > toInclusive)
            {
                continue;
            }

            var rowSource = (row.SourceId ?? string.Empty).Trim();
            if (filter is not null && !string.Equals(rowSource, filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var key = dimension == UsageBreakdownDimension.Provider
                ? rowSource.ToLowerInvariant()
                : DailyUsageReports.NormalizeModelName(row.Model);
            if (!groups.TryGetValue(key, out var accumulator))
            {
                accumulator = new Accumulator();
                groups.Add(key, accumulator);
            }

            accumulator.Add(row);
        }

        return groups
            .Select(pair => new UsageBreakdownRow(
                pair.Key,
                DisplayName(pair.Key, dimension),
                pair.Value.ToTotals()))
            .ToArray();
    }

    /// <summary>
    /// 数值降序或升序排列；没有数值的样本（—）始终排在最后，同值按名称升序保证稳定。
    /// </summary>
    public static IReadOnlyList<UsageBreakdownRow> Sort(
        IReadOnlyList<UsageBreakdownRow> rows,
        UsageBreakdownSortColumn column,
        bool descending)
    {
        ArgumentNullException.ThrowIfNull(rows);
        IOrderedEnumerable<UsageBreakdownRow> ordered = column switch
        {
            UsageBreakdownSortColumn.Requests => Order(rows, row => row.Totals.Requests, descending),
            UsageBreakdownSortColumn.Cost => Order(rows, row => row.Totals.CostMicroUsd, descending),
            UsageBreakdownSortColumn.Tokens => Order(rows, row => row.TotalTokens, descending),
            UsageBreakdownSortColumn.CacheHitRate => OrderNullable(rows, row => row.CacheHitRate, descending),
            UsageBreakdownSortColumn.Speed => OrderNullable(rows, row => row.AverageSpeed, descending),
            UsageBreakdownSortColumn.FastestSpeed => OrderNullable(rows, row => row.PeakSpeed, descending),
            _ => throw new ArgumentOutOfRangeException(nameof(column), column, null)
        };
        return ordered.ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();
    }

    private static string DisplayName(string key, UsageBreakdownDimension dimension)
    {
        if (dimension == UsageBreakdownDimension.Model)
        {
            return key;
        }

        return key.Length == 0 ? "未标注来源" : LiveSources.DisplayName(key);
    }

    private static IOrderedEnumerable<UsageBreakdownRow> Order(
        IEnumerable<UsageBreakdownRow> rows, Func<UsageBreakdownRow, long> selector, bool descending) =>
        descending ? rows.OrderByDescending(selector) : rows.OrderBy(selector);

    private static IOrderedEnumerable<UsageBreakdownRow> OrderNullable(
        IEnumerable<UsageBreakdownRow> rows, Func<UsageBreakdownRow, double?> selector, bool descending)
    {
        var ordered = rows.OrderBy(row => selector(row) is null ? 1 : 0);
        return descending
            ? ordered.ThenByDescending(row => selector(row) ?? 0)
            : ordered.ThenBy(row => selector(row) ?? 0);
    }

    private sealed class Accumulator
    {
        private long _requests;
        private long _inputTokens;
        private long _cachedInputTokens;
        private long _cacheWriteInputTokens;
        private long _outputTokens;
        private long _reasoningTokens;
        private long _costMicroUsd;
        private long _unpricedRequests;
        private long _measuredOutputTokens;
        private long _measuredMs;

        public void Add(DailyUsageRow row)
        {
            _requests += row.Requests;
            _inputTokens += row.InputTokens;
            _cachedInputTokens += row.CachedInputTokens;
            _cacheWriteInputTokens += row.CacheWriteInputTokens;
            _outputTokens += row.OutputTokens;
            _reasoningTokens += row.ReasoningTokens;
            _costMicroUsd += row.CostMicroUsd;
            _unpricedRequests += row.UnpricedRequests;
            _measuredOutputTokens += row.MeasuredOutputTokens;
            _measuredMs += row.MeasuredMs;
        }

        public DailyUsageTotals ToTotals() => new(
            _requests,
            _inputTokens,
            _cachedInputTokens,
            _cacheWriteInputTokens,
            _outputTokens,
            _reasoningTokens,
            _costMicroUsd,
            _unpricedRequests,
            _measuredOutputTokens,
            _measuredMs);
    }
}
