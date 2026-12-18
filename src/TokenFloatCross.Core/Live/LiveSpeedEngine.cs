namespace Buoy.Live;

/// <summary>
/// Buoy 的实时速度引擎（参考 Agent Speed METRICS 3.3 / 6.2 / 6.3 / 6.5 / 6.6 的 Buoy 子集）。
/// 只做纯计算，不读文件、不依赖 UI；调用方每次显式传 nowMs / todayStartMs。
/// </summary>
/// <remarks>
/// 线程约定：一个实例不应被多个线程同时调用 <see cref="Compute"/> 或 <see cref="Reset"/>。
/// 类内只保留「今日运行期观察到的 live 峰值」；其余都从传入的快照重算，因此重放同一输入是确定性的。
/// </remarks>
public sealed class LiveSpeedEngine
{
    public const long WindowMs = 3_000;
    public const int HistorySeconds = 300;
    public const long RecentWindowMs = 10 * 60_000;
    public const long FallbackWindowMs = 30 * 60_000;
    public const long StaleMs = 300_000;
    public const long MaxIntervalMs = 15 * 60_000;
    public const long MinDurationMs = 500;
    public const int RecentCount = 3;
    public const int FallbackCount = 10;

    private static readonly string[] SourceIds = LiveSources.All.ToArray();
    private static readonly Dictionary<string, int> SourceIndexById =
        SourceIds.Select((id, index) => (id, index)).ToDictionary(pair => pair.id, pair => pair.index, StringComparer.Ordinal);
    private static readonly int SourceCount = SourceIds.Length;

    private long _peakDayStartMs = long.MinValue;
    private double? _livePeakOutput;
    private long? _livePeakAtMs;
    private readonly double?[] _sourceLivePeakOutput = new double?[SourceCount];
    private readonly long?[] _sourceLivePeakAtMs = new long?[SourceCount];

    /// <summary>丢掉运行期的今日峰值（切换日界线时也会自动重置）。</summary>
    public void Reset()
    {
        _peakDayStartMs = long.MinValue;
        _livePeakOutput = null;
        _livePeakAtMs = null;
        Array.Clear(_sourceLivePeakOutput);
        Array.Clear(_sourceLivePeakAtMs);
    }

    /// <summary>
    /// 根据当前的响应快照与 agent 状态算出一帧。传入的列表可为任意顺序；同 Key 重复项只取第一个。
    /// </summary>
    public LiveSpeedFrame Compute(
        IReadOnlyList<LiveResponse> responses,
        IReadOnlyList<LiveAgent> agents,
        long nowMs,
        long todayStartMs)
    {
        ArgumentNullException.ThrowIfNull(responses);
        ArgumentNullException.ThrowIfNull(agents);

        if (_peakDayStartMs != todayStartMs)
        {
            Reset();
            _peakDayStartMs = todayStartMs;
        }

        // 1) 去重并按时间过滤：Key 先到先得；已结束时间晚于 nowMs 的响应本轮还不算。
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var eligible = new List<LiveResponse>(responses.Count);
        foreach (var response in responses)
        {
            if (string.IsNullOrEmpty(response.Key) || !seenKeys.Add(response.Key))
            {
                continue;
            }

            if (response.EndMs > nowMs)
            {
                continue;
            }

            eligible.Add(response);
        }

        var latestEndByAgent = new Dictionary<string, long>(StringComparer.Ordinal);
        var todayResponses = new List<LiveResponse>();
        foreach (var response in eligible)
        {
            if (response.EndMs >= todayStartMs)
            {
                todayResponses.Add(response);
            }

            if (!latestEndByAgent.TryGetValue(response.AgentId, out var latest) || response.EndMs > latest)
            {
                latestEndByAgent[response.AgentId] = response.EndMs;
            }
        }

        // 2) 有效区间与 measured / unfinalized 分类。
        var measured = new List<SpeedSample>();
        var unmeasured = new List<SpeedSample>();
        foreach (var response in eligible)
        {
            if (!TryGetSpeedInterval(response, out var effectiveStartMs, out var durationMs))
            {
                continue;
            }

            var sample = new SpeedSample(response, effectiveStartMs, durationMs);
            if (response.Final)
            {
                measured.Add(sample);
            }
            else
            {
                unmeasured.Add(sample);
            }
        }

        // 新的在前；同 EndMs 按 Key 排序，保证“最近 N 条”的选取稳定。
        measured.Sort(static (a, b) =>
        {
            var byEnd = b.Response.EndMs.CompareTo(a.Response.EndMs);
            return byEnd != 0 ? byEnd : string.CompareOrdinal(a.Response.Key, b.Response.Key);
        });

        // 3) 近期参考速度：先每 agent 近 10 分钟最多 3 条；再用同模型/同来源回退。
        var recentByAgent = BuildRecentSpeeds(measured, nowMs);

        // 4) 3 秒窗口的实测贡献 + 历史桶（总、各来源）。
        var windowStart = nowMs - WindowMs;
        var windowSeconds = WindowMs / 1000.0;
        var lastSecond = FloorDiv(nowMs, 1000);
        var firstSecond = lastSecond - HistorySeconds + 1;
        var bucketStartMs = firstSecond * 1000;

        var measuredBuckets = new double[HistorySeconds];
        var estimatedBuckets = new double[HistorySeconds];
        var sourceMeasuredBuckets = CreateSourceArrays();
        var sourceEstimatedBuckets = CreateSourceArrays();

        double measuredTokens = 0;
        double estimatedTokens = 0;
        var sourceMeasuredTokens = new double[SourceCount];
        var sourceEstimatedTokens = new double[SourceCount];

        foreach (var sample in measured)
        {
            var overlap = Overlap(windowStart, nowMs, sample.EffectiveStartMs, sample.EffectiveEndMs);
            var sourceIndex = SourceIndex(sample.Response.SourceId);
            if (overlap > 0)
            {
                var output = NonNegative(sample.Response.OutputTokens);
                var share = (double)overlap / sample.DurationMs;
                var tokens = output * share;
                measuredTokens += tokens;
                if (sourceIndex >= 0)
                {
                    sourceMeasuredTokens[sourceIndex] += tokens;
                }
            }

            AddIntervalToBuckets(
                sample.Response.OutputTokens,
                sample.EffectiveStartMs,
                sample.EffectiveEndMs,
                sample.DurationMs,
                firstSecond,
                lastSecond,
                measuredBuckets,
                sourceIndex >= 0 ? sourceMeasuredBuckets[sourceIndex] : null);
        }

        var estimates = new List<EstimateRange>();

        // 未收尾但有有效区间的 usage：时间是真的，token 数不是最终值，按参考速度估计（参考 6.3）。
        foreach (var sample in unmeasured)
        {
            var reference = LookupReferenceSpeed(sample.Response.AgentId, sample.Response.Model, sample.Response.SourceId,
                recentByAgent, measured, nowMs);
            if (reference is not { } speed)
            {
                continue;
            }

            var overlap = Overlap(windowStart, nowMs, sample.EffectiveStartMs, sample.EffectiveEndMs);
            if (overlap <= 0)
            {
                continue;
            }

            var tokens = speed * overlap / 1000.0;
            estimatedTokens += tokens;
            var sourceIndex = SourceIndex(sample.Response.SourceId);
            if (sourceIndex >= 0)
            {
                sourceEstimatedTokens[sourceIndex] += tokens;
            }

            estimates.Add(new EstimateRange(sample.EffectiveStartMs, sample.EffectiveEndMs, speed, sample.Response.SourceId));
        }

        // 5) 正在生成中的 agent：用近期实测/回退速度估算，并从「自身最近 endMs」之后开始，
        //    避免与该 agent 仍在流式写入的回应重复计数（参考 6.3）。
        var seenAgents = new HashSet<string>(StringComparer.Ordinal);
        int generating = 0;
        int tools = 0;
        var generatingBySource = new int[SourceCount];
        var toolsBySource = new int[SourceCount];
        foreach (var agent in agents)
        {
            if (!seenAgents.Add(agent.Id))
            {
                continue;
            }

            var effectivePhase = agent.EffectivePhase(nowMs);
            if (effectivePhase == LiveAgentPhase.Idle)
            {
                continue;
            }

            var sourceIndex = SourceIndex(agent.SourceId);
            if (effectivePhase == LiveAgentPhase.Tools)
            {
                tools++;
                if (sourceIndex >= 0)
                {
                    toolsBySource[sourceIndex]++;
                }

                continue;
            }

            generating++;
            if (sourceIndex >= 0)
            {
                generatingBySource[sourceIndex]++;
            }

            if (agent.InFlightStartMs is not { } inFlightStartMs || agent.LastLineMs is not { } lastLineMs
                || nowMs - lastLineMs > StaleMs)
            {
                continue;
            }

            var reference = LookupReferenceSpeed(agent.Id, agent.Model, agent.SourceId, recentByAgent, measured, nowMs);
            if (reference is not { } speed)
            {
                continue;
            }

            var estimateStart = inFlightStartMs;
            if (latestEndByAgent.TryGetValue(agent.Id, out var latestEnd) && latestEnd > estimateStart)
            {
                estimateStart = latestEnd;
            }

            if (estimateStart > nowMs)
            {
                continue;
            }

            var overlap = Overlap(windowStart, nowMs, estimateStart, nowMs);
            if (overlap > 0)
            {
                var tokens = speed * overlap / 1000.0;
                estimatedTokens += tokens;
                if (sourceIndex >= 0)
                {
                    sourceEstimatedTokens[sourceIndex] += tokens;
                }
            }

            estimates.Add(new EstimateRange(estimateStart, nowMs, speed, agent.SourceId));
        }

        // 估算段摊入历史桶（总与来源）；以估算起点到 now 的区间为准。
        foreach (var estimate in estimates)
        {
            var sourceIndex = SourceIndex(estimate.SourceId);
            AddEstimateToBuckets(
                estimate,
                firstSecond,
                lastSecond,
                estimatedBuckets,
                sourceIndex >= 0 ? sourceEstimatedBuckets[sourceIndex] : null);
        }

        var totalTokens = measuredTokens + estimatedTokens;
        var outputSpeed = totalTokens / windowSeconds;
        var estimatedShare = totalTokens > 0 ? estimatedTokens / totalTokens : 0;

        var sourceFrames = new List<LiveSourceFrame>(SourceIds.Length);
        for (var i = 0; i < SourceIds.Length; i++)
        {
            var sourceTotal = sourceMeasuredTokens[i] + sourceEstimatedTokens[i];
            var sourceSpeed = sourceTotal / windowSeconds;
            var sourceShare = sourceTotal > 0 ? sourceEstimatedTokens[i] / sourceTotal : 0;
            sourceFrames.Add(BuildSourceFrame(i, sourceSpeed, sourceShare, todayResponses, measured, firstSecond, lastSecond,
                sourceMeasuredBuckets[i], sourceEstimatedBuckets[i], generatingBySource[i], toolsBySource[i], nowMs));
        }

        // 6) 今日汇总（按来源与总体）：所有响应（包括无效区间、未收尾）都计入用量和请求数。
        long outputToday = 0, inputToday = 0, requestsToday = 0;
        var sourceOutputToday = new long[SourceCount];
        var sourceInputToday = new long[SourceCount];
        var sourceRequestsToday = new long[SourceCount];
        foreach (var response in todayResponses)
        {
            var output = NonNegative(response.OutputTokens);
            var input = NonNegative(response.InputTokens);
            outputToday += output;
            inputToday += input;
            requestsToday++;
            var sourceIndex = SourceIndex(response.SourceId);
            if (sourceIndex >= 0)
            {
                sourceOutputToday[sourceIndex] += output;
                sourceInputToday[sourceIndex] += input;
                sourceRequestsToday[sourceIndex]++;
            }
        }

        // measured 的今日平均与逐秒桶峰值（只统计今天结束的实测回应）。
        var measuredToday = measured.Where(s => s.Response.EndMs >= todayStartMs).ToList();
        var averageToday = measuredToday.Count > 0
            ? measuredToday.Sum(s => (double)NonNegative(s.Response.OutputTokens))
              / measuredToday.Sum(s => s.DurationMs / 1000.0)
            : (double?)null;

        var dayFirstSecond = FloorDiv(todayStartMs, 1000);
        var dayLength = lastSecond >= dayFirstSecond ? checked((int)(lastSecond - dayFirstSecond + 1)) : 0;
        var dayBuckets = ComputeDayPeaksRaw(measuredToday, dayFirstSecond, dayLength);
        var totalMeasuredPeak = ComputeDayPeak(dayBuckets.Total, dayFirstSecond);
        var sourceMeasuredPeaks = new (double Peak, long? At)[SourceCount];
        if (dayLength > 0)
        {
            for (var i = 0; i < SourceCount; i++)
            {
                sourceMeasuredPeaks[i] = ComputeDayPeak(dayBuckets.Sources[i], dayFirstSecond);
            }
        }

        // 7) 观察到的 live 峰值（运行期才有，重启后从实测桶里取）。用它补足「3 秒窗口之前看不到的今日峰值」。
        if (outputSpeed > 0 && (_livePeakOutput is null || outputSpeed > _livePeakOutput.Value))
        {
            _livePeakOutput = outputSpeed;
            _livePeakAtMs = nowMs;
        }

        for (var i = 0; i < SourceIds.Length; i++)
        {
            var sourceSpeed = sourceFrames[i].OutputSpeed;
            if (sourceSpeed > 0 && (_sourceLivePeakOutput[i] is null || sourceSpeed > _sourceLivePeakOutput[i]!.Value))
            {
                _sourceLivePeakOutput[i] = sourceSpeed;
                _sourceLivePeakAtMs[i] = nowMs;
            }
        }

        var (peakToday, peakAtMs) = CombinePeak(
            measuredToday.Count > 0 ? totalMeasuredPeak.Peak : null,
            totalMeasuredPeak.At,
            _livePeakOutput,
            _livePeakAtMs);

        var finalSources = new List<LiveSourceFrame>(SourceIds.Length);
        for (var i = 0; i < SourceIds.Length; i++)
        {
            var frame = sourceFrames[i];
            var hasMeasured = measuredToday.Any(s => SourceIndex(s.Response.SourceId) == i);
            var measuredPeak = hasMeasured
                ? sourceMeasuredPeaks[i].Peak
                : (double?)null;
            var sourcePeak = CombinePeak(measuredPeak, sourceMeasuredPeaks[i].At,
                _sourceLivePeakOutput[i], _sourceLivePeakAtMs[i]);

            finalSources.Add(frame with
            {
                OutputTokensToday = sourceOutputToday[i],
                InputTokensToday = sourceInputToday[i],
                RequestsToday = sourceRequestsToday[i],
                AverageToday = BuildAverage(measuredToday, i),
                PeakToday = sourcePeak.Peak,
                PeakAtMs = sourcePeak.At,
                MeasuredOutputBuckets = sourceMeasuredBuckets[i],
                EstimatedOutputBuckets = sourceEstimatedBuckets[i],
                GeneratingAgents = generatingBySource[i],
                ToolAgents = toolsBySource[i],
                BucketStartMs = bucketStartMs
            });
        }

        return new LiveSpeedFrame(
            nowMs,
            todayStartMs,
            outputSpeed,
            estimatedShare,
            outputToday,
            inputToday,
            requestsToday,
            averageToday,
            peakToday,
            peakAtMs,
            generating,
            tools,
            generating > 0,
            bucketStartMs,
            measuredBuckets,
            estimatedBuckets,
            finalSources);

        LiveSourceFrame BuildSourceFrame(
            int sourceIndex,
            double sourceSpeed,
            double sourceShare,
            List<LiveResponse> today,
            List<SpeedSample> measuredSamples,
            long firstSecond,
            long lastSecond,
            double[] sourceMeasured,
            double[] sourceEstimated,
            int sourceGenerating,
            int sourceTools,
            long now)
        {
            return new LiveSourceFrame(
                SourceIds[sourceIndex],
                sourceSpeed,
                sourceShare,
                0,
                0,
                0,
                null,
                null,
                null,
                sourceGenerating,
                sourceTools,
                0,
                sourceMeasured,
                sourceEstimated);
        }
    }

    private (double? Peak, long? At) CombinePeak(double? bucketPeak, long? bucketAt, double? livePeak, long? liveAt)
    {
        if (bucketPeak is null && livePeak is null)
        {
            return (null, null);
        }

        if (livePeak is { } live && (bucketPeak is null || live > bucketPeak.Value))
        {
            return (live, liveAt);
        }

        return (bucketPeak, bucketAt);
    }

    private static double? BuildAverage(List<SpeedSample> measuredToday, int sourceIndex)
    {
        double output = 0;
        double seconds = 0;
        var count = 0;
        foreach (var sample in measuredToday)
        {
            if (SourceIndex(sample.Response.SourceId) != sourceIndex)
            {
                continue;
            }

            output += NonNegative(sample.Response.OutputTokens);
            seconds += sample.DurationMs / 1000.0;
            count++;
        }

        return count > 0 && seconds > 0 ? output / seconds : null;
    }

    /// <summary>返回总体与每个来源的逐秒桶；数组长度是今天的秒数。</summary>
    private static (double[] Total, double[][] Sources) ComputeDayPeaksRaw(
        List<SpeedSample> measuredToday, long dayFirstSecond, int dayLength)
    {
        var total = new double[dayLength];
        var arrays = new double[SourceCount][];
        for (var i = 0; i < SourceCount; i++)
        {
            arrays[i] = new double[dayLength];
        }

        foreach (var sample in measuredToday)
        {
            var from = Math.Max(dayFirstSecond, FloorDiv(sample.EffectiveStartMs, 1000));
            var to = Math.Min(dayFirstSecond + dayLength - 1, FloorDiv(sample.Response.EndMs, 1000));
            if (to < from)
            {
                continue;
            }

            var output = NonNegative(sample.Response.OutputTokens);
            var sourceIndex = SourceIndex(sample.Response.SourceId);
            for (var second = from; second <= to; second++)
            {
                var overlap = Overlap(sample.EffectiveStartMs, sample.Response.EndMs, second * 1000, second * 1000 + 1000);
                if (overlap <= 0)
                {
                    continue;
                }

                var value = output * (double)overlap / sample.DurationMs;
                var index = checked((int)(second - dayFirstSecond));
                total[index] += value;
                if (sourceIndex >= 0)
                {
                    arrays[sourceIndex][index] += value;
                }
            }
        }

        return (total, arrays);
    }

    private static (double Peak, long? At) ComputeDayPeak(double[] buckets, long dayFirstSecond)
    {
        double best = 0;
        long? bestAt = null;
        double previous1 = 0, previous2 = 0;
        for (var i = 0; i < buckets.Length; i++)
        {
            var value = Math.Max(0, buckets[i]);
            var average = (previous2 + previous1 + value) / 3.0;
            if (average > best)
            {
                best = average;
                bestAt = (dayFirstSecond + i + 1) * 1000;
            }

            previous2 = previous1;
            previous1 = value;
        }

        return (best, bestAt);
    }

    private readonly record struct SpeedSample(LiveResponse Response, long EffectiveStartMs, long DurationMs)
    {
        public long EffectiveEndMs => Response.EndMs;
    }

    private readonly record struct EstimateRange(long StartMs, long EndMs, double Speed, string SourceId);

    private static double[][] CreateSourceArrays()
    {
        var arrays = new double[SourceCount][];
        for (var i = 0; i < SourceCount; i++)
        {
            arrays[i] = new double[HistorySeconds];
        }

        return arrays;
    }

    private static void AddIntervalToBuckets(
        long outputTokens,
        long startMs,
        long endMs,
        long durationMs,
        long firstSecond,
        long lastSecond,
        double[] totalBuckets,
        double[]? sourceBuckets)
    {
        var output = NonNegative(outputTokens);
        var from = Math.Max(firstSecond, FloorDiv(startMs, 1000));
        var to = Math.Min(lastSecond, FloorDiv(endMs, 1000));
        if (to < from)
        {
            return;
        }

        for (var second = from; second <= to; second++)
        {
            var overlap = Overlap(startMs, endMs, second * 1000, second * 1000 + 1000);
            if (overlap <= 0)
            {
                continue;
            }

            var value = output * (double)overlap / durationMs;
            var index = checked((int)(second - firstSecond));
            totalBuckets[index] += value;
            if (sourceBuckets is not null)
            {
                sourceBuckets[index] += value;
            }
        }
    }

    private static void AddEstimateToBuckets(
        EstimateRange estimate,
        long firstSecond,
        long lastSecond,
        double[] totalBuckets,
        double[]? sourceBuckets)
    {
        var from = Math.Max(firstSecond, FloorDiv(estimate.StartMs, 1000));
        var to = Math.Min(lastSecond, FloorDiv(estimate.EndMs, 1000));
        if (to < from)
        {
            return;
        }

        for (var second = from; second <= to; second++)
        {
            var overlap = Overlap(estimate.StartMs, estimate.EndMs, second * 1000, second * 1000 + 1000);
            if (overlap <= 0)
            {
                continue;
            }

            var value = estimate.Speed * overlap / 1000.0;
            var index = checked((int)(second - firstSecond));
            totalBuckets[index] += value;
            if (sourceBuckets is not null)
            {
                sourceBuckets[index] += value;
            }
        }
    }

    private static Dictionary<string, double> BuildRecentSpeeds(List<SpeedSample> measuredNewestFirst, long nowMs)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var outputs = new Dictionary<string, double>(StringComparer.Ordinal);
        var seconds = new Dictionary<string, double>(StringComparer.Ordinal);
        var cutoff = nowMs - RecentWindowMs;

        foreach (var sample in measuredNewestFirst)
        {
            if (sample.Response.EndMs < cutoff)
            {
                break;
            }

            var id = sample.Response.AgentId;
            var count = counts.GetValueOrDefault(id);
            if (count >= RecentCount)
            {
                continue;
            }

            counts[id] = count + 1;
            outputs[id] = outputs.GetValueOrDefault(id) + NonNegative(sample.Response.OutputTokens);
            seconds[id] = seconds.GetValueOrDefault(id) + sample.DurationMs / 1000.0;
        }

        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (id, count) in counts)
        {
            if (count > 0 && seconds[id] > 0)
            {
                result[id] = outputs[id] / seconds[id];
            }
        }

        return result;
    }

    private static double? LookupReferenceSpeed(
        string agentId,
        string? model,
        string sourceId,
        Dictionary<string, double> recentByAgent,
        List<SpeedSample> measuredNewestFirst,
        long nowMs)
    {
        if (recentByAgent.TryGetValue(agentId, out var own))
        {
            return own;
        }

        var cutoff = nowMs - FallbackWindowMs;

        if (!string.IsNullOrEmpty(model))
        {
            var byModel = SumFallback(measuredNewestFirst, cutoff, sample =>
                string.Equals(sample.Response.Model, model, StringComparison.Ordinal));
            if (byModel is not null)
            {
                return byModel;
            }
        }

        return SumFallback(measuredNewestFirst, cutoff, sample =>
            string.Equals(sample.Response.SourceId, sourceId, StringComparison.OrdinalIgnoreCase));

        static double? SumFallback(List<SpeedSample> measured, long cutoffMs, Func<SpeedSample, bool> matches)
        {
            double output = 0;
            double seconds = 0;
            var count = 0;
            foreach (var sample in measured)
            {
                if (sample.Response.EndMs < cutoffMs)
                {
                    break;
                }

                if (!matches(sample))
                {
                    continue;
                }

                output += NonNegative(sample.Response.OutputTokens);
                seconds += sample.DurationMs / 1000.0;
                if (++count >= FallbackCount)
                {
                    break;
                }
            }

            return count > 0 && seconds > 0 ? output / seconds : null;
        }
    }

    /// <summary>有效测速区间（3.3）：start 非空、end≥start、跨度≤15 分钟；不足 500ms 按 500ms 计。</summary>
    public static bool TryGetSpeedInterval(LiveResponse response, out long effectiveStartMs, out long durationMs)
    {
        effectiveStartMs = 0;
        durationMs = 0;
        if (response.StartMs is not { } start || response.EndMs < start)
        {
            return false;
        }

        if (start < response.EndMs - MaxIntervalMs)
        {
            return false;
        }

        effectiveStartMs = response.EndMs - start < MinDurationMs ? response.EndMs - MinDurationMs : start;
        durationMs = response.EndMs - effectiveStartMs;
        return durationMs > 0;
    }

    public static long Overlap(long aStart, long aEnd, long bStart, long bEnd) =>
        Math.Max(0, Math.Min(aEnd, bEnd) - Math.Max(aStart, bStart));

    public static long FloorDiv(long value, long divisor)
    {
        var quotient = value / divisor;
        return value % divisor != 0 && (value < 0) != (divisor < 0) ? quotient - 1 : quotient;
    }

    private static long NonNegative(long value) => Math.Max(0, value);

    private static int SourceIndex(string? sourceId) =>
        sourceId is not null && SourceIndexById.TryGetValue(sourceId.ToLowerInvariant(), out var index) ? index : -1;
}
