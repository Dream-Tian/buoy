using KoiDial.Live;
using KoiDial.Pricing;

namespace KoiDial.QuotaEstimate;

/// <summary>
/// 一个当前厂商额度窗口的展示数据。金额均为 USD（不是 micro-USD）：UsedUsd 是本机在当前实例里的已测花费，
/// CapUsd/LowUsd/HighUsd 是历史窗口投票得到的上限估计；没有证据时 Cap 和 Low 都为 null。
/// AtLeast=true 表示只有下界：CapUsd=null 且 LowUsd 有值。Confidence 为 None 时 LowUsd 也为 null。
/// DeviceCount &gt; 1 表示这一条已由调用方合并了同账号的多台设备花费与观测。
/// </summary>
public sealed record QuotaWindowEstimate(
    string SourceId,
    int WindowMinutes,
    long WindowSeconds,
    double UsedPercent,
    long ResetAtMs,
    string? Plan,
    double UsedUsd,
    int UnpricedRequests,
    double? CapUsd,
    double? LowUsd,
    double? HighUsd,
    EstimateConfidence Confidence,
    int Windows,
    bool AtLeast,
    int DeviceCount = 1);

/// <summary>一个上限类别（来源 × 窗口长度 × 套餐）的估算。</summary>
public sealed record QuotaCapEstimate(
    string SourceId,
    int WindowMinutes,
    string? Plan,
    double? CapUsd,
    double? LowUsd,
    double? HighUsd,
    EstimateConfidence Confidence,
    int Windows,
    bool AtLeast);

/// <summary>
/// Codex 5h / 7d 额度上限（API 等价美元）的单机估算器。只做 QUOTAS 10 的核心子集：
/// 观测 → 实例区间（累计 + 增量段）→ 加权区间投票 → 置信度；不做账号键、远程主机、Claude、持久化。
/// 纯函数、无磁盘写入；observations / responses 由调用方持有并每次传入。
/// </summary>
public sealed class QuotaEstimator
{
    private readonly PriceTable _prices;

    public QuotaEstimator(PriceTable? prices = null)
    {
        _prices = prices ?? PriceTable.Bundled;
    }

    /// <summary>
    /// 给每个当前窗口算 UsedUsd / UnpricedRequests 和 cap 估计。
    /// <paramref name="currentWindows"/> 为空时，自动取每个 (SourceId, WindowMinutes) 最新一条带 reset 的观测作为当前窗。
    /// 传入当前窗口时（例如来自 ChatGptQuotaClient 的实时值）把它的 UsedPercent/ResetAtMs/Plan 原样作为“厂商值”。
    /// </summary>
    public IReadOnlyList<QuotaWindowEstimate> Estimate(
        IReadOnlyList<LiveQuotaObservation> observations,
        IReadOnlyList<LiveResponse> responses,
        long nowMs,
        IReadOnlyList<LiveQuotaObservation>? currentWindows = null)
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(responses);

        var history = FilterHistory(observations, nowMs);
        var ledgers = BuildLedgers(responses, nowMs);
        var classes = BuildClasses(history, ledgers, nowMs);
        var windows = (currentWindows ?? LatestWindows(history))
            .Where(item => item.ResetAtMs is not null && item.WindowMinutes > 0)
            .ToArray();

        var result = new List<QuotaWindowEstimate>(windows.Length);
        foreach (var current in windows)
        {
            var source = NormalizeSource(current.SourceId);
            var queryKey = new ClassKey(source, current.WindowMinutes, NormalizePlan(current.Plan));
            if (!classes.TryGetValue(queryKey, out var classResult) && queryKey.Plan is null)
            {
                // 调用方没给 plan 时，单账号下退回到该窗口最近的一类（同来源、同长度）。
                classResult = classes
                    .Where(pair => pair.Key.Source == source && pair.Key.WindowMinutes == current.WindowMinutes)
                    .OrderByDescending(pair => pair.Value.LastObservedMs)
                    .Select(pair => pair.Value)
                    .FirstOrDefault();
            }

            var resetMs = current.ResetAtMs!.Value;
            var startMs = resetMs - (long)current.WindowMinutes * 60_000L;
            if (!ledgers.TryGetValue(source, out var ledger))
            {
                ledger = SpendLedger.Empty;
            }

            var usedMicro = ledger.CPlus(startMs, nowMs);
            var estimatedCap = classResult?.Cap;
            if (classResult is { Cap.CapUsd: { } capUsd })
            {
                // 当前实例的下界是硬约束：K ≥ 100·C/(p+q)。加权投票在窗口刚用时
                // 可能被旧窗口的上界压过（新窗口 1% 的权重只有 0.05，旧 7d 窗口还能
                // 投 0.46），于是把周限报得比 5h 还小。冲突时只报当前下界，不报
                // 已被它否定的旧 cap；等新窗口的证据足够多，正常投票会接管。
                var currentFloor = classResult.Instances
                    .Where(item => Math.Abs(item.R - resetMs) <= EstimateLimits.InstanceJoinMs)
                    .Select(item => item.Lo / 1_000_000d)
                    .DefaultIfEmpty(0)
                    .Max();
                if (currentFloor > capUsd)
                {
                    estimatedCap = estimatedCap! with
                    {
                        CapUsd = null,
                        LowUsd = currentFloor,
                        HighUsd = null,
                        AtLeast = true
                    };
                }
            }

            result.Add(new QuotaWindowEstimate(
                current.SourceId,
                current.WindowMinutes,
                (long)current.WindowMinutes * 60L,
                current.UsedPercent,
                resetMs,
                current.Plan,
                usedMicro / 1_000_000d,
                ledger.UnpricedPlus(startMs, nowMs),
                estimatedCap?.CapUsd,
                estimatedCap?.LowUsd,
                estimatedCap?.HighUsd,
                estimatedCap?.Confidence ?? EstimateConfidence.None,
                estimatedCap?.Windows ?? 0,
                estimatedCap?.AtLeast ?? false));
        }

        return result;
    }

    private static IReadOnlyList<LiveQuotaObservation> FilterHistory(
        IReadOnlyList<LiveQuotaObservation> observations,
        long nowMs)
    {
        var cutoff = nowMs - EstimateLimits.KeepMs;
        var result = new List<LiveQuotaObservation>();
        foreach (var item in observations)
        {
            if (item.ResetAtMs is null
                || item.WindowMinutes <= 0
                || item.ObservedMs > nowMs
                || item.ObservedMs < cutoff)
            {
                continue;
            }

            if (!double.IsFinite(item.UsedPercent) || item.UsedPercent < 0)
            {
                continue;
            }

            result.Add(item);
        }

        return result;
    }

    /// <summary>每个 (来源, 窗口) 取最新的一条带 reset 的观测。</summary>
    public static IReadOnlyList<LiveQuotaObservation> LatestWindows(IReadOnlyList<LiveQuotaObservation> observations)
    {
        return observations
            .Where(item => item.ResetAtMs is not null)
            .GroupBy(item => (NormalizeSource(item.SourceId), item.WindowMinutes))
            .Select(group => group.OrderByDescending(item => item.ObservedMs).First())
            .ToArray();
    }

    private static Dictionary<ClassKey, ClassResult> BuildClasses(
        IReadOnlyList<LiveQuotaObservation> history,
        Dictionary<string, SpendLedger> ledgers,
        long nowMs)
    {
        var result = new Dictionary<ClassKey, ClassResult>();
        foreach (var group in history.GroupBy(item =>
                     new ClassKey(NormalizeSource(item.SourceId), item.WindowMinutes, NormalizePlan(item.Plan))))
        {
            var items = group.ToArray();
            var q = items.Min(item => ResolutionOf(item.UsedPercent));
            if (!ledgers.TryGetValue(group.Key.Source, out var ledger))
            {
                ledger = SpendLedger.Empty;
            }

            var intervals = BuildInstances(items, ledger, nowMs, group.Key.WindowMinutes, q);
            var cap = CapVote.Estimate(intervals, nowMs, CapVote.HalfLifeMs(group.Key.WindowMinutes));
            result[group.Key] = new ClassResult(
                CapEstimateToUsd(group.Key, cap),
                items.Max(item => item.ObservedMs),
                intervals);
        }

        return result;
    }

    private static QuotaCapEstimate CapEstimateToUsd(ClassKey key, CapEstimate estimate)
    {
        var capUsd = estimate.Cap / 1_000_000d;
        var lowUsd = estimate.Low / 1_000_000d;
        var highUsd = estimate.High / 1_000_000d;
        return new QuotaCapEstimate(
            key.Source,
            key.WindowMinutes,
            key.Plan,
            capUsd,
            lowUsd,
            highUsd,
            estimate.Confidence,
            estimate.Windows,
            estimate.Confidence != EstimateConfidence.None && capUsd is null && lowUsd is not null);
    }

    // ------------------------------------------------------------------
    // 实例区间（QUOTAS 10.4–10.5 的累计段 + 增量段）
    // ------------------------------------------------------------------

    private static List<InstanceInterval> BuildInstances(
        IReadOnlyList<LiveQuotaObservation> observations,
        SpendLedger ledger,
        long nowMs,
        int windowMinutes,
        double q)
    {
        var windowMs = windowMinutes * 60_000L;
        var sorted = observations
            .OrderBy(item => item.ResetAtMs!.Value)
            .ThenBy(item => item.ObservedMs)
            .ToArray();
        var result = new List<InstanceInterval>();

        for (var index = 0; index < sorted.Length;)
        {
            var firstReset = sorted[index].ResetAtMs!.Value;
            var end = index + 1;
            while (end < sorted.Length
                   && sorted[end].ResetAtMs!.Value - firstReset <= EstimateLimits.InstanceJoinMs)
            {
                end++;
            }

            var group = sorted[index..end];
            index = end;
            var rMin = group.Min(item => item.ResetAtMs!.Value);
            var rMax = group.Max(item => item.ResetAtMs!.Value);
            var sLo = rMax - windowMs;
            var sPlus = rMin - windowMs;
            if (windowMinutes == 300 && rMin % EstimateLimits.Hour == 0)
            {
                sPlus -= EstimateLimits.HourRoundedSlackMs;
            }

            var valid = group
                .Where(item => item.ObservedMs >= sPlus - EstimateLimits.Minute
                               && item.ObservedMs <= rMax + EstimateLimits.Minute)
                .OrderBy(item => item.ObservedMs)
                .ToArray();
            if (valid.Length == 0)
            {
                continue;
            }

            var runs = BuildRuns(valid);
            if (runs.Count == 0)
            {
                continue;
            }

            var cumulativeLow = new List<double>();
            var cumulativeHigh = new List<double>();
            foreach (var run in runs)
            {
                if (run.P <= 0)
                {
                    continue;
                }

                if (run.P < 100)
                {
                    var spend = ledger.CMinus(sLo, run.T2 - EstimateLimits.LagMs);
                    cumulativeLow.Add(100d * spend / (run.P + q));
                }

                var pForHigh = Math.Min(run.P, 100d);
                cumulativeHigh.Add(pForHigh - q > 0
                    ? 100d * ledger.CPlus(sPlus, run.T1 + EstimateLimits.LagMs) / (pForHigh - q)
                    : double.PositiveInfinity);
            }

            var incrementLow = new List<double>();
            var incrementHigh = new List<double>();
            var anchors = BuildAnchors(runs, q);
            var pairs = new List<(Run A, Run B)>();
            for (var a = 0; a < anchors.Count; a++)
            {
                for (var b = a + 1; b < anchors.Count; b++)
                {
                    pairs.Add((anchors[a], anchors[b]));
                }
            }

            foreach (var (a, b) in pairs
                         .OrderByDescending(pair => pair.B.P - pair.A.P)
                         .ThenBy(pair => pair.A.T1)
                         .ThenBy(pair => pair.B.T1)
                         .Take(32))
            {
                var delta = b.P - a.P;
                var q2 = q + q;
                if (delta <= 0)
                {
                    continue;
                }

                var lowNumerator = ledger.CMinus(sLo, b.T2 - EstimateLimits.LagMs)
                                   - ledger.CPlus(sLo, a.T1 + EstimateLimits.LagMs);
                if (lowNumerator > 0)
                {
                    incrementLow.Add(100d * lowNumerator / (delta + q2));
                }

                var highNumerator = ledger.CPlus(sPlus, b.T1 + EstimateLimits.LagMs)
                                    - ledger.CMinus(sPlus, a.T2 - EstimateLimits.LagMs);
                if (delta - q2 > 0)
                {
                    if (highNumerator >= 0)
                    {
                        incrementHigh.Add(100d * highNumerator / (delta - q2));
                    }
                }
                else
                {
                    incrementHigh.Add(double.PositiveInfinity);
                }
            }

            var useIncrementsOnly = incrementLow.Count > 0 && cumulativeLow.Count > 0
                && cumulativeLow.Max() > incrementHigh.Where(double.IsFinite).DefaultIfEmpty(double.PositiveInfinity).Min();
            var lowerBounds = useIncrementsOnly
                ? incrementLow.ToArray()
                : cumulativeLow.Concat(incrementLow).ToArray();
            var upperBounds = useIncrementsOnly
                ? incrementHigh.ToArray()
                : cumulativeHigh.Concat(incrementHigh).ToArray();
            if (lowerBounds.Length == 0)
            {
                continue;
            }

            var lo = lowerBounds.Max();
            if (!double.IsFinite(lo) || lo <= 0)
            {
                continue;
            }

            var hi = upperBounds.Where(value => double.IsFinite(value) && value >= lo)
                .DefaultIfEmpty(double.PositiveInfinity).Min();
            result.Add(new InstanceInterval(
                rMax,
                lo,
                hi,
                valid.Max(item => item.UsedPercent),
                valid.Max(item => item.ObservedMs)));
        }

        return result;
    }

    private static List<Run> BuildRuns(IReadOnlyList<LiveQuotaObservation> observations)
    {
        var runs = new List<Run>();
        foreach (var item in observations)
        {
            if (runs.Count > 0 && Math.Abs(runs[^1].P - item.UsedPercent) <= 1e-9)
            {
                runs[^1].T2 = item.ObservedMs;
            }
            else
            {
                runs.Add(new Run(item.UsedPercent, item.ObservedMs));
            }
        }

        return runs;
    }

    private static List<Run> BuildAnchors(List<Run> runs, double q)
    {
        var anchors = new List<Run>();
        var step = Math.Max(3d * q, EstimateLimits.IncrementStep);
        foreach (var run in runs)
        {
            if (run.P <= 0)
            {
                continue;
            }

            if (anchors.Count == 0 || run.P >= anchors[^1].P + step - 1e-9)
            {
                anchors.Add(run);
            }
        }

        return anchors;
    }

    private sealed class Run
    {
        public Run(double p, long t1)
        {
            P = p;
            T1 = t1;
            T2 = t1;
        }

        public double P { get; }
        public long T1 { get; }
        public long T2 { get; set; }
    }

    /// <summary>百分比分辨率的近似：整数 → 1，一位小数 → 0.1，否则 0.01（输入已是 double，原始文本精度不可得）。</summary>
    private static double ResolutionOf(double usedPercent)
    {
        if (Math.Abs(usedPercent - Math.Round(usedPercent)) <= 1e-9)
        {
            return 1d;
        }

        return Math.Abs(usedPercent * 10d - Math.Round(usedPercent * 10d)) <= 1e-9 ? 0.1d : 0.01d;
    }

    private static string NormalizeSource(string sourceId) =>
        string.IsNullOrWhiteSpace(sourceId) ? string.Empty : sourceId.Trim().ToLowerInvariant();

    private static string? NormalizePlan(string? plan) =>
        string.IsNullOrWhiteSpace(plan) ? null : plan.Trim().ToLowerInvariant();

    private readonly record struct ClassKey(string Source, int WindowMinutes, string? Plan);

    private sealed record ClassResult(
        QuotaCapEstimate Cap,
        long LastObservedMs,
        IReadOnlyList<InstanceInterval> Instances);

    // ------------------------------------------------------------------
    // 分钟桶 spend（micro-USD）；C⁻ = 完整落在区间内的分钟，C⁺ = 与区间相交的分钟。
    // ------------------------------------------------------------------

    private Dictionary<string, SpendLedger> BuildLedgers(IReadOnlyList<LiveResponse> responses, long nowMs)
    {
        var buckets = new Dictionary<string, SortedDictionary<long, Bucket>>(StringComparer.OrdinalIgnoreCase);
        foreach (var response in responses)
        {
            if (response.EndMs > nowMs)
            {
                continue;
            }

            var source = NormalizeSource(response.SourceId);
            if (!buckets.TryGetValue(source, out var sourceBuckets))
            {
                sourceBuckets = new SortedDictionary<long, Bucket>();
                buckets[source] = sourceBuckets;
            }

            var minuteStart = FloorMinute(response.EndMs);
            if (!sourceBuckets.TryGetValue(minuteStart, out var bucket))
            {
                bucket = new Bucket();
                sourceBuckets[minuteStart] = bucket;
            }

            var cost = _prices.CostMicroUsd(response);
            if (cost is { } micro)
            {
                bucket.CostMicroUsd += micro;
            }
            else
            {
                bucket.UnpricedRequests++;
            }
        }

        return buckets.ToDictionary(
            pair => pair.Key,
            pair => new SpendLedger(pair.Value),
            StringComparer.OrdinalIgnoreCase);
    }

    private static long FloorMinute(long ms) => ms >= 0 ? ms / 60_000 * 60_000 : (ms - 59_999) / 60_000 * 60_000;

    private sealed class Bucket
    {
        public double CostMicroUsd;
        public int UnpricedRequests;
    }

    private sealed class SpendLedger
    {
        public static readonly SpendLedger Empty = new([]);

        private readonly long[] _starts;
        private readonly double[] _costPrefix;
        private readonly int[] _unpricedPrefix;

        public SpendLedger(SortedDictionary<long, Bucket> buckets)
        {
            _starts = buckets.Keys.ToArray();
            _costPrefix = new double[_starts.Length + 1];
            _unpricedPrefix = new int[_starts.Length + 1];
            var index = 0;
            foreach (var bucket in buckets.Values)
            {
                _costPrefix[index + 1] = _costPrefix[index] + bucket.CostMicroUsd;
                _unpricedPrefix[index + 1] = _unpricedPrefix[index] + bucket.UnpricedRequests;
                index++;
            }
        }

        public double CMinus(long a, long b)
        {
            if (b <= a)
            {
                return 0;
            }

            var first = LowerBound(a);
            var last = UpperBound(b - 60_000);
            return last > first ? _costPrefix[last] - _costPrefix[first] : 0;
        }

        public double CPlus(long a, long b)
        {
            if (b <= a)
            {
                return 0;
            }

            var first = UpperBound(a - 60_000);
            var last = LowerBound(b);
            return last > first ? _costPrefix[last] - _costPrefix[first] : 0;
        }

        public int UnpricedPlus(long a, long b)
        {
            if (b <= a)
            {
                return 0;
            }

            var first = UpperBound(a - 60_000);
            var last = LowerBound(b);
            return last > first ? _unpricedPrefix[last] - _unpricedPrefix[first] : 0;
        }

        private int LowerBound(long value)
        {
            var low = 0;
            var high = _starts.Length;
            while (low < high)
            {
                var mid = (low + high) >> 1;
                if (_starts[mid] < value) low = mid + 1;
                else high = mid;
            }

            return low;
        }

        private int UpperBound(long value)
        {
            var low = 0;
            var high = _starts.Length;
            while (low < high)
            {
                var mid = (low + high) >> 1;
                if (value < _starts[mid]) high = mid;
                else low = mid + 1;
            }

            return low;
        }
    }
}
