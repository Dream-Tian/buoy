using System.Globalization;
using KoiDial.History;

namespace KoiDial.Core.Tests;

public sealed class DailyUsageReportTests
{
    private static readonly DateOnly CsvFrom = new(2026, 12, 1);
    private static readonly DateOnly CsvTo = new(2026, 12, 4);

    [Fact]
    public void Indexed_history_matches_reports_previous_periods_rankings_and_csv_with_unsorted_devices()
    {
        var today = new DateOnly(2026, 12, 19);
        DailyUsageRow[] rows =
        [
            Row("2026-12-19", "codex", "model", output: 12, measuredOutput: 11, measuredMs: 500),
            Row("2026-12-13", "claude", "a", output: 7, unpriced: 1),
            Row("2026-12-06", "codex", "old", input: 40),
            Row("2026-12-19", "claude", "b", output: 11, costMicroUsd: 5),
            Row("2026-12-13", "codex", "c", output: 8),
            Row("not-a-day"), Row("2024-01-01", requests: 0)
        ];
        var index = new DailyUsageIndex(rows);
        Assert.Equal(new DateOnly(2026, 12, 6), index.FirstDay);
        Assert.Null(new DailyUsageIndex([]).FirstDay);
        foreach (var source in new[] { "all", "codex", "claude", "unknown" })
        {
            void Compare(DateOnly from, DateOnly through)
            {
                var expected = DailyUsageReports.Build(rows, from, through, source);
                var report = index.Report(from, through, source);
                Assert.Equal(expected.Totals, report.Totals);
                Assert.Equal(expected.ActiveDays, report.ActiveDays);
                Assert.Equal(expected.TopOutputDay, report.TopOutputDay);
                Assert.Equal(DailyUsageCsv.Build(expected), DailyUsageCsv.Build(report));
            }
            foreach (var period in new[] { "today", "yesterday", "7d", "30d", "90d", "year", "all" })
            {
                var range = DailyUsageRanges.Resolve(period, today);
                Compare(period == "all" ? index.FirstDay ?? range.End : range.Start, range.End);
                if (range.PrevStart is { } start && range.PrevEnd is { } end) Compare(start, end);
            }
            Compare(today, today.AddDays(-1));
            Assert.Equal(DailyUsageReports.TopOutputModels(rows, today, source), index.TopOutputModels(today, source));
        }
    }

    [Fact]
    public void Top_output_models_merge_sources_and_include_the_rest_in_the_denominator()
    {
        DailyUsageRow[] rows =
        [
            Row("2026-12-01", "codex", "a", requests: 2, input: 1000, output: 10),
            Row("2026-12-01", "codex", " b ", requests: 1, output: 15),
            Row("2026-12-01", "dsh", "b", requests: 1, output: 35),
            Row("2026-12-01", "dsh", "d", requests: 1, output: 20),
            Row("2026-12-01", "dsh", "c", requests: 1, output: 20),
            Row("2026-12-01", "dsh", "invalid", requests: 0, output: 200),
            Row("2026-12-02", "codex", "other day", requests: 1, output: 200),
            Row("2026-12-03", "codex", "empty", requests: 1, output: 0),
            Row("2026-12-04", "dsh", "", requests: 1, output: 12)
        ];

        Assert.Equal(new[] { ("b", 50L, 0.5), ("c", 20L, 0.2), ("d", 20L, 0.2) },
            DailyUsageReports.TopOutputModels(rows, CsvFrom, "all"));
        Assert.Equal(new[] { ("b", 15L, 0.6), ("a", 10L, 0.4) },
            DailyUsageReports.TopOutputModels(rows, CsvFrom, " CODEX "));
        Assert.Empty(DailyUsageReports.TopOutputModels(rows, CsvFrom.AddDays(2)));
        Assert.Equal(("未标注模型", 12L, 1d), Assert.Single(DailyUsageReports.TopOutputModels(rows, CsvTo)));
    }

    // ------------------------------------------------------------------
    // DailyUsageReports.Build
    // ------------------------------------------------------------------

    [Fact]
    public void Build_aggregates_rows_by_day_and_source_and_zero_fills_days_without_data()
    {
        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 4);
        var rows = new[]
        {
            Row("2026-12-01", "codex", "model-a", requests: 2, input: 100, cachedInput: 11,
                cacheWriteInput: 12, output: 21, reasoning: 13, measuredOutput: 20, measuredMs: 500,
                costMicroUsd: 1111),
            Row("2026-12-01", "codex", "model-b", requests: 1, input: 40, cachedInput: 5,
                output: 9, reasoning: 2, measuredOutput: 9, measuredMs: 300, costMicroUsd: 222),
            Row("2026-12-01", "dsh", "model-c", requests: 3, input: 60, cachedInput: 1,
                cacheWriteInput: 2, output: 30, reasoning: 4, measuredOutput: 30, measuredMs: 1000,
                costMicroUsd: 333, unpriced: 1),
            Row("2026-12-03", "dsh", "model-d", requests: 1, input: 10, output: 5),
            // 范围外、解析不出日期的行都不能混进来。
            Row("2026-11-30", "codex", "old", requests: 5, input: 500, output: 500,
                measuredOutput: 500, measuredMs: 1000, costMicroUsd: 999),
            Row("2026-12-05", "codex", "later", requests: 5, input: 500, output: 500,
                measuredOutput: 500, measuredMs: 1000, costMicroUsd: 999),
            Row("not-a-day", "codex", "bad", requests: 5, output: 5),
        };

        var report = DailyUsageReports.Build(rows, from, to);

        Assert.Equal(from, report.From);
        Assert.Equal(to, report.To);
        Assert.Equal(
            new[] { new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 3), new DateOnly(2026, 12, 4) },
            report.Days.Select(day => day.Day).ToArray());

        var first = report.Days[0];
        Assert.Equal(new[] { "codex", "dsh" }, first.Sources.Select(source => source.SourceId).ToArray());
        Assert.All(first.Sources, source => Assert.Equal(first.Day, source.Day));
        Assert.Equal(
            new DailyUsageTotals(3, 140, 16, 12, 30, 15, 1333, 0, 29, 800),
            first.Sources[0].Totals);
        Assert.Equal(
            new DailyUsageTotals(3, 60, 1, 2, 30, 4, 333, 1, 30, 1000),
            first.Sources[1].Totals);
        Assert.Equal(
            new DailyUsageTotals(6, 200, 17, 14, 60, 19, 1666, 1, 59, 1800),
            first.Totals);

        var third = report.Days[2];
        Assert.Equal(new DateOnly(2026, 12, 3), third.Day);
        var dsh = Assert.Single(third.Sources);
        Assert.Equal("dsh", dsh.SourceId);
        Assert.Equal(new DailyUsageTotals(1, 10, 0, 0, 5, 0, 0, 0, 0, 0), third.Totals);

        // 没数据的日期仍然补一行，Totals 全 0、Sources 为空。
        foreach (var index in new[] { 1, 3 })
        {
            Assert.Equal(DailyUsageTotals.Zero, report.Days[index].Totals);
            Assert.Empty(report.Days[index].Sources);
        }

        Assert.Equal(new DailyUsageTotals(7, 210, 17, 14, 65, 19, 1666, 1, 59, 1800), report.Totals);
        Assert.Equal(2, report.ActiveDays);
        Assert.Equal(new DateOnly(2026, 12, 1), report.TopOutputDay);
        Assert.Equal(new DateOnly(2026, 12, 1), report.TopInputDay);
    }

    [Fact]
    public void Build_filters_by_source_ignoring_case_and_treats_null_empty_and_all_as_every_source()
    {
        var from = new DateOnly(2026, 12, 10);
        var to = new DateOnly(2026, 12, 12);
        var rows = new[]
        {
            Row("2026-12-10", "codex", "m", requests: 2, input: 100, output: 20, costMicroUsd: 500),
            Row("2026-12-10", "dsh", "m", requests: 1, input: 10, output: 5, costMicroUsd: 50),
            Row("2026-12-11", "dsh", "m", requests: 4, input: 40, output: 40, costMicroUsd: 400),
            Row("2026-12-12", "codex", "m", requests: 1, input: 5, output: 1, costMicroUsd: 5),
        };

        var all = DailyUsageReports.Build(rows, from, to);
        Assert.Equal(new DailyUsageTotals(8, 155, 0, 0, 66, 0, 955, 0, 0, 0), all.Totals);
        Assert.Equal(3, all.ActiveDays);

        foreach (var filter in new string?[] { null, "", "all", "ALL", " all " })
        {
            var unfiltered = DailyUsageReports.Build(rows, from, to, filter);
            Assert.Equal(all.From, unfiltered.From);
            Assert.Equal(all.To, unfiltered.To);
            Assert.Equal(all.Totals, unfiltered.Totals);
            Assert.Equal(all.ActiveDays, unfiltered.ActiveDays);
            Assert.Equal(all.TopOutputDay, unfiltered.TopOutputDay);
            Assert.Equal(all.TopInputDay, unfiltered.TopInputDay);
            Assert.Equal(all.Days.Select(day => day.Day), unfiltered.Days.Select(day => day.Day));
            Assert.Equal(
                all.Days.Select(day => string.Join(",", day.Sources.Select(source => source.SourceId))),
                unfiltered.Days.Select(day => string.Join(",", day.Sources.Select(source => source.SourceId))));
        }

        foreach (var filter in new[] { "codex", "CODEX", "Codex" })
        {
            var codex = DailyUsageReports.Build(rows, from, to, filter);

            Assert.Equal(3, codex.Days.Count);
            Assert.Equal(new DailyUsageTotals(3, 105, 0, 0, 21, 0, 505, 0, 0, 0), codex.Totals);
            Assert.Equal(2, codex.ActiveDays);
            Assert.Equal(new DateOnly(2026, 12, 10), codex.TopOutputDay);
            Assert.Equal(new DateOnly(2026, 12, 10), codex.TopInputDay);

            Assert.Equal(new[] { "codex" }, codex.Days[0].Sources.Select(source => source.SourceId).ToArray());
            Assert.Equal(new DailyUsageTotals(2, 100, 0, 0, 20, 0, 500, 0, 0, 0), codex.Days[0].Totals);
            // 只有 dsh 的那天在 codex 过滤后是补零日。
            Assert.Empty(codex.Days[1].Sources);
            Assert.Equal(DailyUsageTotals.Zero, codex.Days[1].Totals);
            Assert.Equal(new[] { "codex" }, codex.Days[2].Sources.Select(source => source.SourceId).ToArray());
            Assert.Equal(1, codex.Days[2].Totals.Requests);
        }

        var none = DailyUsageReports.Build(rows, from, to, "newapi");
        Assert.Equal(3, none.Days.Count);
        Assert.All(none.Days, day =>
        {
            Assert.Equal(DailyUsageTotals.Zero, day.Totals);
            Assert.Empty(day.Sources);
        });
        Assert.Equal(DailyUsageTotals.Zero, none.Totals);
        Assert.Equal(0, none.ActiveDays);
        Assert.Null(none.TopOutputDay);
        Assert.Null(none.TopInputDay);
    }

    [Fact]
    public void Build_counts_active_days_and_resolves_top_days_with_earliest_tie_break()
    {
        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 5);
        var rows = new[]
        {
            Row("2026-12-01", "codex", "m", requests: 1, input: 10, output: 100),
            Row("2026-12-02", "codex", "m", requests: 1, input: 500, output: 100),
            Row("2026-12-03", "dsh", "m", requests: 2, input: 500, output: 100),
            Row("2026-12-04", "codex", "m", requests: 1, input: 20, output: 40),
        };

        var report = DailyUsageReports.Build(rows, from, to);

        Assert.Equal(5, report.Days.Count);
        Assert.Equal(4, report.ActiveDays);
        // 输出并列 100：取最早的 12-01。
        Assert.Equal(new DateOnly(2026, 12, 1), report.TopOutputDay);
        // 输入并列 500（12-02 与 12-03）：取最早的 12-02；12-04 的 999 不在数据里。
        Assert.Equal(new DateOnly(2026, 12, 2), report.TopInputDay);
        // 没有数据的 12-05 仍保留为补零日，也不参与单日最高。
        Assert.Equal(new DateOnly(2026, 12, 5), report.Days[4].Day);
        Assert.Equal(DailyUsageTotals.Zero, report.Days[4].Totals);
        Assert.Empty(report.Days[4].Sources);
    }

    [Fact]
    public void Build_counts_no_active_days_and_has_null_top_days_when_there_is_no_data()
    {
        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 3);

        var empty = DailyUsageReports.Build(Array.Empty<DailyUsageRow>(), from, to);
        Assert.Equal(3, empty.Days.Count);
        Assert.All(empty.Days, day =>
        {
            Assert.Equal(DailyUsageTotals.Zero, day.Totals);
            Assert.Empty(day.Sources);
        });
        Assert.Equal(DailyUsageTotals.Zero, empty.Totals);
        Assert.Equal(0, empty.ActiveDays);
        Assert.Null(empty.TopOutputDay);
        Assert.Null(empty.TopInputDay);

        // 范围外有请求的行不会让空范围变成有活跃日。
        var onlyOutside = DailyUsageReports.Build(
            new[] { Row("2026-11-30", "codex", "m", requests: 1, input: 999, output: 999) },
            from,
            to);
        Assert.Equal(0, onlyOutside.ActiveDays);
        Assert.Null(onlyOutside.TopOutputDay);
        Assert.Null(onlyOutside.TopInputDay);
        Assert.Equal(DailyUsageTotals.Zero, onlyOutside.Totals);
    }

    [Fact]
    public void Build_ignores_rows_without_requests_for_sources_and_totals()
    {
        var from = new DateOnly(2026, 12, 1);
        var rows = new[]
        {
            Row("2026-12-01", "codex", "m", requests: 1, input: 10, output: 10, costMicroUsd: 10),
            // 0 请求的行不是「来源」，也不能用它的 token 撑大单日最高。
            Row("2026-12-01", "ghost", "m", requests: 0, input: 999, output: 999, costMicroUsd: 999),
            Row("2026-12-02", "ghost", "m", requests: 0, input: 999, output: 999),
        };

        var report = DailyUsageReports.Build(rows, from, from.AddDays(1));

        var first = report.Days[0];
        var source = Assert.Single(first.Sources);
        Assert.Equal("codex", source.SourceId);
        Assert.Equal(new DailyUsageTotals(1, 10, 0, 0, 10, 0, 10, 0, 0, 0), first.Totals);
        Assert.Equal(new DailyUsageTotals(1, 10, 0, 0, 10, 0, 10, 0, 0, 0), report.Totals);
        Assert.Equal(1, report.ActiveDays);
        Assert.Equal(from, report.TopOutputDay);
        Assert.Equal(from, report.TopInputDay);

        Assert.Empty(report.Days[1].Sources);
        Assert.Equal(DailyUsageTotals.Zero, report.Days[1].Totals);
    }

    [Fact]
    public void Build_returns_an_empty_report_for_empty_and_reversed_ranges()
    {
        var rows = new[]
        {
            Row("2026-12-01", "codex", "m", requests: 1, input: 10, output: 10),
        };

        var reversed = DailyUsageReports.Build(rows, new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 1));
        Assert.Equal(new DateOnly(2026, 12, 2), reversed.From);
        Assert.Equal(new DateOnly(2026, 12, 1), reversed.To);
        Assert.Empty(reversed.Days);
        Assert.Equal(DailyUsageTotals.Zero, reversed.Totals);
        Assert.Equal(0, reversed.ActiveDays);
        Assert.Null(reversed.TopOutputDay);
        Assert.Null(reversed.TopInputDay);

        // from == to 的单日空范围仍有那一天（补零），不是空列表。
        var sameDay = DailyUsageReports.Build(
            Array.Empty<DailyUsageRow>(),
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 1));
        var onlyDay = Assert.Single(sameDay.Days);
        Assert.Equal(new DateOnly(2026, 12, 1), onlyDay.Day);
        Assert.Equal(DailyUsageTotals.Zero, onlyDay.Totals);
        Assert.Empty(onlyDay.Sources);
        Assert.Equal(0, sameDay.ActiveDays);
        Assert.Null(sameDay.TopOutputDay);
        Assert.Null(sameDay.TopInputDay);
    }

    [Fact]
    public void Build_recomputes_average_speed_from_summed_measured_values()
    {
        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 3);
        var rows = new[]
        {
            Row("2026-12-01", "codex", "m", requests: 1, output: 100, measuredOutput: 100, measuredMs: 1000),
            Row("2026-12-01", "dsh", "m", requests: 1, output: 50, measuredOutput: 50, measuredMs: 100),
            Row("2026-12-02", "dsh", "m", requests: 1, output: 40, measuredOutput: 40, measuredMs: 400),
            Row("2026-12-03", "codex", "m", requests: 1, output: 20),
        };

        var report = DailyUsageReports.Build(rows, from, to);

        var first = report.Days[0];
        Assert.Equal(150 * 1000d / 1100, first.Totals.AverageSpeed!.Value, 10);
        Assert.Equal(100d, report.Days[1].Totals.AverageSpeed!.Value, 10);
        Assert.Null(report.Days[2].Totals.AverageSpeed);
        Assert.Equal(190 * 1000d / 1500, report.Totals.AverageSpeed!.Value, 10);

        // 来源与日的平均速度都来自同一组 Σ measured 值，不是把来源速度取平均。
        Assert.Equal(100d, first.Sources[0].Totals.AverageSpeed!.Value, 10);
        Assert.Equal(500d, first.Sources[1].Totals.AverageSpeed!.Value, 10);
        Assert.NotEqual((100d + 500d) / 2d, first.Totals.AverageSpeed!.Value);

        Assert.Null(DailyUsageTotals.Zero.AverageSpeed);

        // MeasuredMs > 0 但 measured output 为 0 时是 0，不是 null。
        Assert.Equal(0d, new DailyUsageTotals(1, 0, 0, 0, 0, 0, 0, 0, 0, 500).AverageSpeed!.Value);
    }

    [Fact]
    public void Build_keeps_unpriced_requests_out_of_priced_count_and_cost()
    {
        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 2);
        var rows = new[]
        {
            Row("2026-12-01", "codex", "m", requests: 3, input: 50, output: 100,
                costMicroUsd: 1_500_000, unpriced: 1),
            Row("2026-12-01", "dsh", "m", requests: 2, input: 10, output: 20,
                costMicroUsd: 0, unpriced: 2),
            Row("2026-12-02", "codex", "m", requests: 1, input: 1, output: 1, costMicroUsd: 250_000),
        };

        var report = DailyUsageReports.Build(rows, from, to);

        Assert.Equal(6, report.Totals.Requests);
        Assert.Equal(3, report.Totals.UnpricedRequests);
        Assert.Equal(3, report.Totals.PricedRequests);
        Assert.Equal(1_750_000, report.Totals.CostMicroUsd);

        var first = report.Days[0];
        Assert.Equal(5, first.Totals.Requests);
        Assert.Equal(3, first.Totals.UnpricedRequests);
        Assert.Equal(2, first.Totals.PricedRequests);
        Assert.Equal(1_500_000, first.Totals.CostMicroUsd);
        Assert.Equal(2, first.Sources[0].Totals.PricedRequests);
        Assert.Equal(0, first.Sources[1].Totals.PricedRequests);
        Assert.Equal(0, first.Sources[1].Totals.CostMicroUsd);

        var second = report.Days[1];
        Assert.Equal(1, second.Totals.PricedRequests);
        Assert.Equal(0, second.Totals.UnpricedRequests);
        Assert.Equal(250_000, second.Totals.CostMicroUsd);

        // 未定价请求多于总请求（坏数据）时 PricedRequests 也不能变负。
        Assert.Equal(0, new DailyUsageTotals(1, 0, 0, 0, 0, 0, 0, 3, 0, 0).PricedRequests);
        Assert.Equal(0, DailyUsageTotals.Zero.PricedRequests);

        // 只有未定价请求时费用只能是 0，不会按 0 价「猜」出一笔费用。
        var onlyUnpriced = DailyUsageReports.Build(
            new[] { Row("2026-12-01", "codex", "m", requests: 2, output: 5, unpriced: 2) },
            from,
            to);
        Assert.Equal(0, onlyUnpriced.Totals.PricedRequests);
        Assert.Equal(2, onlyUnpriced.Totals.UnpricedRequests);
        Assert.Equal(0, onlyUnpriced.Totals.CostMicroUsd);
    }

    [Fact]
    public void Build_orders_sources_by_ordinal_source_id()
    {
        var day = new DateOnly(2026, 12, 1);
        var rows = new[]
        {
            Row("2026-12-01", "dsh", "m"),
            Row("2026-12-01", "codex", "m"),
            Row("2026-12-01", "DSH", "m"),
            Row("2026-12-01", "Codex", "m"),
        };

        var report = DailyUsageReports.Build(rows, day, day);

        // Ordinal：大写字母排在小写前（'C' < 'D' < 'c' < 'd'），与区域性的排序不同。
        Assert.Equal(
            new[] { "Codex", "DSH", "codex", "dsh" },
            report.Days[0].Sources.Select(source => source.SourceId).ToArray());
        Assert.Equal(4, report.Days[0].Sources.Count);
        Assert.Equal(1, report.ActiveDays);
        Assert.Equal(4, report.Totals.Requests);

        // 来源过滤忽略大小写，所以 codex 过滤同时命中 Codex 与 codex 两个来源。
        var codex = DailyUsageReports.Build(rows, day, day, "codex");
        Assert.Equal(
            new[] { "Codex", "codex" },
            codex.Days[0].Sources.Select(source => source.SourceId).ToArray());
        Assert.Equal(2, codex.Totals.Requests);
    }

    // ------------------------------------------------------------------
    // DailyUsageCsv.Build
    // ------------------------------------------------------------------

    [Fact]
    public void Csv_builds_rows_in_date_and_source_order_with_the_legacy_header_and_formats()
    {
        Assert.Equal(
            "date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests",
            DailyUsageCsv.Header);

        var report = CsvReport();
        var csv = DailyUsageCsv.Build(report);

        var expected = string.Join(Environment.NewLine, new[]
        {
            DailyUsageCsv.Header,
            "2026-12-01,codex,20,100,1,20,1.5,0",
            "2026-12-01,dsh,5,10,2,0,0.25,1",
            "2026-12-02,codex,7,30,1,23.333,1.234567,0",
            "2026-12-02,dsh,10,5,1,3.333,0.000001,0",
            "2026-12-03,dsh,1,1,1,0,0,1",
        }) + Environment.NewLine;

        Assert.Equal(expected, csv);
        Assert.EndsWith(Environment.NewLine, csv);
        Assert.False(csv.Contains('\uFEFF'));
        Assert.Equal(6, csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);

        // 12-04 是补零日：没有来源行，不出现在 CSV 里；全未定价的一行仍然要导出。
        Assert.DoesNotContain("2026-12-04", csv);
        Assert.Contains("2026-12-03,dsh,1,1,1,0,0,1", csv);
    }

    [Fact]
    public void Csv_sorts_days_and_sources_without_mutating_the_report()
    {
        var report = CsvReport();
        var expected = DailyUsageCsv.Build(report);

        var shuffledDays = report.Days
            .Reverse()
            .Select(day => day with { Sources = day.Sources.Reverse().ToArray() })
            .ToArray();
        var shuffled = report with { Days = shuffledDays };

        Assert.Equal(expected, DailyUsageCsv.Build(shuffled));

        // 导出前后，原 report 的日期、来源顺序和内容都不变。
        var snapshot = Snapshot(report);
        DailyUsageCsv.Build(report);
        Assert.Equal(snapshot, Snapshot(report));
        Assert.Equal(new[] { "codex", "dsh" }, report.Days[0].Sources.Select(source => source.SourceId).ToArray());
    }

    [Fact]
    public void Csv_contains_only_the_header_for_an_empty_report()
    {
        var empty = DailyUsageReports.Build(Array.Empty<DailyUsageRow>(), CsvFrom, CsvTo);
        Assert.Equal(DailyUsageCsv.Header + Environment.NewLine, DailyUsageCsv.Build(empty));

        var reversed = DailyUsageReports.Build(CsvRows(), CsvTo, CsvFrom);
        Assert.Equal(DailyUsageCsv.Header + Environment.NewLine, DailyUsageCsv.Build(reversed));
    }

    [Fact]
    public void Csv_column_totals_match_the_report_totals_and_source_filtered_report_totals()
    {
        var report = CsvReport();
        AssertCsvTotalsMatchReport(report, DailyUsageCsv.Build(report));

        var codex = CsvReport("codex");
        AssertCsvTotalsMatchReport(codex, DailyUsageCsv.Build(codex));
    }

    [Fact]
    public void Csv_build_rejects_a_null_report()
    {
        Assert.Throws<ArgumentNullException>(() => DailyUsageCsv.Build(null!));
        Assert.Throws<ArgumentNullException>(() =>
            DailyUsageReports.Build(null!, CsvFrom, CsvTo));
    }

    // ------------------------------------------------------------------
    // 夹具
    // ------------------------------------------------------------------

    private static IReadOnlyList<DailyUsageRow> CsvRows() => new[]
    {
        // 故意乱序：导出必须按日期、来源重新排。
        Row("2026-12-02", "codex", "m", requests: 1, input: 30, output: 7,
            measuredOutput: 7, measuredMs: 300, costMicroUsd: 1_234_567),
        Row("2026-12-01", "dsh", "m", requests: 2, input: 10, output: 5,
            costMicroUsd: 250_000, unpriced: 1),
        Row("2026-12-01", "codex", "m", requests: 1, input: 100, output: 20,
            measuredOutput: 20, measuredMs: 1000, costMicroUsd: 1_500_000),
        Row("2026-12-03", "dsh", "m", requests: 1, input: 1, output: 1, unpriced: 1),
        Row("2026-12-02", "dsh", "m", requests: 1, input: 5, output: 10,
            measuredOutput: 10, measuredMs: 3000, costMicroUsd: 1),
    };

    private static DailyUsageReport CsvReport(string? sourceId = null) =>
        DailyUsageReports.Build(CsvRows(), CsvFrom, CsvTo, sourceId);

    private static void AssertCsvTotalsMatchReport(DailyUsageReport report, string csv)
    {
        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(DailyUsageCsv.Header, lines[0]);

        long output = 0, input = 0, requests = 0, unpriced = 0;
        decimal cost = 0;
        foreach (var line in lines.Skip(1))
        {
            var fields = line.Split(',');
            Assert.Equal(8, fields.Length);
            output += long.Parse(fields[2], CultureInfo.InvariantCulture);
            input += long.Parse(fields[3], CultureInfo.InvariantCulture);
            requests += long.Parse(fields[4], CultureInfo.InvariantCulture);
            cost += decimal.Parse(fields[6], CultureInfo.InvariantCulture);
            unpriced += long.Parse(fields[7], CultureInfo.InvariantCulture);
        }

        Assert.Equal(report.Totals.OutputTokens, output);
        Assert.Equal(report.Totals.InputTokens, input);
        Assert.Equal(report.Totals.Requests, requests);
        Assert.Equal(report.Totals.UnpricedRequests, unpriced);
        Assert.Equal(report.Totals.CostMicroUsd / 1_000_000m, cost);
    }

    private static string Snapshot(DailyUsageReport report) => string.Join(
        "|",
        report.Days.Select(day =>
            $"{day.Day}:{day.Totals.Requests}:{string.Join(",", day.Sources.Select(source => $"{source.Day}:{source.SourceId}:{source.Totals.OutputTokens}"))}"));

    private static DailyUsageRow Row(
        string day,
        string source = "codex",
        string model = "m",
        long requests = 1,
        long input = 0,
        long cachedInput = 0,
        long cacheWriteInput = 0,
        long output = 0,
        long reasoning = 0,
        long measuredOutput = 0,
        long measuredMs = 0,
        long costMicroUsd = 0,
        long unpriced = 0) => new(
        Day: day,
        SourceId: source,
        Model: model,
        Requests: requests,
        InputTokens: input,
        CachedInputTokens: cachedInput,
        CacheWriteInputTokens: cacheWriteInput,
        OutputTokens: output,
        ReasoningTokens: reasoning,
        MeasuredOutputTokens: measuredOutput,
        MeasuredMs: measuredMs,
        CostMicroUsd: costMicroUsd,
        UnpricedRequests: unpriced);
}
