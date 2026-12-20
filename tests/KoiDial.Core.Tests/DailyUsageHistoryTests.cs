using System.Text.Json;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Pricing;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

public sealed class DailyUsageHistoryTests
{
    [Fact]
    public void Cached_summary_is_invalidated_by_other_connections_clear_and_rollback()
    {
        using var home = new LiveTestHome();
        var store = new DailyUsageStore(Path.Combine(home.Root, "history.json"));
        using var index = new SessionIndex(store);
        using var other = new SessionIndex(store);
        DailyUsageSnapshot? committed = null;
        index.Write(() =>
        {
            committed = index.Summarize([], 0, 0, PriceTable.Bundled, 0, home.Now, true, default).Snapshot;
        }, default);
        index.Write(() => Assert.Same(committed, index.Snapshot), default);
        Assert.Throws<InvalidOperationException>(() => index.Write(() =>
        {
            index.Summarize([], 0, 0, PriceTable.Bundled, 0, home.Now + 1, true, default);
            throw new InvalidOperationException();
        }, default));
        index.Write(() => Assert.Equal(home.Now, index.Snapshot.UpdatedAtMs), default);
        other.Write(() => other.Summarize([], 0, 0, PriceTable.Bundled, 0, home.Now + 2, true, default), default);
        index.Write(() => Assert.Equal(home.Now + 2, index.Snapshot.UpdatedAtMs), default);
        index.Write(index.ClearHistory, default);
        index.Write(() => Assert.Equal(0, index.Snapshot.UpdatedAtMs), default);
    }

    [Fact]
    public void Aggregator_groups_by_local_day_source_and_model_and_matches_the_window_metrics()
    {
        var day1 = new DateOnly(2026, 12, 17);
        var day2 = new DateOnly(2026, 12, 18);
        var end1 = LocalNoon(day1);
        var end2 = LocalNoon(day2);

        var priced1 = Response("r1", "codex", "gpt-6.1-sol", end1, input: 1_000, output: 500,
            cached: 200, cacheWrite: 100, reasoning: 50, start: end1 - 3_000);
        var priced2 = Response("r2", "codex", "gpt-6.1-sol", end1, input: 100, output: 50);
        var unpriced = Response("r3", "codex", "not-a-real-model-xyz", end1, input: 10, output: 5,
            start: end1 - 2_000);
        var dsh = Response("r4", "dsh", "deepseek-v4.1-flash-1214", end2, input: 2_000, output: 1_000,
            cached: 500, cacheWrite: 100, start: end2 - 4_000);
        var free = Response("r5", "codex", "glm-4.7-flash", end1, input: 40, output: 0);

        var rows = DailyUsageAggregator.Aggregate(new[] { priced1, priced2, unpriced, dsh, free });

        Assert.Equal(4, rows.Count);
        var priced = rows.Single(row => row.Model == "gpt-6.1-sol");
        Assert.Equal("2026-12-17", priced.Day);
        Assert.Equal("codex", priced.SourceId);
        Assert.Equal(2, priced.Requests);
        Assert.Equal(1_100, priced.InputTokens);
        Assert.Equal(200, priced.CachedInputTokens);
        Assert.Equal(100, priced.CacheWriteInputTokens);
        Assert.Equal(550, priced.OutputTokens);
        Assert.Equal(50, priced.ReasoningTokens);
        Assert.Equal(500, priced.MeasuredOutputTokens);
        Assert.Equal(3_000, priced.MeasuredMs);
        Assert.Equal(
            PriceTable.Bundled.CostMicroUsd(priced1)!.Value + PriceTable.Bundled.CostMicroUsd(priced2)!.Value,
            priced.CostMicroUsd);
        Assert.Equal(0, priced.UnpricedRequests);

        var unknown = rows.Single(row => row.Model == "not-a-real-model-xyz");
        Assert.Equal(1, unknown.Requests);
        Assert.Equal(1, unknown.UnpricedRequests);
        Assert.Equal(0, unknown.CostMicroUsd);
        Assert.Equal(5, unknown.MeasuredOutputTokens);
        Assert.Equal(2_000, unknown.MeasuredMs);

        var dshRow = rows.Single(row => row.SourceId == "dsh");
        Assert.Equal("2026-12-18", dshRow.Day);
        Assert.Equal(2_000, dshRow.InputTokens);
        Assert.Equal(500, dshRow.CachedInputTokens);
        Assert.Equal(100, dshRow.CacheWriteInputTokens);
        Assert.Equal(1_000, dshRow.OutputTokens);
        Assert.Equal(1_000, dshRow.MeasuredOutputTokens);
        Assert.Equal(4_000, dshRow.MeasuredMs);

        var freeRow = rows.Single(row => row.Model == "glm-4.7-flash");
        Assert.Equal(0, freeRow.CostMicroUsd);
        Assert.Equal(0, freeRow.UnpricedRequests); // 免费是「有价且为 0」，不是未定价。

        // 日 → 来源 → 模型 的稳定排序，持久化后每次读回来顺序一致。
        Assert.Equal(
            new[] { "2026-12-17|codex|glm-4.7-flash", "2026-12-17|codex|gpt-6.1-sol",
                "2026-12-17|codex|not-a-real-model-xyz", "2026-12-18|dsh|deepseek-v4.1-flash-1214" },
            rows.Select(row => $"{row.Day}|{row.SourceId}|{row.Model}").ToArray());
    }

    [Fact]
    public void Aggregator_skips_unrepresentable_timestamps_and_clamps_negative_counts()
    {
        var validEnd = LocalNoon(new DateOnly(2026, 12, 17));
        var rows = DailyUsageAggregator.Aggregate(new[]
        {
            Response("future", "codex", "gpt-6.1-sol", long.MaxValue),
            Response("past", "codex", "gpt-6.1-sol", long.MinValue),
            new LiveResponse("neg", "codex", "agent", "session", "gpt-6.1-sol", null, validEnd,
                -1_000, -10, -5, -20, -3, null, false)
        });

        var row = Assert.Single(rows);
        Assert.Equal(1, row.Requests);
        Assert.Equal(0, row.InputTokens);
        Assert.Equal(0, row.CachedInputTokens);
        Assert.Equal(0, row.CacheWriteInputTokens);
        Assert.Equal(0, row.OutputTokens);
        Assert.Equal(0, row.ReasoningTokens);
        Assert.Null(row.AverageSpeed);
    }

    [Fact]
    public void Merge_keeps_stored_rows_when_a_fresh_scan_sees_fewer_requests()
    {
        var stored = Row("2026-12-17", requests: 2, output: 100, measuredOutput: 80, measuredMs: 2_000);
        var freshSmaller = stored with { Requests = 1, OutputTokens = 50 };
        Assert.Equal(stored, DailyUsageMerger.MergeRow(stored, freshSmaller));

        var freshSame = stored with { OutputTokens = 120 };
        Assert.Equal(freshSame, DailyUsageMerger.MergeRow(stored, freshSame));

        var freshLarger = stored with { Requests = 3, OutputTokens = 150 };
        Assert.Equal(freshLarger, DailyUsageMerger.MergeRow(stored, freshLarger));

        var otherDay = Row("2026-12-16", requests: 5, output: 55);
        var newModel = stored with { Model = "another-model" };
        var merged = DailyUsageMerger.Merge(
            new[] { stored, otherDay },
            new[] { freshSmaller, newModel });
        Assert.Equal(3, merged.Count);
        Assert.Equal(stored, merged.Single(row => row.Model == stored.Model && row.Day == stored.Day));
        Assert.Equal(otherDay, merged.Single(row => row.Day == "2026-12-16"));
        Assert.Equal(newModel, merged.Single(row => row.Model == "another-model"));
    }

    [Fact]
    public void Retention_normalizes_and_prunes_days_older_than_the_cutoff_inclusive()
    {
        var today = new DateOnly(2026, 12, 17);
        var now = LocalNoon(today);
        var cutoff = today.AddDays(-89);

        Assert.Equal(0, DailyUsageRetention.Normalize(-5));
        Assert.Equal(90, DailyUsageRetention.Normalize(90));
        Assert.Equal(36_500, DailyUsageRetention.Normalize(999_999));
        Assert.Null(DailyUsageRetention.CutoffDay(0, now));
        Assert.Equal(cutoff, DailyUsageRetention.CutoffDay(90, now));

        var rows = new[]
        {
            Row(DailyUsageTime.FormatDay(cutoff.AddDays(-1))),
            Row(DailyUsageTime.FormatDay(cutoff)),
            Row(DailyUsageTime.FormatDay(today)),
            Row(DailyUsageTime.FormatDay(today.AddDays(1)))
        };

        var pruned = DailyUsageRetention.Prune(rows, 90, now);
        Assert.Equal(
            new[] { DailyUsageTime.FormatDay(cutoff), DailyUsageTime.FormatDay(today),
                DailyUsageTime.FormatDay(today.AddDays(1)) },
            pruned.Select(row => row.Day).ToArray());
        Assert.Same(rows, DailyUsageRetention.Prune(rows, 0, now));
    }

    [Fact]
    public async Task Backfill_persists_daily_totals_and_keeps_them_after_source_logs_are_deleted()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-history.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-history"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "history-resp-1", "thread-history", "gpt-6.1-sol", 100, 20),
            LiveTestHome.CodexTaskStarted(t + 5_000),
            LiveTestHome.CodexReasoning(t + 5_500),
            LiveTestHome.CodexModernUsage(t + 6_000, "history-resp-2", "thread-history", "gpt-6.1-sol", 200, 30)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var first = await history.RefreshAsync(codexEnabled: true, dshEnabled: false, retentionDays: 0);

        Assert.True(first.ScannedLogs);
        Assert.Equal(1, first.FilesScanned);
        Assert.Equal(0, first.MalformedLines);
        var row = Assert.Single(first.Rows);
        Assert.Equal(2, row.Requests);
        Assert.Equal(300, row.InputTokens);
        Assert.Equal(50, row.OutputTokens);
        Assert.True(row.CostMicroUsd > 0);
        Assert.Equal(0, row.UnpricedRequests);
        Assert.True(DailyUsageTime.TryLocalDay(home.Now, out var localDay));
        Assert.Equal(DailyUsageTime.FormatDay(localDay), row.Day);
        Assert.True(File.Exists(storePath));
        var json = File.ReadAllText(storePath);
        Assert.Contains("\"schema_version\":1", json);
        Assert.Contains("\"source\":\"codex\"", json);

        // 原日志被清理后，刷新不能把历史抹掉。
        File.Delete(path);
        var afterDelete = await history.RefreshAsync(true, false, 0);
        Assert.True(afterDelete.ScannedLogs);
        Assert.Equal(0, afterDelete.FilesScanned);
        Assert.Equal(first.Rows.ToArray(), afterDelete.Rows.ToArray());
        Assert.Equal(first.Rows.ToArray(), history.CurrentSnapshot!.Rows.ToArray());

        // 文件游标记录的是「现在一个日志都没有」，再次刷新不该重新扫盘，也不该丢掉已有历史。
        var steady = await history.RefreshAsync(true, false, 0);
        Assert.False(steady.ScannedLogs);
        Assert.Equal(0, steady.FilesScanned);
        Assert.Equal(first.Rows.ToArray(), steady.Rows.ToArray());

        // 换一个实例（模拟重启）仍然从 usage-history.json 读回同样日报表。
        var reopened = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);
        var loaded = await reopened.LoadAsync();
        Assert.Equal(first.Rows.ToArray(), loaded.Rows.ToArray());
        Assert.Empty(loaded.Files);
    }

    [Fact]
    public async Task Appending_logs_updates_the_day_without_double_counting()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-append.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-append"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "append-resp-1", "thread-append", "gpt-6.1-sol", 100, 20)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var first = await history.RefreshAsync(true, false, 0);
        Assert.Equal(1, Assert.Single(first.Rows).Requests);
        Assert.Equal(20, Assert.Single(first.Rows).OutputTokens);

        home.AppendLines(path, new[]
        {
            LiveTestHome.CodexTaskStarted(t + 11_000),
            LiveTestHome.CodexReasoning(t + 11_500),
            LiveTestHome.CodexModernUsage(t + 12_000, "append-resp-2", "thread-append", "gpt-6.1-sol", 200, 30)
        }, home.Now + 1_000);

        var appended = await history.RefreshAsync(true, false, 0);
        Assert.True(appended.ScannedLogs);
        var row = Assert.Single(appended.Rows);
        Assert.Equal(2, row.Requests);
        Assert.Equal(300, row.InputTokens);
        Assert.Equal(50, row.OutputTokens);

        var steady = await history.RefreshAsync(true, false, 0);
        Assert.False(steady.ScannedLogs);
        Assert.Equal(appended.Rows.ToArray(), steady.Rows.ToArray());
        Assert.Equal(2, Assert.Single(steady.Rows).Requests);
    }

    [Fact]
    public async Task Deleting_one_of_two_log_files_keeps_the_day_high_water_mark()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-a.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-a"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "a-resp-1", "thread-a", "gpt-6.1-sol", 100, 100)
        });
        var bPath = home.WriteCodex("sessions/2026/12/17/rollout-b.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-b"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "b-resp-1", "thread-b", "gpt-6.1-sol", 100, 20)
        }, mtimeMs: home.Now + 1_000);

        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var first = await history.RefreshAsync(true, false, 0);
        var firstRow = Assert.Single(first.Rows);
        Assert.Equal(2, firstRow.Requests);
        Assert.Equal(120, firstRow.OutputTokens);

        File.Delete(bPath);
        var afterDelete = await history.RefreshAsync(true, false, 0);
        Assert.True(afterDelete.ScannedLogs);
        var kept = Assert.Single(afterDelete.Rows);
        Assert.Equal(firstRow.Requests, kept.Requests);
        Assert.Equal(firstRow.OutputTokens, kept.OutputTokens);
        Assert.Equal(1, afterDelete.FilesScanned); // 只剩 a 文件被扫描到，但不能拿它覆盖含旧文件贡献的历史。
    }

    [Fact]
    public async Task File_cursor_mismatch_or_force_triggers_a_rescan()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-cursor.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-cursor"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "cursor-resp-1", "thread-cursor", "gpt-6.1-sol", 100, 20)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var first = await history.RefreshAsync(true, false, 0);
        Assert.True(first.ScannedLogs);
        Assert.False((await history.RefreshAsync(true, false, 0)).ScannedLogs);

        // 只改 mtime（长度没变）也必须当作变化重扫。
        home.SetMtime(path, home.Now + 5_000);
        var afterTouch = await history.RefreshAsync(true, false, 0);
        Assert.True(afterTouch.ScannedLogs);
        Assert.Equal(1, afterTouch.FilesScanned);
        Assert.Equal(first.Rows.ToArray(), afterTouch.Rows.ToArray());

        var forced = await history.RefreshAsync(true, false, 0, force: true);
        Assert.True(forced.ScannedLogs);
        Assert.Equal(1, forced.FilesScanned);
    }

    [Fact]
    public async Task List_files_matches_the_cursor_reported_by_a_full_read()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-list.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-list"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "list-resp", "thread-list", "gpt-6.1-sol", 100, 20)
        });

        var reader = new HistoryLogReader(home.CodexHome, home.DshHome);
        var files = await reader.ListFilesAsync(codexEnabled: true, dshEnabled: false);
        var read = await reader.ReadAllAsync(codexEnabled: true, dshEnabled: false);

        var file = Assert.Single(files);
        Assert.Equal(path, file.Path);
        Assert.Equal("codex", file.SourceId);
        Assert.True(file.Length > 0);
        Assert.Equal(files.ToArray(), read.Files.ToArray());
        Assert.Equal(1, read.FilesScanned);
    }

    [Fact]
    public async Task Unreadable_file_is_not_frozen_into_the_cursor_and_is_retried_after_it_recovers()
    {
        if (OperatingSystem.IsWindows() || string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
        {
            return; // chmod 语义只在类 Unix 非 root 上生效；Windows / root 上读失败难模拟。
        }

        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-readable.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-readable"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "readable-resp", "thread-readable", "gpt-6.1-sol", 100, 20)
        });
        var blockedPath = home.WriteCodex("sessions/2026/12/17/rollout-unreadable.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-unreadable"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "unreadable-resp", "thread-unreadable", "gpt-6.1-sol", 100, 20)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        File.SetUnixFileMode(blockedPath, UnixFileMode.None);
        try
        {
            var partial = await history.RefreshAsync(true, false, 0);
            Assert.True(partial.ScannedLogs);
            Assert.Equal(2, partial.FilesScanned); // 两个候选都发现了，但只有一个成功读到。
            Assert.Equal(1, Assert.Single(partial.Rows).Requests);
            // 读失败的文件不能进游标，否则下次会被误判为「文件没变化」而永远不再重试。
            Assert.Equal("rollout-readable.jsonl", Path.GetFileName(Assert.Single(partial.Snapshot.Files).Path));
        }
        finally
        {
            File.SetUnixFileMode(blockedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var recovered = await history.RefreshAsync(true, false, 0);
        Assert.True(recovered.ScannedLogs);
        Assert.Equal(2, recovered.FilesScanned);
        Assert.Equal(2, Assert.Single(recovered.Rows).Requests);
        Assert.Equal(2, recovered.Snapshot.Files.Count);
        Assert.False((await history.RefreshAsync(true, false, 0)).ScannedLogs);
    }
    [Fact]
    public async Task Retention_prunes_old_days_and_relaxing_it_recovers_them_from_still_existing_logs()
    {
        using var home = new LiveTestHome();
        var today = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(home.Now).LocalDateTime);
        var oldDay = today.AddDays(-100);
        var oldStart = LocalNoon(oldDay) - 1_000;
        var recentStart = LocalNoon(today) - 1_000;

        home.WriteCodex("sessions/2026/01/01/rollout-retention-old.jsonl", new[]
        {
            LiveTestHome.CodexMeta(oldStart, "thread-old"),
            LiveTestHome.CodexTurnContext(oldStart + 50, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(oldStart + 100),
            LiveTestHome.CodexReasoning(oldStart + 150),
            LiveTestHome.CodexModernUsage(oldStart + 200, "retention-old-resp", "thread-old", "gpt-6.1-sol", 100, 20)
        });
        home.WriteCodex("sessions/2026/12/17/rollout-retention-recent.jsonl", new[]
        {
            LiveTestHome.CodexMeta(recentStart, "thread-recent"),
            LiveTestHome.CodexTurnContext(recentStart + 50, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(recentStart + 100),
            LiveTestHome.CodexReasoning(recentStart + 150),
            LiveTestHome.CodexModernUsage(recentStart + 200, "retention-recent-resp", "thread-recent", "gpt-6.1-sol", 100, 20)
        });

        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var all = await history.RefreshAsync(true, false, 0);
        Assert.Equal(2, all.Rows.Count);

        var limited = await history.RefreshAsync(true, false, 90);
        Assert.True(limited.ScannedLogs);
        var onlyRecent = Assert.Single(limited.Rows);
        Assert.Equal(DailyUsageTime.FormatDay(today), onlyRecent.Day);
        Assert.Equal(90, limited.Snapshot.RetentionDays);

        var steady = await history.RefreshAsync(true, false, 90);
        Assert.False(steady.ScannedLogs);
        Assert.Equal(limited.Rows.ToArray(), steady.Rows.ToArray());

        // 把保留期限放宽后，仍存在的旧日志能重新回填。
        var relaxed = await history.RefreshAsync(true, false, 0);
        Assert.True(relaxed.ScannedLogs);
        Assert.Equal(2, relaxed.Rows.Count);
    }

    [Fact]
    public async Task Clear_deletes_only_the_summary_then_refresh_rebuilds_from_current_logs()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-clear.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-clear"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "clear-resp", "thread-clear", "gpt-6.1-sol", 100, 20)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var first = await history.RefreshAsync(true, false, 0);
        Assert.True(File.Exists(storePath));

        var cleared = await history.ClearAsync();
        Assert.Empty(cleared.Rows);
        Assert.Empty(cleared.Files);
        Assert.False(File.Exists(storePath));
        Assert.True(File.Exists(path)); // 源日志绝不跟着清掉。

        var rebuilt = await history.RefreshAsync(true, false, 0);
        Assert.True(rebuilt.ScannedLogs);
        Assert.Equal(first.Rows.ToArray(), rebuilt.Rows.ToArray());
        Assert.True(File.Exists(storePath));

        // 日志已经没了再清空，无法恢复：下次刷新不会从源日志回填出任何东西。
        File.Delete(path);
        _ = await history.RefreshAsync(true, false, 0); // 先把游标更新成「没有文件」
        await history.ClearAsync();
        var empty = await history.RefreshAsync(true, false, 0);
        Assert.Empty(empty.Rows);
    }

    [Fact]
    public async Task Clear_and_refresh_is_one_operation_and_rebuilds_the_current_logs()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/2026/12/17/rollout-clear-atomic.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-clear-atomic"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "clear-atomic-resp", "thread-clear-atomic", "gpt-6.1-sol", 100, 20)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var first = await history.RefreshAsync(true, false, 0);
        var rebuilt = await history.ClearAndRefreshAsync(true, false, 0);
        Assert.True(rebuilt.ScannedLogs);
        Assert.Equal(first.Rows.ToArray(), rebuilt.Rows.ToArray());
        Assert.True(File.Exists(storePath));
        Assert.False((await history.RefreshAsync(true, false, 0)).ScannedLogs);

        File.Delete(path);
        var empty = await history.ClearAndRefreshAsync(true, false, 0);
        Assert.Empty(empty.Rows);
        Assert.Empty(empty.Snapshot.Files);
    }

    [Fact]
    public async Task Disabled_source_is_not_scanned_but_its_persisted_rows_survive()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-both-codex.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-both-codex"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "both-codex-resp", "thread-both-codex", "gpt-6.1-sol", 100, 20)
        });

        var dshLines = new[]
        {
            LiveTestHome.DshHeader(t, "s-both"),
            LiveTestHome.DshRequestHeader(t + 1_000, "deepseek-v4.1-flash-1214", 1),
            LiveTestHome.DshStepStart(t + 2_000, 2),
            LiveTestHome.DshAssistantMessage(t + 5_000, 3, "dsh-both-1", null, 100, 20, 30, 5),
            LiveTestHome.DshTurnEnd(t + 6_000, 4)
        };
        var dshPath = home.DshFile("sessions/--project--/session-both/session.v4.jsonl.zstd");
        LiveTestHome.WriteBytes(dshPath, dshLines.SelectMany(LiveTestHome.ZstdFrame).ToArray(), home.Now);

        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        var both = await history.RefreshAsync(true, true, 0);
        Assert.Equal(2, both.Rows.Count);
        Assert.Equal(2, both.Snapshot.Files.Count);

        var dshOnly = await history.RefreshAsync(false, true, 0);
        Assert.True(dshOnly.ScannedLogs);
        Assert.Equal(2, dshOnly.Rows.Count); // 已存的 Codex 行不因为关掉来源而消失。
        Assert.Contains(dshOnly.Rows, row => row.SourceId == "codex");
        Assert.Contains(dshOnly.Rows, row => row.SourceId == "dsh");
        Assert.All(dshOnly.Snapshot.Files, file => Assert.Equal("dsh", file.SourceId));

        var none = await history.RefreshAsync(false, false, 0);
        Assert.Equal(2, none.Rows.Count);
        Assert.Empty(none.Snapshot.Files);

        var again = await history.RefreshAsync(true, true, 0);
        Assert.True(again.ScannedLogs);
        Assert.Equal(both.Rows.ToArray(), again.Rows.ToArray());
    }

    [Fact]
    public async Task Corrupt_or_unknown_schema_store_falls_back_to_empty_and_rebuilds()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        home.WriteCodex("sessions/2026/12/17/rollout-repair.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-repair"),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "repair-resp", "thread-repair", "gpt-6.1-sol", 100, 20)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        File.WriteAllText(storePath, "{ this is not valid json");

        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);
        var loaded = await history.LoadAsync();
        Assert.Empty(loaded.Rows);

        var rebuilt = await history.RefreshAsync(true, false, 0);
        Assert.True(rebuilt.ScannedLogs);
        Assert.Single(rebuilt.Rows);

        // schema 不认识的旧/新文件也不当成有效历史；刷新会按现有日志重建。
        File.WriteAllText(storePath, "{\"schema_version\":999,\"rows\":[],\"files\":[]}");
        var unknown = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);
        Assert.Empty((await unknown.LoadAsync()).Rows);
        Assert.Single((await unknown.RefreshAsync(true, false, 0)).Rows);
    }

    [Fact]
    public void Store_round_trips_snapshot_uses_snake_case_and_sanitizes_values()
    {
        var root = Path.Combine(Path.GetTempPath(), "koidial-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "nested", DailyUsageStore.DefaultFileName);
            var store = new DailyUsageStore(path);
            Assert.Empty(store.Load().Rows);

            var good = Row("2026-12-17", "codex", "gpt-6.1-sol", requests: 3, input: 300, output: 60,
                measuredOutput: 50, measuredMs: 1_000, cost: 12_345, unpriced: 1);
            var badDay = Row("not-a-day", "codex", "x");
            var negative = Row("2026-12-16", "dsh", "m", requests: -1, input: -2, output: -3,
                measuredOutput: -4, measuredMs: -5, cost: -6, unpriced: -7);
            var file = new HistoryFileCursor("/tmp/session.jsonl", "codex", 123, 456);
            var snapshot = new DailyUsageSnapshot(DailyUsageStore.SchemaVersion, 1_700_000_000_000, -9,
                new[] { good, badDay, negative }, new[] { file });

            store.Save(snapshot);
            Assert.True(File.Exists(path));
            var text = File.ReadAllText(path);
            Assert.Contains("\"schema_version\":1", text);
            Assert.Contains("\"updated_at_ms\":1700000000000", text);
            Assert.Contains("\"input_tokens\":300", text);
            Assert.Contains("\"measured_ms\":1000", text);
            Assert.Contains("\"mtime_ticks\":456", text);
            Assert.DoesNotContain("AverageSpeed", text); // 派生值不入库，读回时按 measured 重算。

            var loaded = store.Load();
            Assert.Equal(DailyUsageStore.SchemaVersion, loaded.SchemaVersion);
            Assert.Equal(1_700_000_000_000, loaded.UpdatedAtMs);
            Assert.Equal(0, loaded.RetentionDays); // -9 归一成永久
            Assert.Equal(2, loaded.Rows.Count);
            Assert.Equal(new[] { good.Requests, good.InputTokens, good.OutputTokens }, new[]
            {
                loaded.Rows[0].Requests, loaded.Rows[0].InputTokens, loaded.Rows[0].OutputTokens
            });
            Assert.Equal(good, loaded.Rows[0]);
            var cleaned = loaded.Rows[1];
            Assert.Equal(0, cleaned.Requests);
            Assert.Equal(0, cleaned.InputTokens);
            Assert.Equal(0, cleaned.OutputTokens);
            Assert.Equal(0, cleaned.MeasuredOutputTokens);
            Assert.Equal(0, cleaned.MeasuredMs);
            Assert.Equal(0, cleaned.CostMicroUsd);
            Assert.Equal(0, cleaned.UnpricedRequests);
            Assert.Equal(file, Assert.Single(loaded.Files));

            store.Delete();
            Assert.False(File.Exists(path));
            Assert.Empty(store.Load().Rows);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不影响测试。
            }
        }
    }

    [Fact]
    public async Task Persisted_summary_never_contains_conversation_text()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        const string secret = "TOP-SECRET-CONVERSATION-CONTENT-7f3a";
        home.WriteCodex("sessions/2026/12/17/rollout-secret.jsonl", new[]
        {
            LiveTestHome.CodexMeta(t, "thread-secret"),
            LiveTestHome.CodexEnvelope(t + 300, "response_item", new Dictionary<string, object?>
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["type"] = "input_text",
                        ["text"] = secret
                    }
                }
            }),
            LiveTestHome.CodexTurnContext(t + 500, "gpt-6.1-sol"),
            LiveTestHome.CodexTaskStarted(t + 1_000),
            LiveTestHome.CodexReasoning(t + 1_500),
            LiveTestHome.CodexModernUsage(t + 2_000, "secret-resp", "thread-secret", "gpt-6.1-sol", 100, 20)
        });
        var storePath = Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        var history = new DailyUsageHistory(
            storePath, new HistoryLogReader(home.CodexHome, home.DshHome), nowMs: () => home.Now);

        await history.RefreshAsync(true, false, 0);

        var json = File.ReadAllText(storePath);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-resp", json, StringComparison.Ordinal); // 请求 key 也不落盘。
        Assert.Single(history.CurrentSnapshot!.Rows);
        Assert.Contains("\"output_tokens\":20", json);
    }

    [Fact]
    public void Settings_default_to_unlimited_history_and_normalize_retention()
    {
        var defaults = new CrossAppSettings();
        Assert.Equal(0, defaults.HistoryRetentionDays);
        Assert.Equal(0, defaults.NormalizedHistoryRetentionDays);
        Assert.Equal(90, (defaults with { HistoryRetentionDays = 90 }).NormalizedHistoryRetentionDays);
        Assert.Equal(0, (defaults with { HistoryRetentionDays = -5 }).NormalizedHistoryRetentionDays);
    }

    [Fact]
    public void Range_presets_match_the_previous_window_contract()
    {
        var today = new DateOnly(2026, 12, 17);

        void Check(string? key, DateOnly start, DateOnly end, DateOnly? prevStart, DateOnly? prevEnd)
        {
            var range = DailyUsageRanges.Resolve(key, today);
            Assert.Equal(start, range.Start);
            Assert.Equal(end, range.End);
            Assert.Equal(prevStart, range.PrevStart);
            Assert.Equal(prevEnd, range.PrevEnd);
        }

        Check("today", today, today, today.AddDays(-1), today.AddDays(-1));
        Check("yesterday", today.AddDays(-1), today.AddDays(-1), today.AddDays(-2), today.AddDays(-2));
        Check("7d", today.AddDays(-6), today, today.AddDays(-13), today.AddDays(-7));
        Check("30d", today.AddDays(-29), today, today.AddDays(-59), today.AddDays(-30));
        Check("90d", today.AddDays(-89), today, today.AddDays(-179), today.AddDays(-90));
        Check("year", new DateOnly(2026, 1, 1), today, null, null);
        Check("all", new DateOnly(2000, 1, 1), today, null, null);
        Assert.Equal("7d", DailyUsageRanges.DefaultKey);
        Check("not-a-preset", today.AddDays(-6), today, today.AddDays(-13), today.AddDays(-7));
        Check(null, today.AddDays(-6), today, today.AddDays(-13), today.AddDays(-7));
    }

    private static LiveResponse Response(
        string key,
        string source,
        string? model,
        long endMs,
        long input = 100,
        long output = 20,
        long cached = 0,
        long cacheWrite = 0,
        long reasoning = 0,
        long? start = null,
        bool final = true) => new(
        key, source, "agent", "session", model, start, endMs, input, cached, cacheWrite, output,
        reasoning, null, final);

    private static DailyUsageRow Row(
        string day,
        string source = "codex",
        string model = "m",
        long requests = 1,
        long input = 0,
        long output = 0,
        long measuredOutput = 0,
        long measuredMs = 0,
        long cost = 0,
        long unpriced = 0) => new(
        Day: day,
        SourceId: source,
        Model: model,
        Requests: requests,
        InputTokens: input,
        CachedInputTokens: 0,
        CacheWriteInputTokens: 0,
        OutputTokens: output,
        ReasoningTokens: 0,
        MeasuredOutputTokens: measuredOutput,
        MeasuredMs: measuredMs,
        CostMicroUsd: cost,
        UnpricedRequests: unpriced);

    /// <summary>指定本地日期正午的 Unix 毫秒；不管测试机在什么时区，都稳稳落在同一天。</summary>
    private static long LocalNoon(DateOnly day)
    {
        var local = day.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Local);
        return new DateTimeOffset(local).ToUnixTimeMilliseconds();
    }
}
