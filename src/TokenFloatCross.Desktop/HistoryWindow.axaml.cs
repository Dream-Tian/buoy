using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Buoy.Live;
using Buoy.Pricing;

namespace Buoy;

/// <summary>
/// 本机会话的用量历史：每日 token / 请求 / 平均速度 / API 等价费用。
/// 数据来自 Codex 与 DSH 的会话日志，只读结构字段。
/// </summary>
public partial class HistoryWindow : Window
{
    private readonly HistoryLogReader _reader = App.HistoryReader;
    private string _rangeKey = "30d";
    private string _sourceKey = "all";
    private string _chartMetric = "output";
    private int _loadVersion;
    private bool _loading;

    private DateTime _rangeStartDate = DateTime.Today;
    private DateTime _rangeEndDate = DateTime.Today;
    private DateTime _rangeEndExclusive = DateTime.Now;
    private DateTime? _previousStart;
    private DateTime? _previousEndExclusive;
    private bool _hasPrevious;

    private IReadOnlyList<LiveResponse> _rangeResponses = [];
    private IReadOnlyList<LiveResponse> _previousResponses = [];
    private List<DayAgg> _days = [];
    private string? _loadError;

    public HistoryWindow() : this(null)
    {
    }

    public HistoryWindow(string? initialSource)
    {
        InitializeComponent();
        NativeMenu.SetMenu(this, App.BuildWindowMenu());
        if (initialSource is "codex" or "dsh")
        {
            _sourceKey = initialSource;
        }

        PointerPressed += (_, eventArgs) =>
        {
            if (eventArgs.Source is Visual source &&
                source.FindAncestorOfType<Button>() is null &&
                source.FindAncestorOfType<ScrollViewer>() is null &&
                eventArgs.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(eventArgs);
            }
        };
        Opened += async (_, _) =>
        {
            ApplyShellStyle();
            UpdateButtonStates();
            await LoadAsync();
        };
        SizeChanged += (_, _) => DrawChart();
        Closed += (_, _) => App.SyncActivationPolicySoon();
    }

    private void ApplyShellStyle()
    {
        var radius = App.Settings.NormalizedCornerRadius;
        ShellBorder.CornerRadius = new CornerRadius(radius);
        App.ApplyWindowVibrancy(this, radius);
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    private void UpdateButtonStates()
    {
        SetActive(SourceAllButton, _sourceKey == "all");
        SetActive(SourceCodexButton, _sourceKey == "codex");
        SetActive(SourceDshButton, _sourceKey == "dsh");
        SetActive(RangeTodayButton, _rangeKey == "today");
        SetActive(RangeYesterdayButton, _rangeKey == "yesterday");
        SetActive(Range7Button, _rangeKey == "7d");
        SetActive(Range30Button, _rangeKey == "30d");
        SetActive(Range90Button, _rangeKey == "90d");
        SetActive(RangeYearButton, _rangeKey == "year");
        SetActive(RangeAllButton, _rangeKey == "all");
        SetActive(ChartOutputButton, _chartMetric == "output");
        SetActive(ChartCostButton, _chartMetric == "cost");
    }

    private static void SetActive(Button button, bool active)
    {
        if (active)
        {
            button.Classes.Add("active");
        }
        else
        {
            button.Classes.Remove("active");
        }
    }

    private async void SourceButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || tag == _sourceKey)
        {
            return;
        }

        _sourceKey = tag;
        UpdateButtonStates();
        await LoadAsync();
    }

    private async void RangeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || tag == _rangeKey)
        {
            return;
        }

        _rangeKey = tag;
        UpdateButtonStates();
        await LoadAsync();
    }

    private void ChartMetricButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || tag == _chartMetric)
        {
            return;
        }

        _chartMetric = tag;
        UpdateButtonStates();
        DrawChart();
    }

    /// <summary>本地日期边界（含起始、不含结束）。</summary>
    private (DateTime Start, DateTime EndExclusive, DateTime? PrevStart, DateTime? PrevEnd) ResolveRange()
    {
        var now = DateTime.Now;
        var today = now.Date;
        switch (_rangeKey)
        {
            case "today":
                return (today, now, today.AddDays(-1), today);
            case "yesterday":
                return (today.AddDays(-1), today, today.AddDays(-2), today.AddDays(-1));
            case "7d":
                return (today.AddDays(-6), now, today.AddDays(-13), today.AddDays(-6));
            case "30d":
                return (today.AddDays(-29), now, today.AddDays(-59), today.AddDays(-29));
            case "90d":
                return (today.AddDays(-89), now, today.AddDays(-179), today.AddDays(-89));
            case "year":
                return (new DateTime(today.Year, 1, 1), now, null, null);
            case "all":
                return (new DateTime(2000, 1, 1), now, null, null);
            default:
                return (today.AddDays(-29), now, today.AddDays(-59), today.AddDays(-29));
        }
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        _loading = true;
        _loadError = null;
        ExportButton.IsEnabled = false;
        ChartEmptyText.IsVisible = true;
        ChartEmptyText.Text = "正在统计…";
        DrawChart();

        try
        {
            var range = ResolveRange();
            _rangeStartDate = range.Start.Date;
            _rangeEndDate = _rangeKey == "yesterday" ? DateTime.Today.AddDays(-1) : DateTime.Today;
            _rangeEndExclusive = range.EndExclusive;
            _hasPrevious = range.PrevStart is not null && range.PrevEnd is not null;
            _previousStart = range.PrevStart;
            _previousEndExclusive = range.PrevEnd;

            var queryStart = range.PrevStart is { } prevStart && prevStart < range.Start ? prevStart : range.Start;
            var queryFromMs = ToUnixMs(queryStart);
            var queryToMs = ToUnixMs(range.EndExclusive);
            var result = await _reader.ReadAsync(
                queryFromMs,
                queryToMs,
                App.Settings.CodexLiveEnabled,
                App.Settings.DshLiveEnabled);
            if (version != _loadVersion)
            {
                return;
            }

            var all = result.Responses;
            var rangeEndMs = ToUnixMs(range.EndExclusive);
            var rangeStartMs = ToUnixMs(range.Start);
            _rangeResponses = all
                .Where(response => response.EndMs >= rangeStartMs && response.EndMs < rangeEndMs)
                .ToArray();
            _previousResponses = range.PrevStart is { } pStart && range.PrevEnd is { } pEnd
                ? all.Where(response =>
                    response.EndMs >= ToUnixMs(pStart) && response.EndMs < ToUnixMs(pEnd)).ToArray()
                : [];

            // 「全部」从最早一条响应开始算，没数据时仍以今天作为范围。
            if (_rangeKey == "all" && _rangeResponses.Count > 0)
            {
                _rangeStartDate = DateTimeOffset.FromUnixTimeMilliseconds(_rangeResponses.Min(item => item.EndMs))
                    .LocalDateTime.Date;
            }
            else if (_rangeKey == "all")
            {
                _rangeStartDate = _rangeEndDate;
            }
        }
        catch (Exception exception)
        {
            if (version != _loadVersion)
            {
                return;
            }

            _loadError = exception.Message;
            _rangeResponses = [];
            _previousResponses = [];
            _days = [];
        }
        finally
        {
            if (version == _loadVersion)
            {
                _loading = false;
                ExportButton.IsEnabled = true;
            }
        }

        if (version != _loadVersion)
        {
            return;
        }

        RenderAll();
    }

    private void RenderAll()
    {
        if (_loadError is not null)
        {
            RangeText.Text = "读取失败";
            ScopeNoteText.Text = string.Empty;
            ChartEmptyText.IsVisible = true;
            ChartEmptyText.Text = $"读取会话记录失败：{_loadError}";
            ChartLegend.Children.Clear();
            HistoryChartCanvas.Children.Clear();
            UnpricedNoteText.Text = string.Empty;
            return;
        }

        UpdateRangeText();
        var selected = FilterBySource(_rangeResponses);
        ScopeNoteText.Text = $"{ScopeNoteText.Text} · {selected.Count:N0} 条响应";
        var previous = FilterBySource(_previousResponses);
        var currentSummary = BuildSummary(selected);
        var previousSummary = _hasPrevious ? BuildSummary(previous) : null;
        _days = BuildDays(selected, _rangeStartDate, _rangeEndDate);

        UpdateSummary(currentSummary, previousSummary);
        UpdateLegend();
        UpdateFooter(currentSummary);
        DrawChart();
    }

    private void UpdateRangeText()
    {
        var days = Math.Max(1, (_rangeEndDate - _rangeStartDate).Days + 1);
        RangeText.Text = _rangeStartDate == _rangeEndDate
            ? $"{_rangeStartDate:yyyy/MM/dd} · 1 天"
            : $"{_rangeStartDate:yyyy/MM/dd} – {_rangeEndDate:yyyy/MM/dd} · {days} 天";
        ScopeNoteText.Text = _sourceKey switch
        {
            "codex" => "本机会话 · Codex",
            "dsh" => "本机会话 · DSH",
            _ => "本机会话 · Codex + DSH"
        };
    }

    private IReadOnlyList<LiveResponse> FilterBySource(IReadOnlyList<LiveResponse> source)
    {
        if (_sourceKey == "all")
        {
            return source;
        }

        return source.Where(response =>
            string.Equals(response.SourceId, _sourceKey, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    // ------------------------------------------------------------------
    // 汇总
    // ------------------------------------------------------------------

    private sealed record DayAgg(
        DateTime Date,
        long Output,
        long Input,
        long Requests,
        long CostMicro,
        int UnpricedRequests,
        double? AverageSpeed,
        long CodexOutput,
        long DshOutput,
        long CodexCostMicro,
        long DshCostMicro);

    private sealed record Summary(
        long Output,
        long Input,
        long Requests,
        long CostMicro,
        int UnpricedRequests,
        int PricedRequests,
        double? AverageSpeed,
        int ActiveDays,
        DateTime? TopOutputDate,
        DateTime? TopInputDate);

    private Summary BuildSummary(IReadOnlyList<LiveResponse> responses)
    {
        long output = 0, input = 0, requests = 0, costMicro = 0;
        int unpriced = 0, priced = 0;
        long measuredOutput = 0, measuredMs = 0;
        var perDay = new Dictionary<DateTime, (long Output, long Input)>();

        foreach (var response in responses)
        {
            output += Math.Max(0, response.OutputTokens);
            input += Math.Max(0, response.InputTokens);
            requests++;
            if (CostMicroUsd(response) is { } micro)
            {
                costMicro += micro;
                priced++;
            }
            else
            {
                unpriced++;
            }

            if (response.Final && LiveSpeedEngine.TryGetSpeedInterval(response, out _, out var duration))
            {
                measuredOutput += Math.Max(0, response.OutputTokens);
                measuredMs += duration;
            }

            var date = DateTimeOffset.FromUnixTimeMilliseconds(response.EndMs).LocalDateTime.Date;
            perDay.TryGetValue(date, out var values);
            perDay[date] = (values.Output + Math.Max(0, response.OutputTokens), values.Input + Math.Max(0, response.InputTokens));
        }

        DateTime? topOutputDate = null;
        DateTime? topInputDate = null;
        long topOutput = -1, topInput = -1;
        foreach (var pair in perDay)
        {
            if (pair.Value.Output > topOutput)
            {
                topOutput = pair.Value.Output;
                topOutputDate = pair.Key;
            }

            if (pair.Value.Input > topInput)
            {
                topInput = pair.Value.Input;
                topInputDate = pair.Key;
            }
        }

        var averageSpeed = measuredMs > 0 ? measuredOutput * 1000d / measuredMs : (double?)null;
        return new Summary(output, input, requests, costMicro, unpriced, priced, averageSpeed, perDay.Count, topOutputDate, topInputDate);
    }

    private List<DayAgg> BuildDays(IReadOnlyList<LiveResponse> responses, DateTime startDate, DateTime endDate)
    {
        var count = Math.Max(0, (endDate.Date - startDate.Date).Days + 1);
        if (count == 0)
        {
            return [];
        }

        var builders = new DayBuilder[count];
        for (var index = 0; index < count; index++)
        {
            builders[index] = new DayBuilder { Date = startDate.Date.AddDays(index) };
        }

        foreach (var response in responses)
        {
            var date = DateTimeOffset.FromUnixTimeMilliseconds(response.EndMs).LocalDateTime.Date;
            var index = (date - startDate.Date).Days;
            if (index < 0 || index >= count)
            {
                continue;
            }

            var b = builders[index];
            var output = Math.Max(0, response.OutputTokens);
            b.Output += output;
            b.Input += Math.Max(0, response.InputTokens);
            b.Requests++;
            var isCodex = string.Equals(response.SourceId, "codex", StringComparison.OrdinalIgnoreCase);
            if (isCodex)
            {
                b.CodexOutput += output;
            }
            else
            {
                b.DshOutput += output;
            }

            if (CostMicroUsd(response) is { } micro)
            {
                b.CostMicro += micro;
                if (isCodex)
                {
                    b.CodexCostMicro += micro;
                }
                else
                {
                    b.DshCostMicro += micro;
                }
            }
            else
            {
                b.UnpricedRequests++;
            }

            if (response.Final && LiveSpeedEngine.TryGetSpeedInterval(response, out _, out var duration))
            {
                b.MeasuredOutput += output;
                b.MeasuredMs += duration;
            }
        }

        return builders.Select(b => b.ToAgg()).ToList();
    }

    private sealed class DayBuilder
    {
        public DateTime Date;
        public long Output;
        public long Input;
        public long Requests;
        public long CostMicro;
        public int UnpricedRequests;
        public long MeasuredOutput;
        public long MeasuredMs;
        public long CodexOutput;
        public long DshOutput;
        public long CodexCostMicro;
        public long DshCostMicro;

        public DayAgg ToAgg() => new(
            Date, Output, Input, Requests, CostMicro, UnpricedRequests,
            MeasuredMs > 0 ? MeasuredOutput * 1000d / MeasuredMs : null,
            CodexOutput, DshOutput, CodexCostMicro, DshCostMicro);
    }

    private static long? CostMicroUsd(LiveResponse response) =>
        PriceTable.Bundled.CostMicroUsd(response);

    // ------------------------------------------------------------------
    // 摘要卡片
    // ------------------------------------------------------------------

    private void UpdateSummary(Summary current, Summary? previous)
    {
        OutputValueText.Text = FormatCount(current.Output);
        InputValueText.Text = FormatCount(current.Input);
        RequestsValueText.Text = current.Requests.ToString("N0");
        SpeedValueText.Text = current.AverageSpeed is { } speed ? $"{FormatRate(speed)} tok/s" : "–";
        CostValueText.Text = FormatCost(current.CostMicro, current.PricedRequests, current.UnpricedRequests);

        SetDelta(OutputSubText, current.Output, previous?.Output);
        InputSubText.Text = current.TopInputDate is { } topInputDate
            ? $"单日最高 {topInputDate:M/d}"
            : "—";
        RequestsSubText.Text = current.ActiveDays > 0 ? $"活跃 {current.ActiveDays} 天" : "—";
        SetDelta(SpeedSubText, current.AverageSpeed, previous?.AverageSpeed);
        CostSubText.Text = current.ActiveDays > 0 && current.PricedRequests > 0
            ? $"日均 {FormatUsd(current.CostMicro / 1_000_000m / current.ActiveDays)}"
            : "—";

        if (current.Requests > 0 && current.PricedRequests == 0 && current.UnpricedRequests > 0)
        {
            CostValueText.Text = "—";
        }

        if (current.Requests == 0)
        {
            OutputSubText.Text = "—";
            InputSubText.Text = "—";
            RequestsSubText.Text = "—";
            SpeedSubText.Text = "—";
            CostValueText.Text = "—";
            CostSubText.Text = "—";
        }

        var outputValues = _days.Select(day => (double)day.Output).ToArray();
        var inputValues = _days.Select(day => (double)day.Input).ToArray();
        var requestValues = _days.Select(day => (double)day.Requests).ToArray();
        var speedValues = _days.Select(day => day.AverageSpeed ?? 0).ToArray();
        var costValues = _days.Select(day => day.CostMicro / 1_000_000d).ToArray();
        SetSpark(OutputSparkline, outputValues);
        SetSpark(InputSparkline, inputValues);
        SetSpark(RequestsSparkline, requestValues);
        SetSpark(SpeedSparkline, speedValues);
        SetSpark(CostSparkline, costValues);
    }

    private static void SetSpark(Controls.LiveSparkline sparkline, double[] values)
    {
        sparkline.Estimated = Array.Empty<double>();
        sparkline.Measured = values;
    }

    private void SetDelta(TextBlock target, long current, long? previous)
    {
        if (previous is not { } prev || prev <= 0)
        {
            target.Text = current > 0 ? "上一段无数据" : "—";
            target.Foreground = Brush("AppMutedBrush");
            return;
        }

        var percent = (current - prev) * 100d / prev;
        target.Text = $"比前一段 {(percent >= 0 ? "+" : "")}{percent:0}%";
        target.Foreground = Brush(percent >= 0 ? "AppAccentBrush" : "AppOrangeBrush");
    }

    private void SetDelta(TextBlock target, double? current, double? previous)
    {
        if (current is not { } value || previous is not { } prev || prev <= 0)
        {
            target.Text = current is null ? "—" : "上一段无数据";
            target.Foreground = Brush("AppMutedBrush");
            return;
        }

        var percent = (value - prev) * 100d / prev;
        target.Text = $"比前一段 {(percent >= 0 ? "+" : "")}{percent:0}%";
        target.Foreground = Brush(percent >= 0 ? "AppAccentBrush" : "AppOrangeBrush");
    }

    private void UpdateFooter(Summary summary)
    {
        if (_loadError is not null)
        {
            UnpricedNoteText.Text = string.Empty;
            return;
        }

        if (summary.Requests == 0)
        {
            UnpricedNoteText.Text = string.Empty;
            return;
        }

        var parts = new List<string>();
        if (summary.UnpricedRequests > 0)
        {
            parts.Add($"{summary.UnpricedRequests:N0} 条请求的模型价格未知，未计入费用");
        }

        if (summary.PricedRequests > 0)
        {
            parts.Add("费用为官方 API 列表价的 API 等价估算");
        }

        UnpricedNoteText.Text = string.Join(" · ", parts);
    }

    private void UpdateLegend()
    {
        ChartLegend.Children.Clear();
        if (_sourceKey is "all" or "codex")
        {
            AddLegend("Codex", "AppLiveStartBrush");
        }

        if (_sourceKey is "all" or "dsh")
        {
            AddLegend("DSH", "AppVioletBrush");
        }
    }

    private void AddLegend(string name, string brushKey)
    {
        var item = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        item.Children.Add(new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = Brush(brushKey),
            VerticalAlignment = VerticalAlignment.Center
        });
        item.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 10,
            Foreground = Brush("AppMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        ChartLegend.Children.Add(item);
    }

    // ------------------------------------------------------------------
    // 图表
    // ------------------------------------------------------------------

    private void DrawChart()
    {
        HistoryChartCanvas.Children.Clear();
        var width = HistoryChartCanvas.Bounds.Width;
        var height = HistoryChartCanvas.Bounds.Height;
        if (width < 100 || height < 80)
        {
            return;
        }

        if (_loading)
        {
            ChartEmptyText.Text = "正在统计…";
            ChartEmptyText.IsVisible = true;
            return;
        }

        if (_loadError is not null)
        {
            ChartEmptyText.Text = $"读取会话记录失败：{_loadError}";
            ChartEmptyText.IsVisible = true;
            return;
        }

        if (_days.Count == 0 || _days.All(day => ChartValue(day) <= 0 && day.AverageSpeed is null))
        {
            var sourceName = _sourceKey switch
            {
                "codex" => "Codex",
                "dsh" => "DSH",
                _ => "Codex / DSH"
            };
            ChartEmptyText.Text = App.Settings.HasEnabledLiveSource
                ? $"这段时间没有 {sourceName} 的会话记录"
                : "Codex / DSH 本机会话来源已关闭，请到设置 → 来源开启";
            ChartEmptyText.IsVisible = true;
            return;
        }

        ChartEmptyText.IsVisible = false;

        const double left = 46;
        const double right = 42;
        const double top = 16;
        const double bottom = 24;
        var plotWidth = width - left - right;
        var plotHeight = height - top - bottom;
        if (plotWidth < 10 || plotHeight < 10)
        {
            return;
        }

        var maxValue = _days.Max(ChartValue);
        if (maxValue <= 0)
        {
            maxValue = 1;
        }

        var maxSpeed = _days.Where(day => day.AverageSpeed is not null)
            .Select(day => day.AverageSpeed!.Value).DefaultIfEmpty(0).Max();

        // 横向网格与左轴标签。
        for (var i = 0; i <= 3; i++)
        {
            var fraction = i / 3d;
            var y = top + plotHeight * (1 - fraction);
            HistoryChartCanvas.Children.Add(new Line
            {
                StartPoint = new Point(left, y),
                EndPoint = new Point(left + plotWidth, y),
                Stroke = Brush("AppBorderBrush"),
                StrokeThickness = 0.7,
                Opacity = 0.85
            });
            var label = new TextBlock
            {
                Text = FormatAxisValue(maxValue * fraction),
                FontSize = 9,
                Foreground = Brush("AppMutedBrush"),
                Width = left - 4,
                TextAlignment = TextAlignment.Right
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, y - 7);
            HistoryChartCanvas.Children.Add(label);
        }

        if (maxSpeed > 0)
        {
            var label = new TextBlock
            {
                Text = FormatRate(maxSpeed),
                FontSize = 9,
                Foreground = Brush("AppMutedBrush"),
                Width = right - 4,
                TextAlignment = TextAlignment.Left
            };
            Canvas.SetLeft(label, width - right + 4);
            Canvas.SetTop(label, top - 9);
            HistoryChartCanvas.Children.Add(label);
        }

        var step = plotWidth / _days.Count;
        var barWidth = Math.Clamp(step * 0.58, 2, 22);

        for (var index = 0; index < _days.Count; index++)
        {
            var day = _days[index];
            var x = left + (index + 0.5) * step;
            var bottomY = top + plotHeight;
            var codexValue = ChartValue(day, "codex");
            var dshValue = ChartValue(day, "dsh");

            if (_sourceKey == "all")
            {
                bottomY = DrawBarSegment(x, bottomY, barWidth, codexValue, maxValue, plotHeight, "AppLiveStartBrush", day.Date);
                DrawBarSegment(x, bottomY, barWidth, dshValue, maxValue, plotHeight, "AppVioletBrush", day.Date);
            }
            else
            {
                var value = _sourceKey == "codex" ? codexValue : dshValue;
                var brushKey = _sourceKey == "codex" ? "AppLiveStartBrush" : "AppVioletBrush";
                DrawBarSegment(x, bottomY, barWidth, value, maxValue, plotHeight, brushKey, day.Date);
            }
        }

        // 平均速度折线（右轴），没有测速数据的日期断开。
        if (maxSpeed > 0)
        {
            var points = new List<Point>();
            var inRun = false;
            for (var index = 0; index < _days.Count; index++)
            {
                var day = _days[index];
                if (day.AverageSpeed is not { } speed)
                {
                    FlushSpeedRun(points, inRun);
                    points.Clear();
                    inRun = false;
                    continue;
                }

                var x = left + (index + 0.5) * step;
                var y = top + plotHeight * (1 - speed / maxSpeed);
                points.Add(new Point(x, y));
                inRun = true;
                if (index == _days.Count - 1 || _days[index + 1].AverageSpeed is null)
                {
                    FlushSpeedRun(points, inRun);
                    points.Clear();
                    inRun = false;
                }
            }
        }

        // X 轴日期标签：按可用宽度抽稀。
        var maxLabels = Math.Max(2, (int)(plotWidth / 62));
        var labelStep = Math.Max(1, (int)Math.Ceiling(_days.Count / (double)maxLabels));
        for (var index = 0; index < _days.Count; index += labelStep)
        {
            var x = left + (index + 0.5) * step;
            var label = new TextBlock
            {
                Text = _days[index].Date.ToString("M/d"),
                FontSize = 9,
                Foreground = Brush("AppMutedBrush"),
                Width = 42,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetLeft(label, Math.Clamp(x - 21, 0, Math.Max(0, width - 42)));
            Canvas.SetTop(label, top + plotHeight + 4);
            HistoryChartCanvas.Children.Add(label);
        }
    }

    private double DrawBarSegment(double x, double bottomY, double barWidth, double value, double maxValue,
        double plotHeight, string brushKey, DateTime date)
    {
        if (value <= 0)
        {
            return bottomY;
        }

        var barHeight = value / maxValue * plotHeight;
        var rect = new Rectangle
        {
            Width = barWidth,
            Height = barHeight,
            Fill = Brush(brushKey),
            RadiusX = 2,
            RadiusY = 2,
            Opacity = date == DateTime.Today ? 0.6 : 0.92
        };
        Canvas.SetLeft(rect, x - barWidth / 2);
        Canvas.SetTop(rect, bottomY - barHeight);
        HistoryChartCanvas.Children.Add(rect);
        return bottomY - barHeight;
    }

    private void FlushSpeedRun(List<Point> points, bool inRun)
    {
        if (!inRun || points.Count == 0)
        {
            return;
        }

        if (points.Count == 1)
        {
            var dot = new Ellipse
            {
                Width = 4,
                Height = 4,
                Fill = Brush("AppMutedBrush")
            };
            Canvas.SetLeft(dot, points[0].X - 2);
            Canvas.SetTop(dot, points[0].Y - 2);
            HistoryChartCanvas.Children.Add(dot);
            return;
        }

        var line = new Polyline
        {
            Points = new Points(points),
            Stroke = Brush("AppMutedBrush"),
            StrokeThickness = 1.5,
            StrokeJoin = PenLineJoin.Round,
            StrokeLineCap = PenLineCap.Round
        };
        HistoryChartCanvas.Children.Add(line);
        foreach (var point in points)
        {
            var dot = new Ellipse
            {
                Width = 4,
                Height = 4,
                Fill = Brush("AppMutedBrush")
            };
            Canvas.SetLeft(dot, point.X - 2);
            Canvas.SetTop(dot, point.Y - 2);
            HistoryChartCanvas.Children.Add(dot);
        }
    }

    private double ChartValue(DayAgg day) => _chartMetric == "cost"
        ? day.CostMicro / 1_000_000d
        : day.Output;

    private double ChartValue(DayAgg day, string sourceId)
    {
        if (_chartMetric == "cost")
        {
            return (sourceId == "codex" ? day.CodexCostMicro : day.DshCostMicro) / 1_000_000d;
        }

        return sourceId == "codex" ? day.CodexOutput : day.DshOutput;
    }

    private string FormatAxisValue(double value) => _chartMetric == "cost"
        ? FormatUsd((decimal)value)
        : FormatCount((long)Math.Round(value));

    // ------------------------------------------------------------------
    // CSV 导出
    // ------------------------------------------------------------------

    private async void ExportButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出用量历史",
                SuggestedFileName = $"buoy-history-{DateTime.Now:yyyyMMdd}.csv",
                DefaultExtension = "csv",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("CSV") { Patterns = new[] { "*.csv" } }
                }
            });
            if (file is null)
            {
                return;
            }

            var selected = FilterBySource(_rangeResponses);
            var rows = selected
                .GroupBy(response => (
                    Date: DateTimeOffset.FromUnixTimeMilliseconds(response.EndMs).LocalDateTime.Date,
                    Source: response.SourceId))
                .OrderBy(group => group.Key.Date).ThenBy(group => group.Key.Source)
                .ToArray();

            var builder = new StringBuilder();
            builder.AppendLine("date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests");
            foreach (var group in rows)
            {
                long output = 0, input = 0, requests = 0, costMicro = 0;
                long measuredOutput = 0, measuredMs = 0;
                int unpriced = 0;
                foreach (var response in group)
                {
                    output += Math.Max(0, response.OutputTokens);
                    input += Math.Max(0, response.InputTokens);
                    requests++;
                    if (CostMicroUsd(response) is { } micro)
                    {
                        costMicro += micro;
                    }
                    else
                    {
                        unpriced++;
                    }

                    if (response.Final && LiveSpeedEngine.TryGetSpeedInterval(response, out _, out var duration))
                    {
                        measuredOutput += Math.Max(0, response.OutputTokens);
                        measuredMs += duration;
                    }
                }

                var speed = measuredMs > 0 ? measuredOutput * 1000d / measuredMs : 0;
                builder.Append(group.Key.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(group.Key.Source);
                builder.Append(',');
                builder.Append(output.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(input.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(requests.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(speed.ToString("0.###", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append((costMicro / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(unpriced.ToString(CultureInfo.InvariantCulture));
                builder.AppendLine();
            }

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            await writer.WriteAsync(builder.ToString());
            UnpricedNoteText.Text = $"已导出 {rows.Length} 行 CSV";
        }
        catch (Exception exception)
        {
            UnpricedNoteText.Text = $"导出失败：{exception.Message}";
        }
    }

    // ------------------------------------------------------------------
    // 格式与画刷
    // ------------------------------------------------------------------

    private IBrush Brush(string key) => (IBrush)this.FindResource(key)!;

    private static long ToUnixMs(DateTime local) =>
        new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToUnixTimeMilliseconds();

    private static string FormatCount(long value) => value switch
    {
        >= 100_000_000 => $"{value / 100_000_000d:0.##}亿",
        >= 10_000 => $"{value / 10_000d:0.##}万",
        _ => value.ToString("N0")
    };

    private static string FormatRate(double value) => value switch
    {
        >= 10_000 => $"{value / 10_000d:0.##}万",
        >= 100 => $"{value:0}",
        _ => $"{value:0.##}"
    };

    private static string FormatUsd(decimal value) => value switch
    {
        >= 1_000m => $"${value:N0}",
        >= 1m => $"${value:0.00}",
        >= 0.01m => $"${value:0.000}",
        > 0m => $"${value:0.0000}",
        _ => "$0.00"
    };

    private static string FormatCost(long costMicro, int pricedRequests, int unpricedRequests)
    {
        if (pricedRequests == 0)
        {
            return unpricedRequests > 0 ? "—" : "$0.00";
        }

        var text = FormatUsd(costMicro / 1_000_000m);
        return unpricedRequests > 0 ? $"≥{text}" : text;
    }
}
