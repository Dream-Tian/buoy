using Avalonia.Controls;
using KoiDial.Live;

namespace KoiDial;

public partial class MainWindow
{
    private void RenderNow()
    {
        var settings = App.Settings;
        var enabled = settings.EnabledLiveSources;
        var meter = settings.HasEnabledLiveSource ? _liveFrame : null;
        RenderTodayUsage();
        NowChartStartLabel.Text = ChartRangeLabel();
        NowSparkline.Measured = ChartSamples(meter?.MeasuredOutputBuckets, NowSparkline.Measured);
        NowSparkline.Estimated = ChartSamples(meter?.EstimatedOutputBuckets, NowSparkline.Estimated);
        var speed = meter?.OutputSpeed ?? 0;
        var hasSpeed = speed > 0.05;
        NowSpeedText.Text = hasSpeed ? FormatRate(speed) : "–";
        NowSpeedText.FontSize = NowSpeedText.Text.Length > 4 ? 23 : 32;
        NowRing.Progress = GaugeProgress(speed);
        NowRing.IsIdle = !hasSpeed;
        NowEstimateText.IsVisible = hasSpeed && meter is { EstimatedShare: > 0 };
        if (NowEstimateText.IsVisible && meter is not null)
            NowEstimateText.Text = meter.EstimatedShare < 0.01 ? "< 1% 估算" : $"≈ {meter.EstimatedShare * 100:0}% 估算";

        SetNowStatusVisual(hasSpeed || meter?.IsGenerating == true);
        if (meter is null)
        {
            NowStatusText.Text = !settings.HasEnabledLiveSource ? "已关闭" : _liveError is null ? "读取中" : "读取失败";
            NowActiveTitleText.Text = !settings.HasEnabledLiveSource ? "实时速度已关闭"
                : _liveError is null ? "正在读取本机会话…" : "暂时无法读取本机会话";
            ToolTip.SetTip(NowActiveTitleText, null);
            NowActiveDetailText.Text = settings.HasEnabledLiveSource
                ? _liveError ?? string.Join(" · ", enabled.Select(LiveSources.DisplayName))
                : "在设置 → 来源里开启本机会话来源";
            NowAveragesText.Text = "";
            NowPeakText.Text = "今日实测峰值 —";
            return;
        }

        NowStatusText.Text = meter.IsGenerating ? hasSpeed ? "生成中" : "等待样本"
            : meter.ToolAgents > 0 ? "调用工具" : meter.WaitingAgents > 0 ? "等待日志"
            : hasSpeed ? "刚刚输出" : "空闲";
        var title = "全部来源";
        if (meter.IsGenerating) title += $" · {meter.GeneratingAgents} 个智能体生成中";
        else if (meter.ToolAgents > 0) title += $" · {meter.ToolAgents} 个智能体调用工具";
        else title += " · 合计";
        NowActiveTitleText.Text = title;
        ToolTip.SetTip(NowActiveTitleText, title);
        NowActiveDetailText.Text = _liveRead is not null && _liveRead.Sources.Where(s => s.Enabled).All(s => !s.RootExists)
                ? "未找到已开启来源的会话目录"
                : $"近 1 分钟输入 {FormatCount(meter.InputTokensLastMinute)} token"
                    + (meter.WaitingAgents > 0 ? $"  ·  {meter.WaitingAgents} 个智能体等待日志" : "");
        NowAveragesText.Text = $"今日均速 (tok/s)   全程 {Rate(meter.AverageToday)}  ·  生成 {Rate(meter.GenerationAverageToday)}";
        ToolTip.SetTip(NowAveragesText, $"全程含首字等待。生成均速有 {meter.GenerationSamplesToday} 条有效样本，按生成时长加权。");
        NowPeakText.Text = meter.PeakToday is { } peak && meter.PeakAtMs is { } at
            ? $"今日实测峰值 {FormatRate(peak)} tok/s · {DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime:HH:mm}"
            : "今日实测峰值 —";

        static string Rate(double? value) => value.HasValue ? FormatRate(value.Value) : "–";
    }

    // 同一秒内多次刷新，或只有实测/估算其中一条线变化时，复用未变的样本和画面。
    private IReadOnlyList<double> ChartSamples(IReadOnlyList<double>? buckets, IReadOnlyList<double>? previous)
    {
        if (buckets is null) return [];
        var count = Math.Min(_liveChartSeconds, buckets.Count);
        var offset = buckets.Count - count;
        if (previous?.Count == count)
        {
            var i = 0;
            while (i < count && previous[i] == buckets[offset + i]) i++;
            if (i == count) return previous;
        }
        return offset == 0 ? buckets : buckets.TakeLast(count).ToArray();
    }
}
