namespace Buoy.History;

/// <summary>
/// 一组 <see cref="DailyUsageRow"/> 逐字段相加后的计数。所有字段都是直接求和，所以
/// <see cref="AverageSpeed"/> 始终是「Σ measured output ÷ Σ measured ms」，
/// 不是每日或每个来源平均速度的平均。
/// </summary>
public sealed record DailyUsageTotals(
    long Requests,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningTokens,
    long CostMicroUsd,
    long UnpricedRequests,
    long MeasuredOutputTokens,
    long MeasuredMs)
{
    /// <summary>全部字段为 0；没有数据的日期、空范围与空汇总都用它。</summary>
    public static DailyUsageTotals Zero { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>已定价的请求数：总请求数减未定价请求数，下限为 0。</summary>
    public long PricedRequests => Math.Max(0, Requests - UnpricedRequests);

    /// <summary>Σ measured output ÷ Σ measured ms（tok/s）；<see cref="MeasuredMs"/> 为 0 时为 null。</summary>
    public double? AverageSpeed => MeasuredMs > 0 ? MeasuredOutputTokens * 1000d / MeasuredMs : null;
}

/// <summary>某一天、某个来源的汇总；<see cref="DailyUsageDay.Sources"/> 的元素。</summary>
public sealed record DailyUsageSourceDay(DateOnly Day, string SourceId, DailyUsageTotals Totals);

/// <summary>某一天的全部来源汇总；没有数据的日期也保留，此时 <see cref="Totals"/> 全 0、<see cref="Sources"/> 为空。</summary>
public sealed record DailyUsageDay(DateOnly Day, DailyUsageTotals Totals, IReadOnlyList<DailyUsageSourceDay> Sources);

/// <summary>指定本地日期范围（含端点）与来源的日报表；UI 与 CSV 共用同一份数据。</summary>
public sealed record DailyUsageReport(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<DailyUsageDay> Days,
    DailyUsageTotals Totals,
    int ActiveDays,
    DateOnly? TopOutputDay,
    DateOnly? TopInputDay);

/// <summary>
/// 把持久化的 <see cref="DailyUsageRow"/> 列表整理成按日 × 来源的 <see cref="DailyUsageReport"/>。
/// 口径与原先 <c>HistoryWindow</c> 直接从响应现算时一致：日期是本地日且含端点；来源过滤忽略大小写；
/// 平均速度用汇总后的 measured 值重算。没有请求（<see cref="DailyUsageRow.Requests"/> ≤ 0）的行视为
/// 没有数据，不会出现在 <see cref="DailyUsageDay.Sources"/> 里，也不计入任何合计（与 CSV 同口径）。
/// </summary>
public static class DailyUsageReports
{
    private const string AllSources = "all";

    public static DailyUsageReport Build(
        IReadOnlyList<DailyUsageRow> rows,
        DateOnly from,
        DateOnly toInclusive,
        string? sourceId = null)
    {
        ArgumentNullException.ThrowIfNull(rows);

        if (toInclusive < from)
        {
            return new DailyUsageReport(
                from,
                toInclusive,
                Array.Empty<DailyUsageDay>(),
                DailyUsageTotals.Zero,
                0,
                null,
                null);
        }

        var sourceFilter = NormalizeSourceFilter(sourceId);
        var buckets = new Dictionary<DateOnly, Dictionary<string, TotalsAccumulator>>();
        foreach (var row in rows)
        {
            if (row is null || row.Requests <= 0 || !DailyUsageTime.TryParseDay(row.Day, out var day))
            {
                continue;
            }

            if (day < from || day > toInclusive)
            {
                continue;
            }

            var source = row.SourceId ?? string.Empty;
            if (sourceFilter is not null
                && !string.Equals(source, sourceFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!buckets.TryGetValue(day, out var bySource))
            {
                bySource = new Dictionary<string, TotalsAccumulator>(StringComparer.Ordinal);
                buckets.Add(day, bySource);
            }

            if (!bySource.TryGetValue(source, out var accumulator))
            {
                accumulator = new TotalsAccumulator();
                bySource.Add(source, accumulator);
            }

            accumulator.Add(row);
        }

        var dayCount = toInclusive.DayNumber - from.DayNumber + 1;
        var days = new List<DailyUsageDay>(dayCount);
        var totals = new TotalsAccumulator();
        var activeDays = 0;
        DateOnly? topOutputDay = null;
        DateOnly? topInputDay = null;
        long? topOutput = null;
        long? topInput = null;

        for (var offset = 0; offset < dayCount; offset++)
        {
            var day = from.AddDays(offset);
            if (!buckets.TryGetValue(day, out var bySource))
            {
                days.Add(new DailyUsageDay(day, DailyUsageTotals.Zero, Array.Empty<DailyUsageSourceDay>()));
                continue;
            }

            var sourceIds = new List<string>(bySource.Keys);
            sourceIds.Sort(StringComparer.Ordinal);

            var sources = new List<DailyUsageSourceDay>(sourceIds.Count);
            var dayTotals = new TotalsAccumulator();
            foreach (var source in sourceIds)
            {
                var sourceTotals = bySource[source].ToTotals();
                if (sourceTotals.Requests <= 0)
                {
                    continue;
                }

                sources.Add(new DailyUsageSourceDay(day, source, sourceTotals));
                dayTotals.Add(sourceTotals);
            }

            var dayTotal = dayTotals.ToTotals();
            days.Add(new DailyUsageDay(day, dayTotal, sources.ToArray()));
            totals.Add(dayTotal);

            if (dayTotal.Requests <= 0)
            {
                continue;
            }

            activeDays++;

            // 日期升序遍历配严格大于：并列时保留最早的一天。
            if (topOutput is null || dayTotal.OutputTokens > topOutput.Value)
            {
                topOutput = dayTotal.OutputTokens;
                topOutputDay = day;
            }

            if (topInput is null || dayTotal.InputTokens > topInput.Value)
            {
                topInput = dayTotal.InputTokens;
                topInputDay = day;
            }
        }

        return new DailyUsageReport(
            from,
            toInclusive,
            days.ToArray(),
            totals.ToTotals(),
            activeDays,
            topOutputDay,
            topInputDay);
    }

    private static string? NormalizeSourceFilter(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return null;
        }

        var trimmed = sourceId.Trim();
        return string.Equals(trimmed, AllSources, StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    private sealed class TotalsAccumulator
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

        public void Add(DailyUsageTotals totals)
        {
            _requests += totals.Requests;
            _inputTokens += totals.InputTokens;
            _cachedInputTokens += totals.CachedInputTokens;
            _cacheWriteInputTokens += totals.CacheWriteInputTokens;
            _outputTokens += totals.OutputTokens;
            _reasoningTokens += totals.ReasoningTokens;
            _costMicroUsd += totals.CostMicroUsd;
            _unpricedRequests += totals.UnpricedRequests;
            _measuredOutputTokens += totals.MeasuredOutputTokens;
            _measuredMs += totals.MeasuredMs;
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
