using System.Text;
using Microsoft.Win32;

namespace KoiDial;

/// <summary>
/// 把当前程序登记为登录后启动。Windows 写当前用户的 Run 项，macOS 写用户的 LaunchAgent。
/// </summary>
public static class StartupLaunch
{
    private const string WindowsValueName = "KoiDial";
    private const string LegacyWindowsValueName = "Buoy";
    // 保留已有的 LaunchAgent label，只切换程序路径。
    private const string MacLabel = "app.buoy.desktop";

    /// <summary>仅迁移系统中仍存在的旧启动项，不根据过期的配置重新启用它。</summary>
    internal static void MigrateLegacyEntry()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable)) return;
        try
        {
            if (OperatingSystem.IsWindows() &&
                Path.GetFileName(executable).Equals("KoiDial.exe", StringComparison.OrdinalIgnoreCase))
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                var legacy = (key?.GetValue(LegacyWindowsValueName) as string)?.Trim().Trim('"');
                if (key is null || !string.Equals(Path.GetFileName(legacy), "Buoy.exe", StringComparison.OrdinalIgnoreCase)) return;
                if (key.GetValue(WindowsValueName) is null)
                {
                    key.SetValue(WindowsValueName, $"\"{executable}\"");
                }
                key.DeleteValue(LegacyWindowsValueName, false);
            }
            else if (OperatingSystem.IsMacOS() &&
                     executable.EndsWith(".app/Contents/MacOS/KoiDial", StringComparison.Ordinal) &&
                     !executable.StartsWith("/Volumes/", StringComparison.Ordinal) &&
                     !executable.Contains("/AppTranslocation/", StringComparison.Ordinal))
            {
                var plist = MacPlistPath();
                if (!File.Exists(plist)) return;
                var xml = File.ReadAllText(plist);
                if (xml.Contains(".app/Contents/MacOS/Buoy</string>", StringComparison.Ordinal) ||
                    (xml.Contains("/Buoy.app/Contents/MacOS/KoiDial</string>", StringComparison.Ordinal) &&
                     !xml.Contains(EscapeXml(executable), StringComparison.Ordinal)))
                {
                    SetMac(true);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Trace.WriteLine($"KoiDial startup migration failed: {error.Message}");
        }
    }

    public static bool IsEnabled()
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return IsWindowsEnabled();
        }

        if (OperatingSystem.IsMacOS())
        {
            var plist = MacPlistPath();
            return File.Exists(plist) && File.ReadAllText(plist).Contains(EscapeXml(executablePath), StringComparison.Ordinal);
        }

        return false;
    }

    public static void SetEnabled(bool enabled)
    {
        if (OperatingSystem.IsWindows())
        {
            SetWindows(enabled);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            SetMac(enabled);
            return;
        }

        throw new PlatformNotSupportedException("当前系统不能登记登录启动项。");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsWindowsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        var command = key?.GetValue(WindowsValueName) as string;
        var executablePath = Environment.ProcessPath;
        return string.Equals(command?.Trim().Trim('"'), executablePath, StringComparison.OrdinalIgnoreCase);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)
            ?? throw new InvalidOperationException("无法打开登录启动项。");
        if (!enabled)
        {
            key.DeleteValue(WindowsValueName, false);
            return;
        }

        var executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径。");
        key.SetValue(WindowsValueName, $"\"{executablePath}\"");
    }

    private static void SetMac(bool enabled)
    {
        var plist = MacPlistPath();
        if (!enabled)
        {
            if (File.Exists(plist))
            {
                File.Delete(plist);
            }

            return;
        }

        var executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径。");
        Directory.CreateDirectory(Path.GetDirectoryName(plist)!);
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>Label</key><string>{MacLabel}</string>
              <key>ProgramArguments</key><array><string>{EscapeXml(executablePath)}</string></array>
              <key>RunAtLoad</key><true/>
            </dict></plist>
            """;
        var temporary = plist + ".tmp";
        File.WriteAllText(temporary, xml, Encoding.UTF8);
        File.Move(temporary, plist, overwrite: true);
    }

    private static string MacPlistPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library",
        "LaunchAgents",
        $"{MacLabel}.plist");

    private static string EscapeXml(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);
}
