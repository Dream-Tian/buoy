using KoiDial.History;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

public sealed class SyncStatusTests
{
    private const long Now = 1_797_652_800_000;
    private static readonly CrossAppSettings Settings = new(UsageSyncEnabled: true, UsageSyncFolder: "shared");
    private static readonly UsageSyncSnapshot Local = new(1, "local", "Mac", 1, Now, 0, []);
    private static readonly UsageSyncSnapshot Remote = new(1, "remote", "PC", 2, Now - 1000, 0, []);
    private static readonly UsageSyncViewState State = new(
        true, "shared", Local.DeviceId, Local.DeviceName, [Local, Remote], true, null, [], Now, 2);

    [Fact]
    public void Disabled_missing_and_changed_folders_never_advertise_previously_loaded_devices()
    {
        Assert.False(SyncStatus.Describe(new CrossAppSettings(), State, Now).Visible);
        Assert.Equal(SyncCondition.NeedsFolder, SyncStatus.Describe(
            Settings with { UsageSyncFolder = null }, State, Now).Condition);
        var pending = SyncStatus.Describe(Settings with { UsageSyncFolder = "new" }, State, Now);
        Assert.Equal(SyncCondition.Pending, pending.Condition);
        Assert.Equal("仅本机", pending.Scope);
        Assert.Equal(SyncCondition.LocalOnly, SyncStatus.Describe(Settings, State with { Devices = [Local] }, Now).Condition);
    }

    [Fact]
    public void Successful_checks_do_not_imply_a_new_local_write_or_an_online_remote_device()
    {
        var ok = SyncStatus.Describe(Settings, State, Now);
        Assert.Equal(SyncCondition.Complete, ok.Condition);
        Assert.Equal("2 台", ok.Scope);
        Assert.Equal("已同步 2 台", ok.Title);
        Assert.Equal("已同步", ok.TitleWithoutDeviceCount);
        Assert.Contains("快照未变", ok.Detail);
        Assert.Contains("已写入", SyncStatus.Describe(Settings, State with { WroteLocal = true }, Now).Detail);

        var boundary = Remote with { UpdatedAtMs = Now - UsageSyncQuotaData.StaleAfterMs };
        Assert.Null(SyncStatus.AgeNote(boundary, Now));
        var older = SyncStatus.Describe(Settings, State with { Devices = [Local, boundary] }, Now + 1);
        Assert.Equal(SyncCondition.Older, older.Condition);
        Assert.Contains("仍计入统计", older.Advice);
        Assert.DoesNotContain("2 台", older.Advice);
        Assert.Equal("快照待核对", older.TitleWithoutDeviceCount);
        Assert.Equal(ok.Scope, older.Scope);
        Assert.False(older.CanRetry);
        Assert.Equal("请核对设备时间", SyncStatus.AgeNote(Remote with { UpdatedAtMs = Now + 600_000 }, Now));
        Assert.Equal("更新时间未知", SyncStatus.AgeNote(Remote with { UpdatedAtMs = long.MaxValue }, Now));
        Assert.Equal("时间未知", SyncStatus.Time(long.MaxValue));
    }

    [Fact]
    public void Partial_and_failed_checks_report_the_actual_scope_and_last_complete_check()
    {
        var partial = State with { Warnings = ["bad.json"], LastSuccessfulAtMs = Now - 60_000 };
        var warning = SyncStatus.Describe(Settings, partial, Now);
        Assert.Equal(SyncCondition.Partial, warning.Condition);
        Assert.Equal("2 台", warning.Scope);
        Assert.Equal("部分同步", warning.TitleWithoutDeviceCount);
        Assert.Contains(SyncStatus.Time(Now - 60_000), warning.Detail);
        Assert.Contains("1 个文件", warning.Advice);
        Assert.True(warning.CanRetry);
        var failure = SyncStatus.Describe(Settings, partial with { Succeeded = false, Error = "磁盘不可用" }, Now);
        Assert.Equal(SyncCondition.Failed, failure.Condition);
        Assert.Equal("仅本机", failure.Scope);
        Assert.Contains("磁盘不可用", failure.Description);
        Assert.Contains(SyncStatus.Time(Now - 60_000), failure.Detail);
        Assert.True(failure.CanRetry);
    }

    [Fact]
    public void History_only_changes_when_its_data_or_device_selection_changes()
    {
        Assert.True(State.SameHistory(State with { UpdatedAtMs = Now + 100, Warnings = ["bad.json"] }));
        Assert.True(State.SameHistory(State with { Devices = [Local, Remote with { Revision = 3 }] }));
        Assert.False(State.SameHistory(State with { Devices = [Local] }));
        Assert.False(State.SameHistory(State with { Devices = [Local, Remote with { DeviceName = "new" }] }));
        Assert.False(State.SameHistory(State with { Devices = [Local, Remote with { Rows = new List<DailyUsageRow>() }] }));
    }
}
