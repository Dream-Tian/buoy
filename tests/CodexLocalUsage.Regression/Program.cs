using System.Text.Json;
using Buoy.Platform;
using Buoy.Usage;

static void Expect(bool condition, string description)
{
    if (!condition) throw new Exception(description);
}

static object Counts(long input, long cached, long output, long reasoning) => new
{
    input_tokens = input, cached_input_tokens = cached, output_tokens = output, reasoning_output_tokens = reasoning,
};

static string Context(string model) => JsonSerializer.Serialize(new { type = "turn_context", payload = new { model } });
static string Usage(DateTimeOffset timestamp, object? last, object? total, object? rates = null) => JsonSerializer.Serialize(new
{
    timestamp,
    type = "event_msg",
    payload = new { type = "token_count", info = new { last_token_usage = last, total_token_usage = total }, rate_limits = rates },
});

var now = new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero);
var home = Path.Combine(Path.GetTempPath(), "buoy-codex-test-" + Guid.NewGuid().ToString("N"));
try
{
    var sessions = Directory.CreateDirectory(Path.Combine(home, "sessions", "2026", "12", "08"));
    var archived = Directory.CreateDirectory(Path.Combine(home, "archived_sessions"));
    var first = Usage(now.AddHours(-4), Counts(100, 20, 10, 3), Counts(4_100, 220, 210, 13));
    var duplicate = Usage(now.AddHours(-3), Counts(100, 20, 10, 3), Counts(4_100, 220, 210, 13));
    var second = Usage(now.AddHours(-2), Counts(50, 0, 5, 1), Counts(4_150, 220, 215, 14));
    var future = Usage(now.AddHours(2), Counts(1, 0, 1, 0), Counts(4_151, 220, 216, 14));

    File.WriteAllLines(Path.Combine(sessions.FullName, "rollout-fixture.jsonl"), [
        "{\"type\":\"response_item\",\"payload\":{\"text\":\"token_count in a conversation is not usage\"}}",
        Context("gpt-5.4-2026-03-05"), first, duplicate,
        Context("unlisted-model"), second, future, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"",
    ]);
    File.WriteAllLines(Path.Combine(archived.FullName, "rollout-fork.jsonl"), [
        Context("gpt-5.4-2026-03-05"), first,
    ]);
    File.WriteAllLines(Path.Combine(archived.FullName, "rollout-older.jsonl"), [
        Context("gpt-5.3-codex"),
        Usage(now.AddDays(-4), Counts(30, 0, 10, 0), Counts(30, 0, 10, 0)),
    ]);
    File.WriteAllLines(Path.Combine(home, "auth.json"), [Usage(now, Counts(9000, 0, 200, 0), null)]);

    var scan = CodexLocalUsage.Read(home, now.AddDays(-45));
    Expect(scan.FoundLogs && scan.UnreadableFiles == 0, "Synthetic rollout files should be accessible.");
    Expect(scan.Entries.Count == 4, "Ignore repeated totals, forked copies, malformed lines and non-rollout files.");
    var totals = CodexLocalUsage.Total(scan.Entries, now.AddHours(-5), now);
    Expect(totals.Tokens == new CodexTokens(150, 20, 15, 4), "Do not count prior session totals, reasoning twice, or future events.");
    Expect(totals.EstimatedUsd == 0.000355m, "Charge uncached input, cached input and output separately.");
    Expect(totals.UnpricedTokens == 55, "Missing prices must be reported separately.");

    var plus = new ChatGptQuotaSnapshot("", "Plus", true,
        new(10, 18_000, now.AddHours(2).ToUnixTimeSeconds()),
        new(35, 604_800, now.AddDays(5).ToUnixTimeSeconds()));
    var plusPeriods = CodexLocalUsage.Periods(now, plus, TimeZoneInfo.Utc);
    Expect(plusPeriods.Count == 2 && plusPeriods.All(p => p.OfficialBoundary), "Use both valid Plus windows.");
    Expect(plusPeriods[0].Start == now.AddHours(-3) && plusPeriods[1].Start == now.AddDays(-2),
        "Anchor to actual reset time, not calendar dates or now.");
    Expect(CodexLocalUsage.Total(scan.Entries, plusPeriods[0].Start, now).Tokens.Total == 55,
        "Filter by the official start even when a session spans it.");

    var free = new ChatGptQuotaSnapshot("", "free", true, null, null);
    var freePeriods = CodexLocalUsage.Periods(now, free, TimeZoneInfo.Utc);
    Expect(freePeriods.Count == 1 && !freePeriods[0].OfficialBoundary &&
        freePeriods[0].Start == new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
        "Use a labeled calendar-month fallback, not an invented reset.");
    var freeWithReset = free with { Primary = new(7, 30L * 86_400, now.AddDays(20).ToUnixTimeSeconds()) };
    var freeWindow = CodexLocalUsage.Periods(now, freeWithReset, TimeZoneInfo.Utc).Single();
    Expect(freeWindow.OfficialBoundary && freeWindow.Start == now.AddDays(-10), "Honor a returned monthly boundary.");
    var stale = plus with { Primary = new(100, 18_000, now.AddMinutes(-1).ToUnixTimeSeconds()) };
    Expect(!CodexLocalUsage.Periods(now, stale, TimeZoneInfo.Utc)[0].OfficialBoundary, "Expired snapshots must not claim a valid boundary.");
    Expect(CodexLocalUsage.Periods(now, null, TimeZoneInfo.Utc).Count == 3, "Offline use exposes all three labeled ranges.");
    Expect(!CodexLocalUsage.Read(Path.Combine(home, "empty"), now.AddDays(-1)).FoundLogs, "Missing directory is not an error.");
    var capacityHome = Path.Combine(home, "capacity");
    var capacityFolder = Directory.CreateDirectory(Path.Combine(capacityHome, "sessions"));
    var file = Path.Combine(capacityFolder.FullName, "rollout-capacity.jsonl");
    var baselineTime = now.AddHours(-3);
    var firstTime = now.AddHours(-2);
    var maxTime = now.AddHours(-1);
    var reset = now.AddHours(1);
    object Rates(double pct, string bucket = "codex", int minutes = 300, string plan = "plus") => new
    {
        limit_id = bucket,
        plan_type = plan,
        primary = new { used_percent = pct, window_minutes = minutes, resets_at = reset.ToUnixTimeSeconds() },
    };
    var empty = Counts(0, 0, 0, 0);
    var priced = Counts(100, 20, 10, 3);
    var after = Counts(150, 20, 15, 4);
    IReadOnlyList<CodexFiveHourSample> Measure(IEnumerable<string> lines)
    {
        File.WriteAllLines(file, lines);
        var read = CodexLocalUsage.Read(capacityHome, now.AddDays(-1));
        return CodexLocalUsage.FiveHourSamples(read, now);
    }

    var baselineLine = Usage(baselineTime, empty, empty, Rates(0));
    var middle = Usage(firstTime, priced, priced, Rates(63));
    var official100 = Usage(maxTime, null, null, Rates(100));
    var context = Context("gpt-5.4");
    var matches = Measure([context, baselineLine, middle, official100, Usage(now, priced, after, Rates(100))]);
    var measured = matches.Single();
    Expect(measured.ApiEquivalentUsd == 0.000355m && measured.LocalTokens == 110 && measured.ExhaustedAt == maxTime,
        "A quota-only 100% observation ends the sample. Do not include later calls.");
    Expect(Measure([context, baselineLine, middle]).Count == 0, "A partial window is not a sample.");
    Expect(Measure([context, middle, official100]).Count == 0, "No observed 0% baseline means no estimate.");
    Expect(Measure([context, baselineLine, middle, Usage(maxTime, null, null, Rates(100, minutes: 10080))]).Count == 0,
        "Weekly exhaustion is not a five-hour sample.");
    Expect(Measure([context, baselineLine, middle, Usage(maxTime, null, null, Rates(100, "codex_other"))]).Count == 0,
        "Model-specific exhaustion is not a primary bucket sample.");
    Expect(Measure([context, baselineLine, middle, Usage(maxTime, null, null, Rates(99.99))]).Count == 0,
        "Do not round a near-limit snapshot into a 100% sample.");
    Expect(Measure([Context("not-priced"), baselineLine, middle, official100]).Count == 0,
        "Reject samples with unknown API pricing.");
    Expect(Measure([context, baselineLine, Usage(firstTime, priced, priced), official100]).Count == 0,
        "Reject samples with local entries not tied to the observed window.");
    Console.WriteLine("Codex local usage and exhaustion sample regression checks passed.");
}
finally
{
    if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
}
