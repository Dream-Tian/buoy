using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Platform.MacOS;
using KoiDial.Platform.Windows;

namespace KoiDial;

/// <summary>
/// 本机会话的用量历史：每日 token / 请求 / 平均速度 / API 等价费用。
/// 数据来自本地 SQLite 索引和兼容 JSON 的每日汇总（按日 × 来源 × 模型），
/// 由各本机会话来源的日志回填；日志被清理后仍能看到已有历史。
/// </summary>
public partial class HistoryWindow : Window
{
    private const double ChartLeft = 46;
    private const double ChartRight = 42;
    private const double ChartTop = 12;
    private const double ChartBottom = 22;
    private const double ChartTooltipWidth = 260;
    private const double ChartTooltipContentWidth = ChartTooltipWidth - 22;
    private const string RefreshButtonTip = "重新检查本机日志和共享文件夹";
    private const string ExportButtonTip = "导出当前筛选范围的全部用量为 CSV";

    private string _rangeKey = DailyUsageRanges.DefaultKey;
    private string _sourceKey = "all";
    private string _deviceKey = UsageSyncRows.AllDevices;
    private string _chartMetric = "output";
    private int _loadVersion;
    private bool _loading;
    private List<ComboBoxItem> _sourceItems = [];
    private List<ComboBoxItem> _deviceItems = [];

    private DateOnly _rangeStartDate = DateOnly.FromDateTime(DateTime.Today);
    private DateOnly _rangeEndDate = DateOnly.FromDateTime(DateTime.Today);
    private bool _hasPrevious;

    private DailyUsageIndex _index = new([]);
    private UsageSyncViewState? _state;
    private bool _buildingDeviceBox;
    private DateOnly _reportDate;
    private IReadOnlyList<UsageSyncSnapshot> _deviceSnapshots = [];
    private bool _usageSyncEnabled;
    private DailyUsageReport? _report;
    private DailyUsageReport? _previousReport;
    private IReadOnlyList<DailyUsageDay> _days = [];
    private IReadOnlyList<LiveResponse> _localPeakResponses = [];
    private IReadOnlyList<UsageBreakdownRow> _providerBreakdown = [];
    private IReadOnlyList<UsageBreakdownRow> _modelBreakdown = [];
    private UsageBreakdownDimension _breakdownDimension = UsageBreakdownDimension.Provider;
    private UsageBreakdownSortColumn _breakdownSortColumn = UsageBreakdownSortColumn.Requests;
    private bool _breakdownSortDescending = true;
    private const string BreakdownColumnDefinitions = "2.3*,1*,1.05*,1*,1.1*,1.1*,1.15*";
    private string? _loadError;
    private string? _refreshNote;
    private double _chartWidth;
    private double _chartHeight;
    private double _chartPlotLeft;
    private double _chartPlotTop;
    private double _chartPlotWidth;
    private double _chartPlotHeight;
    private double _chartStep;
    private double _chartMaxSpeed;
    private List<string> _chartSourceIds = [];
    private Point? _chartPointer;
    private int _hoveredDayIndex = -1;
    private readonly DispatcherTimer _refreshFeedbackTimer = new();
    private readonly DispatcherTimer _exportFeedbackTimer = new();
    private static readonly TimeSpan SuccessFeedbackDuration = TimeSpan.FromSeconds(1.8);
    private static readonly TimeSpan ErrorFeedbackDuration = TimeSpan.FromSeconds(2.8);

    public HistoryWindow() : this(null)
    {
    }

    public HistoryWindow(string? initialSource)
    {
        InitializeComponent();
        _refreshFeedbackTimer.Tick += (_, _) => ResetRefreshButtonFeedback();
        _exportFeedbackTimer.Tick += (_, _) => ResetExportButtonFeedback();
        NativeMenu.SetMenu(this, App.BuildWindowMenu(this));
        MacWindowResize.Attach(this);
        WindowsWindowResize.Attach(this);
        if (LiveSources.IsKnown(initialSource))
        {
            _sourceKey = initialSource!;
        }

        BuildSourceBox();
        ApplySourcePopupMaterial();
        App.ThemeApplied += ApplySourcePopupMaterial;
        PointerPressed += (_, eventArgs) =>
        {
            if (eventArgs.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
                !IsInteractiveSource(eventArgs.Source))
            {
                BeginMoveDrag(eventArgs);
            }
        };
        Opened += async (_, _) =>
        {
            ApplyShellStyle();
            UpdateButtonStates();
            if (App.UsageSyncState is { } state && state.Matches(App.Settings)) RefreshSyncedUsage(state);
            await LoadAsync();
        };
        // 图表画布尺寸由布局决定：明细表增删行、窗口缩放都会改变它的高度。
        // 监听画布自身而不是窗口，才能保证重绘时用到的 Bounds 已经是最新值，
        // 否则会按旧高度绘制，底部柱子和日期标签超出画布被裁掉。
        HistoryChartCanvas.SizeChanged += (_, _) => DrawChart();
        HistoryChartCanvas.PointerMoved += HistoryChartCanvas_PointerMoved;
        HistoryChartCanvas.PointerExited += HistoryChartCanvas_PointerExited;
        Closed += (_, _) =>
        {
            _loadVersion++;
            _refreshFeedbackTimer.Stop();
            _exportFeedbackTimer.Stop();
            App.ThemeApplied -= ApplySourcePopupMaterial;
            App.SyncActivationPolicySoon();
        };
    }

    /// <summary>
    /// 指针落在按钮、下拉框、输入框、滚动区这类控件上时不当作窗口拖动，交给控件自己处理。
    /// ComboBox 未展开时不会把 PointerPressed 标记为已处理，如果这里不排除，
    /// 按下就会进入系统的窗口拖动循环并吞掉释放事件，导致下拉列表无法展开。
    /// 判断从命中元素自身开始向上找，避免命中控件本身时漏判。
    /// </summary>
    private static bool IsInteractiveSource(object? source)
    {
        for (var node = source as Visual; node is not null; node = node.GetVisualParent())
        {
            if (node is Button or TextBox or CheckBox or Slider or ComboBox or ScrollBar or ScrollViewer)
            {
                return true;
            }
        }

        return false;
    }

    internal void ApplyShellStyle()
    {
        var radius = App.Settings.NormalizedCornerRadius;
        ShellBorder.CornerRadius = new CornerRadius(radius);
        App.ApplyWindowVibrancy(this, radius);
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    private async void RefreshHistoryButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _refreshFeedbackTimer.Stop();
        RefreshHistoryButton.Classes.Set("feedback-success", false);
        RefreshHistoryButton.Classes.Set("feedback-error", false);
        RefreshHistoryButton.Classes.Set("feedback-busy", true);
        await LoadAsync(recheck: true);
        RefreshHistoryButton.Classes.Set("feedback-busy", false);
        if (!IsVisible) return;

        var failed = _loadError is not null || _refreshNote is not null;
        RefreshHistoryButton.Classes.Set("feedback-error", failed);
        RefreshHistoryButton.Classes.Set("feedback-success", !failed);
        RefreshHistoryButton.Content = failed ? "刷新失败" : "已刷新 ✓";
        _refreshFeedbackTimer.Interval = failed ? ErrorFeedbackDuration : SuccessFeedbackDuration;
        _refreshFeedbackTimer.Start();
    }

    private void ResetRefreshButtonFeedback()
    {
        _refreshFeedbackTimer.Stop();
        RefreshHistoryButton.Classes.Set("feedback-success", false);
        RefreshHistoryButton.Classes.Set("feedback-error", false);
        RefreshHistoryButton.Classes.Set("feedback-busy", false);
        RefreshHistoryButton.Content = "刷新";
        ToolTip.SetTip(RefreshHistoryButton, _loadError is not null
            ? $"刷新失败：{_loadError}"
            : _refreshNote ?? RefreshButtonTip);
    }

    private void ResetExportButtonFeedback()
    {
        _exportFeedbackTimer.Stop();
        ExportButton.Classes.Set("feedback-success", false);
        ExportButton.Classes.Set("feedback-error", false);
        ExportButton.Classes.Set("feedback-busy", false);
        ExportButton.Content = "导出 CSV";
        ToolTip.SetTip(ExportButton, ExportButtonTip);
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
                Content = item.DisplayName,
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
        DeviceBox.Resources["ComboBoxDropDownBackground"] = Brush("AppPanelBrush");
        DeviceBox.Resources["ComboBoxDropDownBorderBrush"] = Brush("AppBorderBrush");
        if (_state is not null)
        {
            // 明细行由代码创建，画刷是创建时的资源快照；主题切换后重建以沿用新配色。
            RenderBreakdownTable();
        }
    }

    private void BuildDeviceBox(UsageSyncViewState state)
    {
        _deviceItems = [];
        _usageSyncEnabled = state.Enabled;
        DeviceBox.IsVisible = state.Enabled;
        if (state.Enabled)
        {
            _deviceItems.Add(new ComboBoxItem
            {
                Content = "全部设备",
                Tag = UsageSyncRows.AllDevices
            });

            var names = state.OrderedDevices
                .GroupBy(device => device.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.Count(),
                    StringComparer.OrdinalIgnoreCase);
            foreach (var device in state.OrderedDevices)
            {
                var display = names[device.DeviceName] > 1
                    ? $"{device.DeviceName} · {device.DeviceId[..4]}"
                    : device.DeviceName;
                if (device.DeviceId == state.LocalDeviceId)
                {
                    display += "（本机）";
                }

                _deviceItems.Add(new ComboBoxItem
                {
                    Content = display,
                    Tag = device.DeviceId
                });
            }
        }

        DeviceBox.ItemsSource = _deviceItems;
        if (!_deviceItems.Any(item => item.Tag is string tag && tag == _deviceKey))
        {
            _deviceKey = UsageSyncRows.AllDevices;
        }

        DeviceBox.SelectedItem = _deviceItems.FirstOrDefault(
            item => item.Tag is string tag && tag == _deviceKey);
    }

    private void DeviceBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_buildingDeviceBox || DeviceBox.SelectedItem is not ComboBoxItem { Tag: string tag } || tag == _deviceKey)
        {
            return;
        }

        _deviceKey = tag;
        if (_deviceSnapshots.Count == 0)
        {
            return;
        }

        RebuildIndex();
        UpdateReport();
    }

    private void SourceBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SourceBox.SelectedItem is not ComboBoxItem { Tag: string tag } || tag == _sourceKey)
        {
            return;
        }

        _sourceKey = tag;
        UpdateReport();
    }

    private void RangeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || tag == _rangeKey)
        {
            return;
        }

        _rangeKey = tag;
        UpdateButtonStates();
        UpdateReport();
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

    private string? SourceFilter => _sourceKey == "all" ? null : _sourceKey;

    // 只在打开和明确刷新时检查磁盘。刷新中仍可使用上次的快照，完成时按当时的选择重新绘制。
    private async Task LoadAsync(bool recheck = false)
    {
        if (_loading) return;
        var version = ++_loadVersion;
        _loading = true;
        _loadError = null;
        RefreshHistoryButton.IsEnabled = false;
        RefreshHistoryButton.Content = "刷新中…";
        ExportButton.IsEnabled = _report is not null;
        if (_report is null)
        {
            ChartEmptyText.IsVisible = true;
            ChartEmptyText.Text = "正在统计…";
        }

        try
        {
            var loaded = await App.UsageHistory.LoadAsync();
            if (version != _loadVersion) return;
            UsageSyncViewState? state;
            try
            {
                await App.RefreshUsageHistoryAsync(reloadWidget: false, recheckSync: recheck);
                state = App.UsageSyncState;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                state = await App.RefreshUsageSyncStateAsync(loaded, recheck: recheck,
                    sourceWarning: $"日志更新失败，{exception.Message}");
                App.RefreshWidgetSnapshot();
            }
            if (version != _loadVersion) return;
            IReadOnlyList<LiveResponse> peakResponses = [];
            try
            {
                peakResponses = await App.HistoryReader.ReadHistoricalResponsesAsync();
            }
            catch (Exception)
            {
                // 峰值只是附加指标，读取失败时显示 —，不影响历史汇总本身。
            }
            if (version != _loadVersion) return;
            _localPeakResponses = peakResponses;
            if (state is not null)
            {
                ApplySnapshot(state);
                // 打开窗口时 Opened 可能已用同步快照先画过一次；原始日志到达后即使快照没变也要补上峰值。
                if (_report is not null) UpdateReport();
            }
        }
        catch (Exception exception)
        {
            if (version != _loadVersion) return;
            if (_report is null) _loadError = exception.Message;
            else _refreshNote = $"刷新失败，仍显示上次数据。{exception.Message}";
            RenderAll();
        }
        finally
        {
            if (version == _loadVersion)
            {
                _loading = false;
                RefreshHistoryButton.IsEnabled = true;
                RefreshHistoryButton.Content = "刷新";
                ExportButton.IsEnabled = _report is not null;
            }
        }
    }

    internal void RefreshSyncedUsage(UsageSyncViewState state)
    {
        if (!_loading && state.Matches(App.Settings)) ApplySnapshot(state);
    }

    private void ApplySnapshot(UsageSyncViewState state)
    {
        if (!state.Matches(App.Settings)) return;
        var unchanged = state.SameHistory(_state);
        var sameNote = _refreshNote == state.SourceWarning;
        _state = state;
        _deviceSnapshots = state.Devices;
        _loadError = null;
        _refreshNote = state.SourceWarning;
        DeviceStatusButton.ShowStatus(SyncStatus.Describe(App.Settings, state, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (!unchanged)
        {
            _buildingDeviceBox = true;
            try { BuildDeviceBox(state); }
            finally { _buildingDeviceBox = false; }
            RebuildIndex();
        }
        if (!unchanged || _report is null || _reportDate != DateOnly.FromDateTime(DateTime.Today))
            UpdateReport();
        else if (!sameNote) RenderAll();
        ExportButton.IsEnabled = _report is not null;
    }

    private void RebuildIndex() =>
        _index = new DailyUsageIndex(UsageSyncRows.Select(_deviceSnapshots, _deviceKey));

    private void UpdateReport()
    {
        if (_state is null) return;
        _reportDate = DateOnly.FromDateTime(DateTime.Today);
        var range = DailyUsageRanges.Resolve(_rangeKey, _reportDate);
        _hasPrevious = range.PrevStart is not null && range.PrevEnd is not null;
        _rangeStartDate = _rangeKey == "all" ? _index.FirstDay ?? range.End : range.Start;
        _rangeEndDate = range.End;
        _report = _index.Report(_rangeStartDate, _rangeEndDate, SourceFilter);
        _previousReport = range.PrevStart is { } start && range.PrevEnd is { } end
            ? _index.Report(start, end, SourceFilter) : null;
        RenderAll();
    }

    private void RenderAll()
    {
        if (_loadError is not null)
        {
            RangeText.Text = "读取失败";
            ChartEmptyText.IsVisible = true;
            ChartEmptyText.Text = $"读取会话记录失败：{_loadError}";
            ChartLegend.Children.Clear();
            HistoryChartCanvas.Children.Clear();
            ToolTip.SetTip(RefreshHistoryButton, $"刷新失败：{_loadError}");
            _providerBreakdown = [];
            _modelBreakdown = [];
            RenderBreakdownTable();
            return;
        }

        UpdateRangeText();
        var report = _report ?? _index.Report(_rangeStartDate, _rangeEndDate, SourceFilter);
        _days = report.Days;
        var previous = _hasPrevious ? _previousReport?.Totals : null;
        UpdateSummary(report, previous);
        var providerRows = _index.Breakdown(_rangeStartDate, _rangeEndDate, SourceFilter,
            UsageBreakdownDimension.Provider);
        var modelRows = _index.Breakdown(_rangeStartDate, _rangeEndDate, SourceFilter,
            UsageBreakdownDimension.Model);
        var peaks = PeaksForSelection(_rangeStartDate, _rangeEndDate);
        _providerBreakdown = providerRows
            .Select(row => row with { PeakSpeed = PeakFor(peaks.ProviderPeaks, row.Key) })
            .ToArray();
        _modelBreakdown = modelRows
            .Select(row => row with { PeakSpeed = PeakFor(peaks.ModelPeaks, row.Key) })
            .ToArray();
        RenderBreakdownTable();
        UpdateLegend();
        ToolTip.SetTip(RefreshHistoryButton, _refreshNote ?? RefreshButtonTip);

        DrawChart();
    }

    private void UpdateRangeText()
    {
        var days = Math.Max(1, _rangeEndDate.DayNumber - _rangeStartDate.DayNumber + 1);
        RangeText.Text = _rangeStartDate == _rangeEndDate
            ? $"{_rangeStartDate:yyyy/MM/dd} · 1 天"
            : $"{_rangeStartDate:yyyy/MM/dd} – {_rangeEndDate:yyyy/MM/dd} · {days} 天";
    }

    /// <summary>只有当前选择包含本机时，才有可读取的逐请求原始日志。</summary>
    private bool IncludesLocalPeaks =>
        !_usageSyncEnabled
        || string.Equals(_deviceKey, UsageSyncRows.AllDevices, StringComparison.OrdinalIgnoreCase)
        || string.Equals(_deviceKey, App.LocalDeviceId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(_deviceKey, _state?.LocalDeviceId, StringComparison.OrdinalIgnoreCase);

    private static double? PeakFor(IReadOnlyDictionary<string, double> peaks, string key) =>
        peaks.TryGetValue(key, out var peak) ? peak : null;

    /// <summary>
    /// 本机用原始日志实时计算；其他设备读取其快照中随每日汇总传来的实测峰值。各设备取最高值，
    /// 不跨设备相加。旧版设备的快照没有峰值时只少一份样本，不影响其余统计。
    /// </summary>
    private HistoryPeakSpeeds PeaksForSelection(DateOnly from, DateOnly toInclusive)
    {
        var peaks = IncludesLocalPeaks
            ? HistoryPeakSpeedReader.Compute(_localPeakResponses, from, toInclusive, SourceFilter)
            : HistoryPeakSpeeds.Empty;
        IEnumerable<UsageSyncSnapshot> devices = _deviceKey == UsageSyncRows.AllDevices
            ? _deviceSnapshots
            : _deviceSnapshots.Where(device =>
                string.Equals(device.DeviceId, _deviceKey, StringComparison.OrdinalIgnoreCase));
        foreach (var device in devices)
        {
            if (device.Peaks is not { Count: > 0 } samples) continue;
            peaks = HistoryPeakSpeeds.Combine(peaks,
                HistoryPeakSpeedReader.Resolve(samples, from, toInclusive, SourceFilter));
        }

        return peaks;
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
    // 统计卡片（保留数字与对比说明，不再绘制迷你趋势线）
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

    // ------------------------------------------------------------------
    // 供应商 / 模型明细表
    // ------------------------------------------------------------------

    private void BreakdownTab_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        var dimension = tag == "model" ? UsageBreakdownDimension.Model : UsageBreakdownDimension.Provider;
        if (dimension == _breakdownDimension)
        {
            return;
        }

        _breakdownDimension = dimension;
        RenderBreakdownTable();
    }

    private void BreakdownSort_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }
            || !Enum.TryParse<UsageBreakdownSortColumn>(tag, out var column)
            || !Enum.IsDefined(column))
        {
            return;
        }

        if (_breakdownSortColumn == column)
        {
            _breakdownSortDescending = !_breakdownSortDescending;
        }
        else
        {
            _breakdownSortColumn = column;
            _breakdownSortDescending = true;
        }

        RenderBreakdownTable();
    }

    private void RenderBreakdownTable()
    {
        var providers = _breakdownDimension == UsageBreakdownDimension.Provider;
        ProviderTableCountText.Text = _providerBreakdown.Count.ToString();
        ModelTableCountText.Text = _modelBreakdown.Count.ToString();
        ProviderTableTab.Classes.Set("active", providers);
        ModelTableTab.Classes.Set("active", !providers);
        ProviderTabIndicator.IsVisible = providers;
        ModelTabIndicator.IsVisible = !providers;
        BreakdownNameHeader.Text = providers ? "供应商" : "模型";
        UpdateBreakdownSortHeaders();

        BreakdownRowsPanel.Children.Clear();
        var source = providers ? _providerBreakdown : _modelBreakdown;
        var rows = UsageBreakdowns.Sort(source, _breakdownSortColumn, _breakdownSortDescending);
        BreakdownEmptyText.IsVisible = rows.Count == 0;
        BreakdownScroll.MinHeight = rows.Count == 0 ? 48 : 0;
        if (rows.Count == 0)
        {
            BreakdownEmptyText.Text = _loadError is not null
                ? $"读取失败：{_loadError}"
                : _loading && _report is null ? "正在统计…" : "所选范围内暂无数据";
            return;
        }

        foreach (var row in rows)
        {
            BreakdownRowsPanel.Children.Add(BuildBreakdownRow(row, providers));
        }
    }

    private void UpdateBreakdownSortHeaders()
    {
        SetSortHeader(SortRequestsButton, SortRequestsArrow, UsageBreakdownSortColumn.Requests);
        SetSortHeader(SortCostButton, SortCostArrow, UsageBreakdownSortColumn.Cost);
        SetSortHeader(SortTokensButton, SortTokensArrow, UsageBreakdownSortColumn.Tokens);
        SetSortHeader(SortCacheButton, SortCacheArrow, UsageBreakdownSortColumn.CacheHitRate);
        SetSortHeader(SortSpeedButton, SortSpeedArrow, UsageBreakdownSortColumn.Speed);
        SetSortHeader(SortFastestSpeedButton, SortFastestSpeedArrow, UsageBreakdownSortColumn.FastestSpeed);
    }

    private void SetSortHeader(Button button, TextBlock arrow, UsageBreakdownSortColumn column)
    {
        var active = column == _breakdownSortColumn;
        button.Classes.Set("sorted", active);
        arrow.IsVisible = active;
        if (active)
        {
            arrow.Text = _breakdownSortDescending ? "↓" : "↑";
        }
    }

    private Border BuildBreakdownRow(UsageBreakdownRow row, bool showSourceColor)
    {
        var grid = new Grid
        {
            Height = 32,
            Margin = new Thickness(16, 0, 10, 0),
            ColumnDefinitions = new ColumnDefinitions(BreakdownColumnDefinitions)
        };
        var label = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (showSourceColor)
        {
            label.Children.Add(new Ellipse
            {
                Width = 5,
                Height = 5,
                Fill = Brush(LiveSources.BrushKey(row.Key)),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var name = new TextBlock
        {
            Text = row.Name,
            FontSize = 11.5,
            Foreground = Brush("AppTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(name, row.Name);
        label.Children.Add(name);
        grid.Children.Add(label);

        var totals = row.Totals;
        AddBreakdownValue(grid, 1, totals.Requests.ToString("N0"));
        AddBreakdownValue(grid, 2,
            FormatCost(totals.CostMicroUsd, totals.PricedRequests, totals.UnpricedRequests),
            muted: totals.Requests > 0 && totals.PricedRequests == 0 && totals.UnpricedRequests > 0);
        AddBreakdownValue(grid, 3, FormatCount(row.TotalTokens));
        AddBreakdownValue(grid, 4, FormatHitRate(row.CacheHitRate), muted: row.CacheHitRate is null);
        AddBreakdownValue(grid, 5, row.AverageSpeed is { } speed ? $"{FormatRate(speed)} tok/s" : "—",
            muted: row.AverageSpeed is null);
        AddBreakdownValue(grid, 6,
            row.PeakSpeed is { } fastest ? $"{FormatRate(fastest)} tok/s" : "—",
            muted: row.PeakSpeed is null);

        return new Border
        {
            BorderBrush = Brush("AppBorderBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = grid
        };
    }

    private void AddBreakdownValue(Grid grid, int column, string text, bool muted = false)
    {
        var value = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = Brush(muted ? "AppMutedBrush" : "AppTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(value, column);
        grid.Children.Add(value);
    }

    private static string FormatHitRate(double? rate)
    {
        if (rate is not { } value)
        {
            return "—";
        }

        return value >= 99.95 ? "100%" : $"{value:0.0}%";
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
        HistoryChartOverlay.Children.Clear();
        _hoveredDayIndex = -1;
        _chartStep = 0;
        var width = HistoryChartCanvas.Bounds.Width;
        var height = HistoryChartCanvas.Bounds.Height;
        _chartWidth = width;
        _chartHeight = height;
        if (width < 100 || height < 64)
        {
            return;
        }

        if (_loading && _report is null && _loadError is null)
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

        const double left = ChartLeft;
        const double right = ChartRight;
        const double top = ChartTop;
        const double bottom = ChartBottom;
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
        _chartPlotLeft = left;
        _chartPlotTop = top;
        _chartPlotWidth = plotWidth;
        _chartPlotHeight = plotHeight;
        _chartMaxSpeed = maxSpeed;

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
        _chartStep = step;
        _chartSourceIds = sourceIds;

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

        if (_chartPointer is { } pointer) UpdateChartHover(pointer);
    }

    private void HistoryChartCanvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        _chartPointer = e.GetPosition(HistoryChartCanvas);
        UpdateChartHover(_chartPointer.Value);
    }

    private void HistoryChartCanvas_PointerExited(object? sender, PointerEventArgs e)
    {
        _chartPointer = null;
        ClearChartHover();
    }

    private void UpdateChartHover(Point pointer)
    {
        if (_chartStep <= 0 || _days.Count == 0
            || pointer.X < _chartPlotLeft || pointer.X >= _chartPlotLeft + _chartPlotWidth
            || pointer.Y < 0 || pointer.Y > _chartHeight)
        {
            ClearChartHover();
            return;
        }

        var index = (int)Math.Floor((pointer.X - _chartPlotLeft) / _chartStep);
        if (index < 0 || index >= _days.Count)
        {
            ClearChartHover();
            return;
        }

        if (index == _hoveredDayIndex) return;
        _hoveredDayIndex = index;
        DrawChartHover(index);
    }

    private void ClearChartHover()
    {
        if (_hoveredDayIndex < 0 && HistoryChartOverlay.Children.Count == 0) return;
        _hoveredDayIndex = -1;
        HistoryChartOverlay.Children.Clear();
    }

    private void DrawChartHover(int index)
    {
        HistoryChartOverlay.Children.Clear();
        if (index < 0 || index >= _days.Count || _chartStep <= 0 || _chartPlotWidth <= 0) return;

        var day = _days[index];
        var centerX = _chartPlotLeft + (index + 0.5) * _chartStep;
        var top = _chartPlotTop;
        var bottom = top + _chartPlotHeight;

        var band = new Rectangle
        {
            Width = _chartStep,
            Height = _chartPlotHeight,
            Fill = Brush("AppMutedBrush"),
            Opacity = 0.08
        };
        Canvas.SetLeft(band, _chartPlotLeft + index * _chartStep);
        Canvas.SetTop(band, top);
        HistoryChartOverlay.Children.Add(band);

        HistoryChartOverlay.Children.Add(new Line
        {
            StartPoint = new Point(centerX, top),
            EndPoint = new Point(centerX, bottom),
            Stroke = Brush("AppMutedBrush"),
            StrokeThickness = 1,
            Opacity = 0.55
        });

        if (day.Totals.AverageSpeed is { } speed && _chartMaxSpeed > 0)
        {
            var y = top + _chartPlotHeight * (1 - speed / _chartMaxSpeed);
            var dot = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = Brush("AppTextBrush"),
                Stroke = Brush("AppBackgroundBrush"),
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(dot, centerX - 4.5);
            Canvas.SetTop(dot, y - 4.5);
            HistoryChartOverlay.Children.Add(dot);
        }

        var tooltip = CreateChartTooltip(day);
        var tipLeft = centerX + 12;
        if (tipLeft + ChartTooltipWidth > _chartWidth - 4)
        {
            tipLeft = centerX - ChartTooltipWidth - 12;
        }

        tipLeft = Math.Clamp(tipLeft, 4, Math.Max(4, _chartWidth - ChartTooltipWidth - 4));
        Canvas.SetLeft(tooltip, tipLeft);
        tooltip.Measure(Size.Infinity);
        Canvas.SetTop(tooltip, Math.Clamp(top + 4, 0, Math.Max(0, _chartHeight - tooltip.DesiredSize.Height - 4)));
        HistoryChartOverlay.Children.Add(tooltip);
    }

    private Border CreateChartTooltip(DailyUsageDay day)
    {
        var compact = _chartHeight < 180;
        var content = new StackPanel { Spacing = compact ? 0 : 4, Width = ChartTooltipContentWidth };
        content.Children.Add(new TextBlock
        {
            Text = $"{day.Day:yyyy/MM/dd} · {WeekdayName(day.Day)}",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush("AppTextBrush")
        });

        if (day.Totals.Requests == 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = "无记录",
                FontSize = 10,
                Foreground = Brush("AppMutedBrush")
            });
        }
        else
        {
            content.Children.Add(CreateTooltipDivider());
            content.Children.Add(CreateTooltipRow("输出", FormatCount(day.Totals.OutputTokens)));
            content.Children.Add(CreateTooltipRow("输入（含缓存）", FormatCount(day.Totals.InputTokens)));
            content.Children.Add(CreateTooltipRow("请求", day.Totals.Requests.ToString("N0")));
            content.Children.Add(CreateTooltipRow("平均速度",
                day.Totals.AverageSpeed is { } speed ? $"{FormatRate(speed)} tok/s" : "—"));
            content.Children.Add(CreateTooltipRow("费用（API 等值）",
                FormatCost(day.Totals.CostMicroUsd, day.Totals.PricedRequests, day.Totals.UnpricedRequests)));

            // 小窗口只保留关键指标；放大后追加模型占比 / 各来源费用，避免提示被画布裁掉。
            if (!compact && _chartMetric == "output" && day.Totals.OutputTokens > 0)
            {
                var models = _index.TopOutputModels(day.Day, SourceFilter);
                AddSection(models.Count == 3 ? "模型输出占比 · 前三" : "模型输出占比");
                foreach (var (model, tokens, share) in models)
                {
                    content.Children.Add(CreateModelOutputRow(model, FormatCount(tokens), share));
                }
            }
            else if (!compact && _chartMetric == "cost" && _sourceKey == "all" && day.Sources.Count > 1)
            {
                var activeSources = _chartSourceIds.Where(id => SourceTotals(day, id).Requests > 0).ToList();
                AddSection("各来源费用");
                foreach (var sourceId in activeSources.Take(4))
                {
                    var totals = SourceTotals(day, sourceId);
                    var value = FormatCost(totals.CostMicroUsd, totals.PricedRequests, totals.UnpricedRequests);
                    content.Children.Add(CreateTooltipRow(LiveSources.DisplayName(sourceId), value,
                        Brush(LiveSources.BrushKey(sourceId))));
                }

                if (activeSources.Count > 4)
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = $"… 另 {activeSources.Count - 4} 个来源",
                        FontSize = 9,
                        Foreground = Brush("AppMutedBrush")
                    });
                }
            }
        }

        return new Border
        {
            Width = ChartTooltipWidth,
            Padding = compact ? new Thickness(8, 4) : new Thickness(10, 8),
            Background = Brush("AppPanelBrush"),
            BorderBrush = Brush("AppBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = content
        };

        void AddSection(string title)
        {
            content.Children.Add(CreateTooltipDivider());
            content.Children.Add(new TextBlock { Text = title, FontSize = 9, Foreground = Brush("AppMutedBrush") });
        }
    }

    private Border CreateTooltipDivider() => new()
    {
        Height = 1,
        Background = Brush("AppBorderBrush"),
        Margin = _chartHeight < 180 ? new Thickness(0, 1, 0, 1) : new Thickness(0, 2, 0, 2)
    };

    private Grid CreateModelOutputRow(string label, string value, double share)
    {
        var grid = new Grid
        {
            Width = ChartTooltipContentWidth,
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,Auto,44")
        };
        grid.Children.Add(new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 10,
            Foreground = Brush("AppMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var valueBlock = new TextBlock
        {
            Text = value,
            FontSize = 10,
            Foreground = Brush("AppTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(valueBlock, 1);
        grid.Children.Add(valueBlock);
        var percentage = new TextBlock
        {
            Text = share < 0.001 ? "<0.1%" : $"{share * 100:0.#}%",
            FontSize = 10,
            Foreground = Brush("AppTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(percentage, 2);
        grid.Children.Add(percentage);
        var bar = new Controls.QuotaBar
        {
            Value = Math.Clamp(share * 100, 0, 100),
            Height = 4,
            MinHeight = 4,
            Margin = new Thickness(0, 3, 0, 0),
            TrackBrush = Brush("AppBorderBrush"),
            FillBrush = Brush("AppAccentBrush"),
            IsHitTestVisible = false
        };
        Grid.SetRow(bar, 1);
        Grid.SetColumnSpan(bar, 3);
        grid.Children.Add(bar);
        return grid;
    }

    private Grid CreateTooltipRow(string label, string value, IBrush? dotBrush = null)
    {
        var grid = new Grid
        {
            Width = ChartTooltipContentWidth,
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
        };
        if (dotBrush is not null)
        {
            grid.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = dotBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            });
        }

        var labelBlock = new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 10,
            Foreground = Brush("AppMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(labelBlock, 1);
        grid.Children.Add(labelBlock);
        var valueBlock = new TextBlock
        {
            Text = value,
            FontSize = 10,
            Foreground = Brush("AppTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(valueBlock, 2);
        grid.Children.Add(valueBlock);
        return grid;
    }

    private static string WeekdayName(DateOnly day) => day.DayOfWeek switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };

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
        ResetExportButtonFeedback();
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
                SuggestedFileName = $"koidial-history-{DateTime.Now:yyyyMMdd}.csv",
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

            ExportButton.IsEnabled = false;
            ExportButton.Classes.Set("feedback-busy", true);
            ExportButton.Content = "导出中…";

            // CSV 与界面卡片共用同一个 DailyUsageReport，避免两处口径不一致。
            var csv = DailyUsageCsv.Build(report);
            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await writer.WriteAsync(csv);
            }

            var rowCount = 0;
            foreach (var day in report.Days)
            {
                rowCount += day.Sources.Count(source => source.Totals.Requests > 0);
            }

            ToolTip.SetTip(ExportButton, $"已导出 {rowCount} 行 CSV");
            ExportButton.Classes.Set("feedback-busy", false);
            ExportButton.Classes.Set("feedback-success", true);
            ExportButton.Content = "已导出 ✓";
            _exportFeedbackTimer.Interval = SuccessFeedbackDuration;
            _exportFeedbackTimer.Start();
        }
        catch (Exception exception)
        {
            ToolTip.SetTip(ExportButton, $"导出失败：{exception.Message}");
            ExportButton.Classes.Set("feedback-busy", false);
            ExportButton.Classes.Set("feedback-success", false);
            ExportButton.Classes.Set("feedback-error", true);
            ExportButton.Content = "导出失败";
            _exportFeedbackTimer.Interval = ErrorFeedbackDuration;
            _exportFeedbackTimer.Start();
        }
        finally
        {
            if (_report is not null)
            {
                ExportButton.IsEnabled = true;
            }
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
