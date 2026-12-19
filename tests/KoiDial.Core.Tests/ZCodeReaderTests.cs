using System.Text.Json;
using KoiDial.History;
using KoiDial.Live;
using Microsoft.Data.Sqlite;

namespace KoiDial.Core.Tests;

[CollectionDefinition("ZCodeEnvironment", DisableParallelization = true)]
public sealed class ZCodeEnvironmentCollection;

[Collection("ZCodeEnvironment")]
public sealed class ZCodeReaderTests : IDisposable
{
    private static readonly string[] Only = [LiveSources.ZCode];
    private readonly LiveTestHome _home = new();

    private static string DbPath(LiveTestHome home) =>
        Path.Combine(home.Root, ".zcode", "cli", "db", "db.sqlite");

    private static SqliteConnection Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void Exec(SqliteConnection connection, string sql,
        params (string Name, object? Value)[] args)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        Exec(connection, """
            CREATE TABLE session (
                id TEXT PRIMARY KEY, project_id TEXT NOT NULL, parent_id TEXT, slug TEXT NOT NULL,
                directory TEXT NOT NULL, title TEXT NOT NULL, version TEXT NOT NULL,
                time_created INTEGER NOT NULL, time_updated INTEGER NOT NULL,
                task_type TEXT NOT NULL DEFAULT 'interactive', time_deleted INTEGER, last_outcome TEXT);
            CREATE TABLE message (
                id TEXT PRIMARY KEY, session_id TEXT NOT NULL, time_created INTEGER NOT NULL,
                time_updated INTEGER NOT NULL, data TEXT NOT NULL, sequence INTEGER);
            CREATE TABLE part (
                id TEXT PRIMARY KEY, message_id TEXT NOT NULL, session_id TEXT NOT NULL,
                time_created INTEGER NOT NULL, time_updated INTEGER NOT NULL, data TEXT NOT NULL, sequence INTEGER);
            CREATE TABLE model_usage (
                id TEXT PRIMARY KEY, logical_request_id TEXT NOT NULL, attempt_index INTEGER NOT NULL DEFAULT 0,
                session_id TEXT NOT NULL, turn_id TEXT, parent_user_message_id TEXT, query_source TEXT NOT NULL,
                provider_id TEXT NOT NULL, model_id TEXT NOT NULL, variant TEXT, status TEXT NOT NULL,
                started_at INTEGER NOT NULL, completed_at INTEGER, duration_ms INTEGER,
                input_tokens INTEGER NOT NULL DEFAULT 0, output_tokens INTEGER NOT NULL DEFAULT 0,
                reasoning_tokens INTEGER NOT NULL DEFAULT 0, cache_creation_input_tokens INTEGER NOT NULL DEFAULT 0,
                cache_read_input_tokens INTEGER NOT NULL DEFAULT 0, raw_usage_json TEXT);
            """);
    }

    private static void InsertSession(SqliteConnection connection, string id, string? parent,
        string directory, long created, long updated)
    {
        Exec(connection, """
            INSERT INTO session(id,project_id,parent_id,slug,directory,title,version,time_created,time_updated)
            VALUES($id,'project',$parent,$id,$directory,'test','1',$created,$updated)
            """,
            ("$id", id), ("$parent", parent), ("$directory", directory),
            ("$created", created), ("$updated", updated));
    }

    private static void InsertUsage(SqliteConnection connection, string id, string sessionId,
        long started, long? completed, long duration, long input, long output, long reasoning,
        long cacheRead, long cacheWrite, string model = "glm-5.3", string status = "completed")
    {
        Exec(connection, """
            INSERT INTO model_usage(id,logical_request_id,attempt_index,session_id,query_source,provider_id,
                model_id,status,started_at,completed_at,duration_ms,input_tokens,output_tokens,reasoning_tokens,
                cache_creation_input_tokens,cache_read_input_tokens)
            VALUES($id,$id,0,$session,'main_turn','zai',$model,$status,$started,$completed,$duration,
                $input,$output,$reasoning,$write,$read)
            """,
            ("$id", id), ("$session", sessionId), ("$model", model), ("$status", status),
            ("$started", started), ("$completed", completed), ("$duration", duration),
            ("$input", input), ("$output", output), ("$reasoning", reasoning),
            ("$write", cacheWrite), ("$read", cacheRead));
    }

    private static void InsertMessage(SqliteConnection connection, string id, string sessionId,
        long created, long updated, object data)
    {
        Exec(connection, """
            INSERT INTO message(id,session_id,time_created,time_updated,data)
            VALUES($id,$session,$created,$updated,$data)
            """,
            ("$id", id), ("$session", sessionId), ("$created", created), ("$updated", updated),
            ("$data", JsonSerializer.Serialize(data)));
    }

    private static void InsertPart(SqliteConnection connection, string id, string messageId,
        string sessionId, long at, object data)
    {
        Exec(connection, """
            INSERT INTO part(id,message_id,session_id,time_created,time_updated,data)
            VALUES($id,$message,$session,$at,$at,$data)
            """,
            ("$id", id), ("$message", messageId), ("$session", sessionId),
            ("$at", at), ("$data", JsonSerializer.Serialize(data)));
    }

    private HistoryLogReader Reader() => new(userHome: _home.Root);

    private DailyUsageHistory History(HistoryLogReader reader) =>
        new(Path.Combine(_home.Root, "usage-history.json"), reader, nowMs: () => _home.Now + 1000);

    [Fact]
    public async Task Named_ZCode_parent_and_seven_children_form_one_selectable_conversation()
    {
        var path = DbPath(_home);
        var t = _home.Now - 4000;
        using var db = Open(path);
        CreateSchema(db);
        InsertSession(db, "main", null, "/work/buoy", t, t);
        Exec(db, "UPDATE session SET title=$name", ("$name", "  整理项目\n  名称与图标  "));
        InsertUsage(db, "parent", "main", t, t + 3000, 3000, 100, 300, 0, 50, 0);
        for (var i = 1; i <= 7; i++)
        {
            InsertSession(db, $"child{i}", "main", "/work/buoy", t, t);
            InsertUsage(db, $"r{i}", $"child{i}", t, t + 3000, 3000, 100, 30, 0, 90, 0);
        }
        Exec(db, "UPDATE session SET title='    ' WHERE id='child1'");
        _home.SetMtime(path, _home.Now);
        using var reader = Reader();
        var history = History(reader);
        var read = await reader.ReadLiveAsync(_home.Now, Only);
        var frame = new LiveSpeedEngine().Compute(read.Responses, read.Agents, _home.Now, _home.Day);
        var source = frame.Sources.Single(s => s.SourceId == LiveSources.ZCode);
        var group = Assert.Single(source.Conversations);
        Assert.Equal("整理项目 名称与图标", group.Agent.SessionTitle);
        Assert.Equal("buoy", group.Agent.Project);
        Assert.Equal(8, group.Members.Count);
        Assert.Equal(7, group.Members.Count(m => m.Agent.ParentSessionId == "main"));
        Assert.Null(group.Members.Single(m => m.Agent.SessionId == "child1").Agent.SessionTitle);
        Assert.Equal(510, group.OutputTokensToday);
        Assert.Equal(510, frame.OutputTokensToday);
        Assert.Equal(0.85, group.CacheHitRateToday!.Value, 8);
        Assert.Equal(8, group.RequestsToday);
        Assert.DoesNotContain("SessionTitle", JsonSerializer.Serialize(read));
        Assert.Equal(510, (await history.RefreshAsync(Only, 0)).Rows.Sum(row => row.OutputTokens));

        Exec(db, "UPDATE session SET title='重命名' WHERE id='main'");
        _home.SetMtime(path, _home.Now + 1000);
        var renamed = await reader.ReadLiveAsync(_home.Now + 1000, Only);
        Assert.Equal("重命名", renamed.Agents.Single(a => a.SessionId == "main").SessionTitle);
        Assert.Equal(read.Responses, renamed.Responses);
    }

    [Fact]
    public async Task Unchanged_old_database_reuses_live_snapshot_until_the_signature_changes()
    {
        var path = DbPath(_home);
        var t = _home.T0;
        using (var db = Open(path))
        {
            CreateSchema(db);
            InsertSession(db, "main", null, "/work/app", t, t);
            InsertUsage(db, "usage", "main", t, t + 1000, 1000, 100, 30, 0, 90, 0);
        }
        _home.SetMtime(path, _home.Now - 3 * 86_400_000L);
        using var reader = Reader();
        var first = await reader.ReadLiveAsync(_home.Now, Only);
        Assert.Single(first.Responses);
        var next = await reader.ReadLiveAsync(_home.Now + 500, Only);
        Assert.Same(first.Responses, next.Responses);
        using (var db = Open(path)) Exec(db, "UPDATE model_usage SET output_tokens=44");
        _home.SetMtime(path, _home.Now + 1000);
        Assert.Equal(44, Assert.Single((await reader.ReadLiveAsync(_home.Now + 1000, Only)).Responses).OutputTokens);
    }

    [Fact]
    public async Task ZCode_latest_valid_start_and_id_determine_phase_without_mixing_response_models()
    {
        var t = _home.T0;
        using (var db = Open(DbPath(_home)))
        {
            CreateSchema(db);
            InsertSession(db, "s", null, "/work/app", t, t);
            InsertUsage(db, "z", "s", t + 2000, null, 0, 0, 0, 0, 0, 0, "running-model", "running");
            InsertUsage(db, "a", "s", t + 2000, t + 3000, 1000, 100, 10, 0, 0, 0, "same-time");
            InsertUsage(db, "b", "s", t, t + 1000, 1000, 100, 35, 0, 0, 0, "early");
            InsertUsage(db, "x", "s", long.MaxValue, null, 0, 0, 0, 0, 0, 0, "invalid");
        }
        using var reader = Reader();
        var result = await reader.ReadLiveAsync(_home.Now, Only);
        var agent = Assert.Single(result.Agents);
        Assert.Equal("running-model", agent.Model);
        Assert.Equal(LiveAgentPhase.Generating, agent.Phase);
        Assert.Equal(t + 2000, agent.InFlightStartMs);
        Assert.Equal(new[] { "early", "same-time" }, result.Responses.Select(r => r.Model));
    }

    [Fact]
    public async Task ZCode_title_is_optional_and_parent_can_have_no_usage_or_message()
    {
        var path = DbPath(_home);
        var t = _home.T0;
        using (var db = Open(path))
        {
            CreateSchema(db);
            InsertSession(db, "main", null, "/work/buoy", t, t);
            InsertSession(db, "child", "main", "/work/buoy", t, t);
            InsertUsage(db, "r", "child", t, t + 1000, 1000, 100, 30, 0, 90, 0);
            Exec(db, "ALTER TABLE session DROP COLUMN title");
        }
        using var reader = Reader();
        var read = await reader.ReadLiveAsync(_home.Now, Only);
        var frame = new LiveSpeedEngine().Compute(read.Responses, read.Agents, _home.Now, _home.Day);
        var group = Assert.Single(frame.Sources.SelectMany(s => s.Conversations));
        Assert.Equal("main", group.Agent.SessionId);
        Assert.Null(group.Agent.SessionTitle);
        Assert.Equal(30, Assert.Single(group.Members).OutputTokensToday);
    }

    [Fact]
    public async Task ZCode_reads_model_usage_and_uses_latest_message_and_running_tool_for_phase()
    {
        var dbPath = DbPath(_home);
        var t = _home.Now - 6000;
        using (var db = Open(dbPath))
        {
            CreateSchema(db);
            InsertSession(db, "sess-main", null, "/Users/dev/projects/quasar", t, t + 5000);
            InsertSession(db, "sess-sub", "sess-main", "/Users/dev/projects/quasar-sub", t, t + 3000);
            InsertSession(db, "sess-running", null, "/Users/dev/work/other", t, t + 2500);
            InsertSession(db, "sess-tools", null, "/Users/dev/projects/quasar", t, t + 3000);
            InsertSession(db, "sess-gen", null, "/Users/dev/projects/quasar", t + 4500, t + 5000);

            InsertUsage(db, "r-main-1", "sess-main", t, t + 4000, 4000, 1200, 200, 50, 500, 100);
            InsertUsage(db, "r-main-2", "sess-main", t + 4200, t + 4700, 500, 300, 40, 0, 100, 0);
            InsertUsage(db, "r-sub", "sess-sub", t + 1000, t + 3000, 2000, 400, 90, 10, 100, 20,
                "GLM-5.1-Highspeed");
            InsertUsage(db, "r-running", "sess-running", t + 2000, null, 0, 0, 0, 0, 0, 0, status: "running");

            InsertMessage(db, "m-main", "sess-main", t + 500, t + 4000, new
            {
                role = "assistant",
                time = new { created = t + 500, completed = t + 4000 },
                modelId = "glm-5.3"
            });
            InsertMessage(db, "m-tools", "sess-tools", t + 2000, t + 3000, new
            {
                role = "assistant",
                time = new { created = t + 2000 },
                modelID = "glm-5.3"
            });
            InsertPart(db, "p-tools", "m-tools", "sess-tools", t + 2500, new
            {
                type = "tool",
                state = new { status = "running" }
            });
            InsertMessage(db, "m-gen", "sess-gen", t + 4500, t + 5000, new
            {
                role = "user",
                time = new { created = t + 4500 },
                modelId = "glm-5.3"
            });
        }

        _home.SetMtime(dbPath, _home.Now);
        using var reader = Reader();
        var live = await reader.ReadLiveAsync(_home.Now, Only);

        Assert.Equal(3, live.Responses.Count);
        var main = live.Responses.Single(row => row.Key == "zcode:r-main-1");
        Assert.Equal(LiveSources.ZCode, main.SourceId);
        Assert.Equal(dbPath + "#sess-main", main.AgentId);
        Assert.Equal("sess-main", main.SessionId);
        Assert.Equal("glm-5.3", main.Model);
        Assert.Equal(t, main.StartMs);
        Assert.Equal(t + 4000, main.EndMs);
        Assert.Equal(1200, main.InputTokens);
        Assert.Equal(500, main.CachedInputTokens);
        Assert.Equal(100, main.CacheWriteInputTokens);
        Assert.Equal(200, main.OutputTokens);
        Assert.Equal(50, main.ReasoningTokens);
        Assert.Null(main.FirstContentMs);
        Assert.True(main.Final);

        var sub = live.Responses.Single(row => row.Key == "zcode:r-sub");
        Assert.Equal("sess-sub", sub.SessionId);
        Assert.Equal("GLM-5.1-Highspeed", sub.Model);
        Assert.Equal(t + 1000, sub.StartMs);
        Assert.Equal(t + 3000, sub.EndMs);
        Assert.Equal(400, sub.InputTokens);
        Assert.Equal(100, sub.CachedInputTokens);
        Assert.Equal(20, sub.CacheWriteInputTokens);
        Assert.Equal(90, sub.OutputTokens);
        Assert.Equal(10, sub.ReasoningTokens);

        Assert.Equal(5, live.Agents.Count);
        var mainAgent = live.Agents.Single(agent => agent.Id == dbPath + "#sess-main");
        Assert.Equal("sess-main", mainAgent.SessionId);
        Assert.Equal("quasar", mainAgent.Project);
        Assert.Equal("glm-5.3", mainAgent.Model);
        Assert.Equal(LiveAgentPhase.Idle, mainAgent.Phase);
        Assert.False(mainAgent.IsSubagent);
        Assert.Null(mainAgent.InFlightStartMs);
        Assert.Equal(t + 5000, mainAgent.LastLineMs);

        var subAgent = live.Agents.Single(agent => agent.Id == dbPath + "#sess-sub");
        Assert.Equal("quasar-sub", subAgent.Project);
        Assert.True(subAgent.IsSubagent);
        Assert.Equal(LiveAgentPhase.Idle, subAgent.Phase);

        var running = live.Agents.Single(agent => agent.Id == dbPath + "#sess-running");
        Assert.Equal("other", running.Project);
        Assert.Equal(LiveAgentPhase.Generating, running.Phase);
        Assert.Equal(t + 2000, running.InFlightStartMs);
        Assert.Equal(t + 2500, running.LastLineMs);

        var tools = live.Agents.Single(agent => agent.Id == dbPath + "#sess-tools");
        Assert.Equal(LiveAgentPhase.Tools, tools.Phase);
        Assert.Equal("glm-5.3", tools.Model);
        Assert.Null(tools.InFlightStartMs);
        Assert.Equal(t + 3000, tools.LastLineMs);

        var generating = live.Agents.Single(agent => agent.Id == dbPath + "#sess-gen");
        Assert.Equal(LiveAgentPhase.Generating, generating.Phase);
        Assert.Equal(t + 4500, generating.InFlightStartMs);
        Assert.Equal(t + 5000, generating.LastLineMs);
        Assert.Equal("quasar", generating.Project);

        var status = live.Sources.Single(source => source.SourceId == LiveSources.ZCode);
        Assert.True(status.Enabled);
        Assert.True(status.RootExists);
        Assert.Equal(1, status.FileCount);
        Assert.Equal(3, status.ResponseCount);
        Assert.Equal(5, status.AgentCount);
    }

    [Fact]
    public async Task ZCode_wal_updates_refresh_live_and_history_without_double_counting()
    {
        var dbPath = DbPath(_home);
        var t = _home.Now - 2000;
        using var db = Open(dbPath);
        CreateSchema(db);
        Exec(db, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        InsertSession(db, "sess-1", null, "/work/quasar", t, t);
        InsertUsage(db, "r1", "sess-1", t, null, 0, 0, 0, 0, 0, 0, status: "running");
        _home.SetMtime(dbPath, _home.Now);

        using var reader = Reader();
        var initial = await reader.ReadLiveAsync(_home.Now, Only);
        Assert.Empty(initial.Responses);
        var running = Assert.Single(initial.Agents);
        Assert.Equal(LiveAgentPhase.Generating, running.Phase);
        Assert.Equal(t, running.InFlightStartMs);
        var originalDbMtime = File.GetLastWriteTimeUtc(dbPath);

        Exec(db, """
            UPDATE model_usage SET status='completed',completed_at=$end,duration_ms=1000,
                input_tokens=120,output_tokens=30,reasoning_tokens=5,
                cache_creation_input_tokens=10,cache_read_input_tokens=40
            WHERE id='r1';
            UPDATE session SET time_updated=$end WHERE id='sess-1';
            """, ("$end", t + 1000));
        _home.SetMtime(dbPath + "-wal", _home.Now + 1000);
        var completed = await reader.ReadLiveAsync(_home.Now + 1000, Only);
        var response = Assert.Single(completed.Responses);
        Assert.Equal("zcode:r1", response.Key);
        Assert.Equal(t, response.StartMs);
        Assert.Equal(t + 1000, response.EndMs);
        Assert.Equal(120, response.InputTokens);
        Assert.Equal(40, response.CachedInputTokens);
        Assert.Equal(10, response.CacheWriteInputTokens);
        Assert.Equal(30, response.OutputTokens);
        Assert.Equal(5, response.ReasoningTokens);
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single(completed.Agents).Phase);
        Assert.Equal(originalDbMtime, File.GetLastWriteTimeUtc(dbPath));

        var history = History(reader);
        var first = await history.RefreshAsync(Only, 0);
        var firstRow = Assert.Single(first.Rows);
        Assert.Equal(1, firstRow.Requests);
        Assert.Equal(120, firstRow.InputTokens);
        Assert.Equal(30, firstRow.OutputTokens);

        Exec(db, """
            INSERT INTO model_usage(id,logical_request_id,attempt_index,session_id,query_source,provider_id,
                model_id,status,started_at,completed_at,duration_ms,input_tokens,output_tokens)
            VALUES('r2','r2',0,'sess-1','main_turn','zai','glm-5.3','completed',$started,$completed,500,60,20);
            UPDATE session SET time_updated=$completed WHERE id='sess-1';
            """, ("$started", t + 1500), ("$completed", t + 2000));
        _home.SetMtime(dbPath + "-wal", _home.Now + 2000);
        var second = await history.RefreshAsync(Only, 0);
        Assert.Equal(2, second.Rows.Sum(row => row.Requests));
        Assert.Equal(50, second.Rows.Sum(row => row.OutputTokens));
        Assert.Equal(180, second.Rows.Sum(row => row.InputTokens));
        Assert.Equal(originalDbMtime, File.GetLastWriteTimeUtc(dbPath));

        // 关闭连接时 SQLite 可能把 WAL 合并回主库。没有 -wal 的 WAL 头部库仍要能读，
        // 并且重新读取不能重复累计。
        db.Dispose();
        var afterClosing = await history.RefreshAsync(Only, 0);
        Assert.Equal(2, afterClosing.Rows.Sum(row => row.Requests));
        Assert.Equal(50, afterClosing.Rows.Sum(row => row.OutputTokens));
    }

    [Fact]
    public async Task ZCode_history_survives_database_removal_and_can_be_rebuilt_or_cleared()
    {
        var dbPath = DbPath(_home);
        var t = _home.Now - 5000;
        void WriteDatabase()
        {
            using var db = Open(dbPath);
            CreateSchema(db);
            InsertSession(db, "sess-1", null, "/work/quasar", t, t + 1200);
            InsertUsage(db, "r1", "sess-1", t, t + 1000, 1000, 100, 20, 0, 0, 0);
            _home.SetMtime(dbPath, _home.Now);
        }

        WriteDatabase();
        DailyUsageRow[] firstRows;
        using (var reader = Reader())
        {
            var history = History(reader);
            var first = await history.RefreshAsync(Only, 0);
            firstRows = first.Rows.ToArray();
            Assert.Equal(20, Assert.Single(firstRows).OutputTokens);
        }

        File.Delete(dbPath);
        using (var reader = Reader())
        {
            var history = History(reader);
            var afterRemoval = await history.RefreshAsync(Only, 0);
            Assert.Equal(firstRows, afterRemoval.Rows);
            Assert.DoesNotContain(afterRemoval.Snapshot.Files, file => file.SourceId == LiveSources.ZCode);
        }

        WriteDatabase();
        using (var reader = Reader())
        {
            var history = History(reader);
            var restored = await history.RefreshAsync(Only, 0);
            Assert.Equal(firstRows, restored.Rows);
            var rebuilt = await history.ClearAndRefreshAsync(Only, 0);
            Assert.Equal(firstRows, rebuilt.Rows);
        }
    }

    [Fact]
    public async Task ZCode_database_without_required_tables_is_ignored_without_throwing()
    {
        var dbPath = DbPath(_home);
        using (var db = Open(dbPath))
        {
            Exec(db, "CREATE TABLE session (id TEXT); CREATE TABLE model_usage (id TEXT);");
        }

        _home.SetMtime(dbPath, _home.Now);
        using var reader = Reader();
        var result = await reader.ReadLiveAsync(_home.Now, Only);
        Assert.Empty(result.Responses);
        Assert.Empty(result.Agents);
        var status = Assert.Single(result.Sources, source => source.SourceId == LiveSources.ZCode);
        Assert.True(status.RootExists);
        Assert.True(status.Enabled);
        Assert.Equal(0, status.FileCount);

        using (var db = Open(dbPath))
        {
            Exec(db, "DROP TABLE model_usage");
        }

        File.WriteAllText(dbPath, "not a sqlite database");
        _home.SetMtime(dbPath, _home.Now + 1000);
        var invalid = await reader.ReadLiveAsync(_home.Now + 1000, Only);
        Assert.Empty(invalid.Responses);
        var invalidStatus = Assert.Single(invalid.Sources, source => source.SourceId == LiveSources.ZCode);
        Assert.True(invalidStatus.RootExists);
        Assert.Equal(0, invalidStatus.FileCount);
    }

    [Fact]
    public async Task ZCode_data_base_dir_replaces_the_home_base()
    {
        var previous = Environment.GetEnvironmentVariable("ZCODE_DATA_BASE_DIR");
        var customBase = Path.Combine(_home.Root, "custom-zcode-base");
        var dbPath = Path.Combine(customBase, ".zcode", "cli", "db", "db.sqlite");
        var t = _home.Now - 2000;
        try
        {
            using (var db = Open(dbPath))
            {
                CreateSchema(db);
                InsertSession(db, "sess-1", null, "/work/quasar", t, t + 1000);
                InsertUsage(db, "r1", "sess-1", t, t + 1000, 1000, 50, 10, 0, 0, 0);
            }

            _home.SetMtime(dbPath, _home.Now);
            Environment.SetEnvironmentVariable("ZCODE_DATA_BASE_DIR", customBase);
            using var reader = Reader();
            var result = await reader.ReadLiveAsync(_home.Now, Only);
            Assert.Equal("zcode:r1", Assert.Single(result.Responses).Key);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZCODE_DATA_BASE_DIR", previous);
        }
    }

    public void Dispose() => _home.Dispose();
}
