namespace Buoy.History;

/// <summary>
/// 每日汇总的保留期限。0 表示永久保留；正数 N 表示只保留最近 N 个本地日（含今天）。
/// 保留期限只影响本机汇总文件，不会动 Codex / DSH 的原始日志。
/// </summary>
public static class DailyUsageRetention
{
    public const int Unlimited = 0;

    /// <summary>设置页给出的几档选择；0 是永久。</summary>
    public static IReadOnlyList<int> Presets { get; } = new[] { 0, 30, 90, 180, 365, 730 };

    /// <summary>负数当永久；拒绝超过 100 年的荒谬值，避免日期运算越界。</summary>
    public static int Normalize(int days) => days <= 0 ? 0 : Math.Min(days, 36_500);

    /// <summary>按保留期限算出的最早保留日；永久保留时为 null。</summary>
    public static DateOnly? CutoffDay(int retentionDays, long nowMs)
    {
        var days = Normalize(retentionDays);
        if (days == 0)
        {
            return null;
        }

        return DailyUsageTime.LocalToday(nowMs).AddDays(-(days - 1));
    }

    /// <summary>删掉早于保留期限的日行；没有变化时原样返回同一个列表，调用方可以据此决定要不要写盘。</summary>
    public static IReadOnlyList<DailyUsageRow> Prune(
        IReadOnlyList<DailyUsageRow> rows,
        int retentionDays,
        long nowMs)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (CutoffDay(retentionDays, nowMs) is not { } cutoff)
        {
            return rows;
        }

        var cutoffText = DailyUsageTime.FormatDay(cutoff);
        var kept = new List<DailyUsageRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row is not null && string.CompareOrdinal(row.Day, cutoffText) >= 0)
            {
                kept.Add(row);
            }
        }

        return kept.Count == rows.Count ? rows : kept;
    }
}
