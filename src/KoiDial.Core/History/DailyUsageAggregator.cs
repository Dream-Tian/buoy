using KoiDial.Live;
using KoiDial.Pricing;

namespace KoiDial.History;

/// <summary>
/// 把一次完整会话扫描得到的 <see cref="LiveResponse"/> 按「本地日 × 来源 × 模型」汇总成
/// <see cref="DailyUsageRow"/>。口径与用量历史窗口原先直接从响应现算时完全一致：
/// <list type="bullet">
/// <item>日期按响应的 <see cref="LiveResponse.EndMs"/> 落到本地日界线；解析不出日期的异常时间戳跳过。</item>
/// <item>请求数 = 响应条数；输入 / 输出等计数按 0 下限截断。</item>
/// <item>测速只算 <see cref="LiveResponse.Final"/> 且通过 <see cref="LiveSpeedEngine.TryGetSpeedInterval"/>
///       的响应：Σ 输出 ÷ Σ 时长。未收尾或区间不合法的仍计入用量，不参与平均速度。</item>
/// <item>费用逐条响应按内置价目表与响应时间计算后求和；未知价模型的请求计入
///       <see cref="DailyUsageRow.UnpricedRequests"/>，费用不按 0 计。</item>
/// </list>
/// </summary>
public static class DailyUsageAggregator
{
    /// <summary>没有模型名（日志没给）的响应统一归到空字符串这一档。</summary>
    public const string UnknownModel = "";

    public static IReadOnlyList<DailyUsageRow> Aggregate(
        IEnumerable<LiveResponse> responses,
        PriceTable? priceTable = null)
    {
        ArgumentNullException.ThrowIfNull(responses);
        priceTable ??= PriceTable.Bundled;

        var builders = new Dictionary<(DateOnly Day, string SourceId, string Model), Builder>();
        foreach (var response in responses)
        {
            if (!DailyUsageTime.TryLocalDay(response.EndMs, out var day))
            {
                // 坏时间戳没有可归属的本地日期，也没有可用的日期价格；不进入每日汇总。
                continue;
            }

            var sourceId = (response.SourceId ?? string.Empty).Trim();
            var model = (response.Model ?? string.Empty).Trim();
            var key = (day, sourceId, model);
            if (!builders.TryGetValue(key, out var builder))
            {
                builder = new Builder();
                builders.Add(key, builder);
            }

            builder.Add(response, priceTable);
        }

        var rows = new List<DailyUsageRow>(builders.Count);
        foreach (var pair in builders)
        {
            rows.Add(pair.Value.ToRow(
                DailyUsageTime.FormatDay(pair.Key.Day),
                pair.Key.SourceId,
                pair.Key.Model));
        }

        rows.Sort(static (left, right) =>
        {
            var byDay = string.CompareOrdinal(left.Day, right.Day);
            if (byDay != 0)
            {
                return byDay;
            }

            var bySource = string.CompareOrdinal(left.SourceId, right.SourceId);
            return bySource != 0 ? bySource : string.CompareOrdinal(left.Model, right.Model);
        });
        return rows;
    }

    private sealed class Builder
    {
        private long _requests;
        private long _input;
        private long _cachedInput;
        private long _cacheWriteInput;
        private long _output;
        private long _reasoning;
        private long _measuredOutput;
        private long _measuredMs;
        private long _costMicro;
        private long _unpriced;

        public void Add(LiveResponse response, PriceTable priceTable)
        {
            var output = Math.Max(0, response.OutputTokens);
            _requests++;
            _input += Math.Max(0, response.InputTokens);
            _cachedInput += Math.Max(0, response.CachedInputTokens);
            _cacheWriteInput += Math.Max(0, response.CacheWriteInputTokens);
            _output += output;
            _reasoning += Math.Max(0, response.ReasoningTokens);

            if (response.Final && LiveSpeedEngine.TryGetSpeedInterval(response, out _, out var durationMs))
            {
                _measuredOutput += output;
                _measuredMs += durationMs;
            }

            if (priceTable.CostMicroUsd(response) is { } costMicro)
            {
                _costMicro += costMicro;
            }
            else
            {
                _unpriced++;
            }
        }

        public DailyUsageRow ToRow(string day, string sourceId, string model) => new(
            day,
            sourceId,
            model,
            _requests,
            _input,
            _cachedInput,
            _cacheWriteInput,
            _output,
            _reasoning,
            _measuredOutput,
            _measuredMs,
            _costMicro,
            _unpriced);
    }
}
