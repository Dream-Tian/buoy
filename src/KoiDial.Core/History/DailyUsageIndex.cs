namespace KoiDial.History;

/// <summary>历史窗口按设备选定数据后建立一次日期索引。区间、上一段对比和悬停只访问相应日期的行。</summary>
public sealed class DailyUsageIndex
{
    private readonly DailyUsageRow[] _rows;

    public DailyUsageIndex(IEnumerable<DailyUsageRow> rows)
    {
        _rows = rows.Where(row => row is { Requests: > 0 } && DailyUsageTime.TryParseDay(row.Day, out _))
            .OrderBy(row => row.Day, StringComparer.Ordinal).ToArray();
        if (_rows.Length > 0 && DailyUsageTime.TryParseDay(_rows[0].Day, out var first)) FirstDay = first;
    }

    public DateOnly? FirstDay { get; }

    public DailyUsageReport Report(DateOnly from, DateOnly through, string? source = null) =>
        DailyUsageReports.Build(Rows(from, through), from, through, source);

    public IReadOnlyList<(string Model, long OutputTokens, double Share)> TopOutputModels(DateOnly day, string? source) =>
        DailyUsageReports.TopOutputModels(Rows(day, day), day, source);

    public IReadOnlyList<UsageBreakdownRow> Breakdown(DateOnly from, DateOnly through, string? source,
        UsageBreakdownDimension dimension) =>
        UsageBreakdowns.Build(Rows(from, through), from, through, source, dimension);

    private ArraySegment<DailyUsageRow> Rows(DateOnly from, DateOnly through)
    {
        if (through < from) return ArraySegment<DailyUsageRow>.Empty;
        var start = Boundary(DailyUsageTime.FormatDay(from), after: false);
        var end = Boundary(DailyUsageTime.FormatDay(through), after: true);
        return new ArraySegment<DailyUsageRow>(_rows, start, end - start);
    }

    private int Boundary(string day, bool after)
    {
        var lo = 0;
        var hi = _rows.Length;
        while (lo < hi)
        {
            var middle = lo + (hi - lo) / 2;
            var comparison = string.CompareOrdinal(_rows[middle].Day, day);
            if (comparison < 0 || (after && comparison == 0)) lo = middle + 1;
            else hi = middle;
        }
        return lo;
    }
}
