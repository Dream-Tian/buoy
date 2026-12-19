using KoiDial.History;

namespace KoiDial;

/// <summary>应用当前持有的多设备视图状态；无论同步是否开启，Devices 里都至少包含本机。</summary>
public sealed record UsageSyncViewState(
    bool Enabled,
    string FolderPath,
    string LocalDeviceId,
    string LocalDeviceName,
    IReadOnlyList<UsageSyncSnapshot> Devices,
    bool Succeeded,
    string? Error,
    IReadOnlyList<string> Warnings,
    long UpdatedAtMs,
    int ScannedFiles)
{
    public bool HasRemoteDevices => Devices.Any(device => device.DeviceId != LocalDeviceId);

    public long LastSuccessfulAtMs { get; init; }

    public string LastSuccessText => LastSuccessfulAtMs > 0
        ? $"上次完整同步于 {DateTimeOffset.FromUnixTimeMilliseconds(LastSuccessfulAtMs).LocalDateTime:MM-dd HH:mm}"
        : "本次启动后尚未完整同步";

    public IEnumerable<UsageSyncSnapshot> OrderedDevices =>
        Devices.OrderByDescending(device => device.DeviceId == LocalDeviceId)
            .ThenBy(device => device.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.DeviceId, StringComparer.Ordinal);
}
