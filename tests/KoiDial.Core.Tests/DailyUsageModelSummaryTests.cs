using KoiDial.History;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

public sealed class DailyUsageModelSummaryTests
{
    [Fact]
    public void ModelsFor_aggregates_by_source_and_model_within_range_and_sorts_by_tokens()
    {
        var from = new DateOnly(2026, 12, 17);
        var to = new DateOnly(2026, 12, 18);
        var rows = new[]
        {
            Row("2026-12-17", "codex", "gpt-a", requests: 2, input: 100, output: 20, cost: 1_000, unpriced: 0),
            Row("2026-12-18", "codex", "gpt-a", requests: 1, input: 50, output: 10, cost: 500, unpriced: 1),
            Row("2026-12-18", "dsh", "gpt-a", requests: 1, input: 20, output: 10, cost: 200, unpriced: 0),
            Row("2026-12-17", "codex", "gpt-b", requests: 1, input: 10, output: 1, cost: 100, unpriced: 0),
            Row("2026-12-17", "codex", "zero", requests: 0, input: 999, output: 999),
            Row("2026-12-16", "codex", "old", requests: 10, input: 10_000, output: 10_000),
            Row("not-a-day", "codex", "bad", requests: 5, input: 5, output: 5)
        };

        var models = DailyUsageReports.ModelsFor(rows, from, to);

        Assert.Equal(3, models.Count);
        var first = models[0];
        Assert.Equal("codex", first.SourceId);
        Assert.Equal("gpt-a", first.Model);
        Assert.Equal("Codex · gpt-a", first.QualifiedModel);
        Assert.Equal(3, first.Requests);
        Assert.Equal(150, first.InputTokens);
        Assert.Equal(30, first.OutputTokens);
        Assert.Equal(180, first.TotalTokens);
        Assert.Equal(1_500, first.CostMicroUsd);
        Assert.Equal(1, first.UnpricedRequests);

        Assert.Equal("DSH · gpt-a", models[1].QualifiedModel);
        Assert.Equal("Codex · gpt-b", models[2].QualifiedModel);
    }

    [Fact]
    public void Saved_DSH_filters_keep_their_selection_after_the_display_name_change()
    {
        var selected = CrossSettingsStore.NormalizeModels(["DSH（DeepSeek Harness） · gpt-a", "DSH · gpt-a"]);
        Assert.Equal("DSH · gpt-a", Assert.Single(selected!));
        var rows = new[]
        {
            Row("2026-12-18", "codex", "gpt-a", requests: 1),
            Row("2026-12-18", "dsh", "gpt-a", requests: 1)
        };
        Assert.Equal("dsh", Assert.Single(DailyUsageReports.FilterByModels(rows, selected)).SourceId);
    }

    [Fact]
    public void ModelsFor_uses_the_unknown_model_placeholder_and_handles_reversed_ranges()
    {
        var day = new DateOnly(2026, 12, 18);
        var rows = new[]
        {
            Row("2026-12-18", "codex", "", requests: 1, input: 10, output: 5)
        };

        var model = Assert.Single(DailyUsageReports.ModelsFor(rows, day, day));
        Assert.Equal("未标注模型", model.Model);
        Assert.Equal("Codex · 未标注模型", model.QualifiedModel);
        Assert.Empty(DailyUsageReports.ModelsFor(rows, day, day.AddDays(-1)));
    }

    [Fact]
    public void FilterByModels_accepts_qualified_or_bare_names_and_empty_selection_means_all()
    {
        var rows = new[]
        {
            Row("2026-12-18", "codex", "gpt-a", requests: 1, input: 10, output: 5),
            Row("2026-12-18", "dsh", "gpt-a", requests: 1, input: 20, output: 10),
            Row("2026-12-18", "codex", "gpt-b", requests: 1, input: 30, output: 15)
        };

        Assert.Same(rows, DailyUsageReports.FilterByModels(rows, null));
        Assert.Same(rows, DailyUsageReports.FilterByModels(rows, Array.Empty<string>()));

        var qualified = Assert.Single(DailyUsageReports.FilterByModels(rows, ["Codex · gpt-a"]));
        Assert.Equal("gpt-a", qualified.Model);
        Assert.Equal("codex", qualified.SourceId);

        var bare = DailyUsageReports.FilterByModels(rows, ["gpt-a"]);
        Assert.Equal(2, bare.Count);
        Assert.Contains(bare, row => row.SourceId == "codex");
        Assert.Contains(bare, row => row.SourceId == "dsh");

        Assert.Empty(DailyUsageReports.FilterByModels(rows, ["missing-model"]));
    }

    private static DailyUsageRow Row(
        string day,
        string source,
        string model,
        long requests,
        long input = 0,
        long output = 0,
        long cost = 0,
        long unpriced = 0) =>
        new(
            day,
            source,
            model,
            requests,
            input,
            0,
            0,
            output,
            0,
            0,
            0,
            cost,
            unpriced);
}
