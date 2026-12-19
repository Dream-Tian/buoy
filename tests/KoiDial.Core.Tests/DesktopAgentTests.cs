using System.Text;
using System.Text.Json;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Settings;
using Microsoft.Data.Sqlite;

namespace KoiDial.Core.Tests;

public sealed class DesktopAgentTests : IDisposable
{
    private readonly LiveTestHome _home = new();
    private static readonly string[] AntigravityOnly = [LiveSources.Antigravity];
    private const string Conversation = "51db4561-d316-4777-b779-c1316c1010ff";
    private HistoryLogReader Reader(bool watch = false) => new(userHome: _home.Root, watch: watch);
    private DailyUsageHistory History(HistoryLogReader reader) =>
        new(Path.Combine(_home.Root, "history.json"), reader, nowMs: () => _home.Now);

    private string Write(string path, params string[] lines)
    {
        var file = Path.Combine(_home.Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllLines(file, lines);
        _home.SetMtime(file, _home.Now);
        return file;
    }

    private string Output(string id, long tokens, string type = "function_call", long? at = null) => JsonSerializer.Serialize(new
    {
        timestamp = at ?? _home.T0 + 3000, type, callId = "call", sessionId = "session",
        providerData = new
        {
            messageId = id, model = "custom:glm-5.3",
            usage = new { inputTokens = 200, outputTokens = tokens, requests = 1 },
            rawUsage = new { cache_read_input_tokens = 80, cache_creation_input_tokens = 10 }
        }
    });

    [Fact]
    public async Task WorkBuddy_editions_have_independent_switches_and_request_keys()
    {
        var user = JsonSerializer.Serialize(new { timestamp = _home.T0, type = "message", role = "user" });
        Write(".workbuddy/projects/p/a.jsonl", user, Output("shared", 12), Output("shared", 15, "model-usage"));
        Write(".workbuddy-ai/projects/p/a.jsonl", user, Output("shared", 21));
        Write(".codebuddy/projects/p/a.jsonl", user, Output("shared", 30));
        Write(".workbuddy/projects/cloud/mirror.jsonl", Output("cloud", 3));
        Write(".workbuddy/projects/p/a/subagents/workflows/w/journal.jsonl", Output("ignore", 1));
        Write(".workbuddy-ai/projects/p/a/subagents/agent-1.jsonl", Output("child", 4));
        using var reader = Reader();
        string[] sources = [LiveSources.WorkBuddy, LiveSources.WorkBuddyAi, LiveSources.CodeBuddy];
        var live = await reader.ReadLiveAsync(_home.Now, sources);
        Assert.Equal(4, live.Responses.Count);
        Assert.True(live.Agents.Single(a => a.Id.EndsWith("agent-1.jsonl")).IsSubagent);
        var china = Assert.Single(live.Responses.Where(r => r.SourceId == LiveSources.WorkBuddy));
        Assert.Equal(_home.T0, china.StartMs);
        Assert.Equal(15, china.OutputTokens);
        Assert.Equal(80, china.CachedInputTokens);
        Assert.Equal(10, china.CacheWriteInputTokens);
        var selected = new CrossAppSettings()
            .WithDetectedLiveSources([LiveSources.WorkBuddy, LiveSources.WorkBuddyAi])
            .WithLiveSource(LiveSources.WorkBuddy, false);
        Assert.True(selected.IsLiveSourceEnabled(LiveSources.WorkBuddyAi));
        var only = await reader.ReadAllAsync([LiveSources.WorkBuddyAi]);
        Assert.Equal(2, only.Responses.Count);
        Assert.All(only.Responses, item => Assert.Equal("workbuddy-ai", item.SourceId));

        var report = await History(reader).RefreshAsync(sources, 0);
        Assert.Equal(4, report.Rows.Sum(r => r.Requests));
        Assert.Equal(25, Assert.Single(DailyUsageReports.FilterByModels(report.Rows, ["WorkBuddy AI · glm-5.3"])).OutputTokens);
    }

    [Fact]
    public async Task WorkBuddy_restarts_resume_an_open_request_and_update_usage_without_counting_twice()
    {
        var path = Write(".workbuddy/projects/p/log.jsonl", Output("shared", 10));
        using (var reader = Reader())
        {
            Assert.Equal(10, Assert.Single((await History(reader).RefreshAsync([LiveSources.WorkBuddy], 0)).Rows).OutputTokens);
        }
        _home.AppendLines(path, [Output("shared", 16, "model-usage")], _home.Now + 1000);
        using var after = Reader();
        var result = await History(after).RefreshAsync([LiveSources.WorkBuddy], 0);
        Assert.Equal(1, after.LastRead.ResumedFiles);
        var row = Assert.Single(result.Rows);
        Assert.Equal(1, row.Requests);
        Assert.Equal(16, row.OutputTokens);
    }

    [Fact]
    public async Task WorkBuddy_history_and_compatibility_cache_share_retention_and_rebuild()
    {
        string[] sources = [LiveSources.WorkBuddy];
        Write(".workbuddy/projects/p/log.jsonl",
            Output("past", 15, at: _home.T0 - 2 * 86_400_000),
            Output("now", 10));
        using var reader = Reader();
        var history = History(reader);
        Assert.Equal(2, (await history.RefreshAsync(sources, 0)).Rows.Count);
        Assert.Equal(10, Assert.Single((await history.RefreshAsync(sources, 1)).Rows).OutputTokens);
        Assert.Equal(10, Assert.Single(await reader.ReadWorkBuddyAsync(DateTime.UnixEpoch, false, true)).OutputTokens);
        var restored = await history.RefreshAsync(sources, 0);
        Assert.Equal(2, restored.Rows.Sum(r => r.Requests));
        var rebuilt = await history.ClearAndRefreshAsync(sources, 0);
        Assert.Equal(restored.Rows, rebuilt.Rows);
        Assert.Equal(2, (await reader.ReadWorkBuddyAsync(DateTime.UnixEpoch, false, true)).Count);
    }

    private string PathFor(string store, string name = Conversation)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_home.Root, ".gemini", store, "conversations"));
        return Path.Combine(folder.FullName, name + ".db");
    }

    private static SqliteConnection Create(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Execute(db, """
            CREATE TABLE steps(idx INTEGER,step_type INTEGER,status INTEGER,metadata BLOB);
            CREATE TABLE gen_metadata(idx INTEGER,data BLOB);
            CREATE TABLE trajectory_metadata_blob(data BLOB);
            CREATE TABLE executor_metadata(idx INTEGER,data BLOB);
            """);
        return db;
    }

    private static void Execute(SqliteConnection db, string sql, params object[] values)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$" + i, values[i]);
        cmd.ExecuteNonQuery();
    }

    private static byte[] Varint(long value)
    {
        var result = new List<byte>();
        while (value >= 128)
        {
            result.Add((byte)((value & 127) | 128));
            value >>= 7;
        }
        result.Add((byte)value);
        return result.ToArray();
    }

    private static byte[] Number(int field, long value) => [.. Varint(field * 8), .. Varint(value)];
    private static byte[] Bytes(int field, byte[] value) => [.. Varint(field * 8 + 2), .. Varint(value.Length), .. value];
    private static byte[] Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));
    private static byte[] Time(int field, long ms) => Bytes(field,
        [.. Number(1, ms / 1000), .. Number(2, ms % 1000 * 1_000_000)]);

    private byte[] Metadata(string id, long output = 30) =>
        [.. Time(1, _home.T0), .. Time(7, _home.T0 + 1250), .. Time(8, _home.T0 + 2000),
         .. Bytes(9, [.. Number(2, 150), .. Number(3, output), .. Number(5, 50), .. Number(9, 11),
                     .. Number(10, 19), .. Text(11, id)])];

    [Fact]
    public async Task Antigravity_reads_native_stores_skips_copies_and_counts_cached_input_and_thinking_once()
    {
        var desktop = PathFor("antigravity");
        using (var db = Create(desktop))
        {
            Execute(db, "INSERT INTO steps VALUES (200,15,3,$0),(201,15,8,$1),(202,23,3,$2)",
                Metadata("a"), Metadata("inflight"), Metadata("checkpoint"));
            byte[] generation = [.. Bytes(2, Varint(200)),
                .. Bytes(1, [.. Bytes(4, new byte[1_200_000]), .. Text(19, "gemini-3.8-flash-n")])];
            Execute(db, "INSERT INTO gen_metadata VALUES(0,$0)", generation);
            Execute(db, "INSERT INTO trajectory_metadata_blob VALUES($0)", Text(7, "file:///work/test%20folder"));
        }
        File.Copy(desktop, PathFor("antigravity-ide"));
        using (var db = Create(PathFor("antigravity-cli")))
        {
            Execute(db, "INSERT INTO steps VALUES (1,15,3,$0),(2,15,6,$1)", Metadata("a"), Metadata("b", 0));
            Execute(db, "INSERT INTO executor_metadata VALUES (0,$0)",
                (byte[])[.. Number(1, 4), .. Number(3, 2), .. Bytes(10, Bytes(1, Text(28, "glm-5.3")))]);
        }
        File.Copy(desktop, PathFor("antigravity", "notes"));
        File.Copy(desktop, PathFor("antigravity-backup"));
        _home.SetMtime(desktop, _home.Now - 2000);
        _home.SetMtime(PathFor("antigravity-ide"), _home.Now - 1000);
        _home.SetMtime(PathFor("antigravity-cli"), _home.Now);
        _home.SetMtime(PathFor("antigravity", "notes"), _home.Now);
        _home.SetMtime(PathFor("antigravity-backup"), _home.Now);
        using var reader = Reader();
        var history = History(reader);
        var live = await reader.ReadLiveAsync(_home.Now, AntigravityOnly);
        Assert.Equal(3, live.Agents.Count);
        Assert.Equal(2, live.Responses.Count);
        Assert.Equal("test folder", live.Agents.Single(a => a.Id == desktop).Project);
        var row = live.Responses.Single(r => r.AgentId == desktop);
        Assert.Equal(_home.T0 + 1250, row.EndMs);
        Assert.Equal(_home.T0, row.StartMs);
        Assert.Equal(200, row.InputTokens);
        Assert.Equal(50, row.CachedInputTokens);
        Assert.Equal(30, row.OutputTokens);
        Assert.Equal(11, row.ReasoningTokens);
        Assert.Equal("gemini-3.8-flash-n", row.Model);
        var aborted = live.Responses.Single(r => r.AgentId == PathFor("antigravity-cli"));
        Assert.Null(aborted.StartMs);
        Assert.Equal("glm-5.3", aborted.Model);
        Assert.Equal(30, aborted.OutputTokens);
        var report = await history.RefreshAsync(AntigravityOnly, 0);
        Assert.Equal(2, report.Rows.Sum(r => r.Requests));
        Assert.Equal(0, report.Rows.Sum(r => r.UnpricedRequests));
        Assert.Equal(0, reader.LastRead.RebuiltFiles);
        Assert.Empty((await reader.ReadAllAsync([LiveSources.Gemini])).Responses);
    }

    [Fact]
    public async Task Antigravity_wal_only_updates_replace_the_step_and_do_not_change_the_source()
    {
        var path = PathFor("antigravity");
        using var db = Create(path);
        Execute(db, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        Execute(db, "INSERT INTO steps VALUES(1,15,8,$0)", Metadata("a"));
        _home.SetMtime(path, _home.Now);
        using var reader = Reader(watch: true);
        var history = History(reader);
        var first = await reader.ReadLiveAsync(_home.Now, AntigravityOnly);
        Assert.Equal(LiveAgentPhase.Generating, Assert.Single(first.Agents).Phase);
        Assert.Empty(first.Responses);
        var original = File.GetLastWriteTimeUtc(path);
        Execute(db, "UPDATE steps SET status=3; INSERT INTO gen_metadata VALUES(1,$0)",
            (byte[])[.. Number(2, 1), .. Bytes(1, Text(21, "test-model"))]);
        Assert.Single((await reader.ReadLiveAsync(_home.Now, AntigravityOnly)).Responses);
        Assert.Equal(1, reader.LastRead.RebuiltFiles);
        Assert.Equal(0, reader.LastRead.DirectoryScans);
        var next = await history.RefreshAsync(AntigravityOnly, 0);
        Assert.Equal("test-model", Assert.Single(next.Rows).Model);
        Execute(db, "UPDATE steps SET metadata=$0; INSERT INTO gen_metadata VALUES(1,$1)", Metadata("a", 55),
            (byte[])[.. Number(2, 1), .. Bytes(1, Text(19, "corrected-model"))]);
        var final = await history.RefreshAsync(AntigravityOnly, 0);
        Assert.Equal(55, Assert.Single(final.Rows).OutputTokens);
        Assert.Equal("corrected-model", final.Rows.Single().Model);
        Assert.Equal(1, final.Rows.Single().Requests);
        Assert.Equal(original, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task Invalid_databases_corrupt_steps_and_copied_fork_history_are_isolated()
    {
        File.WriteAllText(PathFor("antigravity"), "not sqlite");
        using (var fork = Create(PathFor("antigravity-cli")))
        {
            Execute(fork, "INSERT INTO trajectory_metadata_blob VALUES ($0)", Time(2, _home.T0 + 3000));
            Execute(fork, "INSERT INTO steps VALUES(0,15,3,$0)", Metadata("copied"));
        }
        using (var db = Create(PathFor("antigravity-ide")))
        {
            Execute(db, "INSERT INTO steps VALUES(1,15,3,X'4800FF'),(2,15,3,$0)", Metadata("ok"));
        }
        using var reader = Reader();
        var found = await reader.ReadAllAsync(AntigravityOnly);
        Assert.Equal(1, found.MalformedLines);
        Assert.Equal("antigravity:ok", Assert.Single(found.Responses).Key);
        Assert.Equal(2, found.Files.Count);
    }

    public void Dispose() => _home.Dispose();
}
