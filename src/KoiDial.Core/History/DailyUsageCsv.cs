using System.Globalization;
using System.Text;

namespace KoiDial.History;

/// <summary>
/// 用量历史 CSV 导出。表头、列顺序和数字格式与旧 <c>HistoryWindow.ExportButton_Click</c> 一致：
/// 只输出 <see cref="DailyUsageTotals.Requests"/> &gt; 0 的日 × 来源行，日期升序、同一天按
/// <see cref="DailyUsageSourceDay.SourceId"/> 序数升序；行尾是 <see cref="Environment.NewLine"/>，
/// 末尾带换行，不写 BOM。
/// </summary>
public static class DailyUsageCsv
{
    public const string Header = "date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests";

    public static string Build(DailyUsageReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var builder = new StringBuilder();
        builder.AppendLine(Header);

        // 不依赖（也不改）报告里的列表顺序：导出始终按日期、来源排。
        foreach (var day in report.Days.OrderBy(static day => day.Day))
        {
            foreach (var source in day.Sources.OrderBy(static source => source.SourceId, StringComparer.Ordinal))
            {
                var totals = source.Totals;
                if (totals.Requests <= 0)
                {
                    continue;
                }

                builder.Append(source.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(source.SourceId);
                builder.Append(',');
                builder.Append(totals.OutputTokens.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(totals.InputTokens.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(totals.Requests.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append((totals.AverageSpeed ?? 0).ToString("0.###", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append((totals.CostMicroUsd / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(totals.UnpricedRequests.ToString(CultureInfo.InvariantCulture));
                builder.AppendLine();
            }
        }

        return builder.ToString();
    }
}
