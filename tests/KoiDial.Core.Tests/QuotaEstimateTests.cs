using KoiDial.Live;
using KoiDial.QuotaEstimate;

namespace KoiDial.Core.Tests;

public sealed class QuotaEstimateTests
{
    private const long Minute = 60_000;
    private const long Hour = 3_600_000;
    private const long Day = 24 * Hour;

    // 12:00 UTC；下面所有窗口时间都相对于它。
    private static readonly long Now =
        new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    [Fact]
    public void A_clean_5h_window_estimates_the_cap_from_api_equivalent_spend()
    {
        var reset = Now + Hour;                    // 13:00
        var start = reset - 5 * Hour;               // 08:00
        var spendAt = start + Hour;                 // 09:00
        var observedAt = spendAt + 5 * Minute;      // 09:05
        // gpt-6.1-sol output is $10/M → 2M output = $20; p=20 ⇒ cap ≈ $100.
        var responses = new[] { Priced("r1", spendAt, 2_000_000) };
        var observations = new[] { Obs(300, 20, reset, observedAt) };

        var row = Assert.Single(new QuotaEstimator().Estimate(observations, responses, Now));

        Assert.Equal(300, row.WindowMinutes);
        Assert.Equal(18_000, row.WindowSeconds);
        Assert.Equal(20, row.UsedPercent);
        Assert.Equal(reset, row.ResetAtMs);
        Assert.Equal(20, row.UsedUsd, 6);
        Assert.Equal(0, row.UnpricedRequests);
        Assert.NotNull(row.CapUsd);
        Assert.InRange(row.CapUsd!.Value, 95, 106);
        Assert.NotNull(row.LowUsd);
        Assert.NotNull(row.HighUsd);
        Assert.Equal(EstimateConfidence.Medium, row.Confidence);
        Assert.Equal(1, row.Windows);
        Assert.False(row.AtLeast);
    }

    [Fact]
    public void A_zero_percent_current_window_carries_the_cap_from_the_same_plan_and_window_class()
    {
        var oldReset = Now - Hour;                  // 11:00
        var oldStart = oldReset - 5 * Hour;         // 06:00
        var spendAt = oldStart + Hour;              // 07:00
        var currentReset = Now + Hour;              // 13:00
        var responses = new[] { Priced("r1", spendAt, 2_000_000) };
        var observations = new[]
        {
            Obs(300, 20, oldReset, spendAt + 5 * Minute),
            Obs(300, 0, currentReset, Now)
        };

        // 实时 quota 给的 PlanName 是 "Plus"，历史 plan_type 是 "plus"；类别键应大小写不敏感地匹配。
        var currentFromLive = new LiveQuotaObservation("codex", 300, 0, currentReset, Now, "Plus");
        var row = Assert.Single(new QuotaEstimator().Estimate(
            observations, responses, Now, currentWindows: [currentFromLive]));

        Assert.Equal(currentReset, row.ResetAtMs);
        Assert.Equal(0, row.UsedPercent);
        Assert.Equal(0, row.UsedUsd, 6);
        Assert.NotNull(row.CapUsd);
        Assert.InRange(row.CapUsd!.Value, 95, 106);
        Assert.Equal(EstimateConfidence.Medium, row.Confidence);
        Assert.True(row.Windows >= 1);
        Assert.False(row.AtLeast);
    }

    [Fact]
    public void A_window_with_no_historical_evidence_has_no_cap_and_no_invented_lower_bound()
    {
        var current = Obs(300, 0, Now + Hour, Now);

        var row = Assert.Single(new QuotaEstimator().Estimate([], [], Now, currentWindows: [current]));

        Assert.Null(row.CapUsd);
        Assert.Null(row.LowUsd);
        Assert.Null(row.HighUsd);
        Assert.Equal(EstimateConfidence.None, row.Confidence);
        Assert.Equal(0, row.Windows);
        Assert.False(row.AtLeast);
        Assert.Equal(0, row.UsedUsd, 6);
        Assert.Equal(0, row.UnpricedRequests);
    }

    [Fact]
    public void Used_spend_follows_new_responses_then_unknown_models_become_unpriced_count()
    {
        var reset = Now + Hour;
        var start = reset - 5 * Hour;
        var spendAt = start + Hour;
        var observedAt = spendAt + 5 * Minute;
        var observation = new[] { Obs(300, 20, reset, observedAt) };
        var first = Priced("r1", spendAt, 2_000_000);             // $20
        var extra = Priced("r2", observedAt - 3 * Minute, 500_000); // $5, inside the observed span
        var unknown = Unknown("r3", spendAt + Minute);

        var estimator = new QuotaEstimator();
        var before = Assert.Single(estimator.Estimate(observation, [first], Now));
        var after = Assert.Single(estimator.Estimate(observation, [first, extra], Now));
        var withUnknown = Assert.Single(estimator.Estimate(observation, [first, extra, unknown], Now));

        Assert.Equal(20, before.UsedUsd, 6);
        Assert.Equal(25, after.UsedUsd, 6);
        Assert.True(after.CapUsd > before.CapUsd, "more measured spend at the same percent should raise the cap estimate");
        Assert.Equal(0, after.UnpricedRequests);
        Assert.Equal(25, withUnknown.UsedUsd, 6);
        Assert.Equal(1, withUnknown.UnpricedRequests);
    }

    [Fact]
    public void Two_narrow_agreeing_windows_produce_a_high_confidence_estimate()
    {
        var olderReset = Now - 7 * Hour;            // 05:00
        var olderStart = olderReset - 5 * Hour;     // 00:00
        var olderSpend = olderStart + Hour;         // 01:00
        var newerReset = Now - Hour;                // 11:00
        var newerStart = newerReset - 5 * Hour;     // 06:00
        var newerSpend = newerStart + Hour;         // 07:00
        var observations = new[]
        {
            Obs(300, 50, olderReset, olderSpend + 5 * Minute),
            Obs(300, 50, newerReset, newerSpend + 5 * Minute)
        };
        var responses = new[]
        {
            Priced("old", olderSpend, 5_000_000),   // $50 at 50 % ⇒ ≈ $100
            Priced("new", newerSpend, 5_000_000)
        };

        var row = Assert.Single(new QuotaEstimator().Estimate(observations, responses, Now));

        Assert.NotNull(row.CapUsd);
        Assert.InRange(row.CapUsd!.Value, 96, 104);
        Assert.Equal(EstimateConfidence.High, row.Confidence);
        Assert.Equal(2, row.Windows);
    }

    [Fact]
    public void Only_a_lower_bound_is_reported_as_at_least()
    {
        var reset = Now + Hour;
        var start = reset - 5 * Hour;
        var spendAt = start + Hour;
        // p=1 with integer resolution q=1 ⇒ p-q=0 ⇒ upper bound is infinite.
        // 观测必须就在 now（权重 = min(1, p/20) = 0.05，刚够 MinWeight）。
        var observations = new[] { Obs(300, 1, reset, Now) };
        var responses = new[] { Priced("r1", spendAt, 100_000) }; // $1

        var row = Assert.Single(new QuotaEstimator().Estimate(observations, responses, Now));

        Assert.Null(row.CapUsd);
        Assert.Equal(50, row.LowUsd!.Value, 6); // 100 * $1 / (1+1)
        Assert.Null(row.HighUsd);
        Assert.Equal(EstimateConfidence.Low, row.Confidence);
        Assert.True(row.AtLeast);
        Assert.Equal(1, row.Windows);
    }

    [Fact]
    public void A_current_lower_bound_replaces_an_older_cap_the_weighted_vote_would_keep()
    {
        // 旧 7d 窗口 50% 时本机花了 $3 → 区间约 $5.88–6.12；新 7d 窗口才 1%、
        // 花了 $0.4 → 当前下界 $20。旧的窄区间仍有 0.45 权重，新窗口只有 0.05。
        var oldReset = Now - Day;
        var oldStart = oldReset - 7 * Day;
        var oldSpendAt = oldStart + Hour;
        var oldObservedAt = oldSpendAt + 5 * Minute;
        var newReset = Now + Day;
        var newSpendAt = Now - Hour;
        var oldObservation = Obs(10080, 50, oldReset, oldObservedAt);
        var newObservation = Obs(10080, 1, newReset, Now);
        var responses = new[]
        {
            Priced("old", oldSpendAt, 300_000),     // $3
            Priced("current", newSpendAt, 40_000)   // $0.4
        };

        var row = Assert.Single(new QuotaEstimator().Estimate(
            new[] { oldObservation, newObservation }, responses, Now, currentWindows: [newObservation]));

        Assert.Equal(1, row.UsedPercent);
        Assert.Equal(0.4, row.UsedUsd, 6);
        Assert.Null(row.CapUsd);
        Assert.Null(row.HighUsd);
        Assert.Equal(20, row.LowUsd!.Value, 6);
        Assert.Equal(EstimateConfidence.Low, row.Confidence);
        Assert.True(row.AtLeast);
        Assert.Equal(2, row.Windows);
    }

    private static LiveQuotaObservation Obs(int minutes, double percent, long resetAt, long observedAt) =>
        new("codex", minutes, percent, resetAt, observedAt, "plus");

    private static LiveResponse Priced(string key, long endMs, long outputTokens) =>
        new(key, "codex", "agent", null, "gpt-6.1-sol", null, endMs,
            InputTokens: 0, CachedInputTokens: 0, CacheWriteInputTokens: 0,
            OutputTokens: outputTokens, ReasoningTokens: 0, FirstContentMs: null, Final: true);

    private static LiveResponse Unknown(string key, long endMs) =>
        new(key, "codex", "agent", null, "no-such-model-for-pricing", null, endMs,
            InputTokens: 100, CachedInputTokens: 0, CacheWriteInputTokens: 0,
            OutputTokens: 100, ReasoningTokens: 0, FirstContentMs: null, Final: true);
}
