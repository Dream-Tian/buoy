using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using KoiDial.Controls;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Platform.MacOS;
using KoiDial.Pricing;

namespace KoiDial;

/// <summary>
/// 点击菜单栏 / 托盘图标后弹出的用量面板。只保留 CC Switch 快捷面板的「用量」页：
/// 时间范围和指标会记住，面板隐藏时保留窗口（轻量模式下则销毁），每次弹出重新取数。
/// 复用同一个窗口和 300ms 失焦点击保护的做法参考了 CC Switch 的 tray-panel 实现。
/// </summary>
public partial class TrayMenuWindow : Window
{
    private static string _rememberedRange = "today";
    private static string _rememberedMetric = "tokens";

    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private PixelPoint _anchor;
    private string _rangeKey = _rememberedRange;
    private string _metric = _rememberedMetric;
    private DailyUsageSnapshot? _snapshot;
    private DailyUsageReport? _report;
    private IReadOnlyList<TrendBucket>? _hourly;
    private DateOnly _hourlyDay;
    private bool _hourlyAllDevices;
    private int _loadVersion;
    private bool _hourlyLoading;
    private bool _syncingSwitch;
    private bool _closedWindow;

    public TrayMenuWindow()
    {
        InitializeComponent();

        Opened += (_, _) => App.ApplyWindowVibrancy(this, 16);
        Closed += (_, _) =>
        {
            _closedWindow = true;
            _refreshTimer.Stop();
        };
        Deactivated += (_, _) =>
        {
            // 点面板外任意位置就收起，和系统菜单的行为一致。
            if (!IsVisible || _closedWindow)
            {
                return;
            }

            DismissByDeactivation();
        };
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                HideMenu();
                App.NotifyTrayMenuDismissed();
            }
        };
        _refreshTimer.Tick += async (_, _) =>
        {
            // 与 CC Switch 的用量页一样，面板保持打开时每分钟刷新一次；收起后不轮询。
            if (IsVisible)
            {
                await LoadAsync(forceWidgetReload: false);
            }
        };

        SyncSelectionVisuals();
        SyncModeSwitches();
        LightweightSwitch.IsCheckedChanged += LightweightSwitch_Changed;
    }

    /// <summary>
    /// 按 CC Switch tray-panel 的做法：多次点开复用同一个窗口；轻量模式下收起后由 App 销毁。
    /// </summary>
    public void OpenAtCursor()
    {
        _anchor = GetAnchorPoint();
        var screen = Screens.ScreenFromPoint(_anchor) ?? Screens.Primary;
        var scaling = screen?.Scaling ?? 1;
        var area = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);

        // 托盘面板保持窄而紧凑；小屏时只压高度，宽度最多缩到 320。
        var logicalWidth = area.Width / scaling;
        var logicalHeight = area.Height / scaling;
        var width = Math.Min(360, Math.Max(320, logicalWidth - 16));
        var height = Math.Min(540, Math.Max(360, logicalHeight - 24));
        Width = MinWidth = MaxWidth = width;
        Height = MinHeight = height;

        SyncSelectionVisuals();
        SyncModeSwitches();
        _hourlyLoading = false;

        Position = Place(_anchor, new PixelSize(
            (int)Math.Ceiling(width * scaling),
            (int)Math.Ceiling(height * scaling)), area, scaling);
        Show();
        UpdateLayout();
        Position = Place(_anchor, new PixelSize(
            (int)Math.Ceiling(Width * scaling),
            (int)Math.Ceiling(Height * scaling)), area, scaling);
        App.ApplyWindowVibrancy(this, 16);
        MacWindowLevel.SetFollowsActiveSpace(this);
        // 面板是临时浮层，不切普通应用（不出现 Dock 图标），只把应用和面板抬到最前。
        MacWindowLevel.ActivateApplication();
        Activate();
        // 菜单栏图标点击结束后系统可能才把前一个应用切走；在后台优先级再激活一次，
        // 否则以 Accessory 身份从轻量模式打开时面板会被动失去焦点。
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible) return;

            MacWindowLevel.ActivateApplication();
            Activate();
        }, DispatcherPriority.Background);

        _refreshTimer.Stop();
        _refreshTimer.Start();
        _ = LoadAsync(forceWidgetReload: true);
    }

    /// <summary>隐藏但保留窗口和上次的摘要，重新弹出时数据会重新加载。</summary>
    public void HideMenu()
    {
        _refreshTimer.Stop();
        _loadVersion++;
        if (IsVisible)
        {
            Hide();
        }

        MacTrayIcon.SetHighlighted(false);
    }

    /// <summary>设置或别处改变了轻量模式状态时，把开关同步到当前值。</summary>
    public void SyncModeSwitches()
    {
        _syncingSwitch = true;
        try
        {
            LightweightSwitch.IsChecked = App.Settings.LightweightMode;
        }
        finally
        {
            _syncingSwitch = false;
        }
    }

    private void DismissByDeactivation()
    {
        HideMenu();
        App.NotifyTrayMenuDismissed();
    }

    /// <summary>
    /// 菜单栏浮层贴着图标下方弹出并水平居中；托盘在底部时改到上方。
    /// 与 CC Switch 的 place() 一致：图标所在屏幕内居中，边界夹在工作区里。
    /// </summary>
    private static PixelPoint Place(PixelPoint anchor, PixelSize size, PixelRect area, double scaling)
    {
        var margin = (int)Math.Round(8 * scaling);
        var barZone = (int)Math.Round(72 * scaling);
        var x = anchor.X - size.Width / 2;
        var y = anchor.Y <= area.Y + barZone
            ? area.Y + (int)Math.Round(6 * scaling)
            : anchor.Y >= area.Bottom - barZone
                ? anchor.Y - size.Height - (int)Math.Round(6 * scaling)
                : anchor.Y + margin;

        x = Math.Clamp(x, area.X + margin,
            Math.Max(area.X + margin, area.Right - size.Width - margin));
        y = Math.Clamp(y, area.Y + margin,
            Math.Max(area.Y + margin, area.Bottom - size.Height - margin));
        return new PixelPoint(x, y);
    }

    private PixelPoint GetAnchorPoint()
    {
        var primary = Screens.Primary;
        var scaling = primary?.Scaling ?? 1;
        if (OperatingSystem.IsMacOS() && primary is not null && TryGetMacCursor(out var point))
        {
            // CGEvent 返回以主屏左上角为原点的点；Avalonia 的屏幕 / 窗口坐标是物理像素。
            return new PixelPoint(
                (int)Math.Round(point.X * scaling),
                (int)Math.Round(point.Y * scaling));
        }

        if (OperatingSystem.IsWindows() && TryGetCursor(out var cursor))
        {
            return new PixelPoint(cursor.X, cursor.Y);
        }

        var area = primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        return new PixelPoint(
            area.X + area.Width - (int)(170 * scaling),
            area.Y + (int)(30 * scaling));
    }

    // ------------------------------------------------------------------
    // 数据加载
    // ------------------------------------------------------------------

    private async Task LoadAsync(bool forceWidgetReload)
    {
        var version = ++_loadVersion;
        try
        {
            if (App.UsageHistory.CurrentSnapshot is { } cached)
            {
                ApplySnapshot(cached);
            }
            else
            {
                ShowLoading();
            }

            // 每次弹出 / 每分钟刷新时检查一次本机日志和共享目录。
            var result = await App.RefreshUsageHistoryAsync(reloadWidget: forceWidgetReload);
            if (IsStale(version))
            {
                return;
            }

            ApplySnapshot(result.Snapshot);
            if (_rangeKey == "today")
            {
                await LoadHourlyAsync(version, result.Snapshot);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (IsStale(version))
            {
                return;
            }

            Trace.WriteLine($"KoiDial tray usage load failed: {exception.GetType().Name}: {exception.Message}");
            _hourlyLoading = false;
            if (_snapshot is null)
            {
                ShowLoadingError();
            }
            else
            {
                Render();
            }
        }
    }

    private bool IsStale(int version) =>
        version != _loadVersion || _closedWindow || !IsVisible;

    private void ApplySnapshot(DailyUsageSnapshot snapshot)
    {
        _snapshot = snapshot;
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_hourlyDay != today)
        {
            _hourly = null;
            _hourlyDay = default;
            _hourlyAllDevices = false;
        }

        Render();
    }

    private void ShowLoading()
    {
        StatsGrid.IsVisible = true;
        TrendCard.IsVisible = true;
        EmptyStateCard.IsVisible = false;
        CostValueText.Text = "—";
        CostSubText.Text = " ";
        RequestsValueText.Text = "—";
        RequestsSubText.Text = " ";
        TokensValueText.Text = "—";
        TokensSubText.Text = "正在读取用量…";
        CacheHitRateText.Text = "—";
        CacheSubText.Text = " ";
        TrendChart.SetMessage("正在加载趋势…");
    }

    private void ShowLoadingError()
    {
        StatsGrid.IsVisible = true;
        TrendCard.IsVisible = true;
        EmptyStateCard.IsVisible = false;
        CostValueText.Text = "—";
        CostSubText.Text = "读取失败";
        RequestsValueText.Text = "—";
        RequestsSubText.Text = "读取失败";
        TokensValueText.Text = "—";
        TokensSubText.Text = "读取失败";
        CacheHitRateText.Text = "—";
        CacheSubText.Text = "读取失败";
        TrendChart.SetMessage("读取失败，请重试");
    }

    /// <summary>
    /// 当天按小时分组使用日志索引里的原始响应；范围 / 指标切换只重算视图，不重新扫盘。
    /// 与 CC Switch 的 usage trends 一样：当天是小时粒度，其他范围是日粒度。
    /// </summary>
    private async Task LoadHourlyAsync(int version, DailyUsageSnapshot snapshot)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (HasRemoteTodayUsage(App.CurrentUsageSyncDevices(), today))
        {
            // 同步快照只有每日汇总，没有其他设备的逐小时时间。多设备时用一根「今天」柱
            // 展示全部设备合计，而不是把本机的小时曲线误当成总共的走势。
            _hourlyLoading = false;
            _hourlyAllDevices = true;
            _hourlyDay = today;
            _hourly = BuildTodayTotalBucket(snapshot.Rows, today, "当天合计（全部设备）");
            UpdateChart();
            return;
        }

        if (_hourly is not null && _hourlyDay == today && !_hourlyAllDevices)
        {
            UpdateChart();
            return;
        }

        _hourlyAllDevices = false;
        _hourlyLoading = true;
        UpdateChart();
        try
        {
            var start = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue));
            var end = start.AddDays(1);
            var read = await App.HistoryReader.ReadAsync(
                start.ToUnixTimeMilliseconds(),
                end.ToUnixTimeMilliseconds(),
                App.Settings.EnabledLiveSources);
            if (IsStale(version))
            {
                return;
            }

            var buckets = BuildHourlyBuckets(read.Responses, today, App.Settings.SelectedModels);
            if (buckets.All(bucket => bucket.Requests == 0))
            {
                // 只有日报而没有逐条索引时，不伪造逐小时数据：退回一根「今天」的柱子，
                // 数值仍与摘要一致。
                buckets = BuildTodayTotalBucket(snapshot.Rows, today, "当天合计");
            }

            _hourly = buckets;
            _hourlyDay = today;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.WriteLine($"KoiDial tray hourly trend failed: {exception.GetType().Name}: {exception.Message}");
            if (!IsStale(version))
            {
                _hourly = BuildTodayTotalBucket(snapshot.Rows, today, "当天合计");
                _hourlyDay = today;
            }
        }
        finally
        {
            if (!IsStale(version))
            {
                _hourlyLoading = false;
                UpdateChart();
            }
        }
    }

    private IReadOnlyList<TrendBucket> BuildTodayTotalBucket(
        IReadOnlyList<DailyUsageRow> rows, DateOnly today, string tooltipLabel)
    {
        var totals = BuildReport(rows, today).Totals;
        return totals.Requests > 0
            ? new[] { new TrendBucket("今天", tooltipLabel, totals.Requests, totals.TotalTokens, totals.CostMicroUsd) }
            : Array.Empty<TrendBucket>();
    }

    private static bool HasRemoteTodayUsage(
        IReadOnlyList<UsageSyncSnapshot>? devices, DateOnly today)
    {
        if (devices is null)
        {
            return false;
        }

        var key = DailyUsageTime.FormatDay(today);
        return devices.Any(device =>
            !string.Equals(device.DeviceId, App.LocalDeviceId, StringComparison.OrdinalIgnoreCase)
            && device.Rows.Any(row => row.Day == key && row.Requests > 0));
    }

    private static IReadOnlyList<TrendBucket> BuildHourlyBuckets(
        IReadOnlyList<LiveResponse> responses, DateOnly today, IReadOnlyCollection<string> selectedModels)
    {
        var currentHour = Math.Clamp(DateTime.Now.Hour, 0, 23);
        var requests = new long[currentHour + 1];
        var tokens = new long[currentHour + 1];
        var costs = new long[currentHour + 1];

        foreach (var response in responses)
        {
            if (!DailyUsageTime.TryLocalDay(response.EndMs, out var day) || day != today)
            {
                continue;
            }

            if (selectedModels.Count > 0)
            {
                var normalized = DailyUsageReports.NormalizeModelName(response.Model);
                if (!selectedModels.Contains(DailyUsageReports.QualifiedModelName(response.SourceId, normalized))
                    && !selectedModels.Contains(response.Model ?? string.Empty)
                    && !selectedModels.Contains(normalized))
                {
                    continue;
                }
            }

            var hour = DateTimeOffset.FromUnixTimeMilliseconds(response.EndMs).LocalDateTime.Hour;
            if (hour < 0 || hour > currentHour)
            {
                continue;
            }

            requests[hour] += 1;
            tokens[hour] += Math.Max(0, response.InputTokens) + Math.Max(0, response.OutputTokens);
            costs[hour] += PriceTable.Bundled.CostMicroUsd(response) ?? 0;
        }

        var buckets = new List<TrendBucket>(currentHour + 1);
        for (var hour = 0; hour <= currentHour; hour++)
        {
            var label = hour.ToString("00", CultureInfo.InvariantCulture) + ":00";
            var tooltip = hour == currentHour
                ? $"{label} 至现在"
                : $"{label}–{(hour + 1).ToString("00", CultureInfo.InvariantCulture)}:00";
            buckets.Add(new TrendBucket(label, tooltip, requests[hour], tokens[hour], costs[hour]));
        }

        return buckets;
    }

    private static IReadOnlyList<TrendBucket> BuildDailyBuckets(DailyUsageReport report, string rangeKey)
    {
        if (report.Days.Count == 0)
        {
            return Array.Empty<TrendBucket>();
        }

        // 与 CC Switch UsageTab 的 MAX_BARS = 31 一致：超过 31 根时把相邻日期并成一根。
        const int maxBars = 31;
        if (rangeKey != "all" || report.Days.Count <= maxBars)
        {
            return report.Days.Select(day => new TrendBucket(
                day.Day.ToString("M/d", CultureInfo.InvariantCulture),
                day.Day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture),
                day.Totals.Requests,
                day.Totals.TotalTokens,
                day.Totals.CostMicroUsd)).ToArray();
        }

        var bucketSize = (int)Math.Ceiling(report.Days.Count / (double)maxBars);
        var buckets = new List<TrendBucket>();
        for (var start = 0; start < report.Days.Count; start += bucketSize)
        {
            var end = Math.Min(start + bucketSize - 1, report.Days.Count - 1);
            long requests = 0, tokens = 0, cost = 0;
            for (var index = start; index <= end; index++)
            {
                var totals = report.Days[index].Totals;
                requests += totals.Requests;
                tokens += totals.TotalTokens;
                cost += totals.CostMicroUsd;
            }

            var from = report.Days[start].Day;
            var to = report.Days[end].Day;
            var tooltip = from == to
                ? from.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)
                : $"{from.ToString("M/d", CultureInfo.InvariantCulture)}–{to.ToString("M/d", CultureInfo.InvariantCulture)}";
            buckets.Add(new TrendBucket(
                from.ToString("M/d", CultureInfo.InvariantCulture), tooltip, requests, tokens, cost));
        }

        return buckets;
    }

    // ------------------------------------------------------------------
    // 渲染：摘要、范围、指标和趋势
    // ------------------------------------------------------------------

    private void Render()
    {
        if (_snapshot is null)
        {
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var report = BuildReport(_snapshot.Rows, today);
        _report = report;
        if (report.Totals.Requests == 0)
        {
            // 与 CC Switch 一致：无数据时不给一排 0 和空图表，只显示空状态。
            StatsGrid.IsVisible = false;
            TrendCard.IsVisible = false;
            EmptyStateCard.IsVisible = true;
            EmptyStateText.Text = _hourlyLoading ? "正在加载…" : "暂无数据";
            return;
        }

        StatsGrid.IsVisible = true;
        TrendCard.IsVisible = true;
        EmptyStateCard.IsVisible = false;
        RenderSummary(report);
        TrendTitleText.Text = $"使用趋势 · {RangeName(_rangeKey)}";
        UpdateChart();
    }

    private DailyUsageReport BuildReport(IReadOnlyList<DailyUsageRow> rows, DateOnly today)
    {
        var range = DailyUsageRanges.Resolve(_rangeKey, today);
        var merged = UsageSyncRows.ForRange(
            range.Start, range.End, rows, App.LocalDeviceId, App.CurrentUsageSyncDevices());
        // 模型筛选在设备合并之后应用，其他设备的行也要遵守同一个筛选条件。
        rows = App.Settings.HasModelFilter
            ? DailyUsageReports.FilterByModels(merged, App.Settings.SelectedModels)
            : merged;
        if (_rangeKey == "all")
        {
            var first = rows
                .Where(row => row.Requests > 0 && DailyUsageTime.TryParseDay(row.Day, out _))
                .Select(row => DailyUsageTime.TryParseDay(row.Day, out var day) ? day : today)
                .DefaultIfEmpty(today)
                .Min();
            range = new DailyUsageRange(first, today, null, null);
        }

        return DailyUsageReports.Build(rows, range.Start, range.End);
    }

    private void RenderSummary(DailyUsageReport report)
    {
        var totals = report.Totals;
        CostValueText.Text = FormatCost(totals);
        CostSubText.Text = totals.UnpricedRequests > 0
            ? $"{totals.UnpricedRequests:N0} 条未定价"
            : " ";
        RequestsValueText.Text = totals.Requests.ToString("N0", CultureInfo.InvariantCulture);
        RequestsSubText.Text = " ";

        TokensValueText.Text = FormatCompact(totals.TotalTokens);
        var freshInput = Math.Max(0, totals.InputTokens - totals.CachedInputTokens - totals.CacheWriteInputTokens);
        TokensSubText.Text = $"输入 {FormatCompact(freshInput)} · 输出 {FormatCompact(totals.OutputTokens)}";

        if (totals.InputTokens > 0)
        {
            var rate = Math.Clamp(totals.CachedInputTokens * 100d / totals.InputTokens, 0, 100);
            CacheHitRateText.Text = rate >= 99.95 ? "100%" : $"{rate:0.0}%";
        }
        else
        {
            CacheHitRateText.Text = "–";
        }

        CacheSubText.Text =
            $"创建 {FormatCompact(totals.CacheWriteInputTokens)} · 命中 {FormatCompact(totals.CachedInputTokens)}";
    }

    private void UpdateChart()
    {
        if (_snapshot is null || _report is not { } report)
        {
            return;
        }

        if (report.Totals.Requests == 0)
        {
            EmptyStateText.Text = "暂无数据";
            return;
        }

        IReadOnlyList<TrendBucket> buckets;
        if (_rangeKey == "today")
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (_hourly is null || _hourlyDay != today)
            {
                TrendChart.SetMessage(_hourlyLoading ? "正在加载趋势…" : "正在加载趋势…");
                return;
            }

            buckets = _hourly;
        }
        else
        {
            buckets = BuildDailyBuckets(report, _rangeKey);
        }

        if (buckets.Count == 0)
        {
            TrendChart.SetMessage("暂无数据");
            return;
        }

        var points = new UsageTrendPoint[buckets.Count];
        var maximum = 0d;
        for (var index = 0; index < buckets.Count; index++)
        {
            var bucket = buckets[index];
            var value = _metric switch
            {
                "requests" => bucket.Requests,
                "cost" => bucket.CostMicroUsd / 1_000_000d,
                _ => (double)bucket.Tokens
            };
            points[index] = new UsageTrendPoint(bucket.Label, bucket.TooltipLabel, value);
            maximum = Math.Max(maximum, value);
        }

        if (maximum <= 0)
        {
            TrendChart.SetMessage("暂无数据");
            return;
        }

        TrendChart.SetData(points, AxisFormatter, ValueFormatter);
    }

    private string AxisFormatter(double value) => _metric switch
    {
        "cost" => FormatAxisUsd(value),
        _ => FormatTokenAxis(value)
    };

    private string ValueFormatter(double value) => _metric switch
    {
        "requests" => $"{Math.Round(value):N0} 次请求",
        "cost" => FormatUsd((decimal)value),
        _ => $"{FormatCompact((long)Math.Round(value))} Tokens"
    };

    private void RangeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } || key == _rangeKey)
        {
            return;
        }

        _rangeKey = _rememberedRange = key;
        SyncSelectionVisuals();
        if (_snapshot is not null)
        {
            Render();
            if (key == "today")
            {
                _ = LoadHourlyAsync(_loadVersion, _snapshot);
            }
        }
    }

    private void MetricButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string metric } || metric == _metric)
        {
            return;
        }

        _metric = _rememberedMetric = metric;
        SyncSelectionVisuals();
        UpdateChart();
    }

    private void SyncSelectionVisuals()
    {
        SetActive(RangeTodayButton, _rangeKey == "today");
        SetActive(Range7Button, _rangeKey == "7d");
        SetActive(Range30Button, _rangeKey == "30d");
        SetActive(RangeAllButton, _rangeKey == "all");
        SetActive(MetricTokensButton, _metric == "tokens");
        SetActive(MetricRequestsButton, _metric == "requests");
        SetActive(MetricCostButton, _metric == "cost");
        TrendTitleText.Text = $"使用趋势 · {RangeName(_rangeKey)}";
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

    private static string RangeName(string key) => key switch
    {
        "7d" => "近 7 天",
        "30d" => "近 30 天",
        "all" => "全部",
        _ => "当天"
    };

    // ------------------------------------------------------------------
    // 底部操作
    // ------------------------------------------------------------------

    private void LightweightSwitch_Changed(object? sender, RoutedEventArgs e)
    {
        if (_syncingSwitch)
        {
            return;
        }

        App.SetLightweightMode(LightweightSwitch.IsChecked == true);
    }

    private void SettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        HideMenu();
        App.ShowSettings();
    }

    private void ShowButton_Click(object? sender, RoutedEventArgs e)
    {
        HideMenu();
        App.ShowMain();
    }

    private void ExitButton_Click(object? sender, RoutedEventArgs e)
    {
        HideMenu();
        App.ExitApp();
    }

    // ------------------------------------------------------------------
    // 数字格式
    // ------------------------------------------------------------------

    private static string FormatCost(DailyUsageTotals totals)
    {
        if (totals.PricedRequests == 0)
        {
            return totals.UnpricedRequests > 0 ? "—" : "$0.00";
        }

        // 摘要卡与 CC Switch 的用量页一样固定两位小数。
        var text = "$" + (totals.CostMicroUsd / 1_000_000m).ToString("N2", CultureInfo.InvariantCulture);
        return totals.UnpricedRequests > 0 ? $"≥{text}" : text;
    }

    private static string FormatCompact(long value)
    {
        if (value <= 0)
        {
            return "0";
        }

        if (value < 10_000)
        {
            return value.ToString("N0", CultureInfo.InvariantCulture);
        }

        if (value >= 1_000_000_000)
        {
            return CompactNumber(value / 1_000_000_000d) + "B";
        }

        if (value >= 1_000_000)
        {
            return CompactNumber(value / 1_000_000d) + "M";
        }

        return CompactNumber(value / 1_000d) + "K";
    }

    private static string CompactNumber(double value)
    {
        if (value >= 100)
        {
            return Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        }

        return value >= 10
            ? value.ToString("0.#", CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 坐标轴的中文数量级与 CC Switch 的用量趋势一致：25,000,000 →「2.5千万」、
    /// 50,000,000 →「5千万」，小于一千万时用「万」。
    /// </summary>
    private static string FormatTokenAxis(double value)
    {
        if (value <= 0)
        {
            return "0";
        }

        if (value >= 100_000_000)
        {
            return CompactNumber(value / 100_000_000d) + "亿";
        }

        if (value >= 10_000_000)
        {
            var scaled = Math.Round(value / 10_000_000d, 1, MidpointRounding.AwayFromZero);
            return scaled < 10
                ? scaled.ToString("0.#", CultureInfo.InvariantCulture) + "千万"
                : (value / 10_000d).ToString("0", CultureInfo.InvariantCulture) + "万";
        }

        if (value >= 10_000)
        {
            return (value / 10_000d).ToString("0.#", CultureInfo.InvariantCulture) + "万";
        }

        return Math.Round(value).ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string FormatAxisUsd(double value) =>
        "$" + value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatUsd(decimal value) => value switch
    {
        >= 1_000m => $"${value:N0}",
        >= 1m => $"${value:0.00}",
        >= 0.01m => $"${value:0.000}",
        > 0m => $"${value:0.0000}",
        _ => "$0.00"
    };

    private sealed record TrendBucket(
        string Label, string TooltipLabel, long Requests, long Tokens, long CostMicroUsd);

    // ------------------------------------------------------------------
    // 平台光标 / 窗口定位
    // ------------------------------------------------------------------

    private static bool TryGetMacCursor(out CGPoint point)
    {
        point = default;
        var handle = CGEventCreate(IntPtr.Zero);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            point = CGEventGetLocation(handle);
            return double.IsFinite(point.X) && double.IsFinite(point.Y);
        }
        finally
        {
            CFRelease(handle);
        }
    }

    private static bool TryGetCursor(out CursorPoint point)
    {
        point = default;
        return GetCursorPos(out point);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreate(IntPtr source);

    [DllImport(CoreGraphics)]
    private static extern CGPoint CGEventGetLocation(IntPtr @event);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);
}
