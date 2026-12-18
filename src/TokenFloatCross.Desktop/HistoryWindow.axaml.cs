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
using Buoy.History;
using Buoy.Live;

namespace Buoy;

/// <summary>
/// 本机会话的用量历史：每日 token / 请求 / 平均速度 / API 等价费用。
/// 数据来自本地 SQLite 索引和兼容 JSON 的每日汇总（按日 × 来源 × 模型），
/// 由各本机会话来源的日志回填；日志被清理后仍能看到已有历史。
/// </summary>
public partial class HistoryWindow : Window
{
    private string _rangeKey = "30d";
    private string _sourceKey = "all";
    private string _chartMetric = "output";
    private int _loadVersion;
    private bool _loading;
    private List<ComboBoxItem> _sourceItems = [];

    private DateOnly _rangeStartDate = DateOnly.FromDateTime(DateTime.Today);
    private DateOnly _rangeEndDate = DateOnly.FromDateTime(DateTime.Today);
    private bool _hasPrevious;

    private IReadOnlyList<DailyUsageRow> _allRows = [];
    private DailyUsageReport? _report;
    private DailyUsageReport? _previousReport;
    private IReadOnlyList<DailyUsageDay> _days = [];
    private string? _loadError;
    private string? _refreshNote;

    public HistoryWindow() : this(null)
    {
    }

    public HistoryWindow(string? initialSource)
    {
        InitializeComponent();
        NativeMenu.SetMenu(this, App.BuildWindowMenu());
        if (LiveSources.IsKnown(initialSource))
        {
            _sourceKey = initialSource!;
        }

        BuildSourceBox();
        ApplySourcePopupMaterial();
        App.ThemeApplied += ApplySourcePopupMaterial;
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
        Closed += (_, _) =>
        {
            App.ThemeApplied -= ApplySourcePopupMaterial;
            App.SyncActivationPolicySoon();
        };
    }

    private void ApplyShellStyle()
    {
        var radius = App.Settings.NormalizedCornerRadius;
        ShellBorder.CornerRadius = new CornerRadius(radius);
        App.ApplyWindowVibrancy(this, radius);
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    /// <summary>设置页清空历史或改保留期限后，让已经打开的历史窗口用最新日报表重画。</summary>
    public async Task ReloadAsync()
    {
        if (IsVisible)
        {
            await LoadAsync();
        }
    }

    private void UpdateButtonStates()
    {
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

    private void BuildSourceBox()
    {
        _sourceItems = [new ComboBoxItem { Content = "全部来源", Tag = "all" }];
        foreach (var item in LiveSources.Catalog)
        {
            _sourceItems.Add(new ComboBoxItem
            {
                Content = item.Id == LiveSources.Dsh ? "DSH" : item.DisplayName,
                Tag = item.Id
            });
        }

        SourceBox.ItemsSource = _sourceItems;
        foreach (var item in _sourceItems)
        {
            if (item.Tag is string tag && tag == _sourceKey)
            {
                SourceBox.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>
    /// Fluent 的 ComboBox 下拉背景默认是实色。这里把它换成窗口卡片同样的半透明画刷；
    /// 列表在窗口的 OverlayLayer 里，所以透出来的是窗口自己的材质而不是一个孤立的白色弹窗。
    /// 主题切换后再换一次：App 的画刷是整只替换的，StaticResource 会停留在旧画刷上。
    /// </summary>
    private void ApplySourcePopupMaterial()
    {
        SourceBox.Resources["ComboBoxDropDownBackground"] = Brush("AppPanelBrush");
        SourceBox.Resources["ComboBoxDropDownBorderBrush"] = Brush("AppBorderBrush");
    }

    private async void SourceBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SourceBox.SelectedItem is not ComboBoxItem { Tag: string tag } || tag == _sourceKey)
        {
            return;
        }

        _sourceKey = tag;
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

    /// <summary>当前选择的本地日期区间（含端点）与上一段等长区间。</summary>
    private DailyUsageRange ResolveRange() =>
        DailyUsageRanges.Resolve(_rangeKey, DateOnly.FromDateTime(DateTime.Now));

    private string? SourceFilter => _sourceKey == "all" ? null : _sourceKey;

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        _loading = true;
        _loadError = null;
        _refreshNote = null;
        ExportButton.IsEnabled = false;
        ChartEmptyText.IsVisible = true;
        ChartEmptyText.Text = "正在统计…";
        DrawChart();

        try
        {
            var range = ResolveRange();
            _hasPrevious = range.PrevStart is not null && range.PrevEnd is not null;

            // 先把已保存的日报表读回来（通常瞬间完成）；再按文件游标决定要不要扫日志。
            var loaded = await App.UsageHistory.LoadAsync();
            if (version != _loadVersion)
            {
                return;
            }

            DailyUsageSnapshot snapshot;
            try
            {
                snapshot = (await App.UsageHistory.RefreshAsync(
                    App.Settings.EnabledLiveSources,
                    App.Settings.NormalizedHistoryRetentionDays)).Snapshot;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 日志读取失败时，已落盘的历史仍然能看。
                snapshot = loaded;
                _refreshNote = $"日志更新失败：{exception.Message}";
            }

            if (version != _loadVersion)
            {
                return;
            }

            ApplySnapshot(snapshot.Rows, range);
        }
        catch (Exception exception)
        {
            if (version != _loadVersion)
            {
                return;
            }

            _loadError = exception.Message;
            _allRows = [];
            _report = null;
            _previousReport = null;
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

    private void ApplySnapshot(IReadOnlyList<DailyUsageRow> rows, DailyUsageRange range)
    {
        _allRows = rows;
        var start = range.Start;
        if (_rangeKey == "all")
        {
            start = EarliestRowDay(rows) ?? range.End;
        }

        _rangeStartDate = start;
        _rangeEndDate = range.End;

        var filter = SourceFilter;
        _report = DailyUsageReports.Build(rows, _rangeStartDate, _rangeEndDate, filter);
        _previousReport = _hasPrevious && range.PrevStart is { } prevStart && range.PrevEnd is { } prevEnd
            ? DailyUsageReports.Build(rows, prevStart, prevEnd, filter)
            : null;
        _days = _report.Days;
    }

    private static DateOnly? EarliestRowDay(IReadOnlyList<DailyUsageRow> rows)
    {
        DateOnly? earliest = null;
        foreach (var row in rows)
        {
            if (row.Requests > 0
                && DailyUsageTime.TryParseDay(row.Day, out var day)
                && (earliest is null || day < earliest))
            {
                earliest = day;
            }
        }

        return earliest;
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
        var report = _report ?? DailyUsageReports.Build(
            _allRows, _rangeStartDate, _rangeEndDate, SourceFilter);
        _days = report.Days;
        ScopeNoteText.Text = $"{ScopeNoteText.Text} · {report.Totals.Requests:N0} 条响应";
        var previous = _hasPrevious ? _previousReport?.Totals : null;

        UpdateSummary(report, previous);
        UpdateLegend();
        UpdateFooter(report);
        if (_refreshNote is not null)
        {
            UnpricedNoteText.Text = string.IsNullOrEmpty(UnpricedNoteText.Text)
                ? _refreshNote
                : $"{UnpricedNoteText.Text} · {_refreshNote}";
        }

        DrawChart();
    }

    private void UpdateRangeText()
    {
        var days = Math.Max(1, _rangeEndDate.DayNumber - _rangeStartDate.DayNumber + 1);
        RangeText.Text = _rangeStartDate == _rangeEndDate
            ? $"{_rangeStartDate:yyyy/MM/dd} · 1 天"
            : $"{_rangeStartDate:yyyy/MM/dd} – {_rangeEndDate:yyyy/MM/dd} · {days} 天";
        ScopeNoteText.Text = _sourceKey == "all"
            ? "本机会话 · 全部来源"
            : "本机会话 · " + LiveSources.DisplayName(_sourceKey);
    }

    // ------------------------------------------------------------------
    // 汇总
    // ------------------------------------------------------------------

    private static DailyUsageTotals SourceTotals(DailyUsageDay day, string sourceId)
    {
        long requests = 0, input = 0, cached = 0, cacheWrite = 0, output = 0, reasoning = 0;
        long cost = 0, unpriced = 0, measuredOutput = 0, measuredMs = 0;
        var matched = false;
        foreach (var source in day.Sources)
        {
            if (!string.Equals(source.SourceId, sourceId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matched = true;
            var totals = source.Totals;
            requests += totals.Requests;
            input += totals.InputTokens;
            cached += totals.CachedInputTokens;
            cacheWrite += totals.CacheWriteInputTokens;
            output += totals.OutputTokens;
            reasoning += totals.ReasoningTokens;
            cost += totals.CostMicroUsd;
            unpriced += totals.UnpricedRequests;
            measuredOutput += totals.MeasuredOutputTokens;
            measuredMs += totals.MeasuredMs;
        }

        return matched
            ? new DailyUsageTotals(requests, input, cached, cacheWrite, output, reasoning, cost, unpriced,
                measuredOutput, measuredMs)
            : DailyUsageTotals.Zero;
    }

    // ------------------------------------------------------------------
    // 摘要卡片
    // ------------------------------------------------------------------

    private void UpdateSummary(DailyUsageReport report, DailyUsageTotals? previous)
    {
        var current = report.Totals;
        OutputValueText.Text = FormatCount(current.OutputTokens);
        InputValueText.Text = FormatCount(current.InputTokens);
        RequestsValueText.Text = current.Requests.ToString("N0");
        SpeedValueText.Text = current.AverageSpeed is { } speed ? $"{FormatRate(speed)} tok/s" : "–";
        CostValueText.Text = FormatCost(current.CostMicroUsd, current.PricedRequests, current.UnpricedRequests);

        SetDelta(OutputSubText, current.OutputTokens, previous?.OutputTokens);
        InputSubText.Text = report.TopInputDay is { } topInputDate
            ? $"单日最高 {topInputDate:M/d}"
            : "—";
        RequestsSubText.Text = report.ActiveDays > 0 ? $"活跃 {report.ActiveDays} 天" : "—";
        SetDelta(SpeedSubText, current.AverageSpeed, previous?.AverageSpeed);
        CostSubText.Text = report.ActiveDays > 0 && current.PricedRequests > 0
            ? $"日均 {FormatUsd(current.CostMicroUsd / 1_000_000m / report.ActiveDays)}"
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

        var outputValues = _days.Select(day => (double)day.Totals.OutputTokens).ToArray();
        var inputValues = _days.Select(day => (double)day.Totals.InputTokens).ToArray();
        var requestValues = _days.Select(day => (double)day.Totals.Requests).ToArray();
        var speedValues = _days.Select(day => day.Totals.AverageSpeed ?? 0).ToArray();
        var costValues = _days.Select(day => day.Totals.CostMicroUsd / 1_000_000d).ToArray();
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

    private void UpdateFooter(DailyUsageReport report)
    {
        if (_loadError is not null)
        {
            UnpricedNoteText.Text = string.Empty;
            return;
        }

        var summary = report.Totals;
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
        if (_sourceKey == "all")
        {
            foreach (var id in SourcesIn(_days))
            {
                AddLegend(LiveSources.DisplayName(id), LiveSources.BrushKey(id));
            }
        }
        else
        {
            AddLegend(LiveSources.DisplayName(_sourceKey), LiveSources.BrushKey(_sourceKey));
        }
    }

    private void AddLegend(string name, string brushKey)
    {
        var item = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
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

        if (_days.Count == 0 || _days.All(day => ChartValue(day) <= 0 && day.Totals.AverageSpeed is null))
        {
            var sourceName = _sourceKey == "all" ? "本机会话" : LiveSources.DisplayName(_sourceKey);
            ChartEmptyText.Text = App.Settings.HasEnabledLiveSource
                ? $"这段时间没有 {sourceName} 的会话记录"
                : "本机会话来源已关闭，请到设置 → 来源开启";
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

        var maxSpeed = _days.Where(day => day.Totals.AverageSpeed is not null)
            .Select(day => day.Totals.AverageSpeed!.Value).DefaultIfEmpty(0).Max();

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
        var sourceIds = _sourceKey == "all" ? SourcesIn(_days) : new List<string> { _sourceKey };

        for (var index = 0; index < _days.Count; index++)
        {
            var day = _days[index];
            var x = left + (index + 0.5) * step;
            var bottomY = top + plotHeight;

            if (_sourceKey == "all")
            {
                foreach (var sourceId in sourceIds)
                {
                    bottomY = DrawBarSegment(x, bottomY, barWidth, ChartValue(day, sourceId), maxValue,
                        plotHeight, LiveSources.BrushKey(sourceId), day.Day);
                }
            }
            else
            {
                DrawBarSegment(x, bottomY, barWidth, ChartValue(day, _sourceKey), maxValue, plotHeight,
                    LiveSources.BrushKey(_sourceKey), day.Day);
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
                if (day.Totals.AverageSpeed is not { } speed)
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
                if (index == _days.Count - 1 || _days[index + 1].Totals.AverageSpeed is null)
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
                Text = _days[index].Day.ToString("M/d"),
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
        double plotHeight, string brushKey, DateOnly date)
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
            Opacity = date == DateOnly.FromDateTime(DateTime.Today) ? 0.6 : 0.92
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

    private double ChartValue(DailyUsageDay day) => _chartMetric == "cost"
        ? day.Totals.CostMicroUsd / 1_000_000d
        : day.Totals.OutputTokens;

    private double ChartValue(DailyUsageDay day, string sourceId)
    {
        var totals = SourceTotals(day, sourceId);
        return _chartMetric == "cost"
            ? totals.CostMicroUsd / 1_000_000d
            : totals.OutputTokens;
    }

    /// <summary>当前报告区间里出现过请求的来源，按 LiveSources.All 的固定顺序排列。</summary>
    private static List<string> SourcesIn(IReadOnlyList<DailyUsageDay> days)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var day in days)
        {
            foreach (var source in day.Sources)
            {
                if (source.Totals.Requests > 0) set.Add(source.SourceId);
            }
        }

        var list = set.ToList();
        list.Sort((a, b) =>
        {
            var rankA = SourceRank(a);
            var rankB = SourceRank(b);
            return rankA != rankB ? rankA.CompareTo(rankB) : string.CompareOrdinal(a, b);
        });
        return list;
    }

    private static int SourceRank(string sourceId)
    {
        for (var index = 0; index < LiveSources.All.Count; index++)
        {
            if (string.Equals(LiveSources.All[index], sourceId, StringComparison.OrdinalIgnoreCase)) return index;
        }

        return int.MaxValue;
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
            var report = _report;
            if (report is null)
            {
                return;
            }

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

            // CSV 与界面卡片共用同一个 DailyUsageReport，避免两处口径不一致。
            var csv = DailyUsageCsv.Build(report);
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            await writer.WriteAsync(csv);

            var rowCount = 0;
            foreach (var day in report.Days)
            {
                rowCount += day.Sources.Count(source => source.Totals.Requests > 0);
            }

            UnpricedNoteText.Text = $"已导出 {rowCount} 行 CSV";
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

    private static string FormatCost(long costMicro, long pricedRequests, long unpricedRequests)
    {
        if (pricedRequests == 0)
        {
            return unpricedRequests > 0 ? "—" : "$0.00";
        }

        var text = FormatUsd(costMicro / 1_000_000m);
        return unpricedRequests > 0 ? $"≥{text}" : text;
    }
}
