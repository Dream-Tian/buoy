using System.Text.Json;
using Buoy.History;
using Buoy.Live;
using Buoy.Settings;

namespace Buoy.Core.Tests;

public sealed class UsageSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "buoy-usage-sync-tests-" + Guid.NewGuid().ToString("N"));

    public UsageSyncTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Device_id_is_stable_and_corrupt_identity_is_replaced()
    {
        var first = UsageSyncIdentity.LoadOrCreateDeviceId(_root);
        Assert.True(Guid.TryParse(first, out _));
        Assert.Equal(first, UsageSyncIdentity.LoadOrCreateDeviceId(_root));
        Assert.True(File.Exists(Path.Combine(_root, UsageSyncIdentity.DeviceIdFileName)));

        File.WriteAllText(Path.Combine(_root, UsageSyncIdentity.DeviceIdFileName), "not-an-id");
        var second = UsageSyncIdentity.LoadOrCreateDeviceId(_root);
        Assert.True(Guid.TryParse(second, out _));
        Assert.NotEqual(first, second);
        Assert.Equal(second, UsageSyncIdentity.LoadOrCreateDeviceId(_root));
    }

    [Fact]
    public void Publish_writes_a_device_snapshot_without_file_cursors_and_reads_it_back()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("D");
        var rows = new[]
        {
            Row("2026-12-18", "dsh", "model-b", requests: 2, input: 100, output: 30),
            Row("2026-12-17", "codex", "model-a", requests: 1, input: 20, output: 5,
                measuredOutput: 5, measuredMs: 1000, cost: 1234),
            Row("not-a-day", "codex", "bad", requests: 99),
            Row("2026-12-18", "codex", "negative", requests: 1) with { InputTokens = -10, OutputTokens = -2 }
        };

        var result = folder.PublishAndRead(id, "办公室 Windows", rows, 480, nowMs: 1_700_000_000_000);

        Assert.True(result.Wrote);
        Assert.Equal(1, result.Local.Revision);
        Assert.Equal(1_700_000_000_000, result.Local.UpdatedAtMs);
        Assert.Equal(480, result.Local.TimezoneOffsetMinutes);
        Assert.Equal(Guid.Parse(id).ToString("N"), result.Local.DeviceId);
        Assert.Equal(3, result.Local.Rows.Count);
        Assert.Equal(
            new[] { "2026-12-17|codex|model-a", "2026-12-18|codex|negative", "2026-12-18|dsh|model-b" },
            result.Local.Rows.Select(row => $"{row.Day}|{row.SourceId}|{row.Model}").ToArray());
        Assert.Equal(0, result.Local.Rows.Single(row => row.Model == "negative").InputTokens);
        Assert.Equal(0, result.Local.Rows.Single(row => row.Model == "negative").OutputTokens);

        var path = Path.Combine(folder.DevicesPath, $"device-{result.Local.DeviceId}.json");
        Assert.True(File.Exists(path));
        var json = File.ReadAllText(path);
        Assert.Contains("\"device_id\"", json);
        Assert.DoesNotContain("\"files\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("path", json, StringComparison.OrdinalIgnoreCase);

        var read = folder.Read();
        var device = Assert.Single(read.Devices);
        Assert.Equal(result.Local.DeviceId, device.DeviceId);
        Assert.Equal(result.Local.DeviceName, device.DeviceName);
        Assert.Equal(result.Local.Revision, device.Revision);
        Assert.Equal(result.Local.UpdatedAtMs, device.UpdatedAtMs);
        Assert.Equal(result.Local.TimezoneOffsetMinutes, device.TimezoneOffsetMinutes);
        Assert.Equal(result.Local.Rows, device.Rows);
        Assert.Empty(read.Warnings);
        Assert.Equal(1, read.ScannedFiles);
    }

    [Fact]
    public void Unchanged_publish_keeps_revision_and_changed_publish_bumps_it()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var rows = new[] { Row("2026-12-18", "codex", "model-a", requests: 1, input: 10, output: 2) };

        var first = folder.PublishAndRead(id, "MacBook", rows, 480, 1000);
        var again = folder.PublishAndRead(id, "MacBook", rows, 480, 2000);
        Assert.False(again.Wrote);
        Assert.Equal(first.Local.Revision, again.Local.Revision);
        Assert.Equal(first.Local.UpdatedAtMs, again.Local.UpdatedAtMs);
        Assert.Equal(first.Local.Rows, again.Local.Rows);
        Assert.Equal(1, again.Local.Revision);

        var changed = folder.PublishAndRead(
            id, "MacBook", new[] { rows[0] with { Requests = 2 } }, 480, 3000);
        Assert.True(changed.Wrote);
        Assert.Equal(2, changed.Local.Revision);
        Assert.Equal(3000, changed.Local.UpdatedAtMs);
        Assert.Equal(2, changed.Local.Rows.Single().Requests);

        var forced = folder.PublishAndRead(id, "MacBook", changed.Local.Rows, 480, 4000, forceWrite: true);
        Assert.True(forced.Wrote);
        Assert.Equal(3, forced.Local.Revision);
        Assert.Equal(4000, forced.Local.UpdatedAtMs);
    }

    [Fact]
    public void Devices_are_combined_for_all_and_filterable_individually()
    {
        var folder = new UsageSyncFolder(_root);
        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        var day = new DateOnly(2026, 12, 18);
        folder.PublishAndRead(a, "MacBook", new[]
        {
            Row("2026-12-18", "codex", "model-a", requests: 2, input: 100, output: 20)
        }, 480, 1000);
        folder.PublishAndRead(b, "办公室 Windows", new[]
        {
            Row("2026-12-18", "codex", "model-a", requests: 1, input: 50, output: 10)
        }, 480, 2000);

        var read = folder.Read();
        Assert.Equal(2, read.Devices.Count);

        var allRows = UsageSyncRows.Select(read.Devices);
        var all = DailyUsageReports.Build(allRows, day, day);
        Assert.Equal(3, all.Totals.Requests);
        Assert.Equal(150, all.Totals.InputTokens);
        Assert.Equal(30, all.Totals.OutputTokens);

        var aRows = UsageSyncRows.Select(read.Devices, a);
        var onlyA = DailyUsageReports.Build(aRows, day, day);
        Assert.Equal(2, onlyA.Totals.Requests);
        Assert.Equal(100, onlyA.Totals.InputTokens);

        var unknown = UsageSyncRows.Select(read.Devices, Guid.NewGuid().ToString("N"));
        Assert.Empty(unknown);
    }

    [Fact]
    public void Highest_revision_wins_when_the_same_device_has_conflict_copies()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var rows = new[] { Row("2026-12-18", "codex", "model-a", requests: 1) };
        var first = folder.PublishAndRead(id, "MacBook", rows, 480, 1000);

        var newer = first.Local with
        {
            Revision = 5,
            UpdatedAtMs = 5000,
            Rows = new[] { rows[0] with { Requests = 9 } }
        };
        var conflict = Path.Combine(folder.DevicesPath, $"device-{id}-DESKTOP-CONFLICT.json");
        File.WriteAllText(conflict, JsonSerializer.Serialize(newer));

        var read = folder.Read();
        var chosen = Assert.Single(read.Devices);
        Assert.Equal(5, chosen.Revision);
        Assert.Equal(9, chosen.Rows.Single().Requests);

        var next = folder.PublishAndRead(
            id, "MacBook", new[] { chosen.Rows[0] with { Requests = 10 } }, 480, 6000);
        Assert.True(next.Wrote);
        Assert.Equal(6, next.Local.Revision);
        Assert.Equal(10, next.Local.Rows.Single().Requests);
    }

    [Fact]
    public void Corrupt_snapshot_is_skipped_with_a_warning_and_does_not_hide_other_devices()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        folder.PublishAndRead(id, "MacBook", new[] { Row("2026-12-18", "codex", "m", requests: 1) }, 480, 1000);
        File.WriteAllText(Path.Combine(folder.DevicesPath, "bad.json"), "{not json");
        File.WriteAllText(Path.Combine(folder.DevicesPath, "empty.json"), "");

        var read = folder.Read();
        Assert.Single(read.Devices);
        Assert.Equal(3, read.ScannedFiles);
        Assert.Equal(2, read.Warnings.Count);
    }

    [Fact]
    public void Delete_device_removes_only_matching_snapshots_including_conflict_copies()
    {
        var folder = new UsageSyncFolder(_root);
        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        var first = folder.PublishAndRead(a, "MacBook", new[] { Row("2026-12-18", "codex", "m", requests: 1) }, 480, 1000);
        File.WriteAllText(
            Path.Combine(folder.DevicesPath, $"device-{a}-old.json"),
            JsonSerializer.Serialize(first.Local with { Revision = 0 }));
        folder.PublishAndRead(b, "Windows", new[] { Row("2026-12-18", "codex", "m", requests: 2) }, 480, 2000);

        Assert.Equal(2, folder.DeleteDevice(a));
        var remaining = Assert.Single(folder.Read().Devices);
        Assert.Equal(b, remaining.DeviceId);
        Assert.Equal(0, folder.DeleteDevice(a));
    }

    [Fact]
    public void Publish_requires_an_existing_root_folder()
    {
        var folder = new UsageSyncFolder(Path.Combine(_root, "missing"));
        Assert.Throws<DirectoryNotFoundException>(() =>
            folder.PublishAndRead(Guid.NewGuid().ToString("N"), "Mac", Array.Empty<DailyUsageRow>(), 0, 1));
        Assert.Throws<ArgumentException>(() =>
            folder.PublishAndRead("not-a-guid", "Mac", Array.Empty<DailyUsageRow>(), 0, 1));
    }

    [Fact]
    public void Settings_store_round_trips_usage_sync_folder_enabled_and_device_name()
    {
        var dataFolder = Path.Combine(_root, "settings");
        var store = new CrossSettingsStore(
            dataFolder, new LiveSourceDetector(_root, string.Empty, Array.Empty<string>(), _ => null));
        var settings = store.Load() with
        {
            UsageSyncFolder = "  /tmp/OneDrive/BuoySync  ",
            UsageSyncEnabled = true,
            DeviceName = "  办公室 Windows  "
        };
        store.Save(settings);

        var loaded = new CrossSettingsStore(
            dataFolder, new LiveSourceDetector(_root, string.Empty, Array.Empty<string>(), _ => null)).Load();
        Assert.True(loaded.HasUsageSync);
        Assert.Equal("/tmp/OneDrive/BuoySync", loaded.NormalizedUsageSyncFolder);
        Assert.True(loaded.UsageSyncEnabled);
        Assert.Equal("办公室 Windows", loaded.DeviceName);

        store.Save(loaded with { UsageSyncFolder = "", DeviceName = "" });
        var disabled = store.Load();
        Assert.False(disabled.HasUsageSync);
        Assert.Equal(string.Empty, disabled.NormalizedUsageSyncFolder);
        Assert.Null(disabled.DeviceName);
    }

    private static DailyUsageRow Row(
        string day = "2026-12-18",
        string source = "codex",
        string model = "model-a",
        long requests = 1,
        long input = 10,
        long output = 5,
        long measuredOutput = 0,
        long measuredMs = 0,
        long cost = 0) =>
        new(day, source, model, requests, input, 0, 0, output, 0, measuredOutput, measuredMs, cost, 0);
}
