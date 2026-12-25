using System.Diagnostics;
using System.Text.RegularExpressions;

namespace KoiDial.Platform.MacOS;

/// <summary>
/// macOS 桌面小组件靠 LaunchServices 把 WidgetKit 扩展和主程序绑在一起。应用被原地更新后，
/// 旧构建副本的登记记录、以及还映射着旧扩展文件的 KoiDialWidget 进程，都会让 chronod 拒绝
/// 新时间线（日志里是 “Bundle version did not match; LaunchServices DB may need to be rebuilt”），
/// 小组件于是停在旧快照，或者像 ChatGPT 配额这样是空白。
///
/// 启动后在后台清掉指向旧副本的登记，重新登记当前 .app 与扩展；如果确实修过东西，再重启
/// chronod 让它丢掉旧解析并刷新两个小组件。只在 /Applications 或 ~/Applications 里的安装副本
/// 上执行，从构建目录直接启动的调试版本不能反向把用户安装的副本注销掉。
/// </summary>
internal static class MacWidgetRegistration
{
    private const string AppBundleId = "app.buoy.desktop";
    private const string WidgetBundleId = "app.buoy.desktop.widget";
    private const string LsRegister =
        "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister";

    private static readonly Regex PathSuffix = new(@" \(0x[0-9a-fA-F]+\)$", RegexOptions.Compiled);
    private static int _started;

    public static void RepairInBackground()
    {
        if (!OperatingSystem.IsMacOS()) return;
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _ = Task.Run(RepairOnce);
    }

    private static void RepairOnce()
    {
        try
        {
            var app = FindAppBundle();
            if (app is null || !IsInstalledBundle(app, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            {
                return;
            }

            var appex = Path.Combine(app, "Contents", "PlugIns", "KoiDialWidget.appex");
            if (!Directory.Exists(appex)) return;

            var stale = FindStaleRegistrations(DumpBundleRegistrations(), app, appex);
            var changed = stale.Count > 0;
            foreach (var path in stale)
            {
                Run(LsRegister, "-u", path);
            }

            if (KillStaleWidgetProcesses(appex))
            {
                changed = true;
            }

            Run(LsRegister, "-f", app);
            Run("/usr/bin/pluginkit", "-a", appex);

            if (!changed) return;

            // chronod 还缓存着旧的扩展解析：重启它，下一次 reload 才会落到新扩展进程上。
            Run("/usr/bin/killall", "chronod");
            Thread.Sleep(1500);
            MacWidgetSnapshotPublisher.ReloadNow(WidgetKind.Usage);
            MacWidgetSnapshotPublisher.ReloadNow(WidgetKind.Quota);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Trace.WriteLine($"KoiDial widget registration repair failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    internal static string? FindAppBundle()
    {
        var directory = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (directory.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(directory, "Contents", "Info.plist")))
            {
                return Path.GetFullPath(directory).TrimEnd('/');
            }

            directory = Path.GetDirectoryName(Path.GetFullPath(directory));
        }

        return null;
    }

    internal static bool IsInstalledBundle(string app, string home)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(app).TrimEnd('/'));
        if (folder is null) return false;
        var applications = Path.GetFullPath("/Applications").TrimEnd('/');
        var userApplications = Path.Combine(home, "Applications");
        return string.Equals(folder, applications, StringComparison.Ordinal)
            || string.Equals(folder, Path.GetFullPath(userApplications).TrimEnd('/'), StringComparison.Ordinal);
    }

    /// <summary>
    /// 从 `lsregister -dump Bundle` 里找出同一个 bundle id 的其它登记：已经不存在的
    /// 幽灵记录，和不在 Applications 目录里的构建副本。当前安装副本不删。
    /// </summary>
    internal static List<string> FindStaleRegistrations(string dump, string app, string appex, string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var keep = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFullPath(app).TrimEnd('/'),
            Path.GetFullPath(appex).TrimEnd('/')
        };
        var result = new List<string>();
        string? path = null;
        foreach (var line in dump.Split('\n'))
        {
            if (line.StartsWith("path:", StringComparison.Ordinal))
            {
                path = PathSuffix.Replace(line[5..].Trim(), string.Empty);
                continue;
            }

            if (!line.StartsWith("identifier:", StringComparison.Ordinal)) continue;
            var id = line[11..].Trim();
            if (path is not null && (id == AppBundleId || id == WidgetBundleId))
            {
                var full = Path.GetFullPath(path).TrimEnd('/');
                if (!keep.Contains(full) && ShouldUnregister(full, home) && !result.Contains(full))
                {
                    result.Add(full);
                }
            }

            path = null;
        }

        return result;
    }

    private static bool ShouldUnregister(string path, string home)
    {
        if (!Directory.Exists(path) && !File.Exists(path)) return true;
        // 另一个用户的已安装副本（比如 ~/Applications 里还有一份）：不互相注销。
        var folder = Path.GetDirectoryName(path);
        var applications = Path.GetFullPath("/Applications").TrimEnd('/');
        var userApplications = Path.GetFullPath(Path.Combine(home, "Applications")).TrimEnd('/');
        if (folder is null) return true;
        var separator = Path.DirectorySeparatorChar;
        return !string.Equals(folder, applications, StringComparison.Ordinal)
            && !string.Equals(folder, userApplications, StringComparison.Ordinal)
            && !folder.StartsWith(applications + separator, StringComparison.Ordinal)
            && !folder.StartsWith(userApplications + separator, StringComparison.Ordinal);
    }

    /// <summary>扩展可执行文件比正在跑的小组件进程新，说明这个进程还是更新前的旧版本，结束它。</summary>
    internal static bool KillStaleWidgetProcesses(string appex)
    {
        var binary = Path.Combine(appex, "Contents", "MacOS", "KoiDialWidget");
        DateTime builtAt;
        try
        {
            builtAt = File.GetLastWriteTimeUtc(binary);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var killed = false;
        foreach (var process in Process.GetProcessesByName("KoiDialWidget"))
        {
            try
            {
                if (!string.Equals(process.MainModule?.FileName, binary, StringComparison.Ordinal)) continue;
                if (process.StartTime.ToUniversalTime() >= builtAt) continue;
                process.Kill();
                killed = true;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception
                or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                // 进程刚好退出，或拿不到模块路径；跳过。
            }
            finally
            {
                process.Dispose();
            }
        }

        return killed;
    }

    private static string DumpBundleRegistrations()
    {
        var start = new ProcessStartInfo(LsRegister)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-dump");
        start.ArgumentList.Add("Bundle");
        using var process = Process.Start(start);
        if (process is null) return string.Empty;
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private static void Run(string fileName, params string[] arguments)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
        if (process is null) return;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
    }
}
