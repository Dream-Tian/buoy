using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Platform;
using KoiDial.Platform.MacOS;
using KoiDial.Platform.Windows;
using KoiDial.Settings;

namespace KoiDial;

public partial class App : Application
{
    public static CrossSettingsStore SettingsStore { get; } = new();

    public static CrossAppSettings Settings { get; set; } = new();

    /// <summary>历史读取器带文件级缓存；本窗口和用量历史窗口共用，避免重复扫盘。</summary>
    public static HistoryLogReader HistoryReader { get; } = new(watch: true);

    /// <summary>每日汇总的唯一读写入口：历史窗口、设置页和后台回填共用同一个实例。</summary>
    public static DailyUsageHistory UsageHistory { get; } = new(
        Path.Combine(SettingsStore.DataFolder, DailyUsageStore.DefaultFileName), HistoryReader);

    private static readonly string LocalDeviceIdValue =
        UsageSyncIdentity.LoadOrCreateDeviceId(SettingsStore.DataFolder);
    private static readonly SemaphoreSlim UsageSyncGate = new(1, 1);
    private static readonly UsageSyncCheckpoint SyncCheckpoint = new(SettingsStore.DataFolder);
    private static UsageSyncViewState? _usageSyncState;
    // 仅在 UsageSyncGate 内使用，切换共享路径或关闭同步就释放旧目录的缓存。
    private static UsageSyncFolder? _syncFolder;
    private static (WeakReference<HistoryReadResult> History, UsageSyncQuota Quota)? _capturedQuota;
    private static (long UpdatedAtMs, IReadOnlyList<HistoryPeakSpeedSample>? Peaks)? _capturedPeaks;

    public static string LocalDeviceId => LocalDeviceIdValue;

    public static string LocalDeviceName => UsageSyncIdentity.ResolveDeviceName(Settings.DeviceName);

    public static UsageSyncViewState? UsageSyncState => Volatile.Read(ref _usageSyncState);

    /// <summary>
    /// 当前可用于汇总的设备快照。只有同步开启、目录匹配且本轮读取成功时才合并其他设备；
    /// 关闭同步或同步失败时返回 null，调用方回退到本机日报。
    /// </summary>
    public static IReadOnlyList<UsageSyncSnapshot>? CurrentUsageSyncDevices()
    {
        var settings = Settings;
        var state = UsageSyncState;
        return settings.HasUsageSync && state is { Enabled: true, Succeeded: true }
               && state.FolderPath == settings.NormalizedUsageSyncFolder
            ? state.Devices
            : null;
    }

    /// <summary>同步状态、筛选或小组件范围改变后，立即重发包含全部设备的用量快照。</summary>
    public static void RefreshWidgetSnapshot(bool force = false)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RefreshWidgetSnapshot(force));
            return;
        }

        var snapshot = UsageHistory.CurrentSnapshot;
        if (snapshot is null)
        {
            return;
        }

        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow main })
        {
            main.RefreshWidgetSnapshot(force);
            return;
        }

        PublishUsageWidgetStandalone(snapshot, force, UsageSyncState?.SourceWarning);
    }

    private static int _logUpdateScheduled;

    private static async void ScheduleLogUpdate()
    {
        // 一次文件写入常触发多次通知。只排一个后台任务，窗口隐藏时也会保存进度。
        if (Interlocked.Exchange(ref _logUpdateScheduled, 1) != 0) return;
        await Task.Delay(1000).ConfigureAwait(false);
        Interlocked.Exchange(ref _logUpdateScheduled, 0);
        if (IsExiting) return;
        try
        {
            var settings = Settings;
            await HistoryReader.ProcessChangesAsync(settings.EnabledLiveSources, false, false).ConfigureAwait(false);
        }
        catch (Exception e) { Trace.WriteLine($"日志更新失败 {e.Message}"); }
    }

    /// <summary>重新检测已安装或使用过的本机会话来源；不覆盖用户手动开启 / 关闭的项。</summary>
    public static void RefreshLiveSourceDetection()
    {
        var detections = SettingsStore.DetectSources();
        Settings = Settings.WithDetectedLiveSources(
            detections.Where(item => item.Detected).Select(item => item.SourceId));
    }

    private static int _usageHistoryBackfillStarted;
    private static DispatcherTimer? _usageHistoryTimer;
    private static int _updateCheckStarted;
    private static DispatcherTimer? _updateCheckTimer;

    public static bool IsExiting { get; set; }

    public static TimeSpan? LastRefreshDuration { get; set; }

    /// <summary>ApplyTheme 把画刷整套换掉之后触发；打开着的弹层等控件可借此重新取动态材质的当前值。</summary>
    public static event Action? ThemeApplied;

    public override void Initialize()
    {
        // 系统弹窗（比如重启时的「中断了重启」）用的是这个名字，默认值是 "Avalonia Application"。
        Name = "KoiDial";
        Settings = SettingsStore.Load();
        UpdateService.ProxyAddressProvider = () => Settings.EffectiveProxyAddress;
        StartupLaunch.MigrateLegacyEntry();
        AvaloniaXamlLoader.Load(this);
        ApplyTheme(Settings.UseDarkTheme);
        ApplyFont(Settings.FontStyle);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            HistoryReader.LogsChanged += ScheduleLogUpdate;
            desktop.Exit += (_, _) =>
            {
                if (UsageSyncState is { Enabled: true } state)
                    SyncCheckpoint.Save(state.FolderPath, state.LocalDeviceId, state.LastSuccessfulAtMs, flush: true);
                HistoryReader.LogsChanged -= ScheduleLogUpdate;
                HistoryReader.Dispose();
            };
            MacWidgetSnapshotPublisher.StartServer();
            // 更新后清理 LaunchServices 里旧构建副本的登记、旧的小组件进程，否则
            // chronod 会以 bundle version did not match 拒绝新时间线（桌面小组件空白/冻结）。
            MacWidgetRegistration.RepairInBackground();
            // 轻量模式冷启动只驻留托盘；主窗口等用户点「打开主窗口」时再创建。
            if (!Settings.LightweightMode)
            {
                desktop.MainWindow = new MainWindow();
            }
            // 应用级菜单（菜单栏第一项）。窗口菜单只负责「窗口」，两者合起来才是完整菜单栏。
            NativeMenu.SetMenu(this, BuildAppMenu());
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 启动流程马上会把主窗口显示出来。趁它还没出现在屏幕上先切成普通应用：
            // 窗口已经在屏幕上了再切策略，macOS 会把窗口重新摆一遍（切 Space、菜单栏闪一下）。
            if (!Settings.LightweightMode)
            {
                SetRegularApplication(true);
            }

            // 菜单栏常驻用 OnExplicitShutdown，关窗口不退出；但系统注销/重启发来的退出请求要放行，
            // 否则 macOS 会认为应用拒绝退出，弹「中断了重启」并卡住重启。
            desktop.ShutdownRequested += (_, _) =>
            {
                if (IsExiting)
                {
                    return;
                }

                IsExiting = true;
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
            };
            if (desktop.Args?.FirstOrDefault(IsAppUri) is { } startupUri)
            {
                if (startupUri.Contains("settings", StringComparison.OrdinalIgnoreCase))
                {
                    // 冷启动时主窗口会在启动流程末尾自动显示；设置窗口这时先弹会被主窗口压在后面。
                    // 等主窗口显示后再打开设置，保证它出现在最前面。
                    var tab = startupUri.Contains("device", StringComparison.OrdinalIgnoreCase) ? "Device" : null;
                    Dispatcher.UIThread.Post(() => ShowSettings(tab), DispatcherPriority.Background);
                }
                else
                {
                    HandleUri(startupUri);
                }
            }

            if (ApplicationLifetime is IActivatableLifetime activatable)
            {
                activatable.Activated += (_, args) =>
                {
                    if (args.Kind == ActivationKind.OpenUri)
                    {
                        var uri = args is ProtocolActivatedEventArgs protocol
                            ? protocol.Uri?.ToString()
                            : null;
                        HandleUri(uri);
                        return;
                    }

                    // 点 Dock 图标 / Cmd+Tab 回到应用时，macOS 会直接把窗口摆出来，
                    // 不经过 ShowMain，页签就停在上次那个。这里补上同样的处理。
                    if (args.Kind == ActivationKind.Reopen)
                    {
                        ShowMain();
                    }
                };
            }

            if (OperatingSystem.IsWindows())
            {
                WindowsTrayIcon.Install();
                WindowsTrayIcon.UpdateTip("今日 0 · 0次 · 费用 $0.00");
                desktop.Exit += (_, _) => WindowsTrayIcon.Remove();
            }
            else if (OperatingSystem.IsMacOS() && MacTrayIcon.TryInstall())
            {
                // Avalonia 11.3 的 macOS TrayIcon 不触发 Clicked；使用原生 NSStatusItem，
                // 让单击菜单栏锦鲤直接打开用量浮层。插入失败时退回下面的原生菜单。
                desktop.Exit += (_, _) => MacTrayIcon.Remove();
            }
            else
            {
                var tray = new TrayIcon
                {
                    Icon = TrayIconArtwork.CreateWindowIcon(),
                    IsVisible = true
                };
                // Windows 的托盘悬停提示走 WindowsTrayIcon.UpdateTip；macOS 菜单栏图标
                // 悬停不显示这串文字，别再留一个永远停在 0 的 ToolTip。
                if (!OperatingSystem.IsMacOS())
                {
                    tray.ToolTipText = "今日 0 · 0次 · 费用 $0.00";
                }
                var menu = new NativeMenu();
                menu.Add(MenuItem("显示主窗口", null, ShowMain));
                menu.Add(MenuItem("用量历史…", null, ShowHistory));
                menu.Add(MenuItem("设置…", null, () => ShowSettings()));
                menu.Add(MenuItem("刷新", null, RefreshFromMenu));
                menu.Add(new NativeMenuItemSeparator());
                menu.Add(MenuItem("退出", null, ExitApp));
                tray.Menu = menu;
                tray.Clicked += (_, _) => ShowMain();
                TrayIcon.SetIcons(this, new TrayIcons { tray });
                if (OperatingSystem.IsMacOS())
                {
                    ApplyTrayTemplate(tray);
                }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 首屏刷新后每 10 分钟再检查一次日志，窗口隐藏时也会运行。
    /// </summary>
    public static void StartUsageHistoryBackfill(bool retry = false)
    {
        if (Interlocked.Exchange(ref _usageHistoryBackfillStarted, 1) != 0)
        {
            return;
        }

        _usageHistoryTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        _usageHistoryTimer.Tick += async (_, _) => await RefreshUsageHistoryQuietlyAsync();
        _usageHistoryTimer.Start();
        // 首屏已执行完整刷新。仅在首次读取失败时立即补一次，避免启动时连续扫描两轮。
        if (retry) _ = RefreshUsageHistoryQuietlyAsync();
    }

    /// <summary>
    /// 启动后检查一次更新（之后每小时检查是否又过了 24 小时）。只在发现新版时
    /// 打开「设置 → 关于」让用户确认下载安装，不自动替换。
    /// </summary>
    public static void StartUpdateCheck()
    {
        if (Interlocked.Exchange(ref _updateCheckStarted, 1) != 0)
        {
            return;
        }

        _updateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        _updateCheckTimer.Tick += async (_, _) => await CheckForUpdatesQuietlyAsync();
        _updateCheckTimer.Start();
        _ = CheckForUpdatesQuietlyAsync();
    }

    private static async Task CheckForUpdatesQuietlyAsync()
    {
        var settings = Settings;
        if (!settings.AutoUpdateCheck) return;
        if (settings.UpdateLastCheckedUtc is { } checkedAt
            && DateTimeOffset.UtcNow - checkedAt < TimeSpan.FromHours(24))
        {
            return;
        }

        try
        {
            var result = await UpdateService.CheckAsync(settings.ManifestUrl).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                Settings = Settings with { UpdateLastCheckedUtc = DateTimeOffset.UtcNow };
                SettingsStore.Save(Settings);
                if (!Settings.AutoUpdateCheck || !result.IsNewer) return;
                ShowSettings("About");
                _settingsWindow?.ShowUpdateAvailable(result.Manifest);
            });
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"KoiDial automatic update check failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>刷新每日汇总并落盘；失败向上抛，由调用方决定提示还是忽略。</summary>
    public static async Task<DailyUsageRefreshResult> RefreshUsageHistoryAsync(
        bool force = false, bool reloadWidget = true, bool recheckSync = false)
    {
        var settings = Settings;
        var result = await UsageHistory.RefreshAsync(
            settings.EnabledLiveSources,
            settings.NormalizedHistoryRetentionDays,
            force);
        await RefreshUsageSyncStateAsync(result.Snapshot, recheck: recheckSync, sourceWarning: result.SourceWarning);
        if (!SyncHistorySummary(result.Snapshot, reloadWidget, result.SourceWarning))
        {
            PublishUsageWidgetStandalone(result.Snapshot, reloadWidget, result.SourceWarning);
        }

        return result;
    }

    private static bool SyncHistorySummary(DailyUsageSnapshot snapshot, bool reloadWidget, string? sourceWarning)
    {
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow main }
            && (reloadWidget || !Settings.RefreshOnlyWhenVisible || main.IsVisible))
        {
            main.ApplyUpdatedHistory(snapshot, reloadWidget, sourceWarning);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 没有主窗口时（轻量模式），主窗口的 PublishWidgetSnapshot 不会运行；
    /// 这里直接从新汇总发布同一份小组件快照，避免轻量模式下小组件永远停在进入前的数据。
    /// </summary>
    private static void PublishUsageWidgetStandalone(
        DailyUsageSnapshot snapshot, bool reloadWidget, string? sourceWarning)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var latest = MacWidgetSnapshotPublisher.LatestUsageSnapshot;
        var now = DateTimeOffset.Now;
        DateTimeOffset? lastGood = sourceWarning is null
            ? DateTimeOffset.UtcNow
            : latest?.UpdatedAtUnixSeconds is > 0
                ? DateTimeOffset.FromUnixTimeSeconds(latest.UpdatedAtUnixSeconds)
                : null;
        var widget = WidgetSnapshotBuilder.BuildSnapshot(
            snapshot.Rows,
            Settings,
            CurrentUsageSyncDevices(),
            LocalDeviceId,
            now,
            lastGood,
            sourceWarning is not null,
            latest?.ChatGptQuota);
        MacWidgetSnapshotPublisher.Publish(widget, WidgetKind.Usage, reloadWidget);
    }

    /// <summary>后台回填 / 定时刷新用：失败只写 Trace，不能从定时器里抛出去。</summary>
    public static async Task RefreshUsageHistoryQuietlyAsync()
    {
        try
        {
            await RefreshUsageHistoryAsync(reloadWidget: false);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"KoiDial usage history refresh failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>「清空历史」：只删除汇总并清内存，然后在同一把锁里按现有日志重新回填。</summary>
    public static async Task<DailyUsageRefreshResult> ClearUsageHistoryAsync()
    {
        var settings = Settings;
        var result = await UsageHistory.ClearAndRefreshAsync(
            settings.EnabledLiveSources,
            settings.NormalizedHistoryRetentionDays);
        await RefreshUsageSyncStateAsync(result.Snapshot, sourceWarning: result.SourceWarning);
        if (!SyncHistorySummary(result.Snapshot, true, result.SourceWarning))
        {
            PublishUsageWidgetStandalone(result.Snapshot, true, result.SourceWarning);
        }

        return result;
    }

    /// <summary>
    /// 将本机每日汇总写到共享文件夹，并读回所有设备。同步不可用时只保留本机视图和错误信息，
    /// 不把共享目录的 IO 错误抛给刷新 / 历史窗口。
    /// </summary>
    private static void SetUsageSyncState(UsageSyncViewState state)
    {
        if (state.Enabled)
            SyncCheckpoint.Save(state.FolderPath, state.LocalDeviceId, state.LastSuccessfulAtMs,
                flush: !state.Succeeded || state.Warnings.Count > 0);
        Volatile.Write(ref _usageSyncState, state);
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow main })
        {
            // 同步可能在后台线程完成；主窗口的「现在」今日用量和迷你卡片要复用同一份设备快照。
            void RefreshViews()
            {
                main.RefreshSyncedUsage();
                _settingsWindow?.RefreshVisibleSync();
            }
            if (Dispatcher.UIThread.CheckAccess()) RefreshViews();
            else Dispatcher.UIThread.Post(RefreshViews);
        }
    }

    public static async Task<UsageSyncViewState> RefreshUsageSyncStateAsync(
        DailyUsageSnapshot? localSnapshot = null,
        bool forceWrite = false, bool recheck = false, string? sourceWarning = null)
    {
        var syncOnly = localSnapshot is null;
        localSnapshot ??= UsageHistory.CurrentSnapshot ?? await UsageHistory.LoadAsync().ConfigureAwait(false);

        await UsageSyncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 设置可能在等锁期间被改过（例如刚打开 / 关闭同步），以拿到锁后的配置为准。
            var settings = Settings;
            if (UsageHistory.CurrentSnapshot is { } latest && latest.UpdatedAtMs > localSnapshot.UpdatedAtMs)
                localSnapshot = latest;
            var localId = LocalDeviceId;
            var localName = LocalDeviceName;
            var offset = (int)Math.Round(TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now).TotalMinutes);
            var localView = new UsageSyncSnapshot(
                UsageSyncFolder.SchemaVersion,
                localId,
                localName,
                0,
                localSnapshot.UpdatedAtMs,
                offset,
                localSnapshot.Rows);
            var folder = settings.NormalizedUsageSyncFolder;
            var prior = UsageSyncState;
            if (syncOnly) sourceWarning = prior?.SourceWarning;
            if (!settings.HasUsageSync)
            {
                _syncFolder = null;
                _capturedQuota = null;
                _capturedPeaks = null;
                var localOnly = new UsageSyncViewState(
                    false, folder, localId, localName, new[] { localView }, true, null,
                    Array.Empty<string>(), 0, 0) { SourceWarning = sourceWarning };
                SetUsageSyncState(localOnly);
                return localOnly;
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long LastSuccess() => prior is { Enabled: true } && prior.FolderPath == folder && prior.LastSuccessfulAtMs <= nowMs
                ? prior.LastSuccessfulAtMs : SyncCheckpoint.Load(folder, localId, nowMs);
            try
            {
                var snapshot = localSnapshot;
                var syncFolder = GetSyncFolder(folder);
                UsageSyncQuota? quota = null;
                if (settings.ChatGptQuotaEnabled && settings.CodexLiveEnabled)
                    quota = await CaptureUsageSyncQuotaAsync(nowMs).ConfigureAwait(false);
                else _capturedQuota = null;
                var peaks = await CaptureUsageSyncPeaksAsync(snapshot).ConfigureAwait(false);
                if (peaks is not null) localView = localView with { Peaks = peaks };

                var result = await Task.Run(() =>
                {
                    if (recheck) syncFolder.InvalidateCache();
                    return syncFolder.PublishAndRead(localId, localName, snapshot.Rows, offset, nowMs, forceWrite, quota, peaks);
                }).ConfigureAwait(false);
                if (result.PublishError is { } error) throw new InvalidDataException(error);
                var devices = result.Read.Devices.ToList();
                if (!devices.Any(device => device.DeviceId == localId))
                {
                    devices.Add(result.Local);
                }

                var completed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var state = new UsageSyncViewState(
                    true,
                    folder,
                    localId,
                    localName,
                    devices,
                    true,
                    null,
                    result.Read.Warnings,
                    completed,
                    result.Read.ScannedFiles)
                {
                    WroteLocal = result.Wrote,
                    SourceWarning = sourceWarning,
                    LastSuccessfulAtMs = result.Read.Warnings.Count == 0 ? completed : LastSuccess()
                };
                SetUsageSyncState(state);
                return state;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var failed = new UsageSyncViewState(
                    true,
                    folder,
                    localId,
                    localName,
                    new[] { localView },
                    false,
                    exception switch
                    {
                        DirectoryNotFoundException => "共享文件夹不可用，请检查同步工具或重新选择文件夹。",
                        UnauthorizedAccessException => "没有访问共享文件夹的权限，请检查读写权限后重试。",
                        _ => exception.Message
                    },
                    Array.Empty<string>(),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    0) { LastSuccessfulAtMs = LastSuccess(), SourceWarning = sourceWarning };
                SetUsageSyncState(failed);
                Trace.WriteLine($"KoiDial usage sync failed: {exception.GetType().Name}: {exception.Message}");
                return failed;
            }
        }
        finally
        {
            UsageSyncGate.Release();
        }
    }

    private static UsageSyncFolder GetSyncFolder(string folder)
    {
        if (_syncFolder is not null && _syncFolder.RootPath == Path.GetFullPath(folder)) return _syncFolder;
        _capturedQuota = null;
        _capturedPeaks = null;
        return _syncFolder = new UsageSyncFolder(folder);
    }

    /// <summary>
    /// 从本机保留的逐请求日志计算每日峰值，供其他设备的历史表合并。没有逐请求日志的来源不会生成样本；
    /// 只有原始响应发生更新后才重新计算，结果以每日分组速度写入同步快照，不传原始日志。
    /// </summary>
    private static async Task<IReadOnlyList<HistoryPeakSpeedSample>?> CaptureUsageSyncPeaksAsync(
        DailyUsageSnapshot snapshot)
    {
        if (_capturedPeaks is { } cached && cached.UpdatedAtMs == snapshot.UpdatedAtMs) return cached.Peaks;
        var days = new HashSet<string>(StringComparer.Ordinal);
        DateOnly? first = null, last = null;
        foreach (var row in snapshot.Rows)
        {
            if (!DailyUsageTime.TryParseDay(row.Day, out var day)) continue;
            days.Add(row.Day);
            if (first is null || day < first) first = day;
            if (last is null || day > last) last = day;
        }

        if (first is null || last is null) return null;
        try
        {
            var responses = await HistoryReader.ReadHistoricalResponsesAsync().ConfigureAwait(false);
            var samples = HistoryPeakSpeedReader.ComputeDaily(responses, first.Value, last.Value)
                .Where(sample => days.Contains(sample.Day))
                .ToArray();
            IReadOnlyList<HistoryPeakSpeedSample>? result = samples.Length > 0 ? samples : null;
            _capturedPeaks = (snapshot.UpdatedAtMs, result);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.WriteLine($"KoiDial usage sync peak capture failed: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// 读取本机最近 30 天的 Codex 响应用量 / 额度观测，生成与当前账号绑定的同步配额数据。
    /// 读不到或账号未登录时返回 null，不影响每日用量同步；不会上传账号 id 或 token。
    /// </summary>
    private static async Task<UsageSyncQuota?> CaptureUsageSyncQuotaAsync(long nowMs)
    {
        var accountKey = ChatGptQuotaClient.CurrentAccountKey;
        if (accountKey is null)
        {
            _capturedQuota = null;
            return null;
        }
        try
        {
            var history = await HistoryReader.ReadCodexQuotaHistoryAsync(nowMs).ConfigureAwait(false);
            if (!Settings.ChatGptQuotaEnabled || !Settings.CodexLiveEnabled
                || ChatGptQuotaClient.CurrentAccountKey != accountKey) return null;
            if (_capturedQuota is { } cached && cached.Quota.AccountKey == accountKey
                && cached.History.TryGetTarget(out var prior) && ReferenceEquals(prior, history))
                return cached.Quota;

            var quota = UsageSyncQuotaData.Capture(accountKey, history.Responses, history.QuotaObservations);
            _capturedQuota = quota is not null
                && history.Responses.Count + history.QuotaObservations.Count <= UsageSyncQuotaData.MaxCachedEvents
                ? (new WeakReference<HistoryReadResult>(history), quota) : null;
            return quota;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.WriteLine($"KoiDial quota sync capture failed: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// 应用菜单（菜单栏第一项，macOS 会把它显示成应用名）。
    /// 这是应用级菜单的条目，不是二级菜单。
    /// </summary>
    public static NativeMenu BuildAppMenu()
    {
        var menu = new NativeMenu();
        menu.Add(MenuItem("关于 KoiDial", null, ShowAbout));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(MenuItem("设置…", new KeyGesture(Key.OemComma, KeyModifiers.Meta), () => ShowSettings()));
        if (OperatingSystem.IsMacOS() && CreateServicesMenuItem() is { } services)
        {
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(services);
        }

        menu.Add(new NativeMenuItemSeparator());
        menu.Add(MenuItem("隐藏 KoiDial", new KeyGesture(Key.H, KeyModifiers.Meta), HideApplication));
        if (OperatingSystem.IsMacOS())
        {
            menu.Add(MenuItem("隐藏其他", new KeyGesture(Key.H, KeyModifiers.Meta | KeyModifiers.Alt),
                HideOtherApplications));
            menu.Add(MenuItem("全部显示", null, ShowAllApplications));
        }

        menu.Add(new NativeMenuItemSeparator());
        menu.Add(MenuItem("退出 KoiDial", new KeyGesture(Key.Q, KeyModifiers.Meta), ExitApp));
        return menu;
    }

    private static NativeMenuItem? CreateServicesMenuItem()
    {
        try
        {
            var type = Type.GetType("Avalonia.Native.MacOSNativeMenuCommands, Avalonia.Native");
            var property = type?.GetField("IsServicesSubmenuProperty",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static)
                ?.GetValue(null) as AvaloniaProperty;
            if (property is null) return null;
            var submenu = new NativeMenu();
            submenu[property] = true;
            return new NativeMenuItem("服务") { Menu = submenu };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>窗口级菜单：编辑与窗口。每次打开菜单 / 触发快捷键前重建，以反映当前焦点和窗口。</summary>
    public static NativeMenu BuildWindowMenu(Window owner)
    {
        var menu = new NativeMenu();
        void Populate(object? sender, EventArgs args)
        {
            menu.Items.Clear();
            if (OperatingSystem.IsMacOS())
            {
                var editMenu = new NativeMenuItem("编辑") { Menu = new NativeMenu() };
                PopulateEditMenu(editMenu.Menu!, owner);
                menu.Add(editMenu);
            }

            var windowMenu = new NativeMenuItem("窗口") { Menu = new NativeMenu() };
            PopulateWindowMenu(windowMenu.Menu!, owner);
            menu.Add(windowMenu);
        }

        // macOS 的原生菜单可能比窗口活得久。主动解除回调和菜单项对窗口及焦点控件的引用。
        owner.Closed += (_, _) =>
        {
            menu.NeedsUpdate -= Populate;
            menu.Items.Clear();
        };
        menu.NeedsUpdate += Populate;
        Populate(null, EventArgs.Empty);
        return menu;
    }

    private static void PopulateEditMenu(NativeMenu menu, Window owner)
    {
        var box = owner.FocusManager?.GetFocusedElement() as TextBox;
        void Add(string header, KeyGesture gesture, Action<TextBox> action, bool enabled)
        {
            var target = box;
            var item = MenuItem(header, gesture, () =>
            {
                if (target is not null) action(target);
            });
            item.IsEnabled = enabled;
            menu.Add(item);
        }

        Add("撤销", new KeyGesture(Key.Z, KeyModifiers.Meta), target => target.Undo(),
            box is { CanUndo: true });
        Add("重做", new KeyGesture(Key.Z, KeyModifiers.Meta | KeyModifiers.Shift), target => target.Redo(),
            box is { CanRedo: true });
        menu.Add(new NativeMenuItemSeparator());
        Add("剪切", new KeyGesture(Key.X, KeyModifiers.Meta), target => target.Cut(),
            box is { CanCut: true });
        Add("复制", new KeyGesture(Key.C, KeyModifiers.Meta), target => target.Copy(),
            box is { CanCopy: true });
        Add("粘贴", new KeyGesture(Key.V, KeyModifiers.Meta), target => target.Paste(),
            box is { CanPaste: true });
        menu.Add(new NativeMenuItemSeparator());
        Add("全选", new KeyGesture(Key.A, KeyModifiers.Meta), target => target.SelectAll(),
            box is not null && !string.IsNullOrEmpty(box.Text));
    }

    private static void PopulateWindowMenu(NativeMenu menu, Window owner)
    {
        menu.Add(MenuItem("关闭窗口", new KeyGesture(Key.W, KeyModifiers.Meta), () => CloseWindow(owner)));
        menu.Add(MenuItem("用量历史…", new KeyGesture(Key.Y, KeyModifiers.Meta), ShowHistory));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(MenuItem("最小化", new KeyGesture(Key.M, KeyModifiers.Meta), () => MinimizeWindow(owner)));
        var zoom = MenuItem("缩放", null, () => ToggleZoom(owner));
        zoom.IsEnabled = owner.CanResize;
        menu.Add(zoom);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(MenuItem("前置全部窗口", null, BringAllWindowsToFront));
        menu.Add(new NativeMenuItemSeparator());

        var entries = new List<(string Title, Window Window, Action Show, KeyGesture? Gesture)>();
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.MainWindow is MainWindow main)
            {
                entries.Add(("主窗口", main, () => ShowMain(),
                    new KeyGesture(Key.D0, KeyModifiers.Meta)));
            }

            if (_settingsWindow is { IsVisible: true } settings)
            {
                entries.Add(("设置", settings, () => ShowSettings(), null));
            }

            foreach (var history in desktop.Windows.OfType<HistoryWindow>().Where(window => window.IsVisible))
            {
                entries.Add(("用量历史", history, () => ShowHistory(), null));
            }
        }

        if (!entries.Any(entry => ReferenceEquals(entry.Window, owner)))
        {
            entries.Add((string.IsNullOrWhiteSpace(owner.Title) ? "窗口" : owner.Title!, owner,
                () => ActivateWindow(owner), null));
        }

        foreach (var entry in entries)
        {
            var item = MenuItem(entry.Title, entry.Gesture, entry.Show);
            item.ToggleType = NativeMenuItemToggleType.Radio;
            item.IsChecked = ReferenceEquals(entry.Window, owner);
            menu.Add(item);
        }
    }

    private static NativeMenuItem MenuItem(string header, KeyGesture? gesture, Action action)
    {
        var item = new NativeMenuItem(header);
        if (gesture is not null) item.Gesture = gesture;
        item.Click += (_, _) => action();
        return item;
    }

    private static void HideWindows()
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        desktop.MainWindow?.Hide();
        _settingsWindow?.Close();
        foreach (var historyWindow in desktop.Windows.OfType<HistoryWindow>().ToArray())
        {
            historyWindow.Close();
        }

        SyncActivationPolicySoon();
    }

    private static void HideApplication()
    {
        if (OperatingSystem.IsMacOS())
        {
            MacWindowLevel.HideApplication();
        }
        else
        {
            HideWindows();
        }
    }

    private static void HideOtherApplications()
    {
        if (OperatingSystem.IsMacOS()) MacWindowLevel.HideOtherApplications();
    }

    private static void ShowAllApplications()
    {
        if (OperatingSystem.IsMacOS()) MacWindowLevel.ShowAllApplications();
    }

    private static void ShowAbout() => ShowSettings("About");

    private static void CloseWindow(Window window)
    {
        if (window is MainWindow main)
        {
            main.Hide();
            SyncActivationPolicySoon();
        }
        else
        {
            window.Close();
        }
    }

    private static void MinimizeWindow(Window window)
    {
        if (window.WindowState != WindowState.Minimized)
        {
            window.WindowState = WindowState.Minimized;
        }
    }

    private static void ToggleZoom(Window window)
    {
        if (!window.CanResize) return;
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;
    }

    private static void BringAllWindowsToFront()
    {
        if (OperatingSystem.IsMacOS())
        {
            SetRegularApplication(true);
            MacWindowLevel.ActivateApplication();
            MacWindowLevel.BringAllWindowsToFront();
            return;
        }

        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        foreach (var window in desktop.Windows.Where(window => window.IsVisible))
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }
    }

    public static void RefreshFromMenu()
    {
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow main })
        {
            _ = main.RefreshFromMenuAsync();
        }
    }

    /// <summary>
    /// 有可见窗口（主窗口 / 设置窗口）时切普通应用——只有普通应用聚焦时 macOS 才把
    /// 菜单栏交给它；全部收起来后回到 accessory，只剩菜单栏图标，不占 Dock、不进 Cmd+Tab。
    /// 状态没变时直接跳过，重复设置会让菜单栏和 Dock 重新合成、看着像闪。
    /// </summary>
    public static void SyncActivationPolicy()
    {
        if (!OperatingSystem.IsMacOS() ||
            Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        var visible = desktop.MainWindow is { IsVisible: true } || _settingsWindow is { IsVisible: true } ||
                      _trayMenu is { IsVisible: true } ||
                      desktop.Windows.OfType<HistoryWindow>().Any(window => window.IsVisible);
        SetRegularApplication(visible);
    }

    /// <summary>
    /// 窗口显示/隐藏之后调用：延后一拍，等窗口真的收拾完再切身份，免得切换动作被
    /// 窗口的显示流程覆盖，或者反过来把窗口重新摆一次。
    /// </summary>
    public static void SyncActivationPolicySoon()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        Dispatcher.UIThread.Post(SyncActivationPolicy, DispatcherPriority.Background);
    }

    private static void SetRegularApplication(bool regular)
    {
        if (RegularApplied == regular)
        {
            return;
        }

        RegularApplied = regular;
        MacWindowLevel.SetRegularApplication(regular);
    }

    private static bool? RegularApplied { get; set; }

    internal static void ExitApp()
    {
        IsExiting = true;
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    private static bool IsAppUri(string argument) =>
        argument.StartsWith("koidial:", StringComparison.OrdinalIgnoreCase) ||
        argument.StartsWith("buoy:", StringComparison.OrdinalIgnoreCase);

    private static void HandleUri(string? uri)
    {
        if (uri is not null && uri.Contains("settings", StringComparison.OrdinalIgnoreCase))
        {
            ShowSettings(uri.Contains("device", StringComparison.OrdinalIgnoreCase) ? "Device" : null);
            return;
        }

        if (uri is not null && uri.Contains("history", StringComparison.OrdinalIgnoreCase))
        {
            ShowMain();
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopHistory
                && desktopHistory.MainWindow is MainWindow historyWindow)
            {
                historyWindow.ShowHistoryWindow();
            }

            return;
        }

        var quota = uri is not null && uri.Contains("quota", StringComparison.OrdinalIgnoreCase);
        ShowMain();
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is MainWindow window)
        {
            if (quota) window.ShowPage("Quota");
            if (uri?.Contains("from=widget", StringComparison.OrdinalIgnoreCase) == true)
            {
                _ = window.RefreshFromWidgetAsync();
            }
        }
    }

    /// <summary>从共享文件夹删掉一台旧设备的全部快照；不影响本机数据，也不能删除本机自己的记录。</summary>
    public static async Task<int> ForgetUsageSyncDeviceAsync(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId == LocalDeviceId) return 0;

        var deleted = 0;
        await UsageSyncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var settings = Settings;
            if (!settings.HasUsageSync) return 0;
            var folder = settings.NormalizedUsageSyncFolder;
            deleted = await Task.Run(() => GetSyncFolder(folder).DeleteDevice(deviceId)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.WriteLine($"KoiDial usage sync forget failed: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            UsageSyncGate.Release();
        }

        await RefreshUsageSyncStateAsync().ConfigureAwait(false);
        RefreshWidgetSnapshot();
        return deleted;
    }

    public static void UpdateTrayTip(string text)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsTrayIcon.UpdateTip(text);
        }
    }

    public static void ShowMain()
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        // 从轻量模式打开主窗口会退出轻量模式；下次普通启动也会恢复成完整窗口。
        if (Settings.LightweightMode)
        {
            Settings = Settings with { LightweightMode = false };
            SettingsStore.Save(Settings);
            _trayMenu?.SyncModeSwitches();
            SyncSettingsWindow();
        }

        var window = desktop.MainWindow ?? new MainWindow();
        var showNow = !window.IsVisible;
        desktop.MainWindow = window;
        if (window is MainWindow main && showNow)
        {
            // 隐藏后重新显示时回到「现在」；已经在前台时只激活窗口，不改当前页签。
            main.ShowPage("Now");
        }

        // 先切回普通应用再显示窗口：菜单栏在窗口出现的那一刻就已经是 KoiDial 的，
        // 也避免先出窗口后切身份被 macOS 重新摆放一次。
        SetRegularApplication(true);
        // 窗口在别的 Space 上时跟到当前 Space，而不是把用户切回去。
        MacWindowLevel.SetFollowsActiveSpace(window);
        window.Show();
        window.WindowState = WindowState.Normal;
        if (window is MainWindow mainWindow)
        {
            mainWindow.RefreshWindowPlacement();
        }
        // Show 之后 Avalonia 可能重设过 collectionBehavior，再设一次，保证激活时
        // 窗口是"移动到当前 Space"而不是"切到它所在的 Space"。
        MacWindowLevel.SetFollowsActiveSpace(window);
        // 只 makeKeyAndOrderFront 的话窗口虽然到了最前，应用本身没被激活，
        // 菜单栏还挂在上一个应用名下——所以要显式激活一次。
        MacWindowLevel.ActivateApplication();
        window.Activate();
        SyncActivationPolicy();
    }

    private static SettingsWindow? _settingsWindow;

    /// <summary>主窗口从双击/拖动改了状态后，让已经打开的设置页跟着更新选项。</summary>
    public static void SyncSettingsWindow() => _settingsWindow?.SyncFromSettings();

    /// <summary>
    /// 设置窗口按独立窗口显示，不阻塞主窗口；点主窗口可以把它抬到设置上面。
    /// </summary>
    public static void ShowSettings(string? tab = null)
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        if (_settingsWindow is { } existing)
        {
            if (tab is not null) existing.ShowTab(tab);
            ActivateWindow(existing);
            return;
        }

        var main = desktop.MainWindow as MainWindow;
        var sources = Settings.EnabledLiveSources;
        var window = new SettingsWindow(main);
        var openedWith = Settings;
        _settingsWindow = window;
        if (tab is not null) window.ShowTab(tab);
        window.Closed += async (_, _) =>
        {
            _settingsWindow = null;
            SyncActivationPolicySoon();
            // 只查看同步详情后返回，无需再扫描本机日志或重新联网查询配额。
            if (main is not null && (!ReferenceEquals(openedWith, Settings)
                || !sources.SequenceEqual(Settings.EnabledLiveSources)))
            {
                await main.RefreshAfterSettingsAsync();
            }
        };
        ActivateWindow(window);
    }

    /// <summary>打开或激活「用量历史」窗口；不强制显示已经隐藏的主窗口。</summary>
    public static void ShowHistory()
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        var existing = desktop.Windows.OfType<HistoryWindow>().FirstOrDefault(window => window.IsVisible);
        if (existing is not null)
        {
            ActivateWindow(existing);
            return;
        }

        var main = desktop.MainWindow as MainWindow;
        if (main is null)
        {
            ShowMain();
            main = desktop.MainWindow as MainWindow;
            if (main is null) return;
        }

        SetRegularApplication(true);
        main.ShowHistoryWindow();
        var shown = desktop.Windows.OfType<HistoryWindow>().FirstOrDefault(window => window.IsVisible);
        if (shown is not null) ActivateWindow(shown);
    }

    private static void ActivateWindow(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        SetRegularApplication(true);
        MacWindowLevel.ActivateApplication();
        if (!window.IsVisible) window.Show();
        window.Activate();
        SyncActivationPolicy();
    }

    private static TrayMenuWindow? _trayMenu;
    private static long _trayMenuClosedAt;

    /// <summary>
    /// 打开 / 收起用量浮层。Avalonia 和原生菜单栏的点击都没有可靠的「按钮」参数，
    /// 浮层失焦关闭后紧接着到来的图标单击用 300ms 内的时间窗视为同一次开关，不再重新打开。
    /// </summary>
    public static void ShowTrayMenu()
    {
        var now = Environment.TickCount64;
        if (_trayMenu is { IsVisible: true } open)
        {
            _trayMenuClosedAt = now;
            open.HideMenu();
            if (Settings.LightweightMode)
            {
                ReleaseTrayMenuWindow();
            }

            return;
        }

        if (now - _trayMenuClosedAt < 300)
        {
            return;
        }

        if (_trayMenu is null)
        {
            var menu = new TrayMenuWindow();
            menu.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_trayMenu, menu))
                {
                    return;
                }

                _trayMenu = null;
                MacTrayIcon.SetHighlighted(false);
            };
            _trayMenu = menu;
        }

        _trayMenu.OpenAtCursor();
        MacTrayIcon.SetHighlighted(true);
    }

    /// <summary>浮层因为失焦而收起；紧跟着到达的托盘单击会被当成"关闭"而不是重新打开。</summary>
    public static void NotifyTrayMenuDismissed()
    {
        _trayMenuClosedAt = Environment.TickCount64;
        MacTrayIcon.SetHighlighted(false);
        if (Settings.LightweightMode)
        {
            ReleaseTrayMenuWindow();
        }

        SyncActivationPolicySoon();
    }

    private static void ReleaseTrayMenuWindow()
    {
        var window = _trayMenu;
        _trayMenu = null;
        window?.Close();
    }

    /// <summary>
    /// 轻量模式：关闭并销毁主窗口，只留下菜单栏图标和按需创建的用量浮层。
    /// 再次关闭开关（或在浮层里打开主窗口）会重建主窗口并退出轻量模式。
    /// </summary>
    public static void SetLightweightMode(bool enabled)
    {
        if (enabled == Settings.LightweightMode)
        {
            return;
        }

        if (!enabled)
        {
            // 与 CC Switch 的开关语义一致：退出轻量模式会立即打开主窗口。
            ShowMain();
            return;
        }

        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            Settings = Settings with { LightweightMode = true };
            SettingsStore.Save(Settings);
            _trayMenu?.SyncModeSwitches();
            return;
        }

        // 轻量模式只驻留托盘：其他窗口也收起，主窗口直接销毁（不是隐藏），下次打开时重建。
        // 先收窗口再改设置，设置窗口的关闭回调才不会把这次模式切换当成普通设置变更。
        _settingsWindow?.Close();
        foreach (var history in desktop.Windows.OfType<HistoryWindow>().ToArray())
        {
            history.Close();
        }

        if (desktop.MainWindow is MainWindow main)
        {
            desktop.MainWindow = null;
            main.CloseForLightweight();
        }

        Settings = Settings with { LightweightMode = true };
        SettingsStore.Save(Settings);
        _trayMenu?.SyncModeSwitches();
        SyncActivationPolicySoon();
    }

    /// <summary>
    /// Avalonia 11.3 没有公开 template 开关，原生实现里有；反射打开后菜单栏会按深浅色自动着色。
    /// </summary>
    private static void ApplyTrayTemplate(TrayIcon tray)
    {
        try
        {
            var impl = typeof(TrayIcon)
                .GetProperty("Impl", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                ?.GetValue(tray);
            if (impl is null)
            {
                return;
            }

            var iface = impl.GetType().GetInterfaces().FirstOrDefault(item => item.Name == "ITrayIconWithIsTemplateImpl");
            iface?.GetMethod("SetIsTemplateIcon")?.Invoke(impl, new object[] { true });
        }
        catch (Exception)
        {
            // 反射失败时保留白底黑边图标，深浅菜单栏都能看见。
        }
    }

    private static void SetBrush(string key, string hex) =>
        Current!.Resources[key] = new SolidColorBrush(Color.Parse(hex));

    private static void SetBrush(string key, Color color) =>
        Current!.Resources[key] = new SolidColorBrush(color);

    public static void ApplyFont(string key)
    {
        if (Current is null)
        {
            return;
        }

        Current.Resources["AppFontFamily"] = new FontFamily(FontFamilyFor(key));
    }

    private static string FontFamilyFor(string key) => key switch
    {
        "rounded" => "SF Pro Rounded, Yuanti SC, YouYuan, PingFang SC, Microsoft YaHei UI",
        "song" => "Songti SC, STSong, SimSun, serif",
        // 思源宋体 / 思源黑体都是可变字体，字体族名写成一串会让字重匹配失效（渲染成细体），
        // 所以先挑出这台机器上真正装了的那一个，只把单个族名交给 Avalonia。
        "source-serif" => PickInstalled("Noto Serif SC", "Source Han Serif SC", "Source Han Serif CN", "Source Han Serif", "SimSun"),
        "source-sans" => PickInstalled("Noto Sans SC", "Source Han Sans SC", "Source Han Sans CN", "Source Han Sans", "Microsoft YaHei UI"),
        "kai" => "Kaiti SC, KaiTi, STKaiti, serif",
        "mono" => "SF Mono, Menlo, Consolas, monospace",
        _ => "SF Pro Text, SF Pro Display, PingFang SC, Helvetica Neue, Microsoft YaHei UI"
    };

    private static readonly Dictionary<string, string> InstalledFamilyCache = new();

    /// <summary>
    /// 按顺序取第一个本机已安装的字体族；一个都没有时退回最后一个候选。
    /// </summary>
    private static string PickInstalled(params string[] candidates)
    {
        var cacheKey = string.Join('|', candidates);
        if (InstalledFamilyCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var installed = FontManager.Current.SystemFonts
            .Select(family => family.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var picked = candidates.FirstOrDefault(installed.Contains) ?? candidates[^1];
        InstalledFamilyCache[cacheKey] = picked;
        return picked;
    }

    public static void ApplyTheme(bool dark)
    {
        if (Current is null)
        {
            return;
        }

        // 毛玻璃只在 macOS 上生效；关掉或插不进去时，所有画笔退回不透明色。
        var vibrancy = Settings.VibrancyEnabled && OperatingSystem.IsMacOS() && !VibrancyUnavailable;
        // macOS 26+ 的 Liquid Glass 更通透，原来的浅色边框 / 次级文字会被背景吃掉一档，
        // 单独把边界和灰阶文字压深一点（深色主题反向提亮）。
        var liquidGlass = vibrancy && OperatingSystem.IsMacOSVersionAtLeast(26);
        var customBackground = TryParseColor(Settings.BackgroundColor);
        var customText = TryParseColor(Settings.TextColor);
        // 自定义底色决定控件用深色还是浅色模板，避免深色底上出现浅色输入框。
        var effectiveDark = customBackground is { } background ? Luminance(background) < 0.5 : dark;
        Current.RequestedThemeVariant = effectiveDark ? ThemeVariant.Dark : ThemeVariant.Light;
        if (customBackground is null && customText is null)
        {
            ApplyDefaultTheme(effectiveDark, vibrancy, liquidGlass);
        }
        else
        {
            ApplyCustomTheme(effectiveDark, vibrancy, customBackground, customText);
        }

        ApplyPopoverBrushes(effectiveDark, vibrancy);
        ThemeApplied?.Invoke();
    }

    private static void ApplyDefaultTheme(bool dark, bool vibrancy, bool liquidGlass)
    {
        SetBrush("AppBackgroundBrush", dark ? "#1C1C1E" : "#FFFFFF");
        SetBrush("AppVibrancyBrush", !vibrancy
            ? (dark ? "#1C1C1E" : "#FFFFFF")
            : (dark ? "#59000000" : "#59FFFFFF"));
        SetBrush("AppPanelBrush", vibrancy
            ? (dark ? "#D91C1C1E" : "#D9FFFFFF")
            : (dark ? "#1C1C1E" : "#FFFFFF"));
        SetBrush("AppTextBrush", liquidGlass
            ? (dark ? "#FFFFFF" : "#111113")
            : (dark ? "#F5F5F7" : "#1D1D1F"));
        SetBrush("AppMutedBrush", liquidGlass
            ? (dark ? "#C4C4CA" : "#2F2F36")
            : (dark ? "#98989D" : "#86868B"));
        SetBrush("AppBorderBrush", liquidGlass
            ? (dark ? "#4B4B50" : "#C6C6CD")
            : (dark ? "#38383A" : "#E8E8ED"));
        SetBrush("AppAccentBrush", dark ? "#5FD08A" : "#2E9E5B");
        SetBrush("AppAccentSoftBrush", dark ? "#17301F" : "#EAF7EF");
        SetBrush("AppRedBrush", dark ? "#FF7B7B" : "#C93C3C");
        SetBrush("AppOrangeBrush", dark ? "#F0B45A" : "#C26A00");
        SetBrush("AppBlueBrush", dark ? "#6FB3E8" : "#0A6CBF");
        SetBrush("AppVioletBrush", dark ? "#C4B0F0" : "#6B4FB5");
        SetBrush("AppCyanBrush", dark ? "#6AD5EA" : "#0A7E97");
        SetBrush("AppPinkBrush", dark ? "#F2A6C8" : "#B33670");
        SetBrush("AppYellowBrush", dark ? "#E8CD6A" : "#8A6A00");
        SetBrush("AppLimeBrush", dark ? "#B7D86A" : "#5B7A16");
        SetBrush("AppIndigoBrush", dark ? "#9EA8FF" : "#3548B8");
        SetBrush("AppTealBrush", dark ? "#5EC8B0" : "#0C7566");
        SetBrush("AppBrownBrush", dark ? "#D2AE8C" : "#805731");
        SetBrush("AppSubtleBrush", liquidGlass
            ? (dark ? "#A0A0A8" : "#5A5A62")
            : (dark ? "#7C7C80" : "#A1A1A6"));
        SetBrush("AppSegmentBrush", vibrancy
            ? (liquidGlass
                ? (dark ? "#33FFFFFF" : "#26787880")
                : (dark ? "#2EFFFFFF" : "#1F787880"))
            : (dark ? "#2C2C2E" : "#F2F2F4"));
        // 分段按钮的未选中文字：压在轨道上要够清楚，所以比普通 muted 深一档。
        SetBrush("AppSegmentTextBrush", vibrancy
            ? (liquidGlass
                ? (dark ? "#D6D6DC" : "#28282F")
                : (dark ? "#B4B4BA" : "#5E5E66"))
            : (dark ? "#98989D" : "#86868B"));
        SetBrush("AppFrameBrush", liquidGlass
            ? (dark ? "#4B4B50" : "#C6C6CD")
            : (dark ? "#38383A" : "#E8E8ED"));
        SetBrush("AppGroupBrush", vibrancy
            ? (dark ? "#991C1C1E" : "#99FFFFFF")
            : (dark ? "#2C2C2E" : "#F5F5F7"));
        SetBrush("AppFieldBrush", dark ? "#2C2C2E" : "#FFFFFF");
        SetBrush("AppFieldBorderBrush", liquidGlass
            ? (dark ? "#5B5B62" : "#C0C0C8")
            : (dark ? "#48484A" : "#D8D8DE"));
        ApplyLiveBrushes(dark);
    }

    /// <summary>
    /// 自定义颜色只覆盖底色和文字，面板、分组、边框、输入框按底色明暗自动派生，
    /// 这样用户不用逐个调色，也不会出现深底配深字。
    /// </summary>
    private static void ApplyCustomTheme(bool dark, bool vibrancy, Color? customBackground, Color? customText)
    {
        var themeBackground = dark ? Color.Parse("#1C1C1E") : Colors.White;
        var themeText = dark ? Color.Parse("#F5F5F7") : Color.Parse("#1D1D1F");
        var background = customBackground ?? themeBackground;
        var text = customText ?? (customBackground is null ? themeText : ContrastText(background));
        var darkBackground = Luminance(background) < 0.5;

        var panel = customBackground is null
            ? (dark ? Color.Parse("#1C1C1E") : Colors.White)
            : Surface(background, 0.06);
        var group = customBackground is null
            ? (dark ? Color.Parse("#2C2C2E") : Color.Parse("#F5F5F7"))
            : Surface(background, 0.10);
        var border = customBackground is null
            ? (dark ? Color.Parse("#38383A") : Color.Parse("#E8E8ED"))
            : Blend(background, darkBackground ? Colors.White : Colors.Black, darkBackground ? 0.18 : 0.10);
        var field = customBackground is null
            ? (dark ? Color.Parse("#2C2C2E") : Colors.White)
            : Surface(background, 0.12);
        var fieldBorder = customBackground is null
            ? (dark ? Color.Parse("#48484A") : Color.Parse("#D8D8DE"))
            : Blend(background, darkBackground ? Colors.White : Colors.Black, darkBackground ? 0.24 : 0.15);
        var accent = dark ? Color.Parse("#5FD08A") : Color.Parse("#2E9E5B");
        var accentSoft = customBackground is null
            ? (dark ? Color.Parse("#17301F") : Color.Parse("#EAF7EF"))
            : Blend(panel, accent, 0.18);
        var segment = customBackground is null
            ? (vibrancy
                ? (dark ? Color.Parse("#2EFFFFFF") : Color.Parse("#1F787880"))
                : (dark ? Color.Parse("#2C2C2E") : Color.Parse("#F2F2F4")))
            : Surface(panel, 0.06);

        SetBrush("AppBackgroundBrush", background);
        SetBrush("AppVibrancyBrush", !vibrancy ? background : WithAlpha(background, 0x59));
        SetBrush("AppPanelBrush", vibrancy ? WithAlpha(panel, 0xD9) : panel);
        SetBrush("AppTextBrush", text);
        SetBrush("AppMutedBrush", WithAlpha(text, 0x9E));
        SetBrush("AppBorderBrush", border);
        SetBrush("AppAccentBrush", accent);
        SetBrush("AppAccentSoftBrush", accentSoft);
        SetBrush("AppRedBrush", dark ? "#FF7B7B" : "#C93C3C");
        SetBrush("AppOrangeBrush", dark ? "#F0B45A" : "#C26A00");
        SetBrush("AppBlueBrush", dark ? "#6FB3E8" : "#0A6CBF");
        SetBrush("AppVioletBrush", dark ? "#C4B0F0" : "#6B4FB5");
        SetBrush("AppCyanBrush", dark ? "#6AD5EA" : "#0A7E97");
        SetBrush("AppPinkBrush", dark ? "#F2A6C8" : "#B33670");
        SetBrush("AppYellowBrush", dark ? "#E8CD6A" : "#8A6A00");
        SetBrush("AppLimeBrush", dark ? "#B7D86A" : "#5B7A16");
        SetBrush("AppIndigoBrush", dark ? "#9EA8FF" : "#3548B8");
        SetBrush("AppTealBrush", dark ? "#5EC8B0" : "#0C7566");
        SetBrush("AppBrownBrush", dark ? "#D2AE8C" : "#805731");
        SetBrush("AppSubtleBrush", WithAlpha(text, 0x78));
        SetBrush("AppSegmentBrush", segment);
        SetBrush("AppSegmentTextBrush", WithAlpha(text, 0xB8));
        SetBrush("AppFrameBrush", border);
        SetBrush("AppGroupBrush", vibrancy ? WithAlpha(group, 0x99) : group);
        SetBrush("AppFieldBrush", field);
        SetBrush("AppFieldBorderBrush", fieldBorder);
        ApplyLiveBrushes(dark);
    }

    /// <summary>「现在」页表盘和实时曲线的专用色，浅色/深色各一套。</summary>
    private static void ApplyLiveBrushes(bool dark)
    {
        SetBrush("AppRingTrackBrush", dark ? "#2AFFFFFF" : "#1A000000");
        SetBrush("AppLiveStartBrush", dark ? "#63E5D3" : "#0E9384");
        SetBrush("AppLiveEndBrush", dark ? "#7CAFFF" : "#3B71CA");
        SetBrush("AppCoralBrush", dark ? "#FF9977" : "#C24829");
        SetBrush("AppOrchidBrush", dark ? "#E48BF2" : "#9833A1");
        SetBrush("AppCobaltBrush", dark ? "#88A6FF" : "#3657D6");
        SetBrush("AppLiveSoftBrush", dark ? "#2663E5D3" : "#190E9384");
        SetBrush("AppLiveEstimateBrush", dark ? "#A5EFE2" : "#58A99D");
    }

    /// <summary>托盘用量浮层的独立材质色：浅色下是偏冷的灰玻璃，深色下保持低对比的分层。</summary>
    private static void ApplyPopoverBrushes(bool dark, bool vibrancy)
    {
        SetBrush("AppPopoverSurfaceBrush", vibrancy
            ? (dark ? "#E6202125" : "#E6F1F2F5")
            : (dark ? "#1C1C1E" : "#F2F3F6"));
        SetBrush("AppPopoverCardBrush", dark ? "#B32C2D32" : "#B3E2E5EA");
        SetBrush("AppPopoverTrackBrush", dark ? "#802F3035" : "#FFDDE0E5");
        SetBrush("AppPopoverSelectedBrush", dark ? "#FF474950" : "#FFFFFFFF");
        SetBrush("AppPopoverHoverBrush", dark ? "#24FFFFFF" : "#16000000");
        SetBrush("AppPopoverSwitchOffBrush", dark ? "#FF585A61" : "#FFC7CBD2");
        SetBrush("AppPopoverBorderBrush", dark ? "#3DFFFFFF" : "#A6FFFFFF");
        SetBrush("AppUsageBarBrush", dark ? "#FF56CCF2" : "#FF31C1EE");
    }

    private static Color? TryParseColor(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Color.TryParse(value.Trim(), out var color) ? color : null;

    private static double Luminance(Color color) =>
        (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255d;

    /// <summary>按底色明暗往对比方向推一点，得到面板/分组/输入框的颜色。</summary>
    private static Color Surface(Color background, double amount) =>
        Blend(background, Luminance(background) < 0.5 ? Colors.White : Colors.Black, amount);

    private static Color Blend(Color from, Color to, double amount)
    {
        byte Mix(byte start, byte end) => (byte)Math.Round(start + (end - start) * amount);
        return Color.FromArgb(from.A, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color ContrastText(Color background) =>
        Luminance(background) < 0.5
            ? Color.FromRgb(0xF5, 0xF5, 0xF7)
            : Color.FromRgb(0x1D, 0x1D, 0x1F);

    /// <summary>
    /// 按当前设置给窗口垫系统材质；关掉材质时把原生视图摘掉。
    /// 插不进去就把整套画笔退回不透明，免得窗口变成一块看不清的玻璃板。
    /// </summary>
    public static void ApplyWindowVibrancy(Window window, double cornerRadius)
    {
        if (!Settings.VibrancyEnabled || !OperatingSystem.IsMacOS())
        {
            MacVibrancy.Remove(window);
            return;
        }

        // 窗口刚创建或还在屏幕外时，客户端区域可能是 0×0。等首次布局完成再换原生视图，
        // 避免 AppKit 同时处理零尺寸玻璃视图和窗口最小尺寸约束。
        if (window.ClientSize is not { Width: > 0, Height: > 0 })
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (window.IsVisible && window.ClientSize is { Width: > 0, Height: > 0 })
                    ApplyWindowVibrancy(window, cornerRadius);
            }, DispatcherPriority.Loaded);
            return;
        }

        if (MacVibrancy.Apply(window, cornerRadius, Settings.GlassInteractionEnabled) || VibrancyUnavailable)
        {
            return;
        }

        VibrancyUnavailable = true;
        ApplyTheme(Settings.UseDarkTheme);
    }

    /// <summary>原生材质不可用（拿不到原生窗口等），本次运行一律用纯色。</summary>
    private static bool VibrancyUnavailable { get; set; }
}
