using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using KoiDial.History;
using KoiDial.Platform;
using KoiDial.Platform.MacOS;
using KoiDial.Platform.Windows;
using KoiDial.Live;
using KoiDial.QuotaEstimate;
using KoiDial.Settings;

namespace KoiDial;

public partial class MainWindow : Window
{
    private readonly ChatGptQuotaClient _chatGptClient = new();
    private readonly ZaiStartPlanQuotaClient _zaiStartPlanQuotaClient = new();
    private CancellationTokenSource _quotaNetworkSettings = new();
    private int _quotaReadVersion;
    private readonly QuotaEstimator _quotaEstimator = new();
    private IReadOnlyList<QuotaWindowEstimate> _chatGptQuotaEstimates = [];
    private int _chatGptQuotaDeviceCount = 1;
    private string? _chatGptQuotaScopeHint;
    private string? _chatGptQuotaStaleHint;

    private WidgetChatGptQuotaSnapshot? _widgetChatGpt;
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _liveTimer = new();
    private readonly DispatcherTimer _refreshSpinTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer _refreshFeedbackTimer = new();
    private double _refreshSpinAngle;
    private string _statusText = string.Empty;
    private readonly LiveSpeedEngine _liveEngine = new();
    private LiveSpeedFrame? _liveFrame;
    private LiveReadResult? _liveRead;
    private bool _liveBusy;
    private int _refreshesInProgress;
    private string? _liveError;
    private int _liveChartSeconds = 120;
    private HistoryWindow? _historyWindow;
    private ShellMode? _appliedMode;
    private bool _hasBeenShown;
    private bool _allowCloseForLightweight;
    private DateTimeOffset _lastPressUtc;
    private Point _lastPressPoint;
    private bool _suppressCornerCheck;
    private const int DoubleClickMilliseconds = 420;
    private const double DoubleClickSlop = 6;
    private const double FullWidth = 560;
    private const double FullHeight = 470;
    private const double MiniWidth = 180;
    private const double MiniHeight = 54;
    private double _fullWidth = FullWidth;
    private double _fullHeight = FullHeight;
    private bool _lastRefreshHadError;
    private DateTimeOffset? _lastSuccessfulRefreshUtc;

    private string _currentPage = "Now";
    private IReadOnlyList<DailyUsageRow> _allHistoryRows = [];
    private IReadOnlyList<DailyUsageRow> _historyRows = [];
    private string[] _appliedModels = [];
    private DateOnly _trayDay;
    private bool _hasHistorySnapshot;
    private TodayUsage? _todayUsage;
    private TodayUsage? _renderedToday;
    private sealed record TodayUsage(DateOnly Day, CrossAppSettings Settings, UsageSyncViewState? Sync,
        IReadOnlyList<DailyUsageRow> Rows);

    // 窗口收起来以后没人看，数据继续刷（托盘提示和小组件要用），但没必要按 10 秒的节奏打接口。
    private static readonly TimeSpan HiddenRefreshInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RefreshSuccessFeedbackDuration = TimeSpan.FromSeconds(1.8);
    private static readonly TimeSpan RefreshErrorFeedbackDuration = TimeSpan.FromSeconds(2.8);
    private DateTimeOffset _lastRefreshUtc = DateTimeOffset.MinValue;

    public MainWindow()
    {
        InitializeComponent();
        ApplyLiveColumns();
        _refreshSpinTimer.Tick += (_, _) =>
        {
            _refreshSpinAngle = (_refreshSpinAngle + 15) % 360;
            if (RefreshGlyph.RenderTransform is RotateTransform rotation)
            {
                rotation.Angle = _refreshSpinAngle;
            }
        };
        _refreshFeedbackTimer.Tick += (_, _) =>
        {
            _refreshFeedbackTimer.Stop();
            SetRefreshFeedbackState(RefreshFeedbackState.Idle);
        };
        App.ThemeApplied += RenderNow;
        Closed += (_, _) =>
        {
            App.ThemeApplied -= RenderNow;
            _refreshSpinTimer.Stop();
            _refreshFeedbackTimer.Stop();
            _quotaNetworkSettings.Cancel();
            _quotaNetworkSettings.Dispose();
        };
        FullScale.ScaleChanged += (_, _) => RefreshVibrancy();
        MacWindowResize.Attach(this, () => CurrentMode() == ShellMode.Full && CanResize);
        WindowsWindowResize.Attach(this, () => CurrentMode() == ShellMode.Full && CanResize);
        // 窗口激活时菜单栏显示这套菜单，否则 macOS 那边左边是空的。
        NativeMenu.SetMenu(this, App.BuildWindowMenu(this));
        PositionChanged += (_, _) =>
        {
            // 只有真实位置和当前顶角不再重合时才取消固定。程序自己摆窗口时
            // 位置会立刻落在角上，所以不会误清；用户拖动则会在第一个移动事件里清掉。
            if (!_suppressCornerCheck &&
                App.Settings.HasWindowCorner &&
                !IsAtConfiguredCorner())
            {
                ClearWindowCorner();
            }
        };
        Resized += (_, eventArgs) =>
        {
            // 用户缩放和拖动一样，都会让固定顶角的窗口离开原来的位置。
            if (!_suppressCornerCheck && _hasBeenShown && eventArgs.Reason == WindowResizeReason.User
                && App.Settings.HasWindowCorner)
            {
                ClearWindowCorner();
            }
        };
        PointerPressed += (_, eventArgs) =>
        {
            if (!eventArgs.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                return;
            }

            if (IsInteractiveSource(eventArgs.Source))
            {
                return;
            }

            var position = eventArgs.GetPosition(this);
            var now = DateTimeOffset.UtcNow;
            // 双击自己算：按下就进了系统的窗口拖动循环，DoubleTapped 等不到第二次。
            var isDoubleClick = now - _lastPressUtc <= TimeSpan.FromMilliseconds(DoubleClickMilliseconds)
                                && Math.Abs(position.X - _lastPressPoint.X) <= DoubleClickSlop
                                && Math.Abs(position.Y - _lastPressPoint.Y) <= DoubleClickSlop;

            if (isDoubleClick)
            {
                _lastPressUtc = default;
                ToggleMiniMode();
                return;
            }

            _lastPressUtc = now;
            _lastPressPoint = position;
            BeginMoveDrag(eventArgs);
        };
        Closing += (_, eventArgs) =>
        {
            if (!App.IsExiting && !_allowCloseForLightweight)
            {
                eventArgs.Cancel = true;
                _historyWindow?.Close();
                Hide();
                // 全部窗口都收起来后回到纯菜单栏常驻，Dock 图标随之消失。
                App.SyncActivationPolicySoon();
            }
        };
        _refreshTimer.Tick += async (_, _) =>
        {
            if (_refreshesInProgress != 0 || (App.Settings.RefreshOnlyWhenVisible && !IsVisible))
            {
                return;
            }

            // 隐藏时数据还在刷，只是把节奏放慢：托盘提示/小组件不需要 10 秒级的精度。
            if (!IsVisible && DateTimeOffset.UtcNow - _lastRefreshUtc < HiddenRefreshInterval)
            {
                return;
            }

            await RefreshAsync();
        };
        // 实时速度独立于用量历史的刷新间隔：只在「现在」页可见时每 0.5 秒读一次本机会话。
        _liveTimer.Interval = TimeSpan.FromMilliseconds(500);
        _liveTimer.Tick += async (_, _) => await RefreshLiveIfNeededAsync();
        _liveTimer.Start();
        ApplyWindowSettings();
        ApplyWindowMode();
        Opened += async (_, _) =>
        {
            _hasBeenShown = true;
            RefreshVibrancy();
            RenderNow();
            if (_currentPage == "Now")
            {
                _ = RefreshLiveAsync();
            }
            try
            {
                await RefreshAsync();
            }
            finally
            {
                // 首屏数据出来后再在后台回填每日汇总，不和第一次刷新抢磁盘 / 线程。
                // 放进 finally：RefreshAsync 里配额读取失败也不能让回填永远不启动。
                App.StartUsageHistoryBackfill(retry: !_hasHistorySnapshot || _lastRefreshHadError);
                App.StartUpdateCheck();
            }
        };
        RenderNow();
        ShowPage("Now");
    }

    /// <summary>
    /// 标准窗口和迷你卡片共用同一份数据，只在布局和窗口尺寸上切换。
    /// </summary>
    public void ApplyWindowMode()
    {
        var mode = CurrentMode();
        var previousMode = _appliedMode;
        var changed = mode != previousMode;
        _appliedMode = mode;

        FullScale.IsVisible = FullShell.IsVisible = mode == ShellMode.Full;
        MiniShell.IsVisible = mode == ShellMode.Mini;
        Topmost = App.Settings.KeepWindowOnTop;
        RefreshVibrancy();

        if (!changed)
        {
            return;
        }

        // 切换模式时保持左上角不动：迷你卡片拖到哪，展开后的标准窗口就从同一个左上角开始。
        // 只在窗口还没显示过时居中，避免第一次显示前 Position 还是默认值。
        var topLeft = _hasBeenShown ? Position : (PixelPoint?)null;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _suppressCornerCheck = true;
        try
        {
            if (WindowState != WindowState.Normal)
            {
                WindowState = WindowState.Normal;
            }

            if (mode == ShellMode.Mini)
            {
                if (previousMode == ShellMode.Full)
                {
                    _fullWidth = Math.Max(FullWidth, Width);
                    _fullHeight = Math.Max(FullHeight, Height);
                }
                CanResize = false;
                MinWidth = MiniWidth;
                MinHeight = MiniHeight;
                Width = MiniWidth;
                Height = MiniHeight;
                RenderTodayUsage();
            }
            else
            {
                Width = _fullWidth;
                Height = _fullHeight;
                MinWidth = FullWidth;
                MinHeight = FullHeight;
                CanResize = true;
            }

            if (App.Settings.HasWindowCorner)
            {
                SnapToCorner();
            }
            else
            {
                PlaceWindowAt(topLeft);
            }
        }
        finally
        {
            _suppressCornerCheck = false;
        }
        ApplyMacWindowResizeMask();
    }

    /// <summary>
    /// Avalonia 11.3.4 在 macOS 无边框窗口上会清掉 NSWindowStyleMaskResizable；
    /// 显示和尺寸变化由 MacWindowResize.Attach 补回，这里处理模式切换。
    /// </summary>
    private void ApplyMacWindowResizeMask()
    {
        MacWindowResize.SetResizable(this, CurrentMode() == ShellMode.Full && CanResize);
    }

    private static ShellMode CurrentMode() =>
        App.Settings.MiniMode ? ShellMode.Mini : ShellMode.Full;

    /// <summary>
    /// 指针落在按钮、输入框这类控件上时不当作窗口拖动/双击，交给控件自己处理。
    /// </summary>
    private static bool IsInteractiveSource(object? source)
    {
        for (var node = source as Visual; node is not null; node = node.GetVisualParent())
        {
            if (node is Button or TextBox or ScrollBar or ComboBox)
            {
                return true;
            }
        }

        return false;
    }

    public void RefreshWindowMode() => ApplyWindowMode();

    /// <summary>
    /// 「轻量模式」销毁主窗口（而不是像关闭按钮那样只隐藏），下次打开时重新创建。
    /// 由 App 统一处理设置、托盘和激活策略。
    /// </summary>
    public void CloseForLightweight()
    {
        _allowCloseForLightweight = true;
        Close();
    }

    /// <summary>设置页改完圆角/不透明度后立即应用，不用等窗口重新打开。</summary>
    public void RefreshStyle()
    {
        ApplyWindowSettings();
        RefreshVibrancy();
    }

    /// <summary>
    /// 窗口外壳的圆角两种模式各不相同，毛玻璃要跟着改，否则方角会露出来。
    /// </summary>
    public void RefreshVibrancy()
    {
        // 迷你卡片高度只有 54，圆角最多收到 27，免得超过半高。
        var radius = App.Settings.NormalizedCornerRadius;
        App.ApplyWindowVibrancy(this, CurrentMode() == ShellMode.Mini
            ? Math.Min(radius, 27) : radius * FullScale.Scale);
        _historyWindow?.ApplyShellStyle();
    }

    private void CenterOnWorkingArea()
    {
        if (Screens.Primary is not { } screen)
        {
            return;
        }

        var area = screen.WorkingArea;
        var width = (int)Math.Ceiling(Width * screen.Scaling);
        var height = (int)Math.Ceiling(Height * screen.Scaling);
        Position = new PixelPoint(
            area.X + Math.Max(0, (area.Width - width) / 2),
            area.Y + Math.Max(0, (area.Height - height) / 2));
    }

    /// <summary>
    /// 恢复切换前的左上角；首次显示时居中。只改宽高、不改 Position，
    /// 迷你卡片和标准窗口的左上角因此始终重合。
    /// </summary>
    private void PlaceWindowAt(PixelPoint? topLeft)
    {
        if (topLeft is { } position)
        {
            Position = position;
            return;
        }

        CenterOnWorkingArea();
    }

    /// <summary>设置页切换顶角后立即把主窗口摆过去；选「不启用」时保持当前位置。</summary>
    public void RefreshWindowPlacement()
    {
        if (App.Settings.HasWindowCorner)
        {
            SnapToCorner();
        }
    }

    /// <summary>
    /// 手动拖动窗口即视为放弃顶角固定：清掉设置并同步设置页，避免之后又跳回角落。
    /// </summary>
    private void ClearWindowCorner()
    {
        if (!App.Settings.HasWindowCorner)
        {
            return;
        }

        App.Settings = App.Settings with { WindowCorner = "none" };
        App.SettingsStore.Save(App.Settings);
        App.SyncSettingsWindow();
        SetStatus("已取消顶角固定，窗口可以自由移动。");
    }

    /// <summary>
    /// 把窗口贴到当前屏幕工作区的指定角。宽高按屏幕缩放换算成物理像素，
    /// 窗口比工作区还大时至少保留左上角可见。
    /// </summary>
    private void SnapToCorner()
    {
        var corner = App.Settings.WindowCorner;
        if (!App.Settings.HasWindowCorner)
        {
            return;
        }

        var screen = Screens.ScreenFromPoint(Position) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var area = screen.WorkingArea;
        var width = (int)Math.Ceiling(Width * screen.Scaling);
        var height = (int)Math.Ceiling(Height * screen.Scaling);
        var (x, y) = CornerPosition(corner, area, width, height);
        Position = new PixelPoint(x, y);
    }

    /// <summary>窗口当前位置是否还在设置的顶角上（1px 容差用于 DPI 取整）。</summary>
    private bool IsAtConfiguredCorner()
    {
        var screen = Screens.ScreenFromPoint(Position) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return true;
        }

        var area = screen.WorkingArea;
        var width = (int)Math.Ceiling(Width * screen.Scaling);
        var height = (int)Math.Ceiling(Height * screen.Scaling);
        var (x, y) = CornerPosition(App.Settings.WindowCorner, area, width, height);
        return Math.Abs(Position.X - x) <= 1 && Math.Abs(Position.Y - y) <= 1;
    }

    private static (int X, int Y) CornerPosition(string corner, PixelRect area, int width, int height)
    {
        var x = corner is "top-right" or "bottom-right" ? area.Right - width : area.X;
        var y = corner is "bottom-left" or "bottom-right" ? area.Bottom - height : area.Y;
        return (
            Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width)),
            Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - height)));
    }

    /// <summary>双击窗口在标准窗口和迷你卡片之间来回切。</summary>
    private void ToggleMiniMode() => SetMiniMode(!App.Settings.MiniMode);

    private void SetMiniMode(bool enabled)
    {
        if (enabled && App.Settings.MiniMode)
        {
            return;
        }

        App.Settings = App.Settings with { MiniMode = enabled };
        App.SettingsStore.Save(App.Settings);
        RefreshWindowMode();
        App.SyncSettingsWindow();
        if (!enabled)
        {
            SetStatus("已切回标准窗口，双击可再缩成迷你卡片。");
        }
    }

    public void ApplyWindowSettings()
    {
        Topmost = App.Settings.KeepWindowOnTop;
        var radius = App.Settings.NormalizedCornerRadius;
        FullShell.CornerRadius = new CornerRadius(radius);
        MiniShell.CornerRadius = new CornerRadius(Math.Min(radius, 27));
        Opacity = App.Settings.NormalizedOpacity;
        _refreshTimer.Interval = TimeSpan.FromSeconds(App.Settings.NormalizedRefreshSeconds);
        if (!_refreshTimer.IsEnabled)
        {
            _refreshTimer.Start();
        }
    }

    private void SettingsButton_Click(object? sender, RoutedEventArgs e) => App.ShowSettings();

    public async Task RefreshAfterSettingsAsync(bool networkChanged = false)
    {
        if (networkChanged)
        {
            var previous = _quotaNetworkSettings;
            _quotaNetworkSettings = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();
            _widgetChatGpt = null;
            if (!App.Settings.ChatGptQuotaEnabled) await ReadQuotaAsync(forceWidgetReload: true);
        }

        ApplyWindowSettings();
        RefreshWindowMode();
        await RefreshAsync();
        if (_currentPage == "Now")
        {
            await RefreshLiveAsync();
        }
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
    {
        Hide();
        App.SyncActivationPolicySoon();
    }

    private void TabButton_Click(object? sender, RoutedEventArgs e)
    {
        var tag = sender is Button { Tag: string value } ? value : "Now";
        ShowPage(tag);
    }

    /// <summary>
    /// 切到指定页签，供 koidial://quota 这类外部唤起复用。
    /// </summary>
    public void ShowPage(string tag)
    {
        // 旧的用量 / 模型入口不再存在，统一回到「现在」；「配额」保留独立入口。
        var quota = string.Equals(tag, "Quota", StringComparison.OrdinalIgnoreCase);
        _currentPage = quota ? "Quota" : "Now";
        NowPage.IsVisible = !quota;
        QuotaPage.IsVisible = quota;
        SetActive(NowTab, !quota);
        SetActive(QuotaTab, quota);
        if (!quota)
        {
            _ = RefreshLiveAsync();
        }
    }

    private async void RefreshButton_Click(object? sender, RoutedEventArgs e)
    {
        // 刷新期间按钮会禁用；这里再挡一次来自键盘或自动化调用的重复点击。
        if (_refreshesInProgress > 0) return;
        await RefreshAsync(forceWidgetReload: true);
    }

    // 冷启动由 Opened 负责。已驻留菜单栏时，点小组件可主动重新读数。
    public Task RefreshFromWidgetAsync() =>
        _lastRefreshUtc == DateTimeOffset.MinValue ? Task.CompletedTask : RefreshAsync(forceWidgetReload: true);

    public Task RefreshFromMenuAsync() => RefreshAsync(forceWidgetReload: true);

    private async Task RefreshAsync(bool forceWidgetReload = false)
    {
        _refreshesInProgress++;
        var started = Stopwatch.StartNew();
        if (_refreshesInProgress == 1)
        {
            _refreshFeedbackTimer.Stop();
            SetRefreshFeedbackState(RefreshFeedbackState.Busy);
            SetStatus("正在刷新…");
        }

        Exception? failure = null;
        try
        {
            await RefreshUsageAsync(forceWidgetReload);
            await ReadQuotaAsync(forceWidgetReload);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failure = exception;
            _lastRefreshHadError = true;
            SetStatus(exception.Message);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _refreshesInProgress--;
            if (_refreshesInProgress == 0)
            {
                started.Stop();
                App.LastRefreshDuration = started.Elapsed;
                ShowRefreshCompleted(failure);
            }
        }
    }

    private void ShowRefreshCompleted(Exception? failure)
    {
        var detail = _statusText;
        if (failure is not null || _lastRefreshHadError)
        {
            detail = failure?.Message ?? detail;
            ToolTip.SetTip(RefreshButton, string.IsNullOrWhiteSpace(detail)
                ? "刷新失败，请稍后重试。"
                : $"刷新失败 · {detail}");
            SetRefreshFeedbackState(RefreshFeedbackState.Error);
            return;
        }

        var seconds = App.LastRefreshDuration?.TotalSeconds ?? 0;
        var summary = $"刷新成功 · {seconds:0.0} 秒";
        ToolTip.SetTip(RefreshButton, string.IsNullOrWhiteSpace(detail)
            ? summary
            : $"{summary}\n{detail}");
        SetRefreshFeedbackState(RefreshFeedbackState.Success);
    }

    private void SetRefreshFeedbackState(RefreshFeedbackState state)
    {
        var busy = state == RefreshFeedbackState.Busy;
        RefreshButton.Classes.Set("feedback-busy", busy);
        RefreshButton.Classes.Set("feedback-success", state == RefreshFeedbackState.Success);
        RefreshButton.Classes.Set("feedback-error", state == RefreshFeedbackState.Error);
        RefreshButton.IsEnabled = !busy;
        RefreshGlyph.IsVisible = state is RefreshFeedbackState.Idle or RefreshFeedbackState.Busy;
        RefreshSuccessGlyph.IsVisible = state == RefreshFeedbackState.Success;
        RefreshErrorGlyph.IsVisible = state == RefreshFeedbackState.Error;

        if (busy)
        {
            _refreshFeedbackTimer.Stop();
            _refreshSpinTimer.Start();
        }
        else
        {
            _refreshSpinTimer.Stop();
            _refreshSpinAngle = 0;
            if (RefreshGlyph.RenderTransform is RotateTransform rotation)
            {
                rotation.Angle = 0;
            }
        }

        AutomationProperties.SetName(RefreshButton, state switch
        {
            RefreshFeedbackState.Busy => "正在刷新",
            RefreshFeedbackState.Success => "刷新成功",
            RefreshFeedbackState.Error => "刷新失败",
            _ => "刷新"
        });

        if (state is RefreshFeedbackState.Success or RefreshFeedbackState.Error)
        {
            _refreshFeedbackTimer.Stop();
            _refreshFeedbackTimer.Interval = state == RefreshFeedbackState.Success
                ? RefreshSuccessFeedbackDuration
                : RefreshErrorFeedbackDuration;
            _refreshFeedbackTimer.Start();
        }
        else if (state == RefreshFeedbackState.Idle)
        {
            _refreshFeedbackTimer.Stop();
        }
    }

    private async Task RefreshUsageAsync(bool forceWidgetReload)
    {
        var settings = App.Settings;
        SetStatus("正在读取…");
        var started = Stopwatch.StartNew();
        try
        {
            string? error = null;
            string? sourceWarning = null;
            var snapshot = await App.UsageHistory.LoadAsync();
            try
            {
                var result = await App.UsageHistory.RefreshAsync(
                    settings.EnabledLiveSources,
                    settings.NormalizedHistoryRetentionDays);
                snapshot = result.Snapshot;
                sourceWarning = result.SourceWarning;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 日志读取失败时沿用已落盘的日报表，至少让托盘、迷你卡片和小组件保持最近一份可用数据。
                error = exception.Message;
            }

            UpdateHistorySummary(snapshot, error is not null || sourceWarning is not null);
            if (error is null)
            {
                await App.RefreshUsageSyncStateAsync(snapshot, recheck: forceWidgetReload, sourceWarning: sourceWarning);
            }

            SetStatus(error ?? sourceWarning ?? (_allHistoryRows.Count == 0 && !settings.HasEnabledLiveSource
                    ? "未启用数据来源，点 ⚙ 在「来源」页勾选要统计的来源。"
                    : DescribeHistory()));
        }
        catch (Exception exception)
        {
            _lastRefreshHadError = true;
            SetStatus(exception.Message);
        }
        finally
        {
            started.Stop();
            App.LastRefreshDuration = started.Elapsed;
            _lastRefreshUtc = DateTimeOffset.UtcNow;
            PublishWidgetSnapshot(force: forceWidgetReload);
            if (IsVisible)
            {
                RenderTodayUsage();
            }
        }
    }

    /// <summary>
    /// 今日用过的模型，供设置页的筛选列表使用。这里读的是筛选前的全量数据，
    /// 否则勾选一个模型后其他模型就从列表里消失了。
    /// </summary>
    public IReadOnlyList<DailyUsageModelSummary> ModelsForToday()
    {
        var today = GetTodayUsage();
        return DailyUsageReports.ModelsFor(today.Rows, today.Day, today.Day);
    }

    internal IReadOnlySet<string> LocalModelsForToday()
    {
        var today = GetTodayUsage().Day;
        return DailyUsageReports.ModelsFor(_allHistoryRows, today, today)
            .Select(item => item.QualifiedModel).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>设置页改动模型筛选后立即重算，不用等下一次刷新。</summary>
    public void ApplyModelFilterAndRender()
    {
        ApplyModelFilter();
        Render();
        PublishWidgetSnapshot(force: true);
        RenderTodayUsage();
        if (_allHistoryRows.Count > 0)
        {
            SetStatus(DescribeHistory());
        }
    }

    /// <summary>
    /// 托盘和用量小组件只统计本机筛选后的记录。
    /// </summary>
    private void ApplyModelFilter()
    {
        _appliedModels = App.Settings.SelectedModels.ToArray();
        _historyRows = DailyUsageReports.FilterByModels(_allHistoryRows, _appliedModels);
    }

    private string DescribeHistory()
    {
        var text = $"已读取 {_historyRows.Count} 条本地日汇总";
        return App.Settings.HasModelFilter
            ? $"{text} · 已筛选 {App.Settings.SelectedModels.Count} 个模型"
            : text;
    }

    private async Task ReadQuotaAsync(bool forceWidgetReload = false)
    {
        if (_quotaNetworkSettings.IsCancellationRequested) return;
        var version = ++_quotaReadVersion;
        var ct = _quotaNetworkSettings.Token;
        ChatGptQuotaSnapshot? chatGpt;
        try
        {
            chatGpt = await ReadChatGptQuotaAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        if (version != _quotaReadVersion || ct.IsCancellationRequested) return;
        var estimates = await ReadChatGptQuotaEstimatesAsync(chatGpt);
        if (version != _quotaReadVersion || ct.IsCancellationRequested) return;
        if (!App.Settings.ChatGptQuotaEnabled
            || chatGpt is { LoggedIn: true } && chatGpt.AccountKey != ChatGptQuotaClient.CurrentAccountKey)
        {
            chatGpt = null;
            estimates = QuotaDetails.Empty;
        }
        _chatGptQuotaEstimates = estimates.Estimates;
        _chatGptQuotaDeviceCount = estimates.DeviceCount;
        _chatGptQuotaScopeHint = estimates.ScopeHint;
        _chatGptQuotaStaleHint = estimates.StaleHint;
        _widgetChatGpt = chatGpt is null ? null : new WidgetChatGptQuotaSnapshot(
            chatGpt.Message, chatGpt.PlanName, ToWidgetWindow(chatGpt.Primary), ToWidgetWindow(chatGpt.Secondary),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var zaiQuota = ReadZaiStartPlanQuota();

        QuotaList.Children.Clear();
        if (chatGpt is { } chatQuota)
        {
            QuotaList.Children.Add(new TextBlock
            {
                Text = chatQuota.PlanName is { Length: > 0 } plan ? $"ChatGPT · {plan}" : "ChatGPT",
                FontSize = 11,
                FontWeight = FontWeight.Normal,
                Foreground = Brush("AppTextBrush"),
                Margin = new Thickness(0, 0, 0, 2)
            });
            if (chatQuota.Primary is null && chatQuota.Secondary is null)
            {
                QuotaList.Children.Add(new TextBlock
                {
                    Text = chatQuota.Message,
                    FontSize = 11,
                    Foreground = Brush("AppMutedBrush"),
                    Margin = new Thickness(0, 4, 0, 5),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            else
            {
                foreach (var window in new[] { chatQuota.Primary, chatQuota.Secondary })
                {
                    if (window is not null)
                    {
                        AddChatGptWindowRow(ShortWindowLabel(window.WindowSeconds), window, FindChatGptEstimate(window));
                    }
                }

                QuotaList.Children.Add(new TextBlock
                {
                    Text = BuildQuotaEstimateNote(),
                    FontSize = 10,
                    Foreground = Brush("AppMutedBrush"),
                    Margin = new Thickness(4, 7, 4, 2),
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }

        if (zaiQuota is not null)
        {
            AddZaiStartPlanQuotaBlock(zaiQuota);
        }

        if (chatGpt is null && zaiQuota is null)
        {
            QuotaList.Children.Add(new TextBlock
            {
                Text = App.Settings.ChatGptQuotaEnabled
                    ? "检测到 Codex 的 ChatGPT 官方登录时会自动显示 ChatGPT 额度。"
                    : "配额查询已关闭，可在「设置 → 通用 → 网络」中开启。",
                FontSize = 11,
                Foreground = Brush("AppMutedBrush"),
                Margin = new Thickness(0, 12, 0, 5),
                TextWrapping = TextWrapping.Wrap
            });
        }

        QuotaPageSummary.Text = JoinSummary(chatGpt, zaiQuota);
        QuotaStatus.Text = chatGpt?.Message ?? "已用百分比";
        QuotaStatus.IsVisible = chatGpt is not { Primary: not null } and not { Secondary: not null };
        if (_historyRows.Count == 0)
        {
            SetStatus(QuotaStatus.Text);
        }

        PublishWidgetSnapshot(WidgetKind.Quota, forceWidgetReload);
    }

    private static string JoinSummary(ChatGptQuotaSnapshot? chatGpt, ZaiStartPlanQuotaSnapshot? zai)
    {
        var parts = new List<string>();
        if (chatGpt is { } chat && (chat.Primary is not null || chat.Secondary is not null))
        {
            if (chat.PlanName is { } plan)
            {
                parts.Add(plan);
            }

            foreach (var window in new[] { chat.Primary, chat.Secondary })
            {
                if (window is not { } value)
                {
                    continue;
                }

                var used = value.UsedPercent is { } percent ? $"{percent:0.#}%" : "—";
                parts.Add($"{ShortWindowLabel(value.WindowSeconds)} 已用 {used}");
            }
        }

        if (zai is { Buckets.Count: > 0 })
        {
            var nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var active = zai.Buckets
                .Where(bucket => bucket.ExpiresAtUnixSeconds is null || bucket.ExpiresAtUnixSeconds > nowSeconds)
                .ToArray();
            var total = active.Sum(bucket => bucket.TotalUnits);
            if (total > 0)
            {
                var remaining = active.Sum(bucket => bucket.RemainingUnits);
                parts.Add($"{zai.ProviderLabel} 剩余 {Math.Clamp(remaining / total * 100d, 0d, 100d):0.#}%");
            }
        }

        return string.Join(" · ", parts);
    }

    private string BuildQuotaEstimateNote()
    {
        if (!string.IsNullOrEmpty(_chatGptQuotaStaleHint))
        {
            return $"已合并同账号 {_chatGptQuotaDeviceCount} 台设备的 Codex 花费；{_chatGptQuotaStaleHint}";
        }

        if (_chatGptQuotaDeviceCount > 1)
        {
            return $"已合并同账号 {_chatGptQuotaDeviceCount} 台设备的 Codex 花费；≈ 为上限估算，悬停可看范围与置信度";
        }

        return "金额按本机 Codex 花费与官方 API 价目表估算；≈ 为上限估算，悬停可看范围与置信度";
    }

    /// <summary>
    /// 关闭查询或没有官方登录时不发送请求。
    /// </summary>
    private async Task<ChatGptQuotaSnapshot?> ReadChatGptQuotaAsync(CancellationToken ct)
    {
        var settings = App.Settings;
        if (!settings.ChatGptQuotaEnabled || !ChatGptQuotaClient.HasOfficialLogin) return null;
        return await _chatGptClient.ReadAsync(settings.ChatGptBaseUrl, settings.EffectiveProxyAddress, ct,
            approvedOrigin: settings.ApprovedChatGptOrigin);
    }

    /// <summary>
    /// Start Plan 的额度由 ZCode 自己查询后写进 ~/.zcode/v2/logs。这里只读那份日志，
    /// 不读取、不解密 ZCode 的登录凭据。用户关闭 ZCode 来源时也不显示。
    /// </summary>
    private ZaiStartPlanQuotaSnapshot? ReadZaiStartPlanQuota()
    {
        if (!App.Settings.IsLiveSourceEnabled(LiveSources.ZCode)) return null;
        try
        {
            return _zaiStartPlanQuotaClient.ReadLatest();
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"读取 Z.ai Start Plan 配额失败：{exception}");
            return null;
        }
    }

    private void AddZaiStartPlanQuotaBlock(ZaiStartPlanQuotaSnapshot quota)
    {
        var nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var title = quota.PlanName is { Length: > 0 } plan
            ? $"{quota.ProviderLabel} Start Plan · {plan}"
            : $"{quota.ProviderLabel} Start Plan";
        QuotaList.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.Normal,
            Foreground = Brush("AppTextBrush"),
            Margin = new Thickness(0, 12, 0, 2)
        });
        foreach (var bucket in quota.Buckets)
        {
            AddZaiStartPlanQuotaRow(bucket, quota, nowSeconds);
        }

        QuotaList.Children.Add(new TextBlock
        {
            Text = BuildZaiStartPlanNote(quota, nowSeconds),
            FontSize = 10,
            Foreground = Brush("AppMutedBrush"),
            Margin = new Thickness(4, 7, 4, 2),
            TextWrapping = TextWrapping.Wrap
        });
    }

    private void AddZaiStartPlanQuotaRow(ZaiStartPlanQuotaBucket bucket, ZaiStartPlanQuotaSnapshot quota,
        long nowSeconds)
    {
        if (bucket.ExpiresAtUnixSeconds is { } expiresAt && expiresAt <= nowSeconds)
        {
            var expiredAt = DateTimeOffset.FromUnixTimeSeconds(expiresAt).LocalDateTime;
            QuotaList.Children.Add(new TextBlock
            {
                Text = $"{bucket.ModelName} · 已在 {expiredAt:MM/dd HH:mm} 过期（已用 {bucket.UsedPercent:0.#}%）",
                FontSize = 11,
                Foreground = Brush("AppMutedBrush"),
                Margin = new Thickness(4, 4, 4, 2),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var usedPercent = bucket.UsedPercent;
        var warning = usedPercent >= 80;
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,36,104")
        };

        grid.Children.Add(new TextBlock
        {
            Text = bucket.ModelName,
            FontSize = 12,
            FontWeight = FontWeight.Normal,
            Foreground = Brush("AppTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var bar = new Controls.QuotaBar
        {
            Value = usedPercent,
            Height = 5,
            MinHeight = 5,
            MinWidth = 80,
            Margin = new Thickness(0, 6, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TrackBrush = Brush("AppBorderBrush"),
            FillBrush = Brush(warning ? "AppOrangeBrush" : "AppAccentBrush"),
            PaceBrush = Brush("AppMutedBrush")
        };
        Grid.SetRow(bar, 1);
        grid.Children.Add(bar);

        var value = new TextBlock
        {
            Text = $"{usedPercent:0.#}%",
            FontSize = 12,
            FontWeight = FontWeight.Normal,
            MinWidth = 30,
            TextAlignment = TextAlignment.Left,
            Margin = new Thickness(0, 0, 4, 0),
            Foreground = Brush(warning ? "AppOrangeBrush" : "AppTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(value, 1);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);

        var amount = new TextBlock
        {
            Text = $"剩 {FormatZaiStartPlanUnits(bucket.RemainingUnits)}",
            FontSize = 11,
            FontWeight = FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Brush("AppTextBrush")
        };
        Grid.SetRow(amount, 1);
        Grid.SetColumn(amount, 2);
        grid.Children.Add(amount);

        var expiry = new TextBlock
        {
            Text = bucket.ExpiresAtUnixSeconds is { } expires
                ? $"到期 {DateTimeOffset.FromUnixTimeSeconds(expires).LocalDateTime:MM/dd HH:mm}"
                : string.Empty,
            FontSize = 10,
            Foreground = Brush("AppMutedBrush"),
            Margin = new Thickness(4, 0, 0, 0),
            MinWidth = 50,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetRow(expiry, 0);
        Grid.SetColumn(expiry, 2);
        grid.Children.Add(expiry);

        var row = new Border
        {
            Padding = new Thickness(4, 4),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Child = grid
        };
        ToolTip.SetTip(row, BuildZaiStartPlanTooltip(bucket, quota));
        QuotaList.Children.Add(row);
    }

    private static string BuildZaiStartPlanNote(ZaiStartPlanQuotaSnapshot quota, long nowSeconds)
    {
        var text = "Start Plan 为一次性额度，不按 5 小时 / 周重置，到期作废。";
        if (quota.CapturedAtUnixSeconds <= 0) return text;
        var captured = DateTimeOffset.FromUnixTimeSeconds(quota.CapturedAtUnixSeconds).LocalDateTime;
        text += $" 来自 ZCode 最近一次额度查询（{captured:MM/dd HH:mm}）";
        if (nowSeconds - quota.CapturedAtUnixSeconds >= 6 * 3600) text += "，可能不是最新";
        return text + "。";
    }

    private static string BuildZaiStartPlanTooltip(ZaiStartPlanQuotaBucket bucket, ZaiStartPlanQuotaSnapshot quota)
    {
        var unit = bucket.UnitType.Equals("token", StringComparison.OrdinalIgnoreCase) ? "tokens" : bucket.UnitType;
        var lines = new List<string>
        {
            $"已用 {bucket.UsedPercent:0.##}% · {bucket.UsedUnits.ToString("N0", CultureInfo.InvariantCulture)} / " +
            $"{bucket.TotalUnits.ToString("N0", CultureInfo.InvariantCulture)} {unit}",
            $"剩余 {bucket.RemainingUnits.ToString("N0", CultureInfo.InvariantCulture)} {unit}"
        };
        if (bucket.ExpiresAtUnixSeconds is { } expires)
        {
            lines.Add($"到期 {DateTimeOffset.FromUnixTimeSeconds(expires).LocalDateTime:yyyy/MM/dd HH:mm}");
        }

        if (quota.PlanName is { Length: > 0 } plan) lines.Add($"套餐：{plan}");
        lines.Add("数据来自 ZCode 最近一次额度查询；Start Plan 不按 5 小时 / 周重置。");
        return string.Join("\n", lines);
    }

    private static string FormatZaiStartPlanUnits(double value)
    {
        if (value >= 100_000_000) return (value / 100_000_000).ToString("0.##", CultureInfo.InvariantCulture) + " 亿";
        if (value >= 10_000) return (value / 10_000).ToString("0.#", CultureInfo.InvariantCulture) + " 万";
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    private sealed record QuotaDetails(IReadOnlyList<QuotaWindowEstimate> Estimates, int DeviceCount,
        string? ScopeHint, string? StaleHint)
    {
        public static QuotaDetails Empty { get; } = new([], 1, null, null);
    }

    /// <summary>
    /// 用当前官方百分比 + Codex 响应做 5h / 7d 的 API 等价额度上限估算。
    /// 开多设备同步且账号 id 一致时，合并其他设备的 Codex 花费和额度观测；
    /// 否则只使用本机数据，并在悬停提示中说明上限可能偏低。
    /// </summary>
    private async Task<QuotaDetails> ReadChatGptQuotaEstimatesAsync(ChatGptQuotaSnapshot? chatQuota)
    {
        string? scopeHint = null;
        string? staleHint = null;
        if (chatQuota is null || !App.Settings.CodexLiveEnabled)
        {
            return QuotaDetails.Empty;
        }

        var nowMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var current = new List<LiveQuotaObservation>();
        foreach (var window in new[] { chatQuota.Primary, chatQuota.Secondary })
        {
            if (window?.UsedPercent is not { } used || window.WindowSeconds is not { } seconds || seconds <= 0 ||
                window.ResetAtUnixSeconds is not { } resetSeconds)
            {
                continue;
            }

            current.Add(new LiveQuotaObservation(
                "codex",
                (int)Math.Round(seconds / 60d),
                used,
                resetSeconds * 1000L,
                nowMs,
                chatQuota.PlanName));
        }

        if (current.Count == 0)
        {
            return QuotaDetails.Empty;
        }

        try
        {
            // 合并设备数据和估算放在后台执行。只在请求版本、账号仍匹配时更新界面。
            var history = await App.HistoryReader.ReadCodexQuotaHistoryAsync(nowMs).ConfigureAwait(false);
            var observations = history.QuotaObservations.Concat(current).ToList();
            var responses = history.Responses.ToList();

            var state = CurrentSyncState(App.Settings);
            var remoteDevices = state?.Devices
                .Where(device => !string.Equals(device.DeviceId, App.LocalDeviceId, StringComparison.OrdinalIgnoreCase))
                .ToArray() ?? [];
            var accountKey = chatQuota.AccountKey;
            var mergedDevices = 0;
            var staleDevices = new List<string>();
            if (accountKey is not null)
            {
                foreach (var device in remoteDevices)
                {
                    if (device.Quota is not { } quota
                        || !string.Equals(quota.AccountKey, accountKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (UsageSyncQuotaData.IsSnapshotStale(device.UpdatedAtMs, nowMs))
                    {
                        staleDevices.Add(device.DeviceName);
                    }

                    responses.AddRange(UsageSyncQuotaData.ExpandResponses(quota));
                    observations.AddRange(UsageSyncQuotaData.ExpandObservations(quota));
                    mergedDevices++;
                }
            }

            if (staleDevices.Count > 0)
            {
                var names = string.Join("、", staleDevices.Distinct(StringComparer.OrdinalIgnoreCase));
                var staleHours = UsageSyncQuotaData.StaleAfterMs / 3_600_000L;
                staleHint =
                    $"{names} 的配额快照超过 {staleHours} 小时未更新，最近花费可能未计入，上限可能偏低。";
            }

            if (state is { Enabled: true, Succeeded: false })
            {
                scopeHint = "多设备同步当前不可用；额度估算仍只用本机 Codex 花费，可能偏低。";
            }
            else if (state is { Warnings.Count: > 0 })
            {
                scopeHint = $"有 {state.Warnings.Count} 个设备文件无法读取，额度估算可能偏低。";
            }
            else if (mergedDevices == 0 && state is { Enabled: true } && remoteDevices.Length > 0)
            {
                scopeHint = accountKey is null
                    ? "多设备同步已开启，但无法识别当前 Codex 账号；额度估算仍只用本机花费，可能偏低。"
                    : "未找到同账号其他设备的配额数据（两台电脑都需要新版 KoiDial）；当前额度估算仅含本机花费，可能偏低。";
            }

            var distinctObservations = observations.Distinct().ToArray();
            var estimates = _quotaEstimator.Estimate(distinctObservations, responses, nowMs, current);
            var count = mergedDevices + 1;
            if (count > 1) estimates = estimates.Select(item => item with { DeviceCount = count }).ToArray();
            return new QuotaDetails(estimates, count, scopeHint, staleHint);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"额度估算失败：{exception}");
            return QuotaDetails.Empty;
        }
    }

    private QuotaWindowEstimate? FindChatGptEstimate(ChatGptQuotaWindow window)
    {
        if (window.WindowSeconds is not { } seconds || seconds <= 0)
        {
            return null;
        }

        var minutes = (int)Math.Round(seconds / 60d);
        return _chatGptQuotaEstimates.FirstOrDefault(item => item.WindowMinutes == minutes);
    }

    private void AddChatGptWindowRow(string title, ChatGptQuotaWindow window, QuotaWindowEstimate? estimate)
    {
        var usedPercent = Math.Clamp(window.UsedPercent ?? 0, 0, 100);
        var warning = usedPercent >= 80;
        var fillBrush = Brush(warning ? "AppOrangeBrush" : "AppAccentBrush");
        var reset = FormatQuotaReset(window);
        var percent = window.UsedPercent is { } knownPercent ? $"{knownPercent:0.#}%" : "—";
        // 第一行只放窗口标题，第二行放进度条与百分比 / 金额 / 重置时间。
        // 数值列用固定宽度，5h / 7d 两行的进度条和右侧文字都对齐。
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,36,104")
        };

        grid.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeight.Normal,
            Foreground = Brush("AppTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var bar = new Controls.QuotaBar
        {
            Value = usedPercent,
            Height = 5,
            MinHeight = 5,
            MinWidth = 80,
            Margin = new Thickness(0, 6, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TrackBrush = Brush("AppBorderBrush"),
            FillBrush = fillBrush,
            PaceBrush = Brush("AppMutedBrush")
        };
        if (window.WindowSeconds is { } windowSeconds && windowSeconds > 0 &&
            window.ResetAtUnixSeconds is { } resetSeconds)
        {
            var nowMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            var resetMs = resetSeconds * 1000L;
            var startMs = resetMs - windowSeconds * 1000L;
            var pace = (nowMs - startMs) * 100d / (windowSeconds * 1000d);
            if (pace > 0 && pace < 100)
            {
                bar.Pace = pace;
            }
        }

        Grid.SetRow(bar, 1);
        grid.Children.Add(bar);

        var value = new TextBlock
        {
            Text = percent,
            FontSize = 12,
            FontWeight = FontWeight.Normal,
            MinWidth = 30,
            TextAlignment = TextAlignment.Left,
            Margin = new Thickness(0, 0, 4, 0),
            Foreground = Brush(warning ? "AppOrangeBrush" : "AppTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(value, 1);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);

        var amount = BuildQuotaAmountText(estimate);
        amount.TextAlignment = TextAlignment.Left;
        amount.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetRow(amount, 1);
        Grid.SetColumn(amount, 2);
        grid.Children.Add(amount);

        var resetText = new TextBlock
        {
            Text = string.IsNullOrEmpty(reset) ? string.Empty : $"重置 {reset}",
            FontSize = 10,
            Foreground = Brush("AppMutedBrush"),
            Margin = new Thickness(4, 0, 0, 0),
            MinWidth = 50,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetRow(resetText, 0);
        Grid.SetColumn(resetText, 2);
        grid.Children.Add(resetText);

        var row = new Border
        {
            Padding = new Thickness(4, 4),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Child = grid
        };
        ToolTip.SetTip(row, BuildQuotaTooltip(window, estimate));
        QuotaList.Children.Add(row);
    }

    private TextBlock BuildQuotaAmountText(QuotaWindowEstimate? estimate)
    {
        var text = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Left,
            Foreground = Brush("AppTextBrush")
        };
        if (estimate is null)
        {
            text.Text = "—";
            text.Foreground = Brush("AppMutedBrush");
            return text;
        }

        var lowerPrefix = estimate.UnpricedRequests > 0 ? "≥" : string.Empty;
        var amount = $"{lowerPrefix}US${FormatQuotaUsd(estimate.UsedUsd)}";
        if (estimate.CapUsd is { } cap)
        {
            amount += $" / ≈{FormatQuotaUsd(cap)}";
        }
        else if (estimate.AtLeast && estimate.LowUsd is { } low)
        {
            amount += $" / ≥{FormatQuotaUsd(low)}";
        }
        else
        {
            amount += " · 上限待估算";
            text.Foreground = Brush("AppMutedBrush");
        }

        text.Text = amount;
        return text;
    }

    private string BuildQuotaTooltip(ChatGptQuotaWindow window, QuotaWindowEstimate? estimate)
    {
        var lines = new List<string>();
        if (window.UsedPercent is { } used)
        {
            lines.Add($"官方已用 {used:0.#}%{(window.ResetAtUnixSeconds is { } reset ? $" · 重置 {DateTimeOffset.FromUnixTimeSeconds(reset).LocalDateTime:MM/dd HH:mm}" : string.Empty)}");
        }

        if (estimate is null)
        {
            lines.Add("金额估算未启用，或当前窗口缺少可用的重置时间。");
            return string.Join("\n", lines);
        }

        if (estimate.CapUsd is { } cap)
        {
            var range = estimate.LowUsd is { } low && estimate.HighUsd is { } high
                ? $" · 区间 US${FormatQuotaUsd(low)}–{FormatQuotaUsd(high)}"
                : string.Empty;
            lines.Add($"估算上限 ≈US${FormatQuotaUsd(cap)}（{ConfidenceLabel(estimate.Confidence)} · {estimate.Windows} 个历史窗口{range}）");
        }
        else if (estimate.AtLeast && estimate.LowUsd is { } low)
        {
            lines.Add($"只有下界 ≥US${FormatQuotaUsd(low)}，还不足以给出上限（{estimate.Windows} 个历史窗口）");
        }
        else
        {
            lines.Add("还没有足够的窗口证据估算上限。");
        }

        var scope = estimate.DeviceCount > 1 ? $"同账号 {estimate.DeviceCount} 台设备已用" : "本机已用";
        lines.Add($"{scope} US${FormatQuotaUsd(estimate.UsedUsd)}（API 等价）；估算参考 {estimate.Windows} 个历史窗口");
        if (estimate.UnpricedRequests > 0)
        {
            lines.Add($"{estimate.UnpricedRequests} 条响应的模型价格未知，未计入已用金额。");
        }

        if (!string.IsNullOrEmpty(_chatGptQuotaScopeHint))
        {
            lines.Add(_chatGptQuotaScopeHint);
        }
        if (!string.IsNullOrEmpty(_chatGptQuotaStaleHint))
        {
            lines.Add(_chatGptQuotaStaleHint);
        }

        if (estimate.UsedUsd <= 0 && (window.UsedPercent ?? 0) >= 5)
        {
            lines.Add(estimate.DeviceCount > 1
                ? "已合并的设备花费为 0：这个账号近期可能也在其他设备或工具上使用。"
                : "本机花费为 0：这个账号近期可能也在其他设备或工具上使用。");
        }

        lines.Add("金额按官方 API 列表价折算，不是实际账单。");
        return string.Join("\n", lines);
    }

    private static string ConfidenceLabel(EstimateConfidence confidence) => confidence switch
    {
        EstimateConfidence.High => "高置信",
        EstimateConfidence.Medium => "中置信",
        EstimateConfidence.Low => "低置信",
        _ => "证据不足"
    };

    private static string FormatQuotaUsd(double value) => value switch
    {
        >= 100 => $"{value:0.##}",
        >= 1 => $"{value:0.00}",
        > 0 => $"{value:0.000}",
        _ => "0"
    };

    private static string ShortWindowLabel(long? windowSeconds)
    {
        if (windowSeconds is not { } remaining || remaining <= 0)
        {
            return "当前";
        }

        if (remaining == 604_800)
        {
            return "7 天";
        }

        var parts = new List<string>(4);
        foreach (var (unitSeconds, unit) in new[] { (86_400L, "天"), (3_600L, "小时"), (60L, "分钟"), (1L, "秒") })
        {
            if (unitSeconds == 86_400 && remaining < 172_800)
            {
                continue;
            }

            if (remaining >= unitSeconds)
            {
                parts.Add($"{remaining / unitSeconds} {unit}");
                remaining %= unitSeconds;
            }
        }

        return parts.Count == 0 ? "当前" : string.Join(" ", parts);
    }

    private static string FormatQuotaReset(ChatGptQuotaWindow window)
    {
        if (window.ResetAtUnixSeconds is not { } seconds || seconds <= 0)
        {
            return string.Empty;
        }

        var reset = DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
        if ((window.WindowSeconds ?? 0) >= 172800)
        {
            return $"{reset:MM/dd} {reset:HH:mm}";
        }

        return reset.ToString("HH:mm");
    }

    private static WidgetChatGptWindow? ToWidgetWindow(ChatGptQuotaWindow? window) => window is null
        ? null
        : new WidgetChatGptWindow(window.UsedPercent, window.WindowSeconds, window.ResetAtUnixSeconds);

    // ------------------------------------------------------------------
    // 「现在」页：本机会话实时速度
    // ------------------------------------------------------------------

    private async Task RefreshLiveIfNeededAsync()
    {
        if (!IsVisible || _currentPage != "Now" || CurrentMode() != ShellMode.Full)
        {
            return;
        }

        await RefreshLiveAsync();
    }

    /// <summary>
    /// 读取所有已开启来源的本地会话并重算「现在」页。Reader 不能并发调用，所以用
    /// _liveBusy 串行化；进入「现在」页时主动调用，可见时再由 _liveTimer 每 0.5 秒调用。
    /// </summary>
    private async Task RefreshLiveAsync()
    {
        if (_liveBusy)
        {
            return;
        }

        var settings = App.Settings;
        if (!settings.HasEnabledLiveSource)
        {
            if (_liveFrame is null && _liveRead is null && _liveError is null) return;
            _liveEngine.Reset();
            _liveFrame = null;
            _liveRead = null;
            _liveError = null;
            RenderNow();
            return;
        }

        _liveBusy = true;
        try
        {
            var sources = settings.EnabledLiveSources;
            var result = await App.HistoryReader.ReadLiveAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sources);
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var todayStartMs = LiveTime.LocalDayStartMs(nowMs);
            // 仍然每半秒检查日志。五分钟曲线清空后，没新数据、改名或跨日就不用重建整张表。
            if (_liveFrame is { } previous && _liveRead is { } prior
                && previous.TodayStartMs == todayStartMs && previous.NowMs <= nowMs
                && ReferenceEquals(prior.Responses, result.Responses) && ReferenceEquals(prior.Sources, result.Sources)
                && (result.Responses.Count == 0 || result.Responses[^1].EndMs <= previous.BucketStartMs)
                && prior.Agents.SequenceEqual(result.Agents) && !result.Agents.Any(a => a.IsActive(previous.NowMs))
                && sources.SequenceEqual(App.Settings.EnabledLiveSources)) return;

            var frame = await Task.Run(() =>
                _liveEngine.Compute(result.Responses, result.Agents, nowMs, todayStartMs));
            // 读取期间用户可能关掉了某个来源，不能用旧范围的总数配新范围的列表。
            var current = sources.SequenceEqual(App.Settings.EnabledLiveSources);
            if (!current) _liveEngine.Reset();
            if (_liveFrame?.TodayStartMs != todayStartMs) _expandedSessions.Clear();
            _liveRead = current ? result : null;
            _liveFrame = current ? frame : null;
            _liveError = null;
            RenderNow();
        }
        catch (Exception exception)
        {
            _liveEngine.Reset();
            _liveFrame = null;
            _liveRead = null;
            _liveError = exception.Message;
            RenderNow();
        }
        finally
        {
            _liveBusy = false;
        }
    }

    private void SetNowStatusVisual(bool active)
    {
        NowStatusPill.Background = Brush(active ? "AppLiveSoftBrush" : "AppSegmentBrush");
        NowStatusDot.Fill = Brush(active ? "AppLiveStartBrush" : "AppSubtleBrush");
        NowStatusText.Foreground = Brush(active ? "AppLiveStartBrush" : "AppMutedBrush");
    }

    private static double GaugeProgress(double speed) =>
        speed <= 0.05 ? 0 : Math.Clamp(1 - Math.Exp(-speed / 200d), 0, 1);

    private string ChartRangeLabel() => _liveChartSeconds switch
    {
        60 => "1 分钟前",
        300 => "5 分钟前",
        _ => "2 分钟前"
    };

    private void NowChartButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var seconds))
        {
            return;
        }

        _liveChartSeconds = seconds is 60 or 300 ? seconds : 120;
        SetActive(NowChart1mButton, _liveChartSeconds == 60);
        SetActive(NowChart2mButton, _liveChartSeconds == 120);
        SetActive(NowChart5mButton, _liveChartSeconds == 300);
        RenderNow();
    }

    private void HistoryButton_Click(object? sender, RoutedEventArgs e)
    {
        ShowHistoryWindow();
    }

    /// <summary>打开「用量历史」窗口（也可以从 koidial:history 深链进来）。</summary>
    public void ShowHistoryWindow()
    {
        if (_historyWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new HistoryWindow();
        _historyWindow = window;
        window.Closed += (_, _) => _historyWindow = null;
        window.Show();
    }

    /// <summary>
    /// 今日汇总只更新托盘提示；「用量」「模型」页已移除，明细在独立的用量历史窗口。
    /// </summary>
    private void Render()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var totals = DailyUsageReports.Build(_historyRows, today, today).Totals;
        _trayDay = today;
        App.UpdateTrayTip($"今日 {FormatCount(totals.TotalTokens)} · {totals.Requests}次 · 费用 {FormatCost(totals)}");
    }

    private static UsageSyncViewState? CurrentSyncState(CrossAppSettings settings)
    {
        var state = App.UsageSyncState;
        return settings.HasUsageSync && state is { Enabled: true } && state.FolderPath == settings.NormalizedUsageSyncFolder
            ? state : null;
    }

    // 实时速度刷新比日报快得多。换日、更改设置、本机汇总变化或完成同步时才重新汇总。
    private TodayUsage GetTodayUsage()
    {
        var day = DateOnly.FromDateTime(DateTime.Now);
        var settings = App.Settings;
        var sync = CurrentSyncState(settings);

        if (_todayUsage is { } cached && cached.Day == day && ReferenceEquals(cached.Settings, settings))
        {
            if (ReferenceEquals(cached.Sync, sync)) return cached;
            if (sync?.SameHistory(cached.Sync) == true)
                return _todayUsage = cached with { Sync = sync };
        }

        var rows = UsageSyncRows.ForDay(day, _allHistoryRows, App.LocalDeviceId,
            sync is { Succeeded: true } ? sync.Devices : null);
        return _todayUsage = new TodayUsage(day, settings, sync, rows);
    }

    /// <summary>「现在」始终显示全部模型，迷你卡片在同一份今日汇总上应用模型筛选。</summary>
    private void RenderTodayUsage()
    {
        var usage = GetTodayUsage();
        if (ReferenceEquals(usage, _renderedToday)) return;
        var sameNumbers = ReferenceEquals(usage.Rows, _renderedToday?.Rows)
            && ReferenceEquals(usage.Settings, _renderedToday?.Settings);
        _renderedToday = usage;

        var (day, settings, sync, rows) = usage;
        var status = SyncStatus.Describe(settings, sync, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        DeviceStatusButton.ShowStatus(status);
        var suffix = settings.HasUsageSync ? $" · {status.Scope}" : string.Empty;
        NowTodayTitleText.Text = "今日用量" + suffix;
        MiniTokensLabel.Text = "今日 Token" + suffix.Replace(" ", string.Empty);
        MiniFilterIcon.IsVisible = settings.HasModelFilter;
        MiniSyncWarning.IsVisible = status.HasWarning;
        var note = status.Visible ? $"\n{status.Title} · {status.Description}" : string.Empty;
        ToolTip.SetTip(NowTodayPanel, $"今日用量 · {status.Scope} · 全部模型，不受来源或会话选择影响。" + note);
        var filter = settings.HasModelFilter ? $"已筛选 {settings.SelectedModels.Count} 个模型" : "全部模型";
        ToolTip.SetTip(MiniShell, $"今日用量 · {status.Scope} · {filter}" + note);

        if (sameNumbers) return;
        if (!_hasHistorySnapshot || (!settings.HasEnabledLiveSource && rows.Count == 0))
        {
            NowTodayInputText.Text = "—";
            NowTodayOutputText.Text = "—";
            NowTodayRequestsText.Text = "—";
            MiniTokensText.Text = "--";
            MiniCostText.Text = "--";
            return;
        }

        var totals = DailyUsageReports.Build(rows, day, day).Totals;
        NowTodayInputText.Text = FormatCount(totals.InputTokens);
        NowTodayOutputText.Text = FormatCount(totals.OutputTokens);
        NowTodayRequestsText.Text = totals.Requests.ToString("N0");

        var mini = settings.HasModelFilter
            ? DailyUsageReports.Build(DailyUsageReports.FilterByModels(rows, settings.SelectedModels), day, day).Totals
            : totals;
        MiniTokensText.Text = FormatCount(mini.TotalTokens);
        MiniCostText.Text = FormatCost(mini);
    }

    public void RefreshSyncedUsage()
    {
        RenderTodayUsage();
        if (_historyWindow is { IsVisible: true } window && App.UsageSyncState is { } state)
            window.RefreshSyncedUsage(state);
    }

    /// <summary>
    /// 设置页切换系统小组件时间范围后立即重算并发布。
    /// </summary>
    public void RefreshWidgetRange() => PublishWidgetSnapshot(force: true);

    /// <summary>同步状态或设置变化后重新发布小组件快照（保留最近一次配额和错误状态）。</summary>
    public void RefreshWidgetSnapshot(bool force = false) => PublishWidgetSnapshot(force: force);

    // 历史窗口、后台回填和设置里的「立即更新」也能改变日报表。
    public void ApplyUpdatedHistory(DailyUsageSnapshot snapshot, bool forceWidgetReload, string? sourceWarning = null)
    {
        UpdateHistorySummary(snapshot, sourceWarning is not null);
        SetStatus(sourceWarning ?? DescribeHistory());
        PublishWidgetSnapshot(force: forceWidgetReload);
    }

    private void UpdateHistorySummary(DailyUsageSnapshot snapshot, bool failed)
    {
        var changed = !_hasHistorySnapshot || !ReferenceEquals(_allHistoryRows, snapshot.Rows)
            || !_appliedModels.SequenceEqual(App.Settings.SelectedModels);
        if (changed) _todayUsage = null;
        _allHistoryRows = snapshot.Rows;
        _hasHistorySnapshot = true;
        _lastRefreshHadError = failed;
        if (!failed)
        {
            _lastSuccessfulRefreshUtc = DateTimeOffset.UtcNow;
        }
        if (changed) ApplyModelFilter();
        RenderTodayUsage();
        if (changed || _trayDay != DateOnly.FromDateTime(DateTime.Today)) Render();
    }

    /// <summary>
    /// 系统小组件按设置页选择的时间范围发布数据。
    /// </summary>
    private void PublishWidgetSnapshot(WidgetKind kind = WidgetKind.Usage, bool force = false)
    {
        if (!OperatingSystem.IsMacOS()) return;

        var now = DateTimeOffset.Now;
        var snapshot = WidgetSnapshotBuilder.BuildSnapshot(
            _allHistoryRows,
            App.Settings,
            App.CurrentUsageSyncDevices(),
            App.LocalDeviceId,
            now,
            _lastSuccessfulRefreshUtc,
            _lastRefreshHadError,
            _widgetChatGpt);
        MacWidgetSnapshotPublisher.Publish(snapshot, kind, force);
    }

    private static string FormatCost(DailyUsageTotals totals)
    {
        if (totals.PricedRequests == 0)
        {
            return totals.UnpricedRequests > 0 ? "—" : "$0.00";
        }

        var text = FormatUsd(totals.CostMicroUsd / 1_000_000m);
        return totals.UnpricedRequests > 0 ? $"≥{text}" : text;
    }

    private void SetStatus(string text)
    {
        // 底部状态行已移除；刷新结果留作「刷新」按钮的提示，不占版面。
        _statusText = text;
        ToolTip.SetTip(RefreshButton, text);
    }

    private IBrush Brush(string key) => (IBrush)this.FindResource(key)!;

    private async Task ScanLocalIdeAsync()
    {
        await ReadQuotaAsync();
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

    /// <summary>窗口的两种形态：标准窗口、迷你卡片。</summary>
    private enum RefreshFeedbackState
    {
        Idle,
        Busy,
        Success,
        Error
    }

    private enum ShellMode
    {
        Full,
        Mini
    }

    private static string FormatUsd(decimal value) => value switch
    {
        >= 1_000m => $"${value:N0}",
        >= 1m => $"${value:0.00}",
        >= 0.01m => $"${value:0.000}",
        > 0m => $"${value:0.0000}",
        _ => "$0.00"
    };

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
}
