using System.Text;
using KoiDial.History;
using KoiDial.Live;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace KoiDial.Core.Tests;

public sealed class IncrementalIndexTests : IDisposable
{
    private readonly LiveTestHome _home = new();
    private string Store => Path.Combine(_home.Root, DailyUsageStore.DefaultFileName);
    private long T => _home.T0;
    private HistoryLogReader Reader(bool watch = false) =>
        new(_home.CodexHome, _home.DshHome, watch, _home.Root);
    private DailyUsageHistory History(HistoryLogReader reader) => new(Store, reader, nowMs: () => _home.Now);
    private string Usage(string id, int output, long offset = 1000) =>
        LiveTestHome.CodexModernUsage(T + offset, id, "thread", "model", 10, output);

    public void Dispose() => _home.Dispose();

    [Fact]
    public async Task Old_subagent_checkpoints_recover_parent_links_once_without_rebuilding_the_parent()
    {
        _home.WriteCodex("sessions/main.jsonl", [LiveTestHome.CodexMeta(T, "thread"), Usage("parent", 25)]);
        _home.WriteCodex("sessions/child.jsonl", [
            LiveTestHome.CodexEnvelope(T, "session_meta", new()
            {
                ["id"] = "child",
                ["source"] = new { subagent = new { thread_spawn = new { parent_thread_id = "thread" } } }
            }),
            LiveTestHome.CodexModernUsage(T + 2000, "child-key", "child", "model", 10, 40)]);
        _home.WriteCodex("sessions/unknown.jsonl",
            [LiveTestHome.CodexMeta(T, "unknown", threadSource: "subagent")]);
        using (var first = Reader()) await History(first).RefreshAsync(true, false, 0);
        using (var db = new SqliteConnection($"Data Source={Path.ChangeExtension(Store, ".sqlite3")};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE files SET checkpoint = json_remove(
                    json_set(checkpoint, '$.Parser', json_remove(json_extract(checkpoint,'$.Parser'),
                        '$.ParentSessionId') || ''), '$.Agent.ParentSessionId', '$.ParentLinkChecked')
                """;
            Assert.Equal(3, command.ExecuteNonQuery());
        }
        using (var reader = Reader())
        {
            var history = History(reader);
            await history.RefreshAsync(true, false, 0);
            Assert.Equal(0, reader.LastRead.RebuiltFiles);
            var read = await reader.ReadLiveAsync(_home.Now, true, false);
            Assert.Equal(2, reader.LastRead.RebuiltFiles);
            Assert.Equal("thread", read.Agents.Single(a => a.SessionId == "child").ParentSessionId);
            Assert.True(read.Agents.Single(a => a.SessionId == "unknown").IsSubagent);
            Assert.Equal(65, read.Responses.Sum(r => r.OutputTokens));
        }
        using var restarted = Reader();
        History(restarted);
        var again = await restarted.ReadLiveAsync(_home.Now, true, false);
        Assert.Equal(0, restarted.LastRead.RebuiltFiles);
        Assert.Equal("thread", again.Agents.Single(a => a.SessionId == "child").ParentSessionId);
    }

    [Fact]
    public async Task Restart_reuses_unmodified_files_and_only_reads_appended_bytes_across_views()
    {
        var path = _home.WriteCodex("sessions/a.jsonl", [
            LiveTestHome.CodexMeta(T, "thread"),
            new string(' ', 100_000), Usage("a", 12), LiveTestHome.CodexTaskStarted(T + 2000)]);
        _home.WriteCodex("sessions/b.jsonl", [Usage("b", 10)]);
        using (var initial = Reader())
        {
            await History(initial).RefreshAsync(true, false, 0);
            Assert.Equal(2, initial.LastRead.RebuiltFiles);
        }

        using var reader = Reader();
        var history = History(reader);
        var same = await history.RefreshAsync(true, false, 0);
        Assert.False(same.ScannedLogs);
        Assert.Equal(0, reader.LastRead.ContentBytes);
        Assert.Equal(0, reader.LastRead.VerificationBytes);
        var old = new FileInfo(path).Length;
        _home.AppendLines(path, [Usage("c", 20, 4000)], _home.Now + 1000);
        var live = await reader.ReadLiveAsync(_home.Now, true, false);
        Assert.Equal(new FileInfo(path).Length - old, reader.LastRead.ContentBytes);
        Assert.Equal(1, reader.LastRead.ResumedFiles);
        Assert.InRange(reader.LastRead.VerificationBytes, 1, 4096);
        Assert.Equal(T + 2000, live.Responses.Last().StartMs);
        var result = await history.RefreshAsync(true, false, 0);
        Assert.Equal(42, Assert.Single(result.Rows).OutputTokens);
        Assert.Equal(0, reader.LastRead.ContentBytes);
        Assert.Equal(3, (await reader.ReadAllAsync(true, false)).Responses.Count);
        Assert.Equal(0, reader.LastRead.ContentBytes);
    }

    [Fact]
    public async Task Restart_restores_legacy_counters_and_pending_request()
    {
        var path = _home.WriteCodex("sessions/a.jsonl", [
            LiveTestHome.CodexMeta(T, "thread"), LiveTestHome.CodexTurnContext(T + 100, "legacy"),
            LiveTestHome.CodexLegacyTokenCount(T + 1000, LiveTestHome.Usage(100, 20, total: 120), null),
            LiveTestHome.CodexTaskStarted(T + 2000), LiveTestHome.CodexReasoning(T + 2200)]);
        using (var first = Reader()) await History(first).RefreshAsync(true, false, 0);
        _home.AppendLines(path, [LiveTestHome.CodexLegacyTokenCount(T + 4000,
            LiveTestHome.Usage(150, 30, total: 180), null)], _home.Now + 1000);
        using var reader = Reader();
        var history = History(reader);
        var response = (await reader.ReadAllAsync()).Responses.Last();
        Assert.Equal(1, reader.LastRead.ResumedFiles);
        Assert.Equal(50, response.InputTokens);
        Assert.Equal(10, response.OutputTokens);
        Assert.Equal("legacy", response.Model);
        Assert.Equal(T + 2000, response.StartMs);
        Assert.Equal(T + 2200, response.FirstContentMs);
        Assert.Equal(30, Assert.Single((await history.RefreshAsync(true, false, 0)).Rows).OutputTokens);
    }

    [Fact]
    public async Task Replacements_of_equal_and_greater_length_rebuild_only_the_affected_file()
    {
        _home.WriteCodex("sessions/a.jsonl", [Usage("a", 100)]);
        _home.WriteCodex("sessions/b.jsonl", [Usage("b", 30)]);
        using var reader = Reader();
        var history = History(reader);
        await history.RefreshAsync(true, false, 0);
        _home.WriteCodex("sessions/a.jsonl", [Usage("a", 900)], _home.Now + 1000);
        var live = await reader.ReadLiveAsync(_home.Now, true, false);
        Assert.Equal(930, live.Responses.Sum(r => r.OutputTokens));
        Assert.Equal(1, reader.LastRead.RebuiltFiles);
        Assert.Equal(930, Assert.Single((await history.RefreshAsync(true, false, 0)).Rows).OutputTokens);
        _home.WriteCodex("sessions/a.jsonl", [Usage("c", 101), Usage("d", 120)], _home.Now + 2000);
        var rewritten = await history.RefreshAsync(true, false, 0);
        Assert.Equal(1, reader.LastRead.RebuiltFiles);
        Assert.Equal(251, Assert.Single(rewritten.Rows).OutputTokens);
        _home.WriteCodex("sessions/a.jsonl", [Usage("e", 3)], _home.Now + 3000);
        Assert.Equal(33, Assert.Single((await history.RefreshAsync(true, false, 0)).Rows).OutputTokens);
    }

    [Fact]
    public async Task Removing_a_file_then_appending_and_restoring_a_copy_preserves_contributions_once()
    {
        var a = _home.WriteCodex("sessions/a.jsonl", [Usage("a", 100)]);
        var b = _home.WriteCodex("sessions/b.jsonl", [Usage("b", 20)]);
        using (var reader = Reader()) await History(reader).RefreshAsync(true, false, 0);
        File.Delete(b);
        _home.AppendLines(a, [Usage("c", 30)], _home.Now + 1000);
        using var after = Reader();
        var history = History(after);
        var row = Assert.Single((await history.RefreshAsync(true, false, 0)).Rows);
        Assert.Equal(3, row.Requests);
        Assert.Equal(150, row.OutputTokens);
        _home.WriteCodex("archived_sessions/copy.jsonl", [Usage("b", 20)]);
        Assert.Equal(row, Assert.Single((await history.RefreshAsync(true, false, 0)).Rows));
    }

    [Fact]
    public async Task Migration_preserves_missing_history_and_detects_append_since_last_json()
    {
        var path = _home.WriteCodex("sessions/a.jsonl", [Usage("a", 100)]);
        var b = _home.WriteCodex("sessions/b.jsonl", [Usage("b", 20)]);
        using var original = Reader();
        var all = await original.ReadAllAsync();
        var old = DailyUsageAggregator.Aggregate(all.Responses).Single();
        var missing = old with { Day = "2020-01-02", SourceId = "dsh" };
        new DailyUsageStore(Store).Save(new(1, _home.Now, 0, [missing, old], all.Files));
        var json = File.ReadAllBytes(Store);
        File.Delete(b);
        _home.AppendLines(path, [Usage("c", 30)], _home.Now + 1000);
        for (var i = 0; i < 2; i++)
        {
            using var reader = Reader();
            var history = History(reader);
            var rows = (await history.RefreshAsync(true, true, 0)).Rows;
            Assert.Equal(2, rows.Count);
            Assert.Equal(missing, rows[0]);
            Assert.Equal(3, rows[1].Requests);
            Assert.Equal(150, rows[1].OutputTokens);
            Assert.Equal(json, File.ReadAllBytes(Store + ".pre-sqlite.bak"));
            if (i == 1) Assert.Equal(0, reader.LastRead.ContentBytes);
        }
    }

    [Fact]
    public async Task Interrupted_json_export_is_repaired_from_sqlite_even_after_source_disappears()
    {
        var a = _home.WriteCodex("sessions/a.jsonl", [Usage("a", 100)]);
        using (var first = Reader())
        {
            var history = History(first);
            await history.RefreshAsync(true, false, 0);
            _home.AppendLines(a, [Usage("b", 33)], _home.Now + 1000);
            // 实时页提交事件，但还没有机会刷新日报就退出。
            await first.ReadLiveAsync(_home.Now, true, false);
        }
        File.Delete(a);
        File.Delete(Store);
        using var reader = Reader();
        var rows = (await History(reader).RefreshAsync(true, false, 0)).Rows;
        Assert.Equal(133, Assert.Single(rows).OutputTokens);
        Assert.Equal(rows.ToArray(), new DailyUsageStore(Store).Load().Rows.ToArray());
    }

    [Fact]
    public async Task Partial_json_and_raw_request_keys_are_not_saved_to_disk()
    {
        const string secret = "secret-never-save-this-body";
        const string key = "request-id-must-not-appear-verbatim";
        var partial = Usage(key, 36);
        var path = _home.WriteCodex("sessions/a.jsonl", [
            LiveTestHome.CodexEnvelope(T, "response_item", new() { ["content"] = secret })]);
        File.AppendAllText(path, partial[..^5]);
        string database;
        using (var first = Reader())
        {
            var history = History(first);
            database = history.IndexPath;
            Assert.Empty((await history.RefreshAsync(true, false, 0)).Rows);
        }
        File.AppendAllText(path, partial[^5..] + "\n");
        using (var second = Reader())
        {
            var row = Assert.Single((await History(second).RefreshAsync(true, false, 0)).Rows);
            Assert.Equal(36, row.OutputTokens);
            Assert.Equal(1, second.LastRead.ResumedFiles);
        }
        foreach (var file in new[] { database, Store })
        {
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain(key, text);
        }
    }

    [Fact]
    public async Task Restart_handles_both_an_unfinished_frame_and_a_line_split_across_frames()
    {
        var a = LiveTestHome.DshHeader(T, "s") + "\n" + LiveTestHome.DshStepStart(T + 100, 1) + "\n";
        var b = LiveTestHome.DshAssistantMessage(T + 2000, 2, "id", "model", 50, 30);
        using var compressor = new Compressor();
        var frame = compressor.Wrap(Encoding.UTF8.GetBytes(a + b[..20])).ToArray();
        var tail = LiveTestHome.ZstdFrame(b[20..]);
        var path = _home.DshFile("sessions/session.v4.jsonl.zstd");
        LiveTestHome.WriteBytes(path, [.. frame, .. tail[..8]], _home.Now);
        using (var first = Reader())
        {
            Assert.Empty((await History(first).RefreshAsync(false, true, 0)).Rows);
        }
        LiveTestHome.AppendBytes(path, tail[8..], _home.Now + 500);
        using var second = Reader();
        var history = History(second);
        var response = Assert.Single((await second.ReadLiveAsync(_home.Now, false, true)).Responses);
        Assert.Equal(T + 100, response.StartMs);
        Assert.Equal(1, second.LastRead.ResumedFiles);
        Assert.Equal(30, Assert.Single((await history.RefreshAsync(false, true, 0)).Rows).OutputTokens);
    }

    [Fact]
    public async Task WorkBuddy_resumes_and_deduplicates_across_restart_without_joining_codex_daily_totals()
    {
        var root = Directory.CreateDirectory(Path.Combine(_home.Root, ".workbuddy-ai", "projects"));
        var path = Path.Combine(root.FullName, "session.jsonl");
        string Message(string id) => System.Text.Json.JsonSerializer.Serialize(new
        {
            timestamp = T, providerData = new { messageId = id, usage = new { inputTokens = 40, outputTokens = 5 } }
        }) + "\n";
        File.WriteAllText(path, Message("a"));
        using (var reader = Reader())
        {
            History(reader);
            Assert.Single(await reader.ReadWorkBuddyAsync(DateTime.UnixEpoch, true, false));
        }
        var tail = Message("a") + Message("b");
        File.AppendAllText(path, tail);
        using var after = Reader();
        var history = History(after);
        var events = await after.ReadWorkBuddyAsync(DateTime.UnixEpoch, true, false);
        Assert.Equal(2, events.Count);
        Assert.Equal(Encoding.UTF8.GetByteCount(tail), after.LastRead.ContentBytes);
        Assert.Empty((await history.RefreshAsync(true, true, 0)).Rows);
    }

    [Fact]
    public async Task Failed_sqlite_write_rolls_back_both_events_and_position_and_can_retry()
    {
        var path = _home.WriteCodex("sessions/a.jsonl", [Usage("a", 100)]);
        using var reader = Reader();
        var history = History(reader);
        var first = await history.RefreshAsync(true, false, 0);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = history.IndexPath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail BEFORE INSERT ON files BEGIN SELECT RAISE(ABORT,'test'); END";
        command.ExecuteNonQuery();
        _home.AppendLines(path, [Usage("b", 10)], _home.Now + 1000);
        await Assert.ThrowsAsync<SqliteException>(() => history.RefreshAsync(true, false, 0));
        Assert.Equal(first.Rows.ToArray(), new DailyUsageStore(Store).Load().Rows.ToArray());
        command.CommandText = "SELECT count(*) FROM events WHERE kind=0";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "DROP TRIGGER fail";
        command.ExecuteNonQuery();
        Assert.Equal(110, Assert.Single((await history.RefreshAsync(true, false, 0)).Rows).OutputTokens);
        Assert.Equal(1, reader.LastRead.ResumedFiles);
    }

    [Fact]
    public async Task File_watcher_updates_an_appended_file_without_polling_the_tree_on_live_ticks()
    {
        var path = _home.WriteCodex("sessions/a.jsonl", [Usage("a", 30)]);
        using var reader = Reader(watch: true);
        History(reader);
        await reader.ReadLiveAsync(_home.Now, true, false);
        await reader.ReadLiveAsync(_home.Now + 500, true, false);
        Assert.Equal(0, reader.LastRead.DirectoryScans);
        Assert.Equal(0, reader.LastRead.ContentBytes);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.LogsChanged += () => signal.TrySetResult();
        _home.AppendLines(path, [Usage("b", 20)], _home.Now + 1000);
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await reader.ProcessChangesAsync(true, false, false, false);
        Assert.Equal(1, reader.LastRead.ResumedFiles);
        Assert.Equal(0, reader.LastRead.DirectoryScans);
        var live = await reader.ReadLiveAsync(_home.Now + 1000, true, false);
        Assert.Equal(2, live.Responses.Count);
        Assert.Equal(0, reader.LastRead.ContentBytes);
    }

    [Fact]
    public async Task Quota_filter_and_subagent_ordinal_survive_restart_before_the_next_history_refresh()
    {
        string Quota(int ordinal, long ts) => LiveTestHome.CodexEnvelope(ts, "event_msg", new()
        {
            ["type"] = "token_count",
            ["rate_limits"] = new { primary = new { used_percent = 25, window_minutes = 300 } }
        }, ordinal);
        var path = _home.WriteCodex("sessions/a.jsonl", [LiveTestHome.CodexMeta(T, "thread", startOrdinal: 7)]);
        using (var first = Reader()) await History(first).RefreshAsync(true, false, 0);
        _home.AppendLines(path, [Quota(6, T + 1000), Quota(7, T + 2000)], _home.Now + 1000);
        using var reader = Reader();
        var history = History(reader);
        var result = await reader.ReadAsync(T, T + 3000, true, false);
        Assert.Equal(T + 2000, Assert.Single(result.QuotaObservations).ObservedMs);
        Assert.Equal(1, reader.LastRead.ResumedFiles);
        await history.RefreshAsync(true, false, 0);
        Assert.Equal(0, reader.LastRead.ContentBytes);
        using var reopened = Reader();
        History(reopened);
        Assert.Equal(result.QuotaObservations.ToArray(), (await reopened.ReadAllAsync()).QuotaObservations.ToArray());
        Assert.Equal(0, reopened.LastRead.ContentBytes);
    }

    [Fact]
    public async Task Concurrent_views_share_one_checkpoint_and_keep_request_ownership_across_ranges()
    {
        var a = _home.WriteCodex("sessions/a.jsonl", [Usage("a", 100)]);
        _home.WriteCodex("sessions/b.jsonl", [Usage("a", 500, 5000)], _home.Now + 500);
        using var reader = Reader();
        var history = History(reader);
        await history.RefreshAsync(true, false, 0);
        _home.AppendLines(a, [Usage("b", 10, 3000)], _home.Now + 1000);
        var live = reader.ReadLiveAsync(_home.Now, true, false);
        var quota = reader.ReadAsync(T + 4000, T + 7000, true, false);
        var daily = history.RefreshAsync(true, false, 0);
        await Task.WhenAll(live, quota, daily);
        Assert.Equal(110, (await live).Responses.Sum(x => x.OutputTokens));
        Assert.Empty((await quota).Responses);
        Assert.Equal(110, Assert.Single((await daily).Rows).OutputTokens);
    }

    [Fact]
    public async Task Complete_frames_are_never_decoded_again_after_reopen()
    {
        var prior = LiveTestHome.ZstdFrame(LiveTestHome.DshHeader(T, "s") + "\n" +
            LiveTestHome.DshStepStart(T + 100, 1));
        var tail = LiveTestHome.ZstdFrame(LiveTestHome.DshAssistantMessage(T + 1000, 2, "id", "m", 55, 22));
        var path = _home.DshFile("sessions/session.v4.jsonl.zstd");
        LiveTestHome.WriteBytes(path, prior, _home.Now);
        using (var first = Reader()) await History(first).RefreshAsync(false, true, 0);
        LiveTestHome.AppendBytes(path, tail, _home.Now + 500);
        using var after = Reader();
        History(after);
        var response = Assert.Single((await after.ReadAllAsync()).Responses);
        Assert.Equal(T + 100, response.StartMs);
        Assert.Equal(tail.Length, after.LastRead.ContentBytes);
        Assert.Equal(1, after.LastRead.ResumedFiles);
    }

    [Fact]
    public async Task Failed_archive_replacement_keeps_previous_history_and_is_retried()
    {
        var path = _home.CodexFile("archived_sessions/test.jsonl.zst");
        LiveTestHome.WriteBytes(path, LiveTestHome.ZstdFrame(Usage("a", 20)), _home.Now);
        using var reader = Reader();
        var history = History(reader);
        await history.RefreshAsync(true, false, 0);
        LiveTestHome.WriteBytes(path, [1, 2, 3], _home.Now + 1000);
        var failed = await history.RefreshAsync(true, false, 0);
        Assert.Empty(failed.Snapshot.Files);
        Assert.Equal(20, Assert.Single(failed.Rows).OutputTokens);
        LiveTestHome.WriteBytes(path, LiveTestHome.ZstdFrame(Usage("b", 99)), _home.Now + 2000);
        var fixedArchive = await history.RefreshAsync(true, false, 0);
        Assert.Equal(99, Assert.Single(fixedArchive.Rows).OutputTokens);
        Assert.Single(fixedArchive.Snapshot.Files);
    }

    [Fact]
    public async Task Forced_rescan_repairs_an_in_place_edit_with_preserved_metadata()
    {
        var file = _home.WriteCodex("sessions/a.jsonl", [Usage("a", 10)]);
        using var reader = Reader();
        var history = History(reader);
        await history.RefreshAsync(true, false, 0);
        var before = new FileInfo(file).Length;
        _home.WriteCodex("sessions/a.jsonl", [Usage("a", 88)]);
        Assert.Equal(before, new FileInfo(file).Length);
        var refreshed = await history.RefreshAsync(true, false, 0, force: true);
        Assert.Equal(1, reader.LastRead.RebuiltFiles);
        Assert.Equal(88, Assert.Single(refreshed.Rows).OutputTokens);
    }

    [Fact]
    public async Task Midnight_cache_expires_only_the_old_responses_without_rereading()
    {
        var midnight = _home.Day;
        _home.WriteCodex("sessions/a.jsonl", [
            LiveTestHome.CodexModernUsage(midnight - 1200000, "a", "s", "m", 10, 3),
            LiveTestHome.CodexModernUsage(midnight + 1000, "b", "s", "m", 10, 8)]);
        using var reader = Reader(watch: true);
        var first = await reader.ReadLiveAsync(midnight + 5000, true, false);
        Assert.Equal(2, first.Responses.Count);
        var later = await reader.ReadLiveAsync(midnight + 700000, true, false);
        Assert.Equal(8, Assert.Single(later.Responses).OutputTokens);
        Assert.Equal(1, later.Sources.Single(s => s.SourceId == "codex").ResponseCount);
        Assert.Equal(0, reader.LastRead.DirectoryScans);
        Assert.Equal(0, reader.LastRead.ContentBytes);
    }
}
