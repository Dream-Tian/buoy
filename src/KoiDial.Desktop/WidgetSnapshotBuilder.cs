using KoiDial.History;
using KoiDial.Settings;

namespace KoiDial;

internal readonly record struct WidgetRange(DateOnly Start, DateOnly End, string Label);

/// <summary>
/// 小组件快照的统一计算入口。主窗口和轻量模式下没有主窗口时的托盘刷新共用这套口径：
/// 把本机日报与同步文件夹里其他设备的日报相加，再应用模型筛选并按小组件范围汇总。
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

    public static WidgetUsageSnapshot BuildSnapshot(
        IReadOnlyList<DailyUsageRow> localRows,
        CrossAppSettings settings,
        IReadOnlyList<UsageSyncSnapshot>? syncDevices,
        string localDeviceId,
        DateTimeOffset now,
        DateTimeOffset? lastSuccessfulRefreshUtc,
        bool hasError,
        WidgetChatGptQuotaSnapshot? chatGptQuota)
    {
        var range = ResolveRange(settings.WidgetRange, DateOnly.FromDateTime(now.DateTime));
        var merged = UsageSyncRows.ForRange(
            range.Start, range.End, localRows, localDeviceId, syncDevices);
        // 先合并全部设备再筛选；否则其他设备的行会绕过模型筛选。
        var rows = settings.HasModelFilter
            ? DailyUsageReports.FilterByModels(merged, settings.SelectedModels)
            : merged;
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
        var allRows = syncDevices is null
            ? localRows
            : UsageSyncRows.ForRange(new DateOnly(2000, 1, 1), DateOnly.MaxValue,
                localRows, localDeviceId, syncDevices);
        var hasAnyRows = (settings.HasModelFilter
            ? DailyUsageReports.FilterByModels(allRows, settings.SelectedModels)
            : allRows).Count > 0;
        var elapsedMinutes = Math.Max(1d,
            (now - new DateTimeOffset(range.Start.ToDateTime(TimeOnly.MinValue))).TotalMinutes);
        return new WidgetUsageSnapshot(
            totals.TotalTokens,
            totals.Requests,
            totals.Requests / elapsedMinutes,
            totals.TotalTokens / elapsedMinutes,
            lastSuccessfulRefreshUtc?.ToUnixTimeSeconds() ?? 0,
            settings.HasEnabledLiveSource || hasAnyRows,
            hasError,
            topModels,
            totals.CostMicroUsd / 1_000_000d,
            range.Label,
            chatGptQuota,
            trend,
            totals.InputTokens,
            totals.OutputTokens,
            totals.UnpricedRequests,
            settings.HasModelFilter);
    }
}
