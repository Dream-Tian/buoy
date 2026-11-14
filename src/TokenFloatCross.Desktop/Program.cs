using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Threading;

namespace Buoy;

internal static class Program
{
    // 托盘图标被系统收进溢出区时，用户会反复点桌面图标；没有单实例保护就会叠出
    // 好几个进程，各自刷一遍数据、各占一份内存。第二次启动改为把已有窗口叫出来。
    private const string InstanceMutexName = @"Local\Buoy.SingleInstance";
    private const string ShowEventName = @"Local\Buoy.ShowWindow";

    [STAThread]
    public static void Main(string[] args)
    {
        // 命名互斥体和命名事件只有 Windows 有跨进程语义，macOS 走原来的路径。
        if (!OperatingSystem.IsWindows())
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return;
        }

        using var mutex = new Mutex(true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            SignalExistingInstance();
            return;
        }

        InstallCrashLog();
        ListenForShowRequests();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// 托盘常驻的应用没有控制台，未处理异常一来进程就没了，界面上只表现为「窗口自己消失」。
    /// 这里把异常写到 %LOCALAPPDATA%\Buoy\crash.log。
    /// </summary>
    private static void InstallCrashLog()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrash("AppDomain", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrash("Task", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>
    /// UI 线程的处理器必须等平台初始化之后再挂：太早访问 Dispatcher.UIThread 会把
    /// 平台无关的占位实现固定下来，随后 MainLoop 直接抛 PlatformNotSupportedException。
    /// </summary>
    private static void InstallUiCrashLog()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            WriteCrash("UI", e.Exception);
            // 一次绘制或保存失败不值得让整个托盘应用退出。
            e.Handled = true;
        };
    }

    private static void WriteCrash(string source, Exception? exception)
    {
        Trace.WriteLine($"Buoy crash ({source}): {exception}");
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Buoy");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "crash.log");
            var info = new FileInfo(file);
            if (info.Exists && info.Length > 256 * 1024)
            {
                File.Delete(file);
            }

            File.AppendAllText(
                file,
                $"{DateTimeOffset.Now:O} [{source}] {exception}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 连日志都写不进去就算了，别在异常处理里再抛一次。
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SignalExistingInstance()
    {
        try
        {
            using var show = EventWaitHandle.OpenExisting(ShowEventName);
            show.Set();
        }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            // 前一个实例正在退出，事件还没建起来；这次就不打扰它了。
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ListenForShowRequests()
    {
        // 句柄要活到进程结束，不能放在 using 里：方法一返回就被释放了。
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var thread = new Thread(() =>
        {
            while (true)
            {
                show.WaitOne();
                Dispatcher.UIThread.Post(App.ShowMain);
            }
        })
        {
            IsBackground = true,
            Name = "Buoy show-request listener"
        };
        thread.Start();
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            // 窗口只有 560×392，默认那套 GPU 纹理缓存上限对这个尺寸太奢侈了。
            // 卡住以后 Skia 会自己回收旧的图集，不至于把几百 MB 显存/内存一直攥着。
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 64L * 1024 * 1024 })
            .LogToTrace()
            // 平台初始化完成后再挂 UI 线程的异常处理器，见 InstallUiCrashLog。
            .AfterSetup(_ => InstallUiCrashLog());

        if (OperatingSystem.IsMacOS())
        {
            // 平时只驻留菜单栏：没有 Dock 图标，也不进 Cmd+Tab。
            // 有窗口要显示时由 App.SyncActivationPolicy 临时切回普通应用（菜单栏才会
            // 出现「Buoy」「窗口」和 ⌘ 快捷键），窗口全部收起后再回到菜单栏常驻。
            builder = builder.With(new MacOSPlatformOptions
            {
                ShowInDock = false,
                // 关掉 Avalonia 自带的 About/Hide/Quit，应用菜单由 App.BuildAppMenu 提供，
                // 否则菜单栏里会出现两个同名菜单。
                DisableDefaultApplicationMenuItems = true
            });
        }

        return builder;
    }
}
