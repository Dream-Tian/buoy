using KoiDial.Live;

namespace KoiDial.History;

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

    /// <summary>输入（含缓存）+ 输出。</summary>
    public long TotalTokens => InputTokens + OutputTokens;

    /// <summary>Σ measured output ÷ Σ measured ms（tok/s）；<see cref="MeasuredMs"/> 为 0 时为 null。</summary>
    public double? AverageSpeed => MeasuredMs > 0 ? MeasuredOutputTokens * 1000d / MeasuredMs : null;
}

/// <summary>指定日期范围内某个来源模型的汇总，供模型筛选和小组件排行使用。</summary>
public sealed record DailyUsageModelSummary(
    string SourceId,
    string Model,
    long Requests,
    long InputTokens,
    long OutputTokens,
    long CostMicroUsd,
    long UnpricedRequests)
{
    public long TotalTokens => InputTokens + OutputTokens;

    public string QualifiedModel => DailyUsageReports.QualifiedModelName(SourceId, Model);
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

    /// <summary>日志没有模型名时和旧模型筛选列表使用同一个占位名。</summary>
    public static string NormalizeModelName(string? model) =>
        string.IsNullOrWhiteSpace(model) ? "未标注模型" : model.Trim();

    /// <summary>来源显示名 + 模型名；同名模型来自不同来源时不会混在一起。</summary>
    public static string QualifiedModelName(string? sourceId, string? model)
    {
        var normalized = NormalizeModelName(model);
        return string.IsNullOrWhiteSpace(sourceId)
            ? normalized
            : $"{LiveSources.DisplayName(sourceId)} · {normalized}";
    }

    /// <summary>
    /// 应用设置页保存的模型筛选。兼容带来源前缀的完整名称，也兼容只写模型名的旧筛选。
    /// 空列表表示不筛选。
    /// </summary>
    public static IReadOnlyList<DailyUsageRow> FilterByModels(
        IReadOnlyList<DailyUsageRow> rows,
        IReadOnlyCollection<string>? selectedModels)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (selectedModels is not { Count: > 0 })
        {
            return rows;
        }

        var selected = new HashSet<string>(selectedModels, StringComparer.Ordinal);
        return rows.Where(row =>
        {
            if (row is null)
            {
                return false;
            }

            var normalized = NormalizeModelName(row.Model);
            return selected.Contains(QualifiedModelName(row.SourceId, normalized))
                || selected.Contains(normalized)
                || selected.Contains(row.Model ?? string.Empty);
        }).ToArray();
    }

    /// <summary>
    /// 把日期范围内的行按「来源 + 模型」汇总。按总 Token 降序、完整模型名升序，结果稳定。
    /// </summary>
    public static IReadOnlyList<DailyUsageModelSummary> ModelsFor(
        IReadOnlyList<DailyUsageRow> rows,
        DateOnly from,
        DateOnly toInclusive)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (toInclusive < from)
        {
            return Array.Empty<DailyUsageModelSummary>();
        }

        var models = new Dictionary<(string SourceId, string Model), ModelAccumulator>();
        foreach (var row in rows)
        {
            if (row is null || row.Requests <= 0 || !DailyUsageTime.TryParseDay(row.Day, out var day)
                || day < from || day > toInclusive)
            {
                continue;
            }

            var sourceId = row.SourceId ?? string.Empty;
            var model = NormalizeModelName(row.Model);
            var key = (sourceId, model);
            if (!models.TryGetValue(key, out var accumulator))
            {
                accumulator = new ModelAccumulator();
                models.Add(key, accumulator);
            }

            accumulator.Add(row);
        }

        return models
            .Select(pair => pair.Value.ToSummary(pair.Key.SourceId, pair.Key.Model))
            .OrderByDescending(item => item.TotalTokens)
            .ThenBy(item => item.QualifiedModel, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>所选设备和来源在这一天输出最多的三个模型。同名模型合并，分母包含榜外模型。</summary>
    public static IReadOnlyList<(string Model, long OutputTokens, double Share)> TopOutputModels(
        IReadOnlyList<DailyUsageRow> rows, DateOnly day, string? sourceId = null)
    {
        var filter = NormalizeSourceFilter(sourceId);
        var date = DailyUsageTime.FormatDay(day);
        var output = new Dictionary<string, long>(StringComparer.Ordinal);
        long total = 0;
        foreach (var row in rows)
        {
            if (row is not { Requests: > 0, OutputTokens: > 0 } || row.Day != date
                || (filter is not null && !string.Equals(row.SourceId, filter, StringComparison.OrdinalIgnoreCase)))
                continue;

            var model = NormalizeModelName(row.Model);
            output[model] = output.GetValueOrDefault(model) + row.OutputTokens;
            total += row.OutputTokens;
        }

        return output.OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(3)
            .Select(pair => (pair.Key, pair.Value, pair.Value / (double)total))
            .ToArray();
    }

    private sealed class ModelAccumulator
    {
        private long _requests;
        private long _inputTokens;
        private long _outputTokens;
        private long _costMicroUsd;
        private long _unpricedRequests;

        public void Add(DailyUsageRow row)
        {
            _requests += row.Requests;
            _inputTokens += row.InputTokens;
            _outputTokens += row.OutputTokens;
            _costMicroUsd += row.CostMicroUsd;
            _unpricedRequests += row.UnpricedRequests;
        }

        public DailyUsageModelSummary ToSummary(string sourceId, string model) => new(
            sourceId,
            model,
            _requests,
            _inputTokens,
            _outputTokens,
            _costMicroUsd,
            _unpricedRequests);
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
