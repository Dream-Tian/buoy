using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace KoiDial.Live;

internal sealed record OpenCodeReadResult(List<LiveResponse> Responses, List<LiveAgent> Agents);

/// <summary>
/// OpenCode 的 SQLite（opencode.db，session_v2 / session_message）只读读取器。
/// 每个 session 是一个 agent，按 seq 重放 session_message 得到回应与当前阶段（Agent Speed METRICS 4.5 的 KoiDial 子集）。
/// 绝不写库：优先以只读模式打开；WAL 数据库在只读打开失败时复制到临时目录再读，避免在 OpenCode 的目录里建 -shm。
/// </summary>
internal static class OpenCodeReader
{
    public const string FileName = "opencode.db";

    public static string DefaultDatabasePath(string userHome, Func<string, string?>? environment = null)
    {
        var xdg = (environment ?? Environment.GetEnvironmentVariable)("XDG_DATA_HOME");
        var root = string.IsNullOrWhiteSpace(xdg)
            ? Path.Combine(userHome, ".local", "share", "opencode")
            : Path.Combine(Path.GetFullPath(xdg), "opencode");
        return Path.Combine(root, FileName);
    }

    /// <summary>只有成功读完支持的数据库才返回快照。null 表示暂不可用，不能据此清空历史。</summary>
    public static OpenCodeReadResult? Read(string databasePath, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(databasePath) || !File.Exists(databasePath)) return null;

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
            }.ToString());
            connection.Open();
            return ReadSnapshot(connection, databasePath, ct);
        }
        catch (SqliteException)
        {
            // 只读连接在已关闭的 WAL 库（没有 -wal/-shm）上可能失败。复制到临时目录再读，原目录保持原样。
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        var temp = Path.Combine(Path.GetTempPath(), "koidial-opencode-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            var copy = Path.Combine(temp, FileName);
            File.Copy(databasePath, copy, overwrite: true);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                if (File.Exists(databasePath + suffix))
                {
                    File.Copy(databasePath + suffix, copy + suffix, overwrite: true);
                }
            }

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copy, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5
            }.ToString());
            connection.Open();
            return ReadSnapshot(connection, databasePath, ct);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try
            {
                Directory.Delete(temp, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static OpenCodeReadResult? ReadSnapshot(SqliteConnection connection, string databasePath, CancellationToken ct)
    {
        // 表结构、会话与消息必须来自同一个 SQLite 快照。
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('session_v2','session_message')";
        if (Convert.ToInt64(command.ExecuteScalar()) != 2) return null;
        var result = ReadFrom(connection, transaction, databasePath, ct);
        transaction.Commit();
        return result;
    }

    private sealed record SessionInfo(string Id, string? ParentId, string? Directory, long CreatedMs, string? Title);

    private readonly record struct Row(string Id, string? Type, long TimeUpdated, long TimeCreated, string Data);

    private static OpenCodeReadResult ReadFrom(SqliteConnection connection, SqliteTransaction transaction,
        string databasePath, CancellationToken ct)
    {
        var sessions = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT count(*) FROM pragma_table_info('session_v2') WHERE name='title' COLLATE NOCASE";
            var title = Convert.ToInt64(command.ExecuteScalar()) > 0
                ? "CASE WHEN typeof(title)='text' THEN substr(title,1,1024) END" : "NULL";
            command.CommandText = $"SELECT id, parent_id, directory, time_created, {title} FROM session_v2";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.IsDBNull(0)) continue;
                string? parent = reader.IsDBNull(1) ? null : reader.GetString(1);
                string? directory = reader.IsDBNull(2) ? null : reader.GetString(2);
                sessions[reader.GetString(0)] = new SessionInfo(
                    reader.GetString(0), string.IsNullOrWhiteSpace(parent) ? null : parent, directory,
                    reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : LiveSessionTitles.Clean(reader.GetString(4)));
            }
        }

        var responses = new List<LiveResponse>();
        var agents = new List<LiveAgent>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id,session_id,type,time_updated,time_created,data FROM session_message
                WHERE id IS NOT NULL AND session_id IS NOT NULL AND data IS NOT NULL
                ORDER BY session_id,seq
                """;
            using var reader = command.ExecuteReader();
            // 按会话逐行重放，用完即释放消息，避免同时保留所有会话的 JSON。
            var more = reader.Read();
            while (more)
            {
                ct.ThrowIfCancellationRequested();
                var id = reader.GetString(1);
                if (sessions.Remove(id, out var session))
                    Replay(session, Rows(id), databasePath, responses, agents);
                else
                    more = reader.Read();
            }

            IEnumerable<Row> Rows(string id)
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new Row(reader.GetString(0), reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? 0 : reader.GetInt64(3), reader.IsDBNull(4) ? 0 : reader.GetInt64(4),
                        reader.GetString(5));
                    more = reader.Read();
                } while (more && reader.GetString(1) == id);
            }
        }

        // 父会话可能只有元数据。只补入被引用的上级，Remove 也避免沿循环关系重复添加。
        for (var i = 0; i < agents.Count; i++)
        {
            if (agents[i].ParentSessionId is { } id && sessions.Remove(id, out var parent))
                Replay(parent, [], databasePath, responses, agents);
        }
        return new OpenCodeReadResult(responses, agents);
    }

    private static void Replay(SessionInfo session, IEnumerable<Row> rows, string databasePath,
        List<LiveResponse> responses, List<LiveAgent> agents)
    {
        var agentId = databasePath + "#" + session.Id;
        var phase = LiveAgentPhase.Idle;
        long? inFlightStartMs = null;
        long? lastLineMs = null;
        string? model = null;

        foreach (var row in rows)
        {
            if (row.TimeUpdated > (lastLineMs ?? long.MinValue)) lastLineMs = row.TimeUpdated;

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(row.Data, new JsonDocumentOptions { MaxDepth = 256 });
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                var data = document.RootElement;
                if (data.ValueKind != JsonValueKind.Object) continue;

                var type = row.Type ?? LiveJson.String(data, "type");
                if (type == "assistant")
                {
                    var time = LiveJson.TryObject(data, "time", out var timeElement) ? timeElement : default;
                    var created = Number(time, "created") ?? row.TimeCreated;
                    if (created < session.CreatedMs - 2_000) continue; // fork 复制来的历史
                    var streamed = Number(time, "streamed");
                    if (streamed is null)
                    {
                        phase = LiveAgentPhase.Generating;
                        inFlightStartMs = created;
                        continue;
                    }

                    var rowModel = LiveJson.TryObject(data, "model", out var modelObject)
                        ? LiveJson.String(modelObject, "id")
                        : null;
                    if (rowModel is not null) model = rowModel;

                    if (LiveJson.TryObject(data, "tokens", out var usage))
                    {
                        var read = ReadTokens(usage);
                        responses.Add(new LiveResponse("opencode:" + row.Id, LiveSources.OpenCode, agentId,
                            session.Id, rowModel ?? model, created, streamed.Value, read.Input, read.Cached,
                            read.Write, read.Output, read.Reasoning, null, true));
                    }

                    var finish = LiveJson.String(data, "finish");
                    phase = finish == "tool-calls" ? LiveAgentPhase.Tools : LiveAgentPhase.Idle;
                    inFlightStartMs = null;
                }
                else if (type == "compaction")
                {
                    if (!LiveJson.TryObject(data, "tokens", out var usage)) continue;
                    var time = LiveJson.TryObject(data, "time", out var timeElement) ? timeElement : default;
                    var start = Number(time, "created");
                    var end = Number(time, "completed") ?? row.TimeUpdated;
                    var rowModel = LiveJson.TryObject(data, "model", out var modelObject)
                        ? LiveJson.String(modelObject, "id")
                        : null;
                    var read = ReadTokens(usage);
                    responses.Add(new LiveResponse("opencode:" + row.Id, LiveSources.OpenCode, agentId,
                        session.Id, rowModel ?? model, start, end, read.Input, read.Cached, read.Write,
                        read.Output, read.Reasoning, null, true));
                }
                else if (type == "idle")
                {
                    phase = LiveAgentPhase.Idle;
                    inFlightStartMs = null;
                }
            }
        }

        agents.Add(new LiveAgent(
            agentId, LiveSources.OpenCode, session.Id, model, phase, inFlightStartMs, lastLineMs,
            LiveJson.ProjectName(session.Directory), session.ParentId is not null)
            { ParentSessionId = session.ParentId, SessionTitle = session.Title });
    }

    private readonly record struct Tokens(long Input, long Cached, long Write, long Output, long Reasoning);

    private static Tokens ReadTokens(JsonElement usage)
    {
        var cache = LiveJson.TryObject(usage, "cache", out var cacheElement) ? cacheElement : default;
        var read = LiveJson.Count(cache, "read");
        var write = LiveJson.Count(cache, "write");
        var input = LiveJson.AddSaturating(LiveJson.Count(usage, "input"),
            LiveJson.AddSaturating(read, write));
        var reasoning = LiveJson.Count(usage, "reasoning");
        var output = LiveJson.AddSaturating(LiveJson.Count(usage, "output"), reasoning);
        return new Tokens(input, Math.Min(input, read), Math.Min(input, write), output,
            Math.Min(output, reasoning));
    }

    private static long? Number(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number)
            || !double.IsFinite(number)) return null;
        return number >= long.MaxValue ? long.MaxValue : (long)Math.Truncate(number);
    }
}
