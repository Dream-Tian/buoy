using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace KoiDial.Live;

/// <summary>ZCode 一次数据库快照的读取结果。Unreadable 时调用方应保留上一次成功的快照。</summary>
internal sealed record ZCodeReadResult(
    IReadOnlyList<LiveResponse> Responses,
    IReadOnlyList<LiveAgent> Agents,
    bool Supported,
    bool Readable)
{
    internal static ZCodeReadResult Unreadable => new([], [], false, false);
    internal static ZCodeReadResult Unsupported => new([], [], false, true);
}

/// <summary>
/// ZCode 的 SQLite 读取器。每个 session 是一个 agent；<c>model_usage</c> 是唯一的 token
/// 来源，<c>message</c> 与正在运行的 tool <c>part</c> 只用于当前阶段和模型。
/// 始终只读：直接只读打开失败时复制到临时目录，绝不在 ZCode 的数据目录写 -wal / -shm。
/// </summary>
internal static class ZCodeReader
{
    private const long MinTimestampMs = -62_135_596_800_000;
    private const long MaxTimestampMs = 253_402_300_799_999;

    private static readonly string[] RequiredUsageColumns =
    [
        "id", "session_id", "provider_id", "model_id", "status", "started_at", "completed_at",
        "duration_ms", "input_tokens", "output_tokens", "reasoning_tokens",
        "cache_creation_input_tokens", "cache_read_input_tokens"
    ];

    private static readonly string[] RequiredSessionColumns =
        ["id", "parent_id", "directory", "time_created", "time_updated"];

    private static readonly string[] MessageColumns =
        ["id", "session_id", "time_created", "time_updated", "data"];

    public static string DefaultDatabasePath(string userHome, Func<string, string?>? environment = null)
    {
        var baseDir = (environment ?? Environment.GetEnvironmentVariable)("ZCODE_DATA_BASE_DIR");
        var home = string.IsNullOrWhiteSpace(baseDir) ? userHome : Path.GetFullPath(baseDir);
        return Path.Combine(home, ".zcode", "cli", "db", "db.sqlite");
    }

    public static ZCodeReadResult Read(string databasePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
        {
            return ZCodeReadResult.Unreadable;
        }

        try
        {
            using var connection = OpenReadOnly(databasePath);
            using var transaction = connection.BeginTransaction(deferred: true);
            return ReadCore(connection, transaction, databasePath, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 已关闭的 WAL 库在只读打开时可能需要建立 -shm；复制到临时目录再读。
        }

        return ReadCopy(databasePath, ct);
    }

    private static ZCodeReadResult ReadCopy(string databasePath, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), "koidial-zcode-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            var copy = Path.Combine(temp, "db.sqlite");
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
            using var transaction = connection.BeginTransaction(deferred: true);
            return ReadCore(connection, transaction, databasePath, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            return ZCodeReadResult.Unreadable;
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

    private static SqliteConnection OpenReadOnly(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        connection.Open();
        return connection;
    }

    private static ZCodeReadResult ReadCore(SqliteConnection connection, SqliteTransaction transaction,
        string databasePath, CancellationToken ct)
    {
        var sessionColumns = Columns(connection, transaction, "session");
        var usageColumns = Columns(connection, transaction, "model_usage");
        if (!Required(sessionColumns, RequiredSessionColumns) || !Required(usageColumns, RequiredUsageColumns))
        {
            return ZCodeReadResult.Unsupported;
        }

        var hasMessages = Required(Columns(connection, transaction, "message"), MessageColumns);
        var hasParts = Required(Columns(connection, transaction, "part"), ["message_id", "data"]);
        var sessions = ReadSessions(connection, transaction, sessionColumns.Contains("title"), ct);
        var responses = new List<LiveResponse>();
        var agents = new Dictionary<string, AgentBuilder>(StringComparer.Ordinal);

        AgentBuilder GetAgent(string id)
        {
            if (agents.TryGetValue(id, out var existing)) return existing;
            var session = sessions.GetValueOrDefault(id);
            return agents[id] = new AgentBuilder
            {
                Id = databasePath + "#" + id, SessionId = id,
                ParentId = session?.ParentId, Title = session?.Title,
                Project = LiveJson.ProjectName(session?.Directory),
                LastMs = session?.UpdatedMs ?? 0
            };
        }

        // 逐行读取，只保留各会话的最新状态。用校验后的时间比较，避免坏时间戳覆盖真实的最新请求。
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id,session_id,model_id,status,started_at,completed_at,duration_ms,
                       input_tokens,output_tokens,reasoning_tokens,cache_creation_input_tokens,cache_read_input_tokens
                FROM model_usage
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var id = Text(reader, 0);
                var sessionId = Text(reader, 1);
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(sessionId)) continue;

                var agent = GetAgent(sessionId);
                var model = Text(reader, 2)?.Trim();
                if (string.IsNullOrEmpty(model)) model = null;
                var running = Text(reader, 3)?.Trim() == "running";
                var start = ReadTimestamp(reader, 4);
                var end = ReadTimestamp(reader, 5);
                var order = Nullable.Compare(start, agent.LatestStartMs);
                if (order > 0 || (order == 0 && string.CompareOrdinal(id, agent.LatestId) > 0))
                {
                    agent.LatestStartMs = start;
                    agent.LatestId = id;
                    agent.Model = model;
                    agent.Phase = running ? LiveAgentPhase.Generating : LiveAgentPhase.Idle;
                    agent.InFlightStartMs = running ? start : null;
                }
                agent.LastUsageMs = Math.Max(agent.LastUsageMs, end ?? start ?? 0);
                agent.LastMs = Math.Max(agent.LastMs, agent.LastUsageMs);

                if (running || end is not > 0) continue;
                if (start is null && ReadNullableInt64(reader, 6) is > 0 and var duration && duration <= end)
                    start = end - duration;
                var input = Token(reader, 7);
                var output = Token(reader, 8);
                responses.Add(new LiveResponse(
                    "zcode:" + id, LiveSources.ZCode, agent.Id, agent.SessionId, model,
                    start, end.Value, input, Math.Min(input, Token(reader, 11)), Math.Min(input, Token(reader, 10)),
                    output, Math.Min(output, Token(reader, 9)), null, true));
            }
        }

        if (hasMessages)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT m.id,m.session_id,m.time_created,m.time_updated,
                       CASE WHEN length(CAST(m.data AS BLOB))<=1048576 THEN m.data END
                FROM session s JOIN message m ON m.id=(
                    SELECT id FROM message WHERE session_id=s.id ORDER BY time_created DESC,id DESC LIMIT 1)
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var messageId = Text(reader, 0);
                var sessionId = Text(reader, 1);
                var raw = Text(reader, 4);
                if (string.IsNullOrEmpty(messageId) || string.IsNullOrEmpty(sessionId) || raw is null)
                {
                    continue;
                }

                if (!sessions.TryGetValue(sessionId, out var session))
                {
                    continue;
                }

                var message = ReadMessage(connection, transaction, hasParts, messageId, raw,
                    ReadTimestamp(reader, 2), ReadTimestamp(reader, 3), session.UpdatedMs, ct);
                if (message is null) continue;

                var agent = GetAgent(sessionId);
                if (message.LastMs < agent.LastUsageMs) continue;
                if (!string.IsNullOrWhiteSpace(message.Model)) agent.Model = message.Model;
                if (agent.Project is null && !string.IsNullOrWhiteSpace(message.Cwd))
                {
                    agent.Project = LiveJson.ProjectName(message.Cwd);
                }

                agent.LastMs = Math.Max(agent.LastMs, message.LastMs);
                agent.Phase = message.Phase;
                agent.InFlightStartMs = message.InFlightStartMs;
            }
        }

        // 有时只有子智能体产生用量，仍保留其父会话的名称和关联，缺失的父节点不猜测。
        foreach (var parent in agents.Values.Select(a => a.ParentId).OfType<string>().Distinct().ToArray())
        {
            var id = parent;
            while (!agents.ContainsKey(id) && sessions.ContainsKey(id))
            {
                if (GetAgent(id).ParentId is not { } next) break;
                id = next;
            }
        }

        return new ZCodeReadResult(responses, agents.Values.Select(agent => agent.Snapshot()).ToArray(), true, true);
    }

    private static Dictionary<string, SessionRow> ReadSessions(SqliteConnection connection,
        SqliteTransaction transaction, bool hasTitle, CancellationToken ct)
    {
        var result = new Dictionary<string, SessionRow>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var title = hasTitle ? "CASE WHEN typeof(title)='text' THEN substr(title,1,1024) END" : "NULL";
        command.CommandText = $"SELECT id,parent_id,directory,time_updated,{title} FROM session";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var id = Text(reader, 0);
            if (string.IsNullOrEmpty(id)) continue;
            var parent = Text(reader, 1);
            result[id] = new SessionRow(string.IsNullOrWhiteSpace(parent) ? null : parent, Text(reader, 2),
                ReadTimestamp(reader, 3) ?? 0, LiveSessionTitles.Clean(Text(reader, 4)));
        }

        return result;
    }

    private static MessageState? ReadMessage(SqliteConnection connection, SqliteTransaction transaction,
        bool hasParts, string messageId, string raw, long? rowCreated, long? rowUpdated, long sessionUpdated,
        CancellationToken ct)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var role = LiveJson.String(root, "role");
            if (role is not ("user" or "assistant")) return null;

            long? created = null;
            long? completed = null;
            if (LiveJson.TryObject(root, "time", out var time))
            {
                if (time.TryGetProperty("created", out var createdValue))
                    created = JsonTimestamp(createdValue);
                if (time.TryGetProperty("completed", out var completedValue))
                    completed = JsonTimestamp(completedValue);
            }

            created ??= rowCreated;
            var hasError = root.TryGetProperty("error", out var error)
                && error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
            var phase = role == "user" || (completed is null && !hasError)
                ? LiveAgentPhase.Generating : LiveAgentPhase.Idle;
            if (role == "assistant" && hasParts
                && HasRunningTool(connection, transaction, messageId, ct))
            {
                phase = LiveAgentPhase.Tools;
            }

            var model = LiveJson.String(root, "modelId") ?? LiveJson.String(root, "modelID");
            var cwd = LiveJson.TryObject(root, "path", out var path)
                ? LiveJson.String(path, "cwd")
                : null;
            var createdMsValue = created ?? 0;
            var last = Math.Max(sessionUpdated, Math.Max(rowUpdated ?? 0, completed ?? createdMsValue));
            return new MessageState(model, cwd, phase,
                phase == LiveAgentPhase.Generating ? createdMsValue : null, last);
        }
    }

    private static bool HasRunningTool(SqliteConnection connection, SqliteTransaction transaction,
        string messageId, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CASE WHEN length(CAST(data AS BLOB))<=1048576 THEN data END
            FROM part WHERE message_id=$0
            """;
        command.Parameters.AddWithValue("$0", messageId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var raw = Text(reader, 0);
            if (raw is null) continue;
            try
            {
                using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 64 });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || LiveJson.String(root, "type") != "tool"
                    || !LiveJson.TryObject(root, "state", out var state))
                {
                    continue;
                }

                var status = LiveJson.String(state, "status");
                if (status is "pending" or "running") return true;
            }
            catch (JsonException)
            {
            }
        }

        return false;
    }

    private static HashSet<string> Columns(SqliteConnection connection, SqliteTransaction transaction, string table)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var name = Text(reader, 1);
            if (!string.IsNullOrEmpty(name)) result.Add(name);
        }

        return result;
    }

    private static bool Required(HashSet<string> columns, IEnumerable<string> required) =>
        required.All(columns.Contains);

    private static string? Text(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var value = reader.GetValue(ordinal);
        return value switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }

    private static long? ReadNullableInt64(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        return AsInt64(reader.GetValue(ordinal));
    }

    private static long? AsInt64(object? value) => value switch
    {
        long number => number,
        int number => number,
        short number => number,
        byte number => number,
        sbyte number => number,
        uint number => number,
        ulong number => number <= long.MaxValue ? (long)number : long.MaxValue,
        double number when double.IsFinite(number) =>
            number >= long.MaxValue ? long.MaxValue : number <= long.MinValue ? long.MinValue : (long)Math.Truncate(number),
        float number when float.IsFinite(number) =>
            number >= long.MaxValue ? long.MaxValue : number <= long.MinValue ? long.MinValue : (long)Math.Truncate(number),
        decimal number => number >= long.MaxValue ? long.MaxValue : number <= long.MinValue ? long.MinValue
            : (long)Math.Truncate(number),
        string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
        _ => null
    };

    private static long Token(SqliteDataReader reader, int ordinal) =>
        Math.Clamp(ReadNullableInt64(reader, ordinal) ?? 0, 0, LiveJson.MaxTokens);

    private static long? Timestamp(long? value) =>
        value is >= MinTimestampMs and <= MaxTimestampMs ? value : null;

    private static long? ReadTimestamp(SqliteDataReader reader, int ordinal) =>
        Timestamp(ReadNullableInt64(reader, ordinal));

    private static long? JsonTimestamp(JsonElement value) =>
        LiveJson.TryNumberMs(value, out var ms) ? Timestamp(ms)
        : LiveJson.TryTimestamp(value, out ms) ? Timestamp(ms)
        : null;

    private sealed record SessionRow(string? ParentId, string? Directory, long UpdatedMs, string? Title);

    private sealed record MessageState(string? Model, string? Cwd, LiveAgentPhase Phase,
        long? InFlightStartMs, long LastMs);

    private sealed class AgentBuilder
    {
        public string Id { get; init; } = "";
        public string SessionId { get; init; } = "";
        public string? ParentId { get; init; }
        public string? Title { get; init; }
        public long? LatestStartMs { get; set; }
        public string? LatestId { get; set; }
        public long LastUsageMs { get; set; }
        public string? Project { get; set; }
        public string? Model { get; set; }
        public LiveAgentPhase Phase { get; set; } = LiveAgentPhase.Idle;
        public long? InFlightStartMs { get; set; }
        public long LastMs { get; set; }

        public LiveAgent Snapshot() => new(Id, LiveSources.ZCode, SessionId, Model, Phase,
            InFlightStartMs, LastMs, Project, ParentId is not null)
            { ParentSessionId = ParentId, SessionTitle = Title };
    }
}
