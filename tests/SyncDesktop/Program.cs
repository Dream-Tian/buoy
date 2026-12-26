using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KoiDial;
using KoiDial.History;
using KoiDial.Settings;

internal static class Program
{
    private static void Main()
    {
        // 必须在首次访问 App 的静态字段前验证隔离。macOS 的 /private/var 和 /var 可能指向同一处。
        var home = Directory.GetCurrentDirectory();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var path in new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), local,
                     Path.GetDirectoryName(AppDataPaths.Current)! })
        {
            var marker = Path.Combine(path, ".koidial-test-home");
            Check(!OperatingSystem.IsWindows() && File.Exists(marker) && File.ReadAllText(marker) == home,
                "需要隔离的用户目录，请通过 scripts/check-sync-ui.sh 运行。");
        }
        Run(home);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string home)
    {
        AppBuilder.Configure<App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        var folder = Directory.CreateDirectory(Path.Combine(home, "devices-test")).FullName;
        var remoteId = Guid.NewGuid().ToString("N");
        var day = DateOnly.FromDateTime(DateTime.Today);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var local = new DailyUsageRow(DailyUsageTime.FormatDay(day), "claude", "model-a", 1, 80, 0, 0, 20, 0, 20, 1000, 1, 0);
        var remote = local with { Model = "model-b", SourceId = "codex", InputTokens = 180 };
        var yesterday = remote with { Day = DailyUsageTime.FormatDay(day.AddDays(-1)), OutputTokens = 42 };
        var snapshot = new DailyUsageSnapshot(1, now, 0, [local], []);
        new DailyUsageStore(App.UsageHistory.StorePath).Save(snapshot);
        App.Settings = new CrossAppSettings(AutoUpdateCheck: false, VibrancyEnabled: false, UsageSyncEnabled: true,
            UsageSyncFolder: folder, DeviceName: "MacBook", CodexLiveEnabled: false, ChatGptQuotaEnabled: false);
        App.ApplyTheme(false);
        var other = new UsageSyncFolder(folder);
        void Publish(long time) => other.PublishAndRead(remoteId, "Windows", [remote, yesterday], 0, time, forceWrite: true);
        Publish(now);
        var state = App.RefreshUsageSyncStateAsync(snapshot).GetAwaiter().GetResult();
        Check(state.Succeeded && state.Devices.Count == 2, "两台设备");
        var main = new MainWindow();
        main.ApplyUpdatedHistory(snapshot, false);
        var settings = new SettingsWindow(main);
        settings.ShowTab("Filter");
        Check(main.ModelsForToday().Count == 2, "远端独有模型");
        Check(Text(main, "MiniTokensText") == "300", "未筛选");
        Click(settings, "SelectAllModelsButton");
        Check(Text(main, "MiniTokensText") == "300", "全选");
        var boxes = Find<StackPanel>(settings, "FilterModelList").Children.OfType<Grid>()
            .SelectMany(row => row.Children.OfType<CheckBox>()).ToArray();
        var a = boxes.Single(box => box.Tag!.ToString()!.EndsWith("model-a", StringComparison.Ordinal));
        a.IsChecked = false;
        a.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(Text(main, "MiniTokensText") == "200" && Text(main, "NowTodayInputText") == "260", "仅远端模型");
        Capture(main, "main", 560, 360);
        Capture(settings, "filter", 460, 480);
        Click(settings, "ClearModelsButton");
        Check(Text(main, "MiniTokensText") == "300", "清空");
        Console.WriteLine("全部设备、模型全选、远端单选和清空通过");

        var history = new HistoryWindow();
        history.Show();
        WaitFor(() => Find<Button>(history, "RefreshHistoryButton").IsEnabled);
        state = App.UsageSyncState!;
        Check(Text(history, "OutputValueText") == "82", "默认 7 天");
        Directory.Move(folder, folder + ".offline");
        Click(history, "RangeTodayButton");
        Check(Text(history, "OutputValueText") == "40", "今天");
        Select(history, "SourceBox", "codex");
        Check(Text(history, "OutputValueText") == "20", "来源");
        Check(Text(history, "ProviderTableCountText") == "1" && Text(history, "ModelTableCountText") == "1",
            "供应商和模型明细表跟随来源筛选");
        Select(history, "DeviceBox", remoteId);
        Click(history, "RangeYesterdayButton");
        Check(Text(history, "OutputValueText") == "42", "昨天");
        Select(history, "SourceBox", "all");
        Select(history, "DeviceBox", UsageSyncRows.AllDevices);
        Click(history, "Range7Button");
        Check(ReferenceEquals(state, App.UsageSyncState) && Find<Button>(history, "RefreshHistoryButton").IsEnabled,
            "切换日期、来源和设备不触发同步");
        SaveFrame(history, "history");
        Click(history, "RefreshHistoryButton");
        Click(history, "RangeTodayButton");
        WaitFor(() => Find<Button>(history, "RefreshHistoryButton").IsEnabled);
        Check(App.UsageSyncState is { Succeeded: false } && Text(history, "OutputValueText") == "20",
            "手动刷新重新检查离线目录，保留最新选择");
        main.RefreshSyncedUsage();
        Check(Text(main, "MiniTokensText") == "100" && Find<TextBlock>(main, "MiniSyncWarning").IsVisible, "离线回退");
        Capture(main, "offline", 560, 360);
        Find<Control>(main, "FullScale").IsVisible = false;
        Find<Border>(main, "MiniShell").IsVisible = true;
        Capture(main, "mini-offline", 180, 54);
        Find<Border>(main, "MiniShell").IsVisible = false;
        Find<Control>(main, "FullScale").IsVisible = true;
        settings.ShowTab("Device");
        WaitFor(() => Find<Button>(settings, "SyncNowButton").IsEnabled);
        Check(Text(settings, "SyncStatusText").Contains("同步失败") && Text(settings, "SyncAdviceText").Contains("共享文件夹"),
            "目录离线时提供恢复建议");
        Capture(settings, "unavailable", 460, 480);
        Console.WriteLine("日期、来源和设备复用同一批记录，手动刷新与离线回退通过");

        Directory.Move(folder + ".offline", folder);
        var partial = Path.Combine(other.DevicesPath, "partial.json");
        File.WriteAllText(partial, "{");
        Click(settings, "SyncNowButton");
        WaitFor(() => Find<Button>(settings, "SyncNowButton").IsEnabled);
        Check(Text(settings, "SyncStatusText").Contains("部分同步"), "跳过未下载完成的文件");
        Check(Text(settings, "SyncProblemText").Contains("partial.json"), "显示异常文件");
        Check(Text(settings, "SyncDetailText").Contains("上次完整同步"), "保留完整同步时间");
        main.RefreshSyncedUsage();
        Check(Text(main, "MiniTokensText") == "300", "可读设备仍参与统计");
        Capture(settings, "partial", 460, 480);
        File.Delete(partial);
        Publish(now - 25 * 3_600_000L);
        Find<TextBox>(settings, "DeviceNameBox").Text = "未保存的名称";
        void Recheck()
        {
            Click(settings, "SyncNowButton");
            WaitFor(() => Find<Button>(settings, "SyncNowButton").IsEnabled);
            main.RefreshSyncedUsage();
        }
        Recheck();
        Check(Text(settings, "SyncStatusText").Contains("待核对") && Text(main, "MiniTokensText") == "300", "较早快照");
        Check(Find<TextBox>(settings, "DeviceNameBox").Text == "未保存的名称", "刷新保留正在输入的名称");
        Capture(settings, "older", 460, 480);
        Find<TextBox>(settings, "DeviceNameBox").Text = App.LocalDeviceName;
        Publish(now);
        Recheck();
        Check(Text(settings, "SyncStatusText") == "已同步" && !Text(settings, "SyncStatusText").Contains("台")
            && !Find<TextBlock>(main, "MiniSyncWarning").IsVisible,
            "恢复后清除旧警告");
        Capture(settings, "devices", 460, 480);
        App.ApplyTheme(true);
        other.PublishAndRead(remoteId, new string('测', 48), [remote], 0, now, forceWrite: true);
        Recheck();
        Capture(settings, "devices-dark", 460, 480);
        Capture(main, "main-dark", 560, 360);
        App.Settings = App.Settings with { UsageSyncFolder = Directory.CreateDirectory(Path.Combine(home, "other")).FullName };
        Recheck();
        Check(Text(main, "MiniTokensText") == "100" && Text(settings, "SyncStatusText") == "仅本机", "更换文件夹");
        App.Settings = App.Settings with { UsageSyncEnabled = false };
        App.RefreshUsageSyncStateAsync().GetAwaiter().GetResult();
        main.RefreshSyncedUsage();
        Check(!Find<Button>(main, "DeviceStatusButton").IsVisible, "关闭同步后隐藏状态入口");
        Console.WriteLine("部分可读、快照较早、恢复与重试通过");
        history.Close();
        App.HistoryReader.Dispose();
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name) ?? throw new Exception(name);

    private static string Text(Window window, string name) => Find<TextBlock>(window, name).Text ?? "";

    private static void Click(Window window, string name) =>
        Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Select(Window window, string name, string id)
    {
        var box = Find<ComboBox>(window, name);
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, id));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void WaitFor(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            Dispatcher.UIThread.RunJobs();
            if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("界面刷新超时");
            Thread.Sleep(1);
        }
    }

    private static void SaveFrame(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        using var frame = window.CaptureRenderedFrame() ?? throw new Exception($"未渲染窗口 {name}");
        frame.Save(name + ".png");
    }

    // 只显示内容，避免触发主程序 Opened 中的定时读取、更新检查和平台集成。
    private static void Capture(Window owner, string name, int width, int height)
    {
        var content = owner.Content;
        owner.Content = null;
        var host = new Window { Width = width, Height = height, Content = content, FontFamily = owner.FontFamily };
        host.Show();
        SaveFrame(host, name);
        host.Content = null;
        host.Close();
        owner.Content = content;
    }
}
