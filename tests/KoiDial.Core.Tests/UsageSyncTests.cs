using System.Text.Json;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Platform;
using KoiDial.QuotaEstimate;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

public sealed class UsageSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "koidial-usage-sync-tests-" + Guid.NewGuid().ToString("N"));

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
    public void Last_complete_check_survives_restart_without_crossing_folders_or_rewriting_on_every_check()
    {
        var checkpoint = new UsageSyncCheckpoint(_root);
        const long now = 1_797_652_800_000;
        const string folder = "private/cloud/path";
        checkpoint.Save(folder, "local", now);
        checkpoint.Save(folder, "local", now + 10_000);
        var file = Assert.Single(Directory.EnumerateFiles(_root));
        Assert.DoesNotContain(folder, File.ReadAllText(file));
        var reopened = new UsageSyncCheckpoint(_root);
        Assert.Equal(now, reopened.Load(folder, "local", now + 10_000));
        Assert.Equal(0, reopened.Load("another-folder", "local", now + 10_000));
        Assert.Equal(0, reopened.Load(folder, "other-device", now + 10_000));
        Assert.Equal(0, reopened.Load(folder, "local", now - 1));
        checkpoint.Save(folder, "local", now + 10_000, flush: true);
        Assert.Equal(now + 10_000, new UsageSyncCheckpoint(_root).Load(folder, "local", now + 10_000));
        File.WriteAllText(file, "{");
        Assert.Equal(0, new UsageSyncCheckpoint(_root).Load(folder, "local", now + 10_000));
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
    public void Cache_reuses_unmodified_snapshots_and_invalidates_only_changed_or_unreadable_files()
    {
        var folder = new UsageSyncFolder(_root);
        var local = Guid.NewGuid().ToString("N");
        var remote = Guid.NewGuid().ToString("N");
        folder.PublishAndRead(local, "A", [Row()], 0, 1000);
        folder.PublishAndRead(remote, "B", [Row()], 0, 1000);
        var warm = folder.Read();
        Assert.Equal(2, warm.ReusedFiles);
        var path = Path.Combine(folder.DevicesPath, $"device-{remote}.json");
        var oldTime = File.GetLastWriteTimeUtc(path);
        var changed = warm.Devices[1] with { Revision = 2, Rows = [Row(requests: 9)] };
        var originalLength = new FileInfo(path).Length;
        File.WriteAllText(path, JsonSerializer.Serialize(changed));
        File.SetLastWriteTimeUtc(path, oldTime);
        Assert.Equal(originalLength, new FileInfo(path).Length);

        var refreshed = folder.Read();
        Assert.Equal(1, refreshed.ReusedFiles);
        Assert.Same(warm.Devices[0], refreshed.Devices[0]);
        Assert.Equal(9, Assert.Single(refreshed.Devices[1].Rows).Requests);
        File.WriteAllText(path, "{");
        var broken = folder.Read();
        Assert.Single(broken.Warnings);
        Assert.Equal(local, Assert.Single(broken.Devices).DeviceId);
        File.WriteAllText(path, JsonSerializer.Serialize(changed));
        Assert.Equal(1, folder.Read().ReusedFiles);
        File.Delete(path);
        var removed = folder.Read();
        Assert.Equal(local, Assert.Single(removed.Devices).DeviceId);
        Assert.Empty(removed.Warnings);
        File.WriteAllText(path, JsonSerializer.Serialize(changed));
        Assert.Equal(1, folder.Read().ReusedFiles);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    [Fact]
    public void Cache_is_bounded_and_explicit_or_periodic_recheck_does_not_bump_revisions()
    {
        var clock = new Clock();
        var folder = new UsageSyncFolder(_root, clock);
        var id = Guid.NewGuid().ToString("N");
        var first = folder.PublishAndRead(id, "A", [Row()], 0, 1000);
        Assert.Equal(1, folder.Read().ReusedFiles);
        clock.Elapsed = TimeSpan.FromMinutes(5);
        Assert.Equal(0, folder.Read().ReusedFiles);
        Assert.Equal(1, folder.Read().ReusedFiles);
        folder.InvalidateCache();
        var manual = folder.PublishAndRead(id, "A", [Row()], 0, 2000);
        Assert.False(manual.Wrote);
        Assert.Equal(0, manual.Read.ReusedFiles);
        Assert.Equal(1, manual.Local.Revision);

        for (var i = 0; i < UsageSyncFolder.MaxCachedFiles + 2; i++)
        {
            var copy = first.Local with { Revision = i + 2 };
            File.WriteAllText(Path.Combine(folder.DevicesPath, $"conflict-{i}.json"), JsonSerializer.Serialize(copy));
        }
        folder.Read();
        var read = folder.Read();
        Assert.Equal(UsageSyncFolder.MaxCachedFiles, read.ReusedFiles);
        Assert.Equal(UsageSyncFolder.MaxCachedFiles + 3, Assert.Single(read.Devices).Revision);
        Assert.Equal(read.ScannedFiles, folder.DeleteDevice(id));
        Assert.Empty(folder.Read().Devices);
    }

    [Fact]
    public void Published_values_are_isolated_from_mutable_inputs_and_reordered_quota_does_not_trigger_a_write()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var rows = new[] { Row() };
        var spend = new[]
        {
            new UsageSyncQuotaSpend(2, " b ", 1, 2, 3, 4, 5),
            new UsageSyncQuotaSpend(1, "a", -1, 2, 3, 4, 5)
        };
        var quota = new UsageSyncQuota("Account", spend, []);
        var first = folder.PublishAndRead(id, "A", rows, 0, 1000, quota: quota);
        Array.Reverse(spend);
        var again = folder.PublishAndRead(id, "A", rows, 0, 2000, quota: quota);
        Assert.False(again.Wrote);
        Assert.Equal("account", again.Local.Quota!.AccountKey);
        Assert.Equal(0, again.Local.Quota.Spend[0].InputTokens);
        Assert.Equal("b", again.Local.Quota.Spend[1].Model);
        rows[0] = Row(requests: 5);
        spend[0] = spend[0] with { InputTokens = 7 };
        var persisted = Assert.Single(folder.Read().Devices);
        Assert.Equal(1, persisted.Rows[0].Requests);
        Assert.Equal(0, persisted.Quota!.Spend[0].InputTokens);
        var updated = folder.PublishAndRead(id, "A", rows, 0, 3000, quota: quota);
        Assert.Equal(first.Local.Revision + 1, updated.Local.Revision);
        Assert.Equal(7, updated.Local.Quota!.Spend[0].InputTokens);
        Assert.Equal(5, updated.Local.Rows[0].Requests);
    }

    [Fact]
    public void Byte_limit_accepts_the_boundary_and_never_replaces_a_readable_snapshot_with_a_larger_one()
    {
        const int limit = 16 * 1024 * 1024;
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(folder.DevicesPath, $"device-{id}.json");
        var row = Row(model: "模型");
        var baseline = folder.PublishAndRead(id, "Mac", [row], 480, 1000);
        var padding = limit - (int)new FileInfo(path).Length;
        UsageSyncFolderWriteResult Publish(int delta, bool force = false) =>
            folder.PublishAndRead(id, "Mac", [row with { Model = row.Model + new string('x', padding + delta) }],
                480, 2000, force);

        var below = Publish(-1);
        Assert.True(below.Wrote);
        Assert.Equal(limit - 1, new FileInfo(path).Length);
        var exact = Publish(0);
        Assert.True(exact.Wrote);
        Assert.Null(exact.PublishError);
        Assert.Equal(limit, new FileInfo(path).Length);
        Assert.Equal(3, Assert.Single(exact.Read.Devices).Revision);

        foreach (var force in new[] { false, true })
        {
            var rejected = Publish(1, force);
            Assert.False(rejected.Wrote);
            Assert.Contains("16 MiB", rejected.PublishError);
            Assert.Equal(3, rejected.Local.Revision);
            Assert.Equal(3, Assert.Single(rejected.Read.Devices).Revision);
            Assert.Empty(rejected.Read.Warnings);
            Assert.Equal(limit, new FileInfo(path).Length);
            Assert.Single(Directory.EnumerateFiles(folder.DevicesPath));
        }

        Assert.Equal(3, Assert.Single(folder.Read().Devices).Revision);
        Assert.Equal(4, folder.PublishAndRead(id, "Mac", baseline.Local.Rows, 480, 3000).Local.Revision);
    }

    [Fact]
    public void Incomplete_local_snapshot_does_not_get_overwritten_or_reset_the_revision()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var complete = folder.PublishAndRead(id, "Mac", [Row()], 480, 1000);
        var path = Path.Combine(folder.DevicesPath, $"device-{id}.json");
        var newer = complete.Local with { Revision = 8 };
        var original = JsonSerializer.Serialize(newer);
        foreach (var incomplete in new[]
        {
            "", original[..^20], JsonSerializer.Serialize(newer with { SchemaVersion = 2 }),
            JsonSerializer.Serialize(newer with { DeviceId = Guid.NewGuid().ToString("N") }),
            JsonSerializer.Serialize(newer with { Revision = long.MaxValue })
        })
        {
            File.WriteAllText(path, incomplete);
            Assert.Throws<InvalidDataException>(() =>
                folder.PublishAndRead(id, "Mac", [Row()], 480, 2000, forceWrite: true));
            Assert.Equal(incomplete, File.ReadAllText(path));
        }
        File.WriteAllText(path, original);
        var result = folder.PublishAndRead(id, "Mac", [Row(requests: 2)], 480, 3000);
        Assert.Equal(9, Assert.Single(result.Read.Devices).Revision);
    }

    [Fact]
    public void Older_oversized_snapshot_is_skipped_but_its_revision_is_preserved_on_recovery()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var rows = new[] { Row() };
        var first = folder.PublishAndRead(id, "Mac", rows, 480, 1000);
        var path = Path.Combine(folder.DevicesPath, $"device-{id}.json");
        File.WriteAllText(Path.Combine(folder.DevicesPath, "conflict.json"), JsonSerializer.Serialize(first.Local));
        File.WriteAllText(path, JsonSerializer.Serialize(first.Local with { Revision = 42 }));
        using (var stream = File.OpenWrite(path)) stream.SetLength(UsageSyncFolder.MaxSnapshotBytes + 1);
        var read = folder.Read();
        Assert.Equal(1, Assert.Single(read.Devices).Revision);
        Assert.Contains("16 MiB", Assert.Single(read.Warnings));

        var recovered = folder.PublishAndRead(id, "Mac", rows, 480, 2000);
        Assert.True(recovered.Wrote);
        Assert.Equal(43, Assert.Single(recovered.Read.Devices).Revision);
        Assert.Empty(recovered.Read.Warnings);
        Assert.False(folder.PublishAndRead(id, "Mac", rows, 480, 3000).Wrote);
    }

    [Fact]
    public void Today_filter_includes_remote_only_models_uses_latest_local_rows_and_never_counts_local_twice()
    {
        var day = new DateOnly(2026, 12, 18);
        var a = Row(model: "model-a", input: 80, output: 20);
        var b = Row(model: "model-b", input: 180, output: 20);
        var yesterday = Row(day: "2026-12-17", model: "yesterday");
        var local = new UsageSyncSnapshot(1, "LOCAL", "Mac", 1, 1000, 480, [a with { InputTokens = 1 }]);
        var remote = new UsageSyncSnapshot(1, "remote", "PC", 1, 1000, 480, [b, yesterday]);
        var rows = UsageSyncRows.ForDay(day, [a, yesterday], "local", [local, remote]);
        var models = DailyUsageReports.ModelsFor(rows, day, day);
        var all = models.Select(model => model.QualifiedModel).ToArray();
        var remoteOnly = models.Single(model => model.Model == b.Model).QualifiedModel;
        long Total(string[] selection) =>
            DailyUsageReports.Build(DailyUsageReports.FilterByModels(rows, selection), day, day).Totals.TotalTokens;

        Assert.Equal(2, models.Count);
        Assert.Equal(2, rows.Count);
        Assert.Equal(300, Total([]));
        Assert.Equal(300, Total(all));
        Assert.Equal(200, Total([remoteOnly]));
        var offline = UsageSyncRows.ForDay(day, [a, yesterday], "local", null);
        Assert.Equal(100, DailyUsageReports.Build(offline, day, day).Totals.TotalTokens);
        Assert.Empty(DailyUsageReports.FilterByModels(offline, [remoteOnly]));
        Assert.Empty(UsageSyncRows.ForDay(day.AddDays(1), [a], "local", [local, remote]));
        var threeDays = UsageSyncRows.ForRange(day.AddDays(-1), day, [a, yesterday], "local", [local, remote]);
        Assert.Equal(4, threeDays.Count);
        Assert.Equal(2, threeDays.Count(row => row.Model == "yesterday"));
        Assert.Contains(threeDays, row => row.Model == a.Model && row.InputTokens == a.InputTokens);
        Assert.DoesNotContain(threeDays, row => row.Model == a.Model && row.InputTokens != a.InputTokens);
        Assert.Empty(UsageSyncRows.ForRange(day, day.AddDays(-1), [a], "local", [local, remote]));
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
        Assert.Equal(1, folder.DeleteDevice(id));
        Assert.Equal(2, folder.Read().ScannedFiles);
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

    [Fact]
    public void Account_key_is_a_stable_hash_and_never_the_raw_account_id()
    {
        var first = ChatGptQuotaClient.AccountKeyFor(" Account-ABC ");
        Assert.NotNull(first);
        Assert.Equal(64, first!.Length);
        Assert.Equal(first, ChatGptQuotaClient.AccountKeyFor("account-abc"));
        Assert.NotEqual(first, ChatGptQuotaClient.AccountKeyFor("account-xyz"));
        Assert.DoesNotContain("account-abc", first, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Quota_snapshot_is_stale_after_24_hours_without_an_update()
    {
        var now = 1_700_000_000_000L;
        var exactlyADay = now - UsageSyncQuotaData.StaleAfterMs;

        Assert.False(UsageSyncQuotaData.IsSnapshotStale(exactlyADay, now));
        Assert.True(UsageSyncQuotaData.IsSnapshotStale(exactlyADay - 1, now));
        Assert.True(UsageSyncQuotaData.IsSnapshotStale(0, now));
        Assert.False(UsageSyncQuotaData.IsSnapshotStale(now + 1_000, now));
    }

    [Fact]
    public void Quota_payload_round_trips_only_codex_spend_and_observations_and_bumps_revision_when_changed()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var rows = new[] { Row("2026-12-18", "codex", "gpt-6.1-sol", requests: 1, output: 2_000_000) };
        var now = 1_700_000_000_000L;
        var reset = now + 3_600_000;
        var responses = new[]
        {
            new LiveResponse("codex-1", "codex", "agent", "session", "gpt-6.1-sol", null, now,
                100, 20, 5, 2_000_000, 10, null, true),
            new LiveResponse("claude-1", "claude", "agent", "session", "sonnet", null, now,
                100, 0, 0, 500, 0, null, true)
        };
        var observations = new[]
        {
            new LiveQuotaObservation("codex", 300, 20, reset, now, "plus"),
            new LiveQuotaObservation("codex", 300, 21, null, now + 1, "plus")
        };
        var quota = UsageSyncQuotaData.Capture("acct-a", responses, observations);

        Assert.NotNull(quota);
        Assert.Equal("acct-a", quota!.AccountKey);
        Assert.Single(quota.Spend);
        Assert.Equal("gpt-6.1-sol", quota.Spend[0].Model);
        Assert.Equal(2_000_000, quota.Spend[0].OutputTokens);
        Assert.Equal(20, quota.Spend[0].CachedInputTokens);
        Assert.Equal(5, quota.Spend[0].CacheWriteInputTokens);
        Assert.Single(quota.Observations);
        Assert.Equal(reset, quota.Observations[0].ResetAtMs);
        Assert.DoesNotContain("session", JsonSerializer.Serialize(quota));
        Assert.DoesNotContain("agent", JsonSerializer.Serialize(quota));

        var first = folder.PublishAndRead(id, "MacBook", rows, 480, now, quota: quota);
        Assert.NotNull(first.Local.Quota);
        var read = folder.Read();
        var device = Assert.Single(read.Devices);
        Assert.NotNull(device.Quota);
        Assert.Equal(quota.AccountKey, device.Quota!.AccountKey);
        Assert.Equal(quota.Spend, device.Quota.Spend);
        Assert.Equal(quota.Observations, device.Quota.Observations);

        var unchanged = folder.PublishAndRead(id, "MacBook", rows, 480, now + 1, quota: quota);
        Assert.False(unchanged.Wrote);
        Assert.Equal(1, unchanged.Local.Revision);

        var changedQuota = UsageSyncQuotaData.Capture(
            "acct-a", responses.Take(1).ToArray(), Array.Empty<LiveQuotaObservation>())!;
        var changed = folder.PublishAndRead(id, "MacBook", rows, 480, now + 2, quota: changedQuota);
        Assert.True(changed.Wrote);
        Assert.Equal(2, changed.Local.Revision);
        Assert.Equal(changedQuota.Spend, changed.Local.Quota!.Spend);
        Assert.Equal(changedQuota.Observations, changed.Local.Quota.Observations);
        Assert.Null(folder.PublishAndRead(id, "MacBook", rows, 480, now + 3).Local.Quota);
    }

    [Fact]
    public void Measured_peak_samples_sync_with_daily_rows_and_only_rewrite_when_their_values_change()
    {
        var folder = new UsageSyncFolder(_root);
        var id = Guid.NewGuid().ToString("N");
        var rows = new[] { Row("2026-12-20", "dsh", "model-a", requests: 2) };
        HistoryPeakSpeedSample[] peaks =
        [
            new("2026-12-20", HistoryPeakScopes.Provider, "dsh", "", 226.5),
            new("2026-12-20", HistoryPeakScopes.SourceModel, "dsh", "model-a", 180.25)
        ];

        var first = folder.PublishAndRead(id, "MacBook", rows, 480, 1000, peaks: peaks);
        Assert.True(first.Wrote);
        Assert.Equal(1, first.Local.Revision);
        Assert.Equal(peaks, first.Local.Peaks);
        var device = Assert.Single(folder.Read().Devices);
        Assert.Equal(peaks, device.Peaks);
        Assert.Equal(first.Local.Rows, device.Rows);

        var unchanged = folder.PublishAndRead(id, "MacBook", rows, 480, 2000,
            peaks: peaks.Reverse().ToArray());
        Assert.False(unchanged.Wrote);
        Assert.Equal(1, unchanged.Local.Revision);

        var changed = folder.PublishAndRead(id, "MacBook", rows, 480, 3000,
            peaks: [new("2026-12-20", HistoryPeakScopes.Provider, "dsh", "", 300)]);
        Assert.True(changed.Wrote);
        Assert.Equal(2, changed.Local.Revision);
        Assert.Equal(300, Assert.Single(changed.Local.Peaks!).Speed);
        Assert.Equal(rows, changed.Local.Rows);

        var cleared = folder.PublishAndRead(id, "MacBook", rows, 480, 4000);
        Assert.True(cleared.Wrote);
        Assert.Equal(3, cleared.Local.Revision);
        Assert.Null(cleared.Local.Peaks);
    }

    [Fact]
    public void Account_scoped_multi_device_spend_raises_the_same_official_percent_cap_estimate()
    {
        const long hour = 3_600_000;
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var reset = now + hour;
        var spendAt = reset - 5 * hour + hour;
        var observedAt = spendAt + 5 * 60_000;
        var observation = new LiveQuotaObservation("codex", 300, 20, reset, observedAt, "plus");
        var localResponse = new LiveResponse("local", "codex", "agent", null, "gpt-6.1-sol", null,
            spendAt, 0, 0, 0, 1_000_000, 0, null, true);
        var remoteResponse = localResponse with { Key = "remote" };
        var remoteQuota = UsageSyncQuotaData.Capture("shared-account", new[] { remoteResponse }, new[] { observation })!;
        var estimator = new QuotaEstimator();

        var localOnly = Assert.Single(estimator.Estimate(new[] { observation }, new[] { localResponse }, now));
        var combined = new[] { localResponse }
            .Concat(UsageSyncQuotaData.ExpandResponses(remoteQuota))
            .ToArray();
        var merged = Assert.Single(estimator.Estimate(
            new[] { observation }.Concat(UsageSyncQuotaData.ExpandObservations(remoteQuota)).Distinct().ToArray(),
            combined,
            now));

        Assert.Equal(10, localOnly.UsedUsd, 6);
        Assert.InRange(localOnly.CapUsd!.Value, 47, 53);
        Assert.Equal(20, merged.UsedUsd, 6);
        Assert.InRange(merged.CapUsd!.Value, 95, 106);
        Assert.Equal(1, merged.DeviceCount);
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
