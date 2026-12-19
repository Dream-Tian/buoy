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

    public IEnumerable<UsageSyncSnapshot> OrderedDevices =>
        Devices.OrderByDescending(device => device.DeviceId == LocalDeviceId)
            .ThenBy(device => device.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.DeviceId, StringComparer.Ordinal);
}
