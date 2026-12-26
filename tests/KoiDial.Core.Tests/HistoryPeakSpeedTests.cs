using KoiDial.History;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public sealed class HistoryPeakSpeedTests
{
    private static LiveResponse Response(string key, string source, string model, long startMs, long endMs,
        long output, bool final = true) =>
        new(key, source, key, key, model, startMs, endMs, 0, 0, 0, output, 0, null, final);

    private static long LocalNoon(DateOnly day)
    {
        var local = day.ToDateTime(new TimeOnly(12, 0));
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeMilliseconds();
    }

    [Fact]
    public void Provider_and_model_peaks_use_the_same_overlapping_three_second_measurement_as_the_now_page()
    {
        var day = DateOnly.FromDateTime(DateTime.Today);
        var noon = LocalNoon(day);
        LiveResponse[] responses =
        [
            Response("a", "dsh", "model-x", noon + 1000, noon + 5000, 800),
            Response("b", "dsh", "model-y", noon + 1200, noon + 5200, 1200),
            Response("c", "codex", "model-x", noon + 1200, noon + 5200, 400)
        ];

        var peaks = HistoryPeakSpeedReader.Compute(responses, day, day);
        Assert.Equal(2, peaks.ProviderPeaks.Count);
        Assert.Equal(500, peaks.ProviderPeaks["dsh"], 4);
        Assert.Equal(100, peaks.ProviderPeaks["codex"], 4);
        Assert.Equal(300, peaks.ModelPeaks["model-x"], 4);
        Assert.Equal(300, peaks.ModelPeaks["model-y"], 4);

        var localDay = day.ToDateTime(TimeOnly.MinValue);
        var dayStart = new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay)).ToUnixTimeMilliseconds();
        var now = new LiveSpeedEngine().Compute(responses, [], noon + 9000, dayStart);
        Assert.Equal(600, now.PeakToday!.Value, 4);

        var onlyDsh = HistoryPeakSpeedReader.Compute(responses, day, day, "DSH");
        Assert.Equal(["dsh"], onlyDsh.ProviderPeaks.Keys);
        Assert.Equal(200, onlyDsh.ModelPeaks["model-x"], 4);
    }

    [Fact]
    public void Peaks_respect_date_range_and_ignore_unfinished_or_empty_responses()
    {
        var first = new DateOnly(2026, 12, 20);
        var second = first.AddDays(1);
        var firstNoon = LocalNoon(first);
        var secondNoon = LocalNoon(second);
        LiveResponse[] responses =
        [
            Response("day1", "dsh", "m", firstNoon, firstNoon + 3000, 600),
            Response("day1-partial", "dsh", "m", firstNoon + 100, firstNoon + 3100, 9000, final: false),
            Response("day1-empty", "dsh", "m", firstNoon + 200, firstNoon + 3200, 0),
            Response("day2", "dsh", "m", secondNoon, secondNoon + 3000, 2400)
        ];

        Assert.Equal(200, HistoryPeakSpeedReader.Compute(responses, first, first).ProviderPeaks["dsh"], 4);
        Assert.Equal(800, HistoryPeakSpeedReader.Compute(responses, first, second).ProviderPeaks["dsh"], 4);
        Assert.Equal(800, HistoryPeakSpeedReader.Compute(responses, second, second).ProviderPeaks["dsh"], 4);
        Assert.Empty(HistoryPeakSpeedReader.Compute(responses, second, first).ProviderPeaks);
        Assert.Empty(HistoryPeakSpeedReader.Compute(responses, first, second, "claude").ProviderPeaks);
    }

    [Fact]
    public void Daily_sync_samples_keep_provider_model_and_per_source_model_scopes_separate()
    {
        var day = DateOnly.FromDateTime(DateTime.Today);
        var noon = LocalNoon(day);
        LiveResponse[] responses =
        [
            Response("a", "dsh", "model-x", noon + 1000, noon + 5000, 800),
            Response("b", "dsh", "model-y", noon + 1000, noon + 5000, 1200),
            Response("c", "codex", "model-x", noon + 1000, noon + 5000, 400)
        ];

        var daily = HistoryPeakSpeedReader.ComputeDaily(responses, day, day);
        Assert.Equal(7, daily.Count);
        double Speed(string scope, string source, string model) =>
            daily.Single(sample => sample.Scope == scope && sample.SourceId == source && sample.Model == model).Speed;
        Assert.Equal(500, Speed(HistoryPeakScopes.Provider, "dsh", ""), 4);
        Assert.Equal(100, Speed(HistoryPeakScopes.Provider, "codex", ""), 4);
        Assert.Equal(300, Speed(HistoryPeakScopes.Model, "", "model-x"), 4);
        Assert.Equal(300, Speed(HistoryPeakScopes.Model, "", "model-y"), 4);
        Assert.Equal(200, Speed(HistoryPeakScopes.SourceModel, "dsh", "model-x"), 4);
        Assert.Equal(300, Speed(HistoryPeakScopes.SourceModel, "dsh", "model-y"), 4);
        Assert.Equal(100, Speed(HistoryPeakScopes.SourceModel, "codex", "model-x"), 4);

        var allSources = HistoryPeakSpeedReader.Resolve(daily, day, day);
        Assert.Equal(500, allSources.ProviderPeaks["dsh"], 4);
        Assert.Equal(300, allSources.ModelPeaks["model-x"], 4);
        var onlyDsh = HistoryPeakSpeedReader.Resolve(daily, day, day, "DSH");
        Assert.Equal(["dsh"], onlyDsh.ProviderPeaks.Keys);
        Assert.Equal(200, onlyDsh.ModelPeaks["model-x"], 4);
        Assert.Equal(300, onlyDsh.ModelPeaks["model-y"], 4);

        var remote = HistoryPeakSpeedReader.Resolve(daily, day, day);
        var combined = HistoryPeakSpeeds.Combine(remote, new HistoryPeakSpeeds(
            new Dictionary<string, double> { ["dsh"] = 460 },
            new Dictionary<string, double> { ["model-x"] = 180 }));
        Assert.Equal(500, combined.ProviderPeaks["dsh"], 4);
        Assert.Equal(300, combined.ModelPeaks["model-x"], 4);
    }

    [Fact]
    public void Sync_peak_normalization_drops_invalid_or_duplicate_samples()
    {
        var normalized = HistoryPeakSpeedData.Normalize(
        [
            new("2026-12-20", "provider", " DSH ", "ignored", 226.5),
            new("2026-12-20", "provider", "dsh", "", 180),
            new("bad-day", "provider", "dsh", "", 999),
            new("2026-12-20", "unknown", "dsh", "", 999),
            new("2026-12-20", "source_model", "Codex", " gpt-x ", double.NaN),
            new("2026-12-20", "source_model", "Codex", "gpt-x", 83.25),
            new("2026-12-20", "model", "ignored", "gpt-x", -1)
        ]);
        Assert.NotNull(normalized);
        Assert.Equal(2, normalized!.Count);
        Assert.Equal(new HistoryPeakSpeedSample("2026-12-20", "provider", "dsh", "", 226.5), normalized[0]);
        Assert.Equal(new HistoryPeakSpeedSample("2026-12-20", "source_model", "codex", "gpt-x", 83.25),
            normalized[1]);
        Assert.Null(HistoryPeakSpeedData.Normalize([]));
    }
}
