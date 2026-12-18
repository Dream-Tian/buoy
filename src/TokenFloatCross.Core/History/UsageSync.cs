using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Buoy.History;

/// <summary>
/// 多设备同步里一台设备的每日汇总快照。<see cref="Revision"/> 只在一台设备内部递增，
/// 用来在单设备文件重复 / 冲突时选最新的一份；跨设备不做比较。
/// 快照只带每日计数，不带原始日志、对话内容或本机文件游标。
/// </summary>
public sealed record UsageSyncSnapshot(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("device_name")] string DeviceName,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("updated_at_ms")] long UpdatedAtMs,
    [property: JsonPropertyName("timezone_offset_minutes")] int TimezoneOffsetMinutes,
    [property: JsonPropertyName("rows")] IReadOnlyList<DailyUsageRow> Rows);

/// <summary>读取共享文件夹里所有设备快照的结果。损坏或缺字段的文件会跳过并记入 Warnings。</summary>
public sealed record UsageSyncReadResult(
    IReadOnlyList<UsageSyncSnapshot> Devices,
    IReadOnlyList<string> Warnings,
    int ScannedFiles);

/// <summary>把本机快照写进共享文件夹后再读回所有设备的结果。</summary>
public sealed record UsageSyncFolderWriteResult(
    UsageSyncSnapshot Local,
    bool Wrote,
    UsageSyncReadResult Read);

/// <summary>把多个设备快照按「全部设备」或指定设备展平成普通日报行，交给现有报表聚合。</summary>
public static class UsageSyncRows
{
    public const string AllDevices = "all";

    public static IReadOnlyList<DailyUsageRow> Select(
        IReadOnlyList<UsageSyncSnapshot> devices,
        string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var filter = string.IsNullOrWhiteSpace(deviceId)
                     || string.Equals(deviceId.Trim(), AllDevices, StringComparison.OrdinalIgnoreCase)
            ? null
            : deviceId.Trim();
        return devices
            .Where(device => filter is null
                             || string.Equals(device.DeviceId, filter, StringComparison.OrdinalIgnoreCase))
            .SelectMany(device => device.Rows)
            .ToArray();
    }
}

/// <summary>本机设备身份的持久化和设备名归一化。</summary>
public static class UsageSyncIdentity
{
    public const string DeviceIdFileName = "device-id.txt";

    /// <summary>
    /// 设备 id 单独存在文件里，不跟着普通设置一起改；重装应用只要数据目录还在，设备就还是同一台。
    /// 读到损坏的文件会换一个新 id；目录不可写时本次仍返回 id，不因为同步失败挡住应用启动。
    /// </summary>
    public static string LoadOrCreateDeviceId(string dataFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataFolder);
        var folder = Path.GetFullPath(dataFolder);
        var path = Path.Combine(folder, DeviceIdFileName);

        try
        {
            if (File.Exists(path))
            {
                var stored = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (Guid.TryParse(stored, out var parsed))
                {
                    return parsed.ToString("N");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Guid.NewGuid().ToString("N");
        }

        var created = Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(folder);
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, created, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 身份文件写不进去时仍然让本次运行有一个稳定 id；不能因此影响主程序启动。
        }

        return created;
    }

    /// <summary>用户填了名字就用用户的名字，否则用机器名；最多 48 个字符。</summary>
    public static string ResolveDeviceName(string? customName)
    {
        var name = customName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            name = Environment.MachineName.Trim();
        }

        return NormalizeDeviceName(name, "我的设备");
    }

    public static string NormalizeDeviceName(string? name, string fallback = "未命名设备")
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) trimmed = fallback;
        return trimmed.Length <= 48 ? trimmed : trimmed[..48];
    }
}

/// <summary>
/// 共享文件夹布局：<c>&lt;选择的目录&gt;/devices/device-&lt;uuid&gt;.json</c>。
/// 每台设备只写自己的文件，读者枚举目录并按 device_id + revision 去重。
/// 不要求目录本身叫 BuoySync；它是用户在 iCloud / OneDrive / Syncthing 里选的任意目录。
/// </summary>
public sealed class UsageSyncFolder
{
    public const int SchemaVersion = 1;
    public const string DevicesDirectoryName = "devices";
    private const long MaxSnapshotBytes = 16L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly object _gate = new();

    public UsageSyncFolder(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        RootPath = Path.GetFullPath(rootPath);
    }

    public string RootPath { get; }

    public string DevicesPath => Path.Combine(RootPath, DevicesDirectoryName);

    /// <summary>一写一读：先把本机快照写到自己的文件，再读回所有设备。</summary>
    /// <param name="deviceId">本机 uuid；无效值会抛 <see cref="ArgumentException"/>。</param>
    /// <param name="deviceName">本机显示名。</param>
    /// <param name="rows">本机每日汇总，只应包含本机数据。</param>
    /// <param name="timezoneOffsetMinutes">本机当前 UTC 偏移，用于未来跨时区展示。</param>
    /// <param name="nowMs">快照更新时刻，Unix 毫秒。</param>
    /// <param name="forceWrite">即使内容没变也递增 revision 写一份。</param>
    public UsageSyncFolderWriteResult PublishAndRead(
        string deviceId,
        string deviceName,
        IReadOnlyList<DailyUsageRow> rows,
        int timezoneOffsetMinutes,
        long nowMs,
        bool forceWrite = false)
    {
        var normalizedId = NormalizeDeviceId(deviceId);
        var normalizedName = UsageSyncIdentity.NormalizeDeviceName(deviceName);
        var normalizedRows = NormalizeRows(rows);
        var offset = Math.Clamp(timezoneOffsetMinutes, -14 * 60, 14 * 60);

        lock (_gate)
        {
            if (!Directory.Exists(RootPath))
            {
                throw new DirectoryNotFoundException($"同步文件夹不存在：{RootPath}");
            }

            Directory.CreateDirectory(DevicesPath);
            var before = ReadLocked();
            var own = before.Devices
                .Where(snapshot => snapshot.DeviceId == normalizedId)
                .OrderByDescending(snapshot => snapshot.Revision)
                .ThenByDescending(snapshot => snapshot.UpdatedAtMs)
                .FirstOrDefault();

            var same = own is not null
                       && own.DeviceName == normalizedName
                       && own.TimezoneOffsetMinutes == offset
                       && RowsEqual(own.Rows, normalizedRows);
            if (same && !forceWrite)
            {
                return new UsageSyncFolderWriteResult(own!, false, before);
            }

            var revision = before.Devices
                .Where(snapshot => snapshot.DeviceId == normalizedId)
                .Select(snapshot => snapshot.Revision)
                .DefaultIfEmpty(0)
                .Max() + 1;
            var local = new UsageSyncSnapshot(
                SchemaVersion,
                normalizedId,
                normalizedName,
                revision,
                Math.Max(0, nowMs),
                offset,
                normalizedRows);
            WriteSnapshot(local);
            return new UsageSyncFolderWriteResult(local, true, ReadLocked());
        }
    }

    /// <summary>读取所有有效快照；同一设备有多份（冲突副本等）时取 revision 最大的一份。</summary>
    public UsageSyncReadResult Read()
    {
        lock (_gate)
        {
            return ReadLocked();
        }
    }

    /// <summary>
    /// 删除某台设备的全部快照文件（包括 OneDrive 冲突副本）。只删除带同一 device_id 的文件，
    /// 不动其他设备或用户自己的文件。返回删除的文件数。
    /// </summary>
    public int DeleteDevice(string deviceId)
    {
        var normalizedId = NormalizeDeviceId(deviceId);
        lock (_gate)
        {
            if (!Directory.Exists(DevicesPath)) return 0;
            var deleted = 0;
            foreach (var path in Directory.EnumerateFiles(DevicesPath, "*.json").ToArray())
            {
                try
                {
                    var snapshot = LoadFile(path, out _);
                    if (snapshot is null || snapshot.DeviceId != normalizedId) continue;
                    File.Delete(path);
                    deleted++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                     or NotSupportedException)
                {
                    // 单个文件被 OneDrive 占用或暂时不可访问时继续处理其他文件。
                }
            }

            return deleted;
        }
    }

    private UsageSyncReadResult ReadLocked()
    {
        if (!Directory.Exists(DevicesPath))
        {
            return new UsageSyncReadResult(Array.Empty<UsageSyncSnapshot>(), Array.Empty<string>(), 0);
        }

        var warnings = new List<string>();
        var snapshots = new List<UsageSyncSnapshot>();
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(DevicesPath, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            warnings.Add("无法读取同步文件夹：" + exception.Message);
            return new UsageSyncReadResult(Array.Empty<UsageSyncSnapshot>(), warnings, 0);
        }

        foreach (var path in files)
        {
            try
            {
                var snapshot = LoadFile(path, out var problem);
                if (snapshot is null)
                {
                    if (problem is not null) warnings.Add($"{Path.GetFileName(path)}：{problem}");
                    continue;
                }

                snapshots.Add(snapshot);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                 or JsonException or NotSupportedException)
            {
                warnings.Add($"{Path.GetFileName(path)}：无法读取（{exception.GetType().Name}）");
            }
        }

        var devices = snapshots
            .GroupBy(snapshot => snapshot.DeviceId, StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(snapshot => snapshot.Revision)
                .ThenByDescending(snapshot => snapshot.UpdatedAtMs)
                .First())
            .OrderBy(snapshot => snapshot.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(snapshot => snapshot.DeviceId, StringComparer.Ordinal)
            .ToArray();
        return new UsageSyncReadResult(devices, warnings, files.Length);
    }

    private static UsageSyncSnapshot? LoadFile(string path, out string? problem)
    {
        problem = null;
        var info = new FileInfo(path);
        if (info.Length > MaxSnapshotBytes)
        {
            problem = "文件过大";
            return null;
        }

        var json = File.ReadAllText(path, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(json))
        {
            problem = "文件为空";
            return null;
        }

        var snapshot = JsonSerializer.Deserialize<UsageSyncSnapshot>(json, JsonOptions);
        if (snapshot is null)
        {
            problem = "不是有效的快照";
            return null;
        }

        if (snapshot.SchemaVersion != SchemaVersion)
        {
            problem = $"schema {snapshot.SchemaVersion} 不受支持";
            return null;
        }

        if (!Guid.TryParse(snapshot.DeviceId, out var parsedId))
        {
            problem = "设备 id 无效";
            return null;
        }

        return new UsageSyncSnapshot(
            SchemaVersion,
            parsedId.ToString("N"),
            UsageSyncIdentity.NormalizeDeviceName(snapshot.DeviceName),
            Math.Max(0, snapshot.Revision),
            Math.Max(0, snapshot.UpdatedAtMs),
            Math.Clamp(snapshot.TimezoneOffsetMinutes, -14 * 60, 14 * 60),
            NormalizeRows(snapshot.Rows));
    }

    private void WriteSnapshot(UsageSyncSnapshot snapshot)
    {
        Directory.CreateDirectory(DevicesPath);
        var path = Path.Combine(DevicesPath, $"device-{snapshot.DeviceId}.json");
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, snapshot, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 临时文件清理失败不掩盖写入的原始错误。
            }

            throw;
        }
    }

    private static IReadOnlyList<DailyUsageRow> NormalizeRows(IReadOnlyList<DailyUsageRow>? rows)
    {
        if (rows is null) return Array.Empty<DailyUsageRow>();
        var cleaned = new List<DailyUsageRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row is null || !DailyUsageTime.TryParseDay(row.Day, out _)) continue;
            cleaned.Add(new DailyUsageRow(
                row.Day,
                (row.SourceId ?? string.Empty).Trim(),
                row.Model ?? string.Empty,
                NonNegative(row.Requests),
                NonNegative(row.InputTokens),
                NonNegative(row.CachedInputTokens),
                NonNegative(row.CacheWriteInputTokens),
                NonNegative(row.OutputTokens),
                NonNegative(row.ReasoningTokens),
                NonNegative(row.MeasuredOutputTokens),
                NonNegative(row.MeasuredMs),
                NonNegative(row.CostMicroUsd),
                NonNegative(row.UnpricedRequests)));
        }

        return cleaned
            .OrderBy(row => row.Day, StringComparer.Ordinal)
            .ThenBy(row => row.SourceId, StringComparer.Ordinal)
            .ThenBy(row => row.Model, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool RowsEqual(IReadOnlyList<DailyUsageRow> left, IReadOnlyList<DailyUsageRow> right) =>
        left.Count == right.Count && left.SequenceEqual(right);

    private static long NonNegative(long value) => value < 0 ? 0 : value;

    private static string NormalizeDeviceId(string deviceId)
    {
        if (!Guid.TryParse(deviceId, out var parsed))
        {
            throw new ArgumentException("设备 id 必须是 UUID", nameof(deviceId));
        }

        return parsed.ToString("N");
    }
}
