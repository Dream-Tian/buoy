using System.Text.Json;
using KoiDial.Live;
using Microsoft.Data.Sqlite;

namespace KoiDial.Core.Tests;

public class OpenCodeReaderTests
{
    private static readonly string[] Only = ["opencode"];

    private static string DbPath(LiveTestHome home) =>
        Path.Combine(home.Root, ".local/share/opencode/opencode.db");

    private static void Exec(SqliteConnection connection, string sql, params (string Name, object? Value)[] args)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static SqliteConnection Open(LiveTestHome home)
    {
        var path = DbPath(home);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        Exec(connection, "CREATE TABLE session_v2 (id TEXT PRIMARY KEY, parent_id TEXT, directory TEXT, time_created INTEGER, time_updated INTEGER)");
        Exec(connection, "CREATE TABLE session_message (id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, time_created INTEGER, time_updated INTEGER, data TEXT)");
    }

    private static void InsertSession(SqliteConnection connection, string id, string directory, long created, long updated,
        string? parent = null)
    {
        Exec(connection, "INSERT INTO session_v2 VALUES ($id,$parent,$directory,$created,$updated)",
            ("$id", id), ("$parent", parent), ("$directory", directory), ("$created", created), ("$updated", updated));
    }

    private static void InsertMessage(SqliteConnection connection, string id, string sessionId, string type, int seq,
        long created, long updated, object data)
    {
        Exec(connection, "INSERT INTO session_message VALUES ($id,$session,$type,$seq,$created,$updated,$data)",
            ("$id", id), ("$session", sessionId), ("$type", type), ("$seq", seq), ("$created", created),
            ("$updated", updated), ("$data", JsonSerializer.Serialize(data)));
    }

    private static Dictionary<string, object?> AssistantData(long created, long? streamed, string? finish,
        long input = 1000, long output = 50, long reasoning = 10, long cacheRead = 200, long cacheWrite = 30,
        string model = "claude-sonnet-4-5")
    {
        var time = new Dictionary<string, object?> { ["created"] = created };
        if (streamed is not null) time["streamed"] = streamed;
        return new Dictionary<string, object?>
        {
            ["time"] = time,
            ["finish"] = finish,
            ["model"] = new Dictionary<string, object?> { ["id"] = model },
            ["tokens"] = new Dictionary<string, object?>
            {
                ["input"] = input, ["output"] = output, ["reasoning"] = reasoning,
                ["cache"] = new Dictionary<string, object?> { ["read"] = cacheRead, ["write"] = cacheWrite }
            }
        };
    }

    private static HistoryLogReader Reader(LiveTestHome home) =>
        new(home.CodexHome, home.DshHome, userHome: home.Root);

    [Fact]
    public async Task Optional_session_titles_and_parent_ids_are_attached_without_reading_message_text_as_titles()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        using (var db = Open(home))
        {
            CreateSchema(db);
            InsertSession(db, "main", "/work/app", t, t);
            InsertSession(db, "child", "/work/app", t, t, "main");
            Exec(db, "ALTER TABLE session_v2 ADD COLUMN title TEXT");
            Exec(db, "UPDATE session_v2 SET title='  Main    task ' WHERE id='main'");
            InsertMessage(db, "a1", "main", "assistant", 1, t, t + 1000, AssistantData(t, t + 1000, "stop"));
            InsertMessage(db, "b1", "child", "assistant", 1, t, t + 1000, AssistantData(t, t + 1000, "stop"));
            InsertMessage(db, "b2", "child", "idle", 2, t, t + 2000, new { title = "secret" });
        }
        using var reader = Reader(home);
        var read = await reader.ReadLiveAsync(home.Now, Only);
        var frame = new LiveSpeedEngine().Compute(read.Responses, read.Agents, home.Now, home.Day);
        var group = Assert.Single(frame.Sources.SelectMany(s => s.Conversations));
        Assert.Equal("Main task", group.Agent.SessionTitle);
        Assert.Null(group.Members.Single(m => m.Agent.ParentSessionId == "main").Agent.SessionTitle);
        Assert.Equal(120, group.OutputTokensToday);
        Assert.DoesNotContain("Main task", JsonSerializer.Serialize(read));
    }

    [Fact]
    public async Task Empty_ancestors_are_kept_for_grouping_without_including_unrelated_empty_sessions()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        using (var db = Open(home))
        {
            CreateSchema(db);
            InsertSession(db, "root", "/work/app", t, t);
            InsertSession(db, "mid", "/work/app", t, t, "root");
            InsertSession(db, "child", "/work/app", t, t, "mid");
            InsertSession(db, "extra", "/work/app", t, t);
            InsertMessage(db, "a1", "child", "assistant", 1, t, t + 1000, AssistantData(t, t + 1000, "stop"));
        }
        using var reader = Reader(home);
        var read = await reader.ReadLiveAsync(home.Now, Only);
        Assert.Equal(3, read.Agents.Count);
        var frame = new LiveSpeedEngine().Compute(read.Responses, read.Agents, home.Now, home.Day);
        var group = Assert.Single(frame.Sources.SelectMany(s => s.Conversations));
        Assert.Equal("root", group.Agent.SessionId);
        Assert.Equal("child", Assert.Single(group.Members).Agent.SessionId);
        Assert.Equal(60, group.OutputTokensToday);
    }

    [Fact]
    public async Task Assistant_row_becomes_a_response_with_cache_and_reasoning_included_in_the_right_fields()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        using (var connection = Open(home))
        {
            CreateSchema(connection);
            InsertSession(connection, "ses-1", "/Users/dev/projects/atlas", t, t + 5_000);
            InsertMessage(connection, "msg-1", "ses-1", "assistant", 1, t + 500, t + 3_000,
                AssistantData(t + 1_000, t + 3_000, "stop"));
        }

        // 让签名稳定：文件刚写完的时间就是新的。
        File.SetLastWriteTimeUtc(DbPath(home), DateTime.UtcNow);

        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, Only);
        var response = Assert.Single(result.Responses);
        Assert.Equal("opencode", response.SourceId);
        Assert.Equal("opencode:msg-1", response.Key);
        Assert.Equal(t + 1_000, response.StartMs);
        Assert.Equal(t + 3_000, response.EndMs);
        Assert.Equal(1_230, response.InputTokens);
        Assert.Equal(200, response.CachedInputTokens);
        Assert.Equal(30, response.CacheWriteInputTokens);
        Assert.Equal(60, response.OutputTokens);
        Assert.Equal(10, response.ReasoningTokens);
        Assert.Equal("claude-sonnet-4-5", response.Model);
        Assert.True(response.Final);

        var agent = Assert.Single(result.Agents);
        Assert.Equal("opencode", agent.SourceId);
        Assert.Equal("ses-1", agent.SessionId);
        Assert.Equal("atlas", agent.Project);
        Assert.Equal("claude-sonnet-4-5", agent.Model);
        Assert.Equal(LiveAgentPhase.Idle, agent.Phase);
        Assert.False(agent.IsSubagent);
        var status = result.Sources.Single(s => s.SourceId == "opencode");
        Assert.True(status.RootExists);
        Assert.Equal(1, status.FileCount);
        Assert.Equal(1, status.ResponseCount);
    }

    [Fact]
    public async Task Missing_streamed_means_in_flight_and_updating_the_row_shows_the_completed_response()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        using (var connection = Open(home))
        {
            CreateSchema(connection);
            InsertSession(connection, "ses-1", "/Users/dev/projects/atlas", t, t + 5_000);
            InsertMessage(connection, "msg-1", "ses-1", "assistant", 1, t + 500, t + 2_000,
                AssistantData(t + 1_000, null, null));
        }

        File.SetLastWriteTimeUtc(DbPath(home), DateTime.UtcNow);
        using var reader = Reader(home);
        var pending = await reader.ReadLiveAsync(home.Now, Only);
        Assert.Empty(pending.Responses);
        var generating = Assert.Single(pending.Agents);
        Assert.Equal(LiveAgentPhase.Generating, generating.Phase);
        Assert.Equal(t + 1_000, generating.InFlightStartMs);

        using (var connection = Open(home))
        {
            Exec(connection, "UPDATE session_message SET data=$data, time_updated=$updated WHERE id='msg-1'",
                ("$data", JsonSerializer.Serialize(AssistantData(t + 1_000, t + 3_000, "stop"))), ("$updated", t + 3_001L));
        }

        File.SetLastWriteTimeUtc(DbPath(home), DateTime.UtcNow.AddSeconds(2));
        var complete = await reader.ReadLiveAsync(home.Now + 1_000, Only);
        var response = Assert.Single(complete.Responses);
        Assert.Equal(t + 3_000, response.EndMs);
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single(complete.Agents).Phase);
    }

    [Fact]
    public async Task OpenCode_responses_flow_into_daily_history_once_and_clear_and_refresh_rebuilds_them()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        using (var connection = Open(home))
        {
            CreateSchema(connection);
            InsertSession(connection, "ses-1", "/Users/dev/projects/atlas", t, t + 5_000);
            InsertMessage(connection, "msg-1", "ses-1", "assistant", 1, t + 500, t + 3_000,
                AssistantData(t + 1_000, t + 3_000, "stop"));
            InsertSession(connection, "ses-child", "/Users/dev/projects/atlas", t, t + 5_000, parent: "ses-1");
            InsertMessage(connection, "msg-child", "ses-child", "assistant", 1, t + 500, t + 4_000,
                AssistantData(t + 2_000, t + 4_000, "stop", input: 10, output: 5, reasoning: 0,
                    cacheRead: 0, cacheWrite: 0, model: "gpt-other"));
        }

        File.SetLastWriteTimeUtc(DbPath(home), DateTime.UtcNow);
        using var reader = Reader(home);
        var history = new KoiDial.History.DailyUsageHistory(Path.Combine(home.Root, "usage-history.json"), reader,
            nowMs: () => home.Now);
        var refreshed = await history.RefreshAsync(Only, retentionDays: 0);
        Assert.Equal(2, refreshed.Rows.Sum(row => row.Requests));
        var main = refreshed.Rows.Single(row => row.Model == "claude-sonnet-4-5");
        Assert.Equal("opencode", main.SourceId);
        Assert.Equal(60, main.OutputTokens);
        Assert.Equal(1_230, main.InputTokens);

        var cleared = await history.ClearAndRefreshAsync(Only, retentionDays: 0);
        Assert.Equal(2, cleared.Rows.Sum(row => row.Requests));
        Assert.Equal(60, cleared.Rows.Single(row => row.Model == "claude-sonnet-4-5").OutputTokens);
    }

    [Fact]
    public async Task Database_without_the_required_tables_is_unsupported_and_does_not_throw()
    {
        using var home = new LiveTestHome();
        using (var connection = Open(home))
        {
            Exec(connection, "CREATE TABLE something_else (id TEXT)");
        }

        File.SetLastWriteTimeUtc(DbPath(home), DateTime.UtcNow);
        using var reader = Reader(home);
        var result = await reader.ReadLiveAsync(home.Now, Only);
        Assert.Empty(result.Responses);
        Assert.Empty(result.Agents);
        var status = result.Sources.Single(s => s.SourceId == "opencode");
        Assert.True(status.Enabled);
        Assert.True(status.RootExists);
        Assert.Equal(0, status.FileCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    [InlineData("unsupported")]
    public async Task Unavailable_database_keeps_history_across_restart_and_retries_without_stale_live_agents(string problem)
    {
        using var home = new LiveTestHome();
        var path = DbPath(home);
        var store = Path.Combine(home.Root, "usage-history.json");
        var t = home.T0;
        using (var db = Open(home))
        {
            CreateSchema(db);
            InsertSession(db, "s", "/work", t, t + 1_000);
            InsertMessage(db, "m", "s", "assistant", 1, t, t + 1_000, AssistantData(t, t + 1_000, "stop"));
        }

        using (var reader = Reader(home))
        {
            var history = new KoiDial.History.DailyUsageHistory(store, reader, nowMs: () => home.Now);
            Assert.Equal(1, Assert.Single((await history.RefreshAsync(Only, 0)).Rows).Requests);
            Assert.Single((await reader.ReadLiveAsync(home.Now, Only)).Agents);
            File.Move(path, path + ".original");
            if (problem == "damaged") File.WriteAllText(path, "invalid database");
            if (problem == "unsupported")
            {
                using var db = Open(home);
                Exec(db, "CREATE TABLE other (id TEXT)");
            }
            var live = await reader.ReadLiveAsync(home.Now + 1, Only);
            Assert.Empty(live.Agents);
            Assert.Empty(live.Responses);
            var unavailable = await history.RefreshAsync(Only, 0);
            Assert.Contains("OpenCode", unavailable.SourceWarning);
            Assert.Equal(1, Assert.Single(unavailable.Rows).Requests);
            Assert.Equal(1, Assert.Single(new KoiDial.History.DailyUsageStore(store).Load().Rows).Requests);
        }

        using var reopened = Reader(home);
        var reloaded = new KoiDial.History.DailyUsageHistory(store, reopened, nowMs: () => home.Now);
        Assert.Equal(1, Assert.Single((await reloaded.RefreshAsync(Only, 0, force: true)).Rows).Requests);
        File.Move(path + ".original", path, overwrite: true);
        var recovered = await reloaded.RefreshAsync(Only, 0);
        Assert.Null(recovered.SourceWarning);
        Assert.Equal(1, Assert.Single(recovered.Rows).Requests);
        Assert.Single((await reopened.ReadLiveAsync(home.Now + 2, Only)).Agents);

        // 支持的结构中消息确实清空，完整快照依然替换原有贡献。
        using (var db = Open(home)) Exec(db, "DELETE FROM session_message");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        var empty = await reloaded.RefreshAsync(Only, 0);
        Assert.Null(empty.SourceWarning);
        Assert.Empty(empty.Rows);
    }
}
