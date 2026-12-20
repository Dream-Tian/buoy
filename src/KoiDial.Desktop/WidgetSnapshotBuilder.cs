using KoiDial.History;
using KoiDial.Settings;

namespace KoiDial;

internal readonly record struct WidgetRange(DateOnly Start, DateOnly End, string Label);

internal sealed record WidgetUsageSummary(
    WidgetRange Range,
    DailyUsageTotals Totals,
    WidgetModelUsage[] TopModels,
    double[]? TrendTokens,
    bool HasAnyRows);

/// <summary>
/// 小组件快照的统一计算入口。主窗口和轻量模式下没有主窗口时的托盘刷新共用这套口径，
/// 避免一边算筛选后的行、另一边算全量，或轻量模式干脆不更新小组件。
/// </summary>
internal static class WidgetSnapshotBuilder
{
    public static WidgetRange ResolveRange(string key, DateOnly today)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        return key switch
        {
            "week" => new WidgetRange(monday, today, "本周"),
            "month" => new WidgetRange(new DateOnly(today.Year, today.Month, 1), today, "本月"),
            "7d" => new WidgetRange(today.AddDays(-6), today, "最近 7 天"),
            "30d" => new WidgetRange(today.AddDays(-29), today, "最近 30 天"),
            _ => new WidgetRange(today, today, "今日")
        };
    }

    public static WidgetUsageSummary BuildSummary(IReadOnlyList<DailyUsageRow> rows, WidgetRange range)
    {
        var report = DailyUsageReports.Build(rows, range.Start, range.End);
        var totals = report.Totals;
        var topModels = DailyUsageReports.ModelsFor(rows, range.Start, range.End)
            .Take(3)
            .Select(item => new WidgetModelUsage(
                item.QualifiedModel,
                item.TotalTokens,
                item.Requests,
                totals.TotalTokens > 0 ? item.TotalTokens / (double)totals.TotalTokens : 0,
                item.CostMicroUsd / 1_000_000d,
                item.UnpricedRequests))
            .ToArray();
        // 历史只有日粒度：范围不止一天时用每日总量画走势；只有今天一天时不画伪小时曲线。
        var trend = report.Days.Count > 1
            ? report.Days.Select(day => (double)day.Totals.TotalTokens).ToArray()
            : null;
        return new WidgetUsageSummary(range, totals, topModels, trend, rows.Count > 0);
    }

    public static WidgetUsageSnapshot BuildSnapshot(
        WidgetUsageSummary summary,
        CrossAppSettings settings,
        DateTimeOffset now,
        DateTimeOffset? lastSuccessfulRefreshUtc,
        bool hasError,
        WidgetChatGptQuotaSnapshot? chatGptQuota)
    {
        var range = summary.Range;
        var totals = summary.Totals;
        var elapsedMinutes = Math.Max(1d,
            (now - new DateTimeOffset(range.Start.ToDateTime(TimeOnly.MinValue))).TotalMinutes);
        return new WidgetUsageSnapshot(
            totals.TotalTokens,
            totals.Requests,
            totals.Requests / elapsedMinutes,
            totals.TotalTokens / elapsedMinutes,
            lastSuccessfulRefreshUtc?.ToUnixTimeSeconds() ?? 0,
            settings.HasEnabledLiveSource || summary.HasAnyRows,
            hasError,
            summary.TopModels,
            totals.CostMicroUsd / 1_000_000d,
            range.Label,
            chatGptQuota,
            summary.TrendTokens,
            totals.InputTokens,
            totals.OutputTokens,
            totals.UnpricedRequests,
            settings.HasModelFilter);
    }

    /// <summary>没有主窗口时（例如轻量模式）直接从日报表发布，筛选、范围和 Top 模型口径和主窗口一致。</summary>
    public static WidgetUsageSnapshot BuildSnapshot(
        IReadOnlyList<DailyUsageRow> allRows,
        CrossAppSettings settings,
        DateTimeOffset now,
        DateTimeOffset? lastSuccessfulRefreshUtc,
        bool hasError,
        WidgetChatGptQuotaSnapshot? chatGptQuota)
    {
        var rows = DailyUsageReports.FilterByModels(allRows, settings.SelectedModels);
        var range = ResolveRange(settings.WidgetRange, DateOnly.FromDateTime(now.DateTime));
        return BuildSnapshot(BuildSummary(rows, range), settings, now, lastSuccessfulRefreshUtc, hasError,
            chatGptQuota);
    }
}
