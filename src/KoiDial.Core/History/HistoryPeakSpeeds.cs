using System.Globalization;
using System.Text.Json.Serialization;
using KoiDial.Live;

namespace KoiDial.History;

/// <summary>可同步的峰值作用域：供应商、跨来源模型、单来源内模型。</summary>
public static class HistoryPeakScopes
{
    public const string Provider = "provider";
    public const string Model = "model";
    public const string SourceModel = "source_model";
}

/// <summary>
/// 某台设备某个本地日内，一组请求的实测峰值速度（tok/s，未四舍五入）。
/// 只保存日期、分组标识和速度，不包含请求键、会话、文件路径或任何文本。
/// </summary>
public sealed record HistoryPeakSpeedSample(
    [property: JsonPropertyName("day")] string Day,
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("source")] string SourceId,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("speed")] double Speed);

/// <summary>历史表可显示的本机或跨设备实测峰值速度（tok/s），未四舍五入。</summary>
public sealed record HistoryPeakSpeeds(
    IReadOnlyDictionary<string, double> ProviderPeaks,
    IReadOnlyDictionary<string, double> ModelPeaks)
{
    public static HistoryPeakSpeeds Empty { get; } = new(
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));

    /// <summary>多设备或多个来源的峰值取最大，不相加，因为不同设备的请求并不共享同一个输出窗口。</summary>
    public static HistoryPeakSpeeds Combine(HistoryPeakSpeeds left, HistoryPeakSpeeds right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var providers = new Dictionary<string, double>(left.ProviderPeaks, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in right.ProviderPeaks)
        {
            if (!providers.TryGetValue(pair.Key, out var current) || pair.Value > current) providers[pair.Key] = pair.Value;
        }

        var models = new Dictionary<string, double>(left.ModelPeaks, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in right.ModelPeaks)
        {
            if (!models.TryGetValue(pair.Key, out var current) || pair.Value > current) models[pair.Key] = pair.Value;
        }

        return new HistoryPeakSpeeds(providers, models);
    }
}

public static class HistoryPeakSpeedData
{
    /// <summary>校验并规范化同步快照里的峰值；非法项丢弃，重复分组取最高值。没有有效项时返回 null。</summary>
    public static IReadOnlyList<HistoryPeakSpeedSample>? Normalize(IReadOnlyList<HistoryPeakSpeedSample>? samples)
    {
        if (samples is null || samples.Count == 0) return null;
        var unique = new Dictionary<(string Day, string Scope, string Source, string Model), double>();
        foreach (var sample in samples)
        {
            if (sample is null || !DailyUsageTime.TryParseDay(sample.Day, out var parsedDay)
                || !double.IsFinite(sample.Speed) || sample.Speed <= 0) continue;
            var scope = (sample.Scope ?? string.Empty).Trim().ToLowerInvariant();
            if (scope is not (HistoryPeakScopes.Provider or HistoryPeakScopes.Model or HistoryPeakScopes.SourceModel))
            {
                continue;
            }

            var source = scope == HistoryPeakScopes.Model
                ? string.Empty
                : (sample.SourceId ?? string.Empty).Trim().ToLowerInvariant();
            var model = scope == HistoryPeakScopes.Provider
                ? string.Empty
                : DailyUsageReports.NormalizeModelName(sample.Model);
            var day = parsedDay.ToString(DailyUsageTime.DayFormat, CultureInfo.InvariantCulture);
            var key = (day, scope, source, model);
            if (!unique.TryGetValue(key, out var current) || sample.Speed > current) unique[key] = sample.Speed;
        }

        if (unique.Count == 0) return null;
        return Array.AsReadOnly(unique
            .OrderBy(pair => pair.Key.Day, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Scope, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Source, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Model, StringComparer.Ordinal)
            .Select(pair => new HistoryPeakSpeedSample(pair.Key.Day, pair.Key.Scope, pair.Key.Source,
                pair.Key.Model, pair.Value))
            .ToArray());
    }
}

/// <summary>
/// 按主界面相同的 3 秒实测滑窗，从本机保留的逐条 <see cref="LiveResponse"/> 计算每日峰值。
/// 设备同步只携带计算后的分组峰值；本机原始日志不离开设备。
/// </summary>
public static class HistoryPeakSpeedReader
{
    /// <summary>把一台设备的每日峰值按日期、来源筛选后，取范围内各组的最高值。</summary>
    public static HistoryPeakSpeeds Resolve(
        IReadOnlyList<HistoryPeakSpeedSample>? samples,
        DateOnly from,
        DateOnly toInclusive,
        string? sourceId = null)
    {
        if (samples is null || samples.Count == 0 || toInclusive < from) return HistoryPeakSpeeds.Empty;
        var filter = NormalizeSourceFilter(sourceId);
        var providers = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var sample in samples)
        {
            if (!DailyUsageTime.TryParseDay(sample.Day, out var day) || day < from || day > toInclusive
                || !double.IsFinite(sample.Speed) || sample.Speed <= 0) continue;
            if (sample.Scope == HistoryPeakScopes.Provider)
            {
                if (filter is not null && !string.Equals(sample.SourceId, filter, StringComparison.OrdinalIgnoreCase)) continue;
                KeepMax(providers, sample.SourceId, sample.Speed);
            }
            else if (sample.Scope == HistoryPeakScopes.Model && filter is null)
            {
                KeepMax(models, sample.Model, sample.Speed);
            }
            else if (sample.Scope == HistoryPeakScopes.SourceModel && filter is not null
                     && string.Equals(sample.SourceId, filter, StringComparison.OrdinalIgnoreCase))
            {
                KeepMax(models, sample.Model, sample.Speed);
            }
        }

        return new HistoryPeakSpeeds(providers, models);
    }

    /// <summary>按主界面同口径计算本机范围内各供应商、模型的最高实测峰值。</summary>
    public static HistoryPeakSpeeds Compute(
        IReadOnlyList<LiveResponse> responses,
        DateOnly from,
        DateOnly toInclusive,
        string? sourceId = null)
    {
        ArgumentNullException.ThrowIfNull(responses);
        if (toInclusive < from) return HistoryPeakSpeeds.Empty;
        return Resolve(ComputeDaily(responses, from, toInclusive), from, toInclusive, sourceId);
    }

    /// <summary>
    /// 计算设备范围内每日三种分组的实测峰值，用于写入同步快照。模型作用域同时保留跨来源并发
    /// （source=全部时使用）与单来源内并发（按来源筛选时使用），不能拿两者互相替代。
    /// </summary>
    public static IReadOnlyList<HistoryPeakSpeedSample> ComputeDaily(
        IReadOnlyList<LiveResponse> responses,
        DateOnly from,
        DateOnly toInclusive)
    {
        ArgumentNullException.ThrowIfNull(responses);
        if (toInclusive < from) return [];
        var dayStarts = new Dictionary<DateOnly, long>();
        var providers = new Dictionary<(DateOnly Day, string Source), PeakTracker>();
        var models = new Dictionary<(DateOnly Day, string Model), PeakTracker>();
        var sourceModels = new Dictionary<(DateOnly Day, string Source, string Model), PeakTracker>();
        foreach (var response in responses)
        {
            if (response is null || !response.Final || response.OutputTokens <= 0
                || !DailyUsageTime.TryLocalDay(response.EndMs, out var day)
                || day < from || day > toInclusive
                || !LiveSpeedEngine.TryGetSpeedInterval(response, out _, out _))
            {
                continue;
            }

            if (!dayStarts.TryGetValue(day, out var dayStart))
            {
                dayStart = LocalDayStartMs(day);
                dayStarts[day] = dayStart;
            }

            var source = (response.SourceId ?? string.Empty).Trim().ToLowerInvariant();
            var model = DailyUsageReports.NormalizeModelName(response.Model);
            Add(providers, (day, source), response, dayStart);
            Add(models, (day, model), response, dayStart);
            Add(sourceModels, (day, source, model), response, dayStart);
        }

        var samples = new List<HistoryPeakSpeedSample>();
        foreach (var pair in providers)
        {
            if (pair.Value.Peak is { } peak)
                samples.Add(Sample(pair.Key.Day, HistoryPeakScopes.Provider, pair.Key.Source, string.Empty, peak));
        }

        foreach (var pair in models)
        {
            if (pair.Value.Peak is { } peak)
                samples.Add(Sample(pair.Key.Day, HistoryPeakScopes.Model, string.Empty, pair.Key.Model, peak));
        }

        foreach (var pair in sourceModels)
        {
            if (pair.Value.Peak is { } peak)
                samples.Add(Sample(pair.Key.Day, HistoryPeakScopes.SourceModel, pair.Key.Source, pair.Key.Model, peak));
        }

        samples.Sort((left, right) =>
        {
            var compared = string.CompareOrdinal(left.Day, right.Day);
            if (compared != 0) return compared;
            compared = string.CompareOrdinal(left.Scope, right.Scope);
            if (compared != 0) return compared;
            compared = string.CompareOrdinal(left.SourceId, right.SourceId);
            return compared != 0 ? compared : string.CompareOrdinal(left.Model, right.Model);
        });
        return samples;
    }

    private static HistoryPeakSpeedSample Sample(DateOnly day, string scope, string source, string model, double speed) =>
        new(day.ToString(DailyUsageTime.DayFormat, CultureInfo.InvariantCulture), scope, source, model, speed);

    private static string? NormalizeSourceFilter(string? sourceId) =>
        string.IsNullOrWhiteSpace(sourceId)
        || string.Equals(sourceId.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : sourceId.Trim();

    private static void KeepMax(Dictionary<string, double> target, string key, double value)
    {
        if (!target.TryGetValue(key, out var current) || value > current) target[key] = value;
    }

    private static void Add<TKey>(Dictionary<TKey, PeakTracker> groups, TKey key, LiveResponse response, long dayStart)
        where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var tracker))
        {
            tracker = new PeakTracker();
            groups.Add(key, tracker);
        }

        tracker.Add(response, dayStart);
    }

    private static long LocalDayStartMs(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeMilliseconds();
    }

    /// <summary>与 LiveSpeedEngine.DayStats 相同的分段线性滑窗，只保留峰值计算。</summary>
    private sealed class PeakTracker
    {
        private readonly Dictionary<long, double> _slopeChanges = new();
        private long _lastEnd = long.MinValue;

        public void Add(LiveResponse response, long dayStart)
        {
            if (!LiveSpeedEngine.TryGetSpeedInterval(response, out var start, out var duration)) return;
            var output = Math.Max(0, response.OutputTokens);
            if (output == 0) return;

            _lastEnd = Math.Max(_lastEnd, response.EndMs);
            var rate = (double)output / duration;
            start = Math.Max(start, dayStart);
            Change(start, rate);
            Change(response.EndMs, -rate);
            Change(start + LiveSpeedEngine.WindowMs, -rate);
            Change(response.EndMs + LiveSpeedEngine.WindowMs, rate);
        }

        private void Change(long at, double delta) =>
            _slopeChanges[at] = _slopeChanges.GetValueOrDefault(at) + delta;

        public double? Peak
        {
            get
            {
                double slope = 0, tokens = 0, best = 0;
                long previous = 0;
                long? peakAt = null;
                foreach (var (time, delta) in _slopeChanges.OrderBy(item => item.Key))
                {
                    if (time > _lastEnd) break;
                    tokens += slope * (time - previous);
                    if (tokens > best + 1e-9)
                    {
                        best = tokens;
                        peakAt = time;
                    }

                    slope += delta;
                    if (Math.Abs(slope) < 1e-12) slope = 0;
                    previous = time;
                }

                return peakAt.HasValue ? best * 1000 / LiveSpeedEngine.WindowMs : null;
            }
        }
    }
}
