namespace KoiDial.History;

/// <summary>
/// 把新扫描出的日报表和已落盘的日报表按 (day, source, model) 合并。
/// <para>
/// 会话日志只追加：同一档的请求数通常只增不减，所以请求数更多的一份代表「看到了更多日志」，
/// 用新的；请求数变少说明部分源日志已经被删掉，不能拿新的覆盖旧历史 —— 保留已存的那份。
/// 请求数相同则用新的（价格表、模型解析或数字修正都可以刷新），不会重复计数。
/// </para>
/// <para>
/// 这是不用「每条响应的 key」也能保证「日志被删后历史仍在、重复刷新不会翻倍」的折中：
/// 每行独立取高水位，不保存逐响应 key 或按文件的贡献记录。同一行内如果既有删减又有新增，
/// 只能按请求数高低整行取新或取旧，无法精确拆开两部分。
/// </para>
/// </summary>
public static class DailyUsageMerger
{
    public static IReadOnlyList<DailyUsageRow> Merge(
        IReadOnlyList<DailyUsageRow> stored,
        IReadOnlyList<DailyUsageRow> fresh)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(fresh);

        var merged = new Dictionary<RowKey, DailyUsageRow>();
        foreach (var row in stored)
        {
            if (row is null)
            {
                continue;
            }

            merged[new RowKey(row.Day, row.SourceId, row.Model)] = row;
        }

        foreach (var row in fresh)
        {
            if (row is null)
            {
                continue;
            }

            var key = new RowKey(row.Day, row.SourceId, row.Model);
            merged[key] = merged.TryGetValue(key, out var old) ? MergeRow(old, row) : row;
        }

        var rows = merged.Values.ToList();
        rows.Sort(static (left, right) =>
        {
            var byDay = string.CompareOrdinal(left.Day, right.Day);
            if (byDay != 0)
            {
                return byDay;
            }

            var bySource = string.CompareOrdinal(left.SourceId, right.SourceId);
            return bySource != 0 ? bySource : string.CompareOrdinal(left.Model, right.Model);
        });
        return rows;
    }

    /// <summary>同一档的新旧两行怎么选：新扫描看到的请求数不少于旧值就用新的，否则保留旧值。</summary>
    public static DailyUsageRow MergeRow(DailyUsageRow stored, DailyUsageRow fresh) =>
        Math.Max(0, fresh.Requests) >= Math.Max(0, stored.Requests) ? fresh : stored;

    private readonly record struct RowKey(string Day, string SourceId, string Model);
}
