using KoiDial.History;
using KoiDial.Settings;

namespace KoiDial;

/// <summary>应用当前持有的多设备视图状态。Devices 至少包含本机。</summary>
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
    public bool WroteLocal { get; init; }
    public string? SourceWarning { get; init; }

    public bool Matches(CrossAppSettings settings) =>
        Enabled == settings.HasUsageSync && FolderPath == settings.NormalizedUsageSyncFolder;

    public IEnumerable<UsageSyncSnapshot> OrderedDevices =>
        Devices.OrderByDescending(device => device.DeviceId == LocalDeviceId)
            .ThenBy(device => device.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.DeviceId, StringComparer.Ordinal);

    // 只改变检查时间或配额时，历史图表无需重新绘制。设备顺序由读入时的名称和 ID 决定。
    public bool SameHistory(UsageSyncViewState? previous)
    {
        if (ReferenceEquals(this, previous)) return true;
        if (previous is null || Enabled != previous.Enabled || FolderPath != previous.FolderPath
            || Devices.Count != previous.Devices.Count) return false;
        for (var i = 0; i < Devices.Count; i++)
        {
            var current = Devices[i];
            var prior = previous.Devices[i];
            if (current.DeviceId != prior.DeviceId || current.DeviceName != prior.DeviceName
                || !ReferenceEquals(current.Rows, prior.Rows)
                || !ReferenceEquals(current.Peaks, prior.Peaks)) return false;
        }
        return true;
    }
}

internal enum SyncCondition { Off, NeedsFolder, Pending, LocalOnly, Complete, Older, Partial, Failed }

/// <summary>主窗、历史和设备页对同一轮共享目录检查给出相同结论。快照写入时间与目录检查时间分开。</summary>
internal sealed record SyncStatus(SyncCondition Condition, string Title, string Scope, string Detail, string Advice = "")
{
    private const long ClockToleranceMs = 5 * 60_000;
    public bool Visible => Condition != SyncCondition.Off;
    public bool HasWarning => Condition is SyncCondition.Older or SyncCondition.Partial or SyncCondition.Failed;
    public bool CanRetry => Condition is SyncCondition.Partial or SyncCondition.Failed;
    public string Description => Advice.Length == 0 ? Detail : Detail + "\n" + Advice;
    /// <summary>不重复设备数量的状态名；只有同步入口的徽标展示具体台数。</summary>
    public string TitleWithoutDeviceCount => Condition switch
    {
        SyncCondition.Complete => "已同步",
        SyncCondition.Older => "快照待核对",
        SyncCondition.Partial => "部分同步",
        _ => Title
    };

    public static string Time(long ms) => DailyUsageTime.TryLocalDay(ms, out _) && ms > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("MM-dd HH:mm:ss")
        : "时间未知";

    public static string? AgeNote(UsageSyncSnapshot device, long now)
    {
        if (device.UpdatedAtMs <= 0 || !DailyUsageTime.TryLocalDay(device.UpdatedAtMs, out _)) return "更新时间未知";
        if (device.UpdatedAtMs > now + ClockToleranceMs) return "请核对设备时间";
        return UsageSyncQuotaData.IsSnapshotStale(device.UpdatedAtMs, now) ? "超过 24 小时未更新" : null;
    }

    public static SyncStatus Describe(CrossAppSettings settings, UsageSyncViewState? state, long now)
    {
        const string local = "仅本机";
        if (!settings.UsageSyncEnabled)
            return new(SyncCondition.Off, "同步已关闭", local, "当前只统计本机，开启后才会读写共享文件夹。");
        if (!settings.HasUsageSync)
            return new(SyncCondition.NeedsFolder, "待选择文件夹", local, "请选择各台设备共用的同步文件夹。");
        if (state is null || !state.Matches(settings))
            return new(SyncCondition.Pending, "等待同步", local, "暂时只显示本机数据，可点「立即同步」检查共享文件夹。");

        var scope = state.Succeeded && state.HasRemoteDevices ? $"{state.Devices.Count} 台" : local;
        var last = state.LastSuccessfulAtMs > 0
            ? $"上次完整同步于 {Time(state.LastSuccessfulAtMs)}" : "暂无完整同步记录";
        var check = $"最近检查 {Time(state.UpdatedAtMs)}";
        if (!state.Succeeded)
            return new(SyncCondition.Failed, "同步失败 · 仅本机", local, $"{check} · {last}",
                state.Error ?? "请检查共享文件夹后重试。");

        var write = state.WroteLocal ? "已写入本机快照" : "本机快照未变";
        var detail = $"{check} · {write}";
        var older = state.Devices.Count(d => d.DeviceId != state.LocalDeviceId && AgeNote(d, now) is not null);
        var ageNote = older == 0 ? "" : "部分设备的快照较早或时间异常，仍计入统计。";
        if (state.Warnings.Count > 0)
            return new(SyncCondition.Partial, $"部分同步 · {scope}", scope, $"{check} · {last}",
                $"{state.Warnings.Count} 个文件无法读取，已跳过。{ageNote}");
        if (older != 0)
            return new(SyncCondition.Older, $"快照待核对 · {scope}", scope, detail,
                ageNote + "没有新用量时快照不会改写。");
        if (!state.HasRemoteDevices)
            return new(SyncCondition.LocalOnly, "仅本机", local, detail, "尚未读到其他设备的快照。请确认各台设备选择了同一个共享文件夹。");
        return new(SyncCondition.Complete, $"已同步 {scope}", scope, detail);
    }
}
