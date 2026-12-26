using KoiDial.History;

namespace KoiDial.Core.Tests;

public sealed class UsageBreakdownTests
{
    private static DailyUsageRow Row(string day, string source, string model, long requests,
        long input, long cached, long output, long measuredOutput, long measuredMs, long cost, long unpriced = 0) =>
        new(day, source, model, requests, input, cached, 0, output, 0, measuredOutput, measuredMs, cost, unpriced);

    [Fact]
    public void Provider_and_model_tables_aggregate_with_the_daily_report_accounting()
    {
        DailyUsageRow[] rows =
        [
            Row("2026-12-20", "codex", "model-a", 2, 100, 80, 20, 20, 1000, 1_000_000),
            Row("2026-12-20", "codex", "model-b", 1, 50, 10, 10, 10, 1000, 0, 1),
            Row("2026-12-21", "claude", "model-a", 3, 200, 150, 30, 0, 0, 2_000_000)
        ];

        var providers = UsageBreakdowns.Build(rows, new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 21),
            null, UsageBreakdownDimension.Provider);
        Assert.Equal(2, providers.Count);
        var codex = providers.Single(item => item.Key == "codex");
        Assert.Equal("Codex", codex.Name);
        Assert.Equal(3, codex.Totals.Requests);
        Assert.Equal(180, codex.TotalTokens);
        Assert.Equal(1_000_000, codex.Totals.CostMicroUsd);
        Assert.Equal(1, codex.Totals.UnpricedRequests);
        Assert.Equal(60, codex.CacheHitRate!.Value, 6);
        Assert.Equal(15, codex.AverageSpeed!.Value, 6);

        var claude = providers.Single(item => item.Key == "claude");
        Assert.Equal(230, claude.TotalTokens);
        Assert.Equal(75, claude.CacheHitRate!.Value, 6);
        Assert.Null(claude.AverageSpeed);

        var models = UsageBreakdowns.Build(rows, new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 21),
            null, UsageBreakdownDimension.Model);
        Assert.Equal(2, models.Count);
        var modelA = models.Single(item => item.Key == "model-a");
        Assert.Equal(5, modelA.Totals.Requests);
        Assert.Equal(350, modelA.TotalTokens);
        Assert.Equal(3_000_000, modelA.Totals.CostMicroUsd);
        Assert.Equal(230d / 300 * 100, modelA.CacheHitRate!.Value, 6);
        Assert.Equal(20, modelA.AverageSpeed!.Value, 6);
    }

    [Fact]
    public void Breakdown_respects_date_source_filters_and_skips_empty_rows()
    {
        DailyUsageRow[] rows =
        [
            Row("2026-12-20", "codex", "model-a", 1, 10, 5, 2, 2, 100, 10),
            Row("2026-12-21", "claude", "model-a", 2, 20, 10, 4, 4, 100, 20),
            Row("2026-12-21", "codex", "", 1, 8, 4, 2, 2, 100, 5),
            Row("2026-12-22", "codex", "model-b", 0, 99, 99, 99, 99, 100, 99),
            Row("bad-date", "codex", "model-b", 9, 99, 99, 99, 99, 100, 99)
        ];
        var from = new DateOnly(2026, 12, 20);
        var to = new DateOnly(2026, 12, 21);

        var models = UsageBreakdowns.Build(rows, from, to, null, UsageBreakdownDimension.Model);
        Assert.Equal(3, models.Single(item => item.Key == "model-a").Totals.Requests);
        Assert.Equal(1, models.Single(item => item.Key == "未标注模型").Totals.Requests);
        Assert.DoesNotContain(models, item => item.Key == "model-b");

        var codex = UsageBreakdowns.Build(rows, from, to, "CODEX", UsageBreakdownDimension.Model);
        Assert.Equal(2, codex.Count);
        Assert.Equal(2, codex.Sum(item => item.Totals.Requests));
        Assert.Equal(15, codex.Sum(item => item.Totals.CostMicroUsd));

        var reversed = UsageBreakdowns.Build(rows, to, from, null, UsageBreakdownDimension.Provider);
        Assert.Empty(reversed);
    }

    [Fact]
    public void Sorting_is_stable_and_keeps_missing_numeric_samples_last()
    {
        UsageBreakdownRow Make(string name, long requests, long cost, long cached, long measuredMs, long measuredOutput,
            double? peak = null) =>
            new(name.ToLowerInvariant(), name, new DailyUsageTotals(requests, 100, cached, 0, 0, 0, cost, 0,
                measuredOutput, measuredMs), peak);
        UsageBreakdownRow[] rows =
        [
            Make("Alpha", 2, 500, 0, 0, 0, peak: 50),
            Make("Beta", 5, 100, 50, 1000, 20_000, peak: 25),
            Make("Gamma", 2, 300, 75, 1000, 10_000, peak: 40),
            Make("Delta", 1, 50, 0, 0, 0)
        ];

        Assert.Equal(["Beta", "Alpha", "Gamma", "Delta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.Requests, descending: true).Select(item => item.Name));
        Assert.Equal(["Delta", "Alpha", "Gamma", "Beta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.Requests, descending: false).Select(item => item.Name));
        Assert.Equal(["Alpha", "Gamma", "Beta", "Delta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.Cost, descending: true).Select(item => item.Name));
        Assert.Equal(["Gamma", "Beta", "Alpha", "Delta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.CacheHitRate, descending: true).Select(item => item.Name));
        Assert.Equal(["Beta", "Gamma", "Alpha", "Delta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.Speed, descending: true).Select(item => item.Name));
        Assert.Equal(["Gamma", "Beta", "Alpha", "Delta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.Speed, descending: false).Select(item => item.Name));
        Assert.Equal(["Alpha", "Gamma", "Beta", "Delta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.FastestSpeed, descending: true).Select(item => item.Name));
        Assert.Equal(["Beta", "Gamma", "Alpha", "Delta"],
            UsageBreakdowns.Sort(rows, UsageBreakdownSortColumn.FastestSpeed, descending: false).Select(item => item.Name));
    }
}
