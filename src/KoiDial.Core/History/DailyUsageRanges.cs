namespace KoiDial.History;

/// <summary>
/// 用量历史窗口的日期预设（含端点）以及用于「上一段」对比的等长区间。
/// <see cref="PrevStart"/> / <see cref="PrevEnd"/> 为 null 表示这个预设没有上一段
/// （今年 / 全部）。由 <see cref="DailyUsageRanges.Resolve"/> 从预设 key 和今天的本地日算出来。
/// </summary>
public readonly record struct DailyUsageRange(
    DateOnly Start,
    DateOnly End,
    DateOnly? PrevStart,
    DateOnly? PrevEnd);

/// <summary>
/// 历史窗口的范围预设，和旧 <c>HistoryWindow.ResolveRange</c> 的日期边界逐项一致：
/// 今天 / 昨天 / 7 天 / 30 天 / 90 天 / 今年 / 全部。纯函数，方便单测，不依赖 Avalonia。
/// </summary>
public static class DailyUsageRanges
{
    public const string DefaultKey = "30d";

    public static DailyUsageRange Resolve(string? rangeKey, DateOnly today)
    {
        switch (rangeKey)
        {
            case "today":
                return new DailyUsageRange(today, today, today.AddDays(-1), today.AddDays(-1));
            case "yesterday":
                return new DailyUsageRange(today.AddDays(-1), today.AddDays(-1), today.AddDays(-2), today.AddDays(-2));
            case "7d":
                return new DailyUsageRange(today.AddDays(-6), today, today.AddDays(-13), today.AddDays(-7));
            case "30d":
                return new DailyUsageRange(today.AddDays(-29), today, today.AddDays(-59), today.AddDays(-30));
            case "90d":
                return new DailyUsageRange(today.AddDays(-89), today, today.AddDays(-179), today.AddDays(-90));
            case "year":
                return new DailyUsageRange(new DateOnly(today.Year, 1, 1), today, null, null);
            case "all":
                return new DailyUsageRange(new DateOnly(2000, 1, 1), today, null, null);
            default:
                return new DailyUsageRange(today.AddDays(-29), today, today.AddDays(-59), today.AddDays(-30));
        }
    }
}
