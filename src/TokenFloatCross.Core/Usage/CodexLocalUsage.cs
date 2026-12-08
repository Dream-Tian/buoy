using System.Globalization;
using System.Text.Json;
using Buoy.Platform;

namespace Buoy.Usage;

public readonly record struct CodexTokens(long Input, long CachedInput, long Output, long Reasoning)
{
    public long Total => Input + Output; // Reasoning is already included in output.
    public static CodexTokens operator +(CodexTokens a, CodexTokens b) =>
        new(a.Input + b.Input, a.CachedInput + b.CachedInput, a.Output + b.Output, a.Reasoning + b.Reasoning);

    public CodexTokens? DeltaFrom(CodexTokens previous) =>
        Input >= previous.Input && CachedInput >= previous.CachedInput &&
        Output >= previous.Output && Reasoning >= previous.Reasoning
            ? new(Input - previous.Input, CachedInput - previous.CachedInput, Output - previous.Output,
                Reasoning - previous.Reasoning)
            : null;
}

public sealed record CodexUsageEntry(DateTimeOffset Time, string? Model, CodexTokens Tokens,
    DateTimeOffset? PlusFiveHourReset = null);

public sealed record CodexFiveHourObservation(DateTimeOffset Time, DateTimeOffset Reset, double UsedPercent);

public sealed record CodexFiveHourSample(DateTimeOffset ExhaustedAt, decimal ApiEquivalentUsd, long LocalTokens);

public sealed record CodexUsageScan(bool FoundLogs, int UnreadableFiles, IReadOnlyList<CodexUsageEntry> Entries,
    IReadOnlyList<CodexFiveHourObservation> FiveHourObservations);

public sealed record CodexUsagePeriod(string Label, DateTimeOffset Start, bool OfficialBoundary);

public sealed record CodexUsageTotals(CodexTokens Tokens, decimal EstimatedUsd, long UnpricedTokens);

public static class CodexLocalUsage
{
    private sealed record Rate(decimal Input, decimal CachedInput, decimal Output);

    // USD per million tokens, Standard short-context list pricing, 2026-12-08.
    // https://developers.openai.com/api/docs/pricing
    private static readonly Dictionary<string, Rate> Rates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-6.2-astra"] = new(8m, 0.40m, 40m),
        ["gpt-6.2-sol"] = new(2m, 0.10m, 10m),
        ["gpt-6-astra"] = new(10m, 1m, 50m),
        ["gpt-6.1-sol"] = new(2m, 0.10m, 10m),
        ["gpt-6.1-terra"] = new(1m, 0.05m, 5m),
        ["gpt-6-luna"] = new(0.10m, 0.01m, 0.50m),
        ["gpt-5.5"] = new(5m, 0.50m, 30m),
        ["gpt-5.4"] = new(2.50m, 0.25m, 15m),
        ["gpt-5.4-mini"] = new(0.75m, 0.075m, 4.50m),
        ["gpt-5.3-codex"] = new(1.75m, 0.175m, 14m),
    };

    public static string DefaultHome =>
        Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    public static CodexUsageScan Read(string home, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var found = false;
        var unreadable = 0;
        var entries = new List<CodexUsageEntry>();
        var observations = new HashSet<CodexFiveHourObservation>();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Forked/archived sessions can repeat an existing event. Only usage metadata is used as the key.
        var seen = new Dictionary<(DateTimeOffset, CodexTokens, CodexTokens?), string>();
        foreach (var folder in new[] { "sessions", "archived_sessions" })
        {
            var directory = Path.Combine(home, folder);
            try
            {
                if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    MaxRecursionDepth = 8,
                };
                foreach (var file in Directory.EnumerateFiles(directory, "rollout-*.jsonl", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    found = true;
                    try
                    {
                        // Enumerate only recent logs, but read their whole sequence for correct cumulative deltas.
                        if (File.GetLastWriteTimeUtc(file) < since.UtcDateTime || !files.Add(Path.GetFileName(file)))
                            continue;
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var reader = new StreamReader(stream);
                        foreach (var (entry, total) in ReadEntries(reader, since, observations, cancellationToken))
                        {
                            var key = (entry.Time, entry.Tokens, total);
                            if (seen.TryAdd(key, file) || seen[key] == file)
                                entries.Add(entry);
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        unreadable++;
                        files.Remove(Path.GetFileName(file));
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                unreadable++;
            }
        }
        return new(found, unreadable, entries, observations.ToArray());
    }

    private static IEnumerable<(CodexUsageEntry Entry, CodexTokens? Total)> ReadEntries(
        TextReader reader, DateTimeOffset since, HashSet<CodexFiveHourObservation> observations,
        CancellationToken cancellationToken)
    {
        string? model = null;
        CodexTokens? previous = null;
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Ignore prompts, messages and file contents; parse only relevant rollout records.
            if (!line.Contains("\"turn_context\"", StringComparison.Ordinal) &&
                !line.Contains("\"session_meta\"", StringComparison.Ordinal) &&
                !line.Contains("\"token_count\"", StringComparison.Ordinal))
                continue;
            var data = TryParse(line);
            if (data is not { } row)
                continue;
            if (row.IsContext)
            {
                model = row.Model;
                continue;
            }
            if (row.Time >= since && row.FiveHour is { } observation)
                observations.Add(observation); // Even when the percentage updates without new tokens.
            if (row.Total is { } total && previous == total)
                continue; // Quota-only updates and duplicate cumulative snapshots.
            var delta = row.Last;
            if (row.Total is { } cumulative)
            {
                if (previous is { } baseline)
                    delta = cumulative.DeltaFrom(baseline) ?? row.Last;
                previous = cumulative;
            }
            if (row.Time >= since && delta is { Total: > 0 } used)
                yield return (new(row.Time, row.Model ?? model, used, row.FiveHour?.Reset), row.Total);
        }
    }

    private sealed record Row(bool IsContext, string? Model, DateTimeOffset Time, CodexTokens? Last, CodexTokens? Total,
        CodexFiveHourObservation? FiveHour = null);

    private static Row? TryParse(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var type = Value(root, "type");
            var payload = Field(root, "payload");
            if (type is "turn_context" or "session_meta")
                return new(true, Value(payload, "model"), default, null, null);
            if (type != "event_msg" || Value(payload, "type") != "token_count" ||
                !DateTimeOffset.TryParse(Value(root, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var timestamp))
                return null;
            var info = Field(payload, "info");
            var last = Tokens(Field(info, "last_token_usage"));
            var total = Tokens(Field(info, "total_token_usage"));
            var observation = FiveHourObservation(Field(payload, "rate_limits"), timestamp);
            return last is null && total is null && observation is null
                ? null : new(false, Value(payload, "model"), timestamp, last, total, observation);
        }
        catch (JsonException)
        {
            return null; // A line may still be in the process of being written.
        }
    }

    private static CodexFiveHourObservation? FiveHourObservation(JsonElement rates, DateTimeOffset time)
    {
        // Only the main Codex bucket and explicit Plus observations qualify.
        // A model-specific 100% or the weekly 100% is not a Plus five-hour exhaustion.
        if (!string.Equals(Value(rates, "plan_type"), "plus", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Value(rates, "limit_id"), "codex", StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var key in new[] { "primary", "secondary" })
        {
            var window = Field(rates, key);
            if (Count(window, "window_minutes") != 300 ||
                Count(window, "resets_at") is not (> 0 and <= 253_402_300_799) ||
                Field(window, "used_percent") is not { ValueKind: JsonValueKind.Number } percent ||
                !percent.TryGetDouble(out var used) || used is < 0 or > 100)
                continue;

            var reset = DateTimeOffset.FromUnixTimeSeconds(Count(window, "resets_at")!.Value);
            if (time >= reset.AddHours(-5) && time < reset)
                return new(time, reset, used);
        }
        return null;
    }

    public static IReadOnlyList<CodexFiveHourSample> FiveHourSamples(CodexUsageScan scan, DateTimeOffset now)
    {
        if (scan.UnreadableFiles > 0)
            return [];

        var result = new List<CodexFiveHourSample>();
        var entries = scan.Entries.Where(e => e.PlusFiveHourReset is not null).ToLookup(e => e.PlusFiveHourReset);
        foreach (var window in scan.FiveHourObservations.Where(o => o.Time <= now).GroupBy(o => o.Reset))
        {
            var exhausted = window.Where(o => o.UsedPercent == 100).MinBy(o => o.Time);
            if (exhausted is null)
                continue;

            var baseline = window.Where(o => o.UsedPercent == 0 && o.Time < exhausted.Time).MaxBy(o => o.Time);
            if (baseline is null || scan.Entries.Any(e => e.Time > baseline.Time &&
                    e.Time <= exhausted.Time && e.PlusFiveHourReset != window.Key))
                continue;

            // Use only records linked to this exact window, and stop at the first official 100%.
            // A report at the 0% timestamp may be the preceding call; leave it out.
            var afterBaseline = entries[window.Key].Where(e => e.Time > baseline.Time);
            var totals = Total(afterBaseline, baseline.Time, exhausted.Time);
            if (totals.Tokens.Total > 0 && totals.UnpricedTokens == 0)
                result.Add(new(exhausted.Time, totals.EstimatedUsd, totals.Tokens.Total));
        }
        return result.OrderByDescending(s => s.ExhaustedAt).ToArray();
    }

    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) ? field : default;

    private static string? Value(JsonElement item, string key) =>
        Field(item, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long? Count(JsonElement item, string key) =>
        Field(item, key) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetInt64(out var n) && n is >= 0 and <= 1_000_000_000_000 ? n : null;

    private static CodexTokens? Tokens(JsonElement usage)
    {
        if (Count(usage, "input_tokens") is not { } input || Count(usage, "output_tokens") is not { } output)
            return null;
        return new(input, Math.Min(input, Count(usage, "cached_input_tokens") ?? 0),
            output, Math.Min(output, Count(usage, "reasoning_output_tokens") ?? 0));
    }

    public static IReadOnlyList<CodexUsagePeriod> Periods(DateTimeOffset now, ChatGptQuotaSnapshot? quota, TimeZoneInfo? zone = null)
    {
        var windows = new[] { quota?.Primary, quota?.Secondary };
        var free = string.Equals(quota?.PlanName, "free", StringComparison.OrdinalIgnoreCase);
        var plus = string.Equals(quota?.PlanName, "plus", StringComparison.OrdinalIgnoreCase);
        var result = new List<CodexUsagePeriod>();
        var tz = zone ?? TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTime(now, tz);
        var month = new DateTime(local.Year, local.Month, 1);
        if (!plus || windows.Any(w => Monthly(w?.WindowSeconds)))
            result.Add(Period("月度", windows.FirstOrDefault(w => Monthly(w?.WindowSeconds)),
                new DateTimeOffset(month, tz.GetUtcOffset(month)), now, "本地本月"));
        if (!free || windows.Any(w => w?.WindowSeconds == 18_000))
            result.Add(Period("5 小时", windows.FirstOrDefault(w => w?.WindowSeconds == 18_000), now.AddHours(-5), now, "最近 5 小时"));
        if (!free || windows.Any(w => w?.WindowSeconds == 604_800))
            result.Add(Period("周度", windows.FirstOrDefault(w => w?.WindowSeconds == 604_800), now.AddDays(-7), now, "最近 7 天"));
        return result;
    }

    private static bool Monthly(long? seconds) =>
        seconds is >= 2_419_200 and <= 2_678_400 && seconds % 86_400 == 0;

    private static CodexUsagePeriod Period(string label, ChatGptQuotaWindow? official, DateTimeOffset fallback,
        DateTimeOffset now, string fallbackLabel)
    {
        if (official is { ResetAtUnixSeconds: > 0 and <= 253_402_300_799, WindowSeconds: > 0 })
        {
            var end = DateTimeOffset.FromUnixTimeSeconds(official.ResetAtUnixSeconds.Value);
            var start = end.AddSeconds(-official.WindowSeconds.Value);
            if (start <= now && now < end)
                return new(label, start, true);
        }
        return new(fallbackLabel, fallback, false);
    }

    public static CodexUsageTotals Total(IEnumerable<CodexUsageEntry> entries, DateTimeOffset start, DateTimeOffset now)
    {
        CodexTokens tokens = default;
        decimal usd = 0;
        long unpriced = 0;
        foreach (var entry in entries)
        {
            if (entry.Time < start || entry.Time > now)
                continue;
            var usage = entry.Tokens;
            tokens += usage;
            var model = entry.Model;
            if (model is not null && model.Length > 11 &&
                DateOnly.TryParseExact(model[^10..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                model[^11] == '-')
                model = model[..^11];
            if (model is not null && Rates.TryGetValue(model, out var rate))
                usd += ((usage.Input - usage.CachedInput) * rate.Input + usage.CachedInput * rate.CachedInput +
                    usage.Output * rate.Output) / 1_000_000m;
            else
                unpriced += usage.Total;
        }
        return new(tokens, usd, unpriced);
    }
}
