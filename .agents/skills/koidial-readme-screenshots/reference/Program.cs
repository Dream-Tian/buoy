using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using KoiDial;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Platform;
using KoiDial.QuotaEstimate;
using KoiDial.Settings;

internal static class Program
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static string _outDir = "";

    private static void Main(string[] args)
    {
        _outDir = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Environment.CurrentDirectory, "out");
        var demoPath = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(Environment.CurrentDirectory, "demo-usage.json");
        Directory.CreateDirectory(_outDir);

        AppBuilder.Configure<App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        var settings = new CrossAppSettings(
            UseDarkTheme: false,
            AutoUpdateCheck: false,
            VibrancyEnabled: false,
            ChatGptQuotaEnabled: false,
            CodexLiveEnabled: true,
            DshLiveEnabled: true,
            DetectedLiveSources: ["codex", "dsh", "claude"]);
        App.Settings = settings;
        App.ApplyTheme(false);

        var snapshot = JsonSerializer.Deserialize<DailyUsageSnapshot>(File.ReadAllText(demoPath))!;
        new DailyUsageStore(App.UsageHistory.StorePath).Save(snapshot);

        CaptureMain(snapshot);
        CaptureQuota(snapshot);
        CaptureSettingsSources(snapshot);
        CaptureHistory(snapshot);
        CaptureSettingsDevices(snapshot);

        App.HistoryReader.Dispose();
        Console.WriteLine("DONE");
    }

    private static void CaptureMain(DailyUsageSnapshot snapshot)
    {
        var main = new MainWindow();
        // The constructor kicks off an async live read (empty in the isolated home).
        // Let it finish before replacing its result with the demo frame.
        WaitFor(() => typeof(MainWindow).GetField("_liveBusy", Hidden)!.GetValue(main) is false);
        var timer = (DispatcherTimer)typeof(MainWindow).GetField("_liveTimer", Hidden)!.GetValue(main)!;
        timer.Stop();
        main.ApplyUpdatedHistory(snapshot, false);

        // The live frame is normally produced by LiveSpeedEngine from real logs.
        // Build an equivalent-looking frame by hand for the screenshot only.
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var todayStart = LiveTime.LocalDayStartMs(nowMs);
        var meter = new LiveMeterFrame
        {
            OutputSpeed = 216,
            EstimatedShare = 0,
            InputTokensLastMinute = 84_400,
            OutputTokensToday = 711_200,
            InputTokensToday = 12_128_800,
            CachedInputTokensToday = 10_800_000,
            RequestsToday = 1_246,
            AverageToday = 74.4,
            GenerationAverageToday = 96.2,
            GenerationSamplesToday = 214,
            PeakToday = 284,
            PeakAtMs = todayStart + (16 * 60 + 39) * 60_000L,
            GeneratingAgents = 3,
            ToolAgents = 0,
            WaitingAgents = 0,
            BucketStartMs = nowMs,
            MeasuredOutputBuckets = DemoCurve()
        };

        var ctor = typeof(LiveSpeedFrame).GetConstructors(Hidden)
            .Single(c => c.GetParameters().Length == 4);
        var frame = (LiveSpeedFrame)ctor.Invoke([meter, nowMs, todayStart, Array.Empty<LiveSourceFrame>()]);
        typeof(MainWindow).GetField("_liveFrame", Hidden)!.SetValue(main, frame);
        typeof(MainWindow).GetField("_liveRead", Hidden)!.SetValue(main, null);
        typeof(MainWindow).GetMethod("RenderNow", Hidden)!.Invoke(main, null);

        var png = Path.Combine(_outDir, "main.png");
        Capture(main, png, 560, 360, 2);
        Console.WriteLine($"wrote {png}");
    }

    private static void CaptureHistory(DailyUsageSnapshot snapshot)
    {
        var history = new HistoryWindow();
        history.Show();
        WaitFor(() => history.FindControl<Button>("RefreshHistoryButton") is { IsEnabled: true }
                      && history.FindControl<TextBlock>("OutputValueText")?.Text is not ("--" or null));
        Dispatcher.UIThread.RunJobs();

        // Peaks are read from raw responses inside LoadAsync; feed the same
        // reader synthetic responses so the screenshot can show that column.
        typeof(HistoryWindow).GetField("_localPeakResponses", Hidden)!
            .SetValue(history, DemoPeakResponses(DateOnly.FromDateTime(DateTime.Today)));
        typeof(HistoryWindow).GetMethod("UpdateReport", Hidden)!.Invoke(history, null);
        Dispatcher.UIThread.RunJobs();

        var chartHeight = (double)typeof(HistoryWindow).GetField("_chartHeight", Hidden)!.GetValue(history)!;
        Console.WriteLine($"  chart height: {chartHeight:0.##}");

        var png = Path.Combine(_outDir, "history.png");
        Capture(history, png, 760, 580, 2);
        Console.WriteLine($"wrote {png}");

        // Hover state on the best day, then the model dimension of the table.
        typeof(HistoryWindow).GetField("_hoveredDayIndex", Hidden)!.SetValue(history, 4);
        typeof(HistoryWindow).GetMethod("DrawChartHover", Hidden)!.Invoke(history, [4]);
        Dispatcher.UIThread.RunJobs();
        Capture(history, Path.Combine(_outDir, "history-hover.png"), 760, 580, 2);

        typeof(HistoryWindow).GetMethod("ClearChartHover", Hidden)!.Invoke(history, null);
        var modelTab = history.FindControl<Button>("ModelTableTab")!;
        modelTab.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Capture(history, Path.Combine(_outDir, "history-model.png"), 760, 580, 2);

        history.Close();
    }


    private static void CaptureQuota(DailyUsageSnapshot snapshot)
    {
        var main = new MainWindow();
        main.ApplyUpdatedHistory(snapshot, false);

        var now = DateTimeOffset.Now;
        var nowSec = now.ToUnixTimeSeconds();
        // Pick resets in the future and mimic the old sample values.
        var reset5 = new DateTimeOffset(now.Date.AddHours(now.Hour + 2), now.Offset).ToUnixTimeSeconds();
        var reset7 = new DateTimeOffset(now.Date.AddDays(2).AddHours(23).AddMinutes(50), now.Offset).ToUnixTimeSeconds();
        var primary = new ChatGptQuotaWindow(32, 5 * 3600, reset5);
        var secondary = new ChatGptQuotaWindow(83, 7 * 86400, reset7);
        var estimates = new List<QuotaWindowEstimate>
        {
            new("codex", 300, 5 * 3600, 32, reset5 * 1000, "plus", 5.12, 0, 16.0, 14.2, 18.4,
                EstimateConfidence.Medium, 6, false, 1),
            new("codex", 10080, 7 * 86400, 83, reset7 * 1000, "plus", 49.80, 0, 60.0, 54.0, 66.0,
                EstimateConfidence.Medium, 3, false, 1)
        };
        typeof(MainWindow).GetField("_chatGptQuotaEstimates", Hidden)!.SetValue(main, (IReadOnlyList<QuotaWindowEstimate>)estimates);

        var quotaList = main.FindControl<StackPanel>("QuotaList")!;
        quotaList.Children.Clear();

        quotaList.Children.Add(new TextBlock
        {
            Text = "ChatGPT · Plus", FontSize = 11,
            Foreground = (IBrush)main.FindResource("AppTextBrush")!,
            Margin = new Thickness(0, 0, 0, 2)
        });
        var addRow = typeof(MainWindow).GetMethod("AddChatGptWindowRow", Hidden)!;
        addRow.Invoke(main, ["5 小时", primary, estimates[0]]);
        addRow.Invoke(main, ["7 天", secondary, estimates[1]]);
        var note = (string)typeof(MainWindow).GetMethod("BuildQuotaEstimateNote", Hidden)!.Invoke(main, null)!;
        quotaList.Children.Add(new TextBlock
        {
            Text = note, FontSize = 10,
            Foreground = (IBrush)main.FindResource("AppMutedBrush")!,
            Margin = new Thickness(4, 7, 4, 2), TextWrapping = TextWrapping.Wrap
        });

        var zai = new ZaiStartPlanQuotaSnapshot("Z.ai", "ZCODE WEEKEND BUILD",
        [
            new ZaiStartPlanQuotaBucket("GLM-5.4", "token", 100_000_000, 42_800_000, 57_200_000,
                new DateTimeOffset(now.Date.AddDays(4).AddHours(18).AddMinutes(30), now.Offset).ToUnixTimeSeconds())
        ], nowSec - 3 * 3600);
        typeof(MainWindow).GetMethod("AddZaiStartPlanQuotaBlock", Hidden)!.Invoke(main, [zai]);

        main.FindControl<TextBlock>("QuotaPageSummary")!.Text =
            "Plus · 5 小时 已用 32% · 7 天 已用 83% · Z.ai 剩余 57.2%";
        main.FindControl<TextBlock>("QuotaStatus")!.IsVisible = false;
        main.ShowPage("Quota");

        var png = Path.Combine(_outDir, "quota.png");
        Capture(main, png, 560, 360, 2);
        Console.WriteLine($"wrote {png}");
        main.Close();
    }


    private static void CaptureSettingsSources(DailyUsageSnapshot snapshot)
    {
        var main = new MainWindow();
        main.ApplyUpdatedHistory(snapshot, false);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LiveSourceDetection[] detections =
        [
            new("codex", false, true, null, Path.Combine(home, ".codex", "sessions"), []),
            new("dsh", false, true, null, Path.Combine(home, ".dsh", "sessions"), []),
            new("claude", false, true, null, Path.Combine(home, ".claude", "projects"), []),
            new("zcode", false, true, null, Path.Combine(home, ".zcode", "cli", "db", "db.sqlite"), [])
        ];
        var allDetections = LiveSources.Catalog
            .Select(s => detections.FirstOrDefault(d => d.SourceId == s.Id)
                         ?? new LiveSourceDetection(s.Id, false, false, null, null, []))
            .ToArray();
        void SetDetection()
        {
            App.Settings = App.Settings.WithDetectedLiveSources(detections.Select(d => d.SourceId));
            typeof(CrossSettingsStore).GetProperty("LastDetection")!
                .SetValue(App.SettingsStore, allDetections);
        }

        SetDetection();
        var settings = new SettingsWindow(main);
        // The constructor re-runs detection; put the demo result back for the capture.
        SetDetection();
        typeof(SettingsWindow).GetMethod("BuildLiveSourceRows", Hidden)!.Invoke(settings, null);
        settings.ShowTab("Source");
        Dispatcher.UIThread.RunJobs();

        var png = Path.Combine(_outDir, "settings-sources.png");
        Capture(settings, png, 460, 612, 2);
        Console.WriteLine($"wrote {png}");
        settings.Close();
    }


    private static void CaptureSettingsDevices(DailyUsageSnapshot snapshot)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var syncFolder = Path.Combine(home, "sync-demo");
        Directory.CreateDirectory(syncFolder);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        App.Settings = App.Settings with
        {
            UsageSyncEnabled = true,
            UsageSyncFolder = syncFolder,
            DeviceName = "MacBook"
        };

        var remoteId = Guid.NewGuid().ToString("N");
        var folder = new UsageSyncFolder(syncFolder);
        folder.PublishAndRead(remoteId, "Windows PC", snapshot.Rows, 0, nowMs - 90_000, forceWrite: true);
        var state = App.RefreshUsageSyncStateAsync(snapshot, recheck: true).GetAwaiter().GetResult();
        Console.WriteLine($"  sync state: succeeded={state.Succeeded} devices={state.Devices.Count}");

        var main = new MainWindow();
        main.ApplyUpdatedHistory(snapshot, false);
        var settings = new SettingsWindow(main);
        settings.ShowTab("Device");
        WaitFor(() => settings.FindControl<Button>("SyncNowButton") is { IsEnabled: true });
        Dispatcher.UIThread.RunJobs();

        var png = Path.Combine(_outDir, "settings-devices.png");
        Capture(settings, png, 460, 612, 2);
        Console.WriteLine($"wrote {png}");
        settings.Close();
        main.Close();
    }

    private static double[] DemoCurve()
    {
        // 300 one-second buckets, oldest first. Only the last 120 are visible
        // at the default 2-minute range.
        var values = new double[300];
        var rng = new Random(20261226);
        for (var i = 0; i < values.Length; i++)
        {
            var t = i / (double)(values.Length - 1);
            var envelope = 92 + 50 * Math.Sin(t * 17.5) + 27 * Math.Sin(t * 41.0 + 0.8)
                           + 14 * Math.Sin(t * 93.0);
            var noise = rng.NextDouble() * 22;
            values[i] = Math.Max(0, envelope + noise - 14);
        }

        // Shape the visible tail into a readable curve ending near 216 tok/s.
        for (var i = 240; i < values.Length; i++)
        {
            var p = (i - 240) / 59.0;
            var bump = 30 + 150 * Math.Pow(Math.Max(0, Math.Sin(p * Math.PI * 1.35)), 1.7);
            values[i] = Math.Max(0, bump + 15 * Math.Sin(p * 27) + 12);
        }
        values[^1] = 216;
        return values;
    }

    private static IReadOnlyList<LiveResponse> DemoPeakResponses(DateOnly today)
    {
        // One 3 s response per model puts the provider/model 3 s peaks at:
        // codex 190, claude 150, dsh 120.
        var models = new[] { ("codex", "gpt-5.2", 190), ("codex", "gpt-5.3-codex", 170),
            ("claude", "claude-sonnet-4-5", 150), ("dsh", "deepseek-v3", 120),
            ("dsh", "deepseek-v4.1-flash-1214", 100) };
        var day = today.AddDays(-2);
        var dayMs = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8))
            .ToUnixTimeMilliseconds();
        var result = new List<LiveResponse>();
        var i = 0;
        foreach (var (source, model, speed) in models)
        {
            var end = dayMs + (10 + i) * 3_600_000L;
            result.Add(new LiveResponse($"demo-peak-{i}", source, $"demo-agent-{i}", $"demo-session-{i}", model,
                end - 3000, end, 5000, 2000, 0, speed * 3, 0, end - 3000, true));
            i++;
        }
        return result;
    }

    private static void Capture(Window owner, string path, int width, int height, double scale)
    {
        Dispatcher.UIThread.RunJobs();
        var content = owner.Content;
        owner.Content = null;

        var stage = new Border { Width = width, Height = height, Child = content as Control };
        var host = new Window
        {
            Width = width * scale,
            Height = height * scale,
            Content = new Viewbox { Child = stage, Stretch = Stretch.Fill },
            FontFamily = owner.FontFamily
        };
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
            Dispatcher.UIThread.RunJobs();
            using var frame = host.CaptureRenderedFrame() ?? throw new Exception($"未渲染窗口 {path}");
            frame.Save(path);
            Console.WriteLine($"  frame {frame.PixelSize.Width}x{frame.PixelSize.Height}");
        }
        finally
        {
            if (host.Content is Viewbox viewbox) viewbox.Child = null;
            stage.Child = null;
            host.Content = null;
            host.Close();
            owner.Content = content;
        }
    }

    private static void WaitFor(Func<bool> ready, int timeoutMs = 15_000)
    {
        var start = Environment.TickCount64;
        while (!ready())
        {
            Dispatcher.UIThread.RunJobs();
            if (Environment.TickCount64 - start > timeoutMs)
                throw new TimeoutException("界面刷新超时");
            Thread.Sleep(5);
        }
    }
}
