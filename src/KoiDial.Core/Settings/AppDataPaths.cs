namespace KoiDial.Settings;

/// <summary>
/// 一台设备只使用一个目录。原地沿用 Buoy 的整个数据目录，避免在两个目录间拆分
/// SQLite（含 WAL）、每日汇总、设备 ID 和同步设置，也不阻止用户退回旧版。
/// </summary>
public static class AppDataPaths
{
    public static string Current { get; } =
        Resolve(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    public static string Resolve(string localApplicationData)
    {
        var current = Path.Combine(localApplicationData, "KoiDial");
        var legacy = Path.Combine(localApplicationData, "Buoy");
        return !HasProfile(current) && HasProfile(legacy) ? legacy : current;
    }

    // 空文件夹或单独一份崩溃日志不能遮住已有数据。
    private static bool HasProfile(string folder) =>
        File.Exists(Path.Combine(folder, "app-settings.json")) ||
        File.Exists(Path.Combine(folder, "device-id.txt")) ||
        File.Exists(Path.Combine(folder, "usage-history.sqlite3")) ||
        File.Exists(Path.Combine(folder, "usage-history.json"));
}
