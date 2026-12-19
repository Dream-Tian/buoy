using Microsoft.Data.Sqlite;

namespace KoiDial.Live;

/// <summary>
/// 桌面版、IDE 和 agy CLI 每个会话一个 SQLite 库。只计已结束的模型响应，
/// gen_metadata 用来关联模型名，不重复累计生成记录中的用量。
/// </summary>
internal sealed class AntigravityReader
{
    private const int UserInput = 14;
    private const int PlannerResponse = 15;
    private readonly Dictionary<long, string> _models = [];
    private readonly SortedDictionary<long, string> _executorModels = [];
    private readonly List<LiveResponse> _responses = [];
    private long _malformed;
    private long _terminatedThrough = -1;
    private long? _created;
    private long? _last;
    private string? _project;
    private string? _model;
    private bool _subagent;
    private LiveAgentPhase _phase;
    private long? _inFlight;

    internal sealed record Snapshot(LiveAgent Agent, IReadOnlyList<LiveResponse> Responses, long Malformed);

    internal static Snapshot Read(string path, CancellationToken ct)
    {
        try
        {
            // 关闭的 WAL 库以 immutable 打开，避免 SQLite 在来源目录创建 -wal 或 -shm。
            var wal = File.Exists(path + "-wal");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = wal ? path : new Uri(path).AbsoluteUri + "?immutable=1",
                Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var transaction = db.BeginTransaction(deferred: true);
            var reader = new AntigravityReader();
            var conversation = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            reader.ReadTables(db, transaction, path, conversation, ct);
            transaction.Commit();
            var agent = new LiveAgent(path, LiveSources.Antigravity, conversation, reader._model,
                reader._phase, reader._inFlight, reader._last, reader._project, reader._subagent);
            return new Snapshot(agent, reader._responses, reader._malformed);
        }
        catch (SqliteException error)
        {
            // 单个会话繁忙或不兼容，沿用索引中已提交的历史。让下一次扫描重试。
            throw new IOException("Antigravity 会话暂时无法读取", error);
        }
    }

    private void ReadTables(SqliteConnection db, SqliteTransaction transaction, string path,
        string conversation, CancellationToken ct)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
        var tables = new HashSet<string>();
        using (var table = command.ExecuteReader())
            while (table.Read()) tables.Add(table.GetString(0));

        void Query(string sql, Action<SqliteDataReader> read)
        {
            command.CommandText = sql;
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                try { read(rows); }
                catch (InvalidDataException) { _malformed++; }
            }
        }

        if (tables.Contains("trajectory_metadata_blob"))
            Query("SELECT data FROM trajectory_metadata_blob WHERE typeof(data)='blob' AND length(data)<=1048576 LIMIT 1",
                row => ReadTrajectory(Metadata(row, 0)));

        if (tables.Contains("gen_metadata"))
            Query("""
                SELECT rowid FROM gen_metadata
                WHERE rowid IN (SELECT max(rowid) FROM gen_metadata GROUP BY idx)
                  AND typeof(data)='blob' AND length(data) BETWEEN 1 AND 67108864
                ORDER BY idx
                """, row =>
            {
                using var blob = new SqliteBlob(db, "gen_metadata", "data", row.GetInt64(0), readOnly: true);
                ReadGeneration(new AntigravityMetadata(blob));
            });

        if (tables.Contains("executor_metadata"))
            Query("""
                SELECT data FROM executor_metadata
                WHERE rowid IN (SELECT max(rowid) FROM executor_metadata GROUP BY idx)
                  AND typeof(data)='blob' AND length(data)<=1048576
                ORDER BY idx
                """, row => ReadExecutor(Metadata(row, 0)));

        // 每个步骤只看最近的版本。绝不查询 step_payload（提示词、回答和工具输出）。
        Query("""
            SELECT idx,step_type,status,metadata FROM steps
            WHERE rowid IN (SELECT max(rowid) FROM steps GROUP BY idx)
              AND typeof(metadata)='blob' AND length(metadata)<=1048576
              AND typeof(idx)='integer' AND typeof(step_type)='integer' AND typeof(status)='integer'
            ORDER BY idx
            """, row => ReadStep(path, conversation, row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), Metadata(row, 3)));
    }

    private static AntigravityMetadata Metadata(SqliteDataReader row, int column) =>
        new(new MemoryStream((byte[])row.GetValue(column), writable: false));

    private void ReadTrajectory(AntigravityMetadata data)
    {
        _created = _last = data.Message(2).Timestamp();
        _subagent = data.Message(5).Text() != null || data.Integer(17) > 0 || data.Fields().Any(f => f.Number == 8);
        var workspace = data.Fields().FirstOrDefault(f => f.Number == 7).Bytes.Text()
            ?? data.Fields().FirstOrDefault(f => f.Number == 1).Bytes.Message(1).Text();
        if (Uri.TryCreate(workspace, UriKind.Absolute, out var uri)) workspace = uri.LocalPath;
        _project = LiveJson.ProjectName(workspace);
    }

    private void ReadGeneration(AntigravityMetadata data)
    {
        var steps = new List<long>();
        string? model = null;
        foreach (var field in data.Fields())
        {
            if (field.Number == 2)
            {
                if (field.Value is { } index) steps.Add(index);
                else steps.AddRange(field.Bytes.PackedIndices());
                if (steps.Count > 65536) throw new InvalidDataException("Too many generation steps");
            }
            if (field.Number != 1 || field.Value != null) continue;
            string? name = null;
            string? display = null;
            foreach (var chat in field.Bytes.Fields())
            {
                if (chat.Number == 19) name = chat.Bytes.Text();
                if (chat.Number == 21) display = chat.Bytes.Text();
            }
            model = name ?? display;
        }
        if (model != null)
            foreach (var step in steps) _models.TryAdd(step, model);
    }

    private void ReadExecutor(AntigravityMetadata data)
    {
        var end = data.Integer(3);
        if (data.Integer(1) != 0) _terminatedThrough = Math.Max(_terminatedThrough, end);
        if (data.Message(10).Message(1).Message(28).Text() is { } model) _executorModels.TryAdd(end, model);
    }

    private void ReadStep(string path, string conversation, long idx, long type, long status, AntigravityMetadata data)
    {
        var created = data.Message(1).Timestamp();
        if (_created.HasValue && created < _created - 2000) return; // 分叉时复制的旧步骤
        var completed = data.Message(8).Timestamp();
        var finished = data.Message(7).Timestamp();
        var chunk = data.Message(22).Timestamp();
        var last = new[] { created, data.Message(6).Timestamp(), finished, completed, chunk, data.Message(32).Timestamp() }.Max();
        if (last > (_last ?? 0)) _last = last;

        var open = status is 1 or 2 or 8 or 9 or 11;
        var failed = status is 6 or 7 or 12;
        _phase = type switch
        {
            _ when idx <= _terminatedThrough => LiveAgentPhase.Idle,
            PlannerResponse => open ? LiveAgentPhase.Generating : LiveAgentPhase.Idle,
            UserInput => failed ? LiveAgentPhase.Idle : LiveAgentPhase.Generating,
            _ when open => LiveAgentPhase.Tools,
            _ when status == 3 => LiveAgentPhase.Generating,
            _ => LiveAgentPhase.Idle
        };
        _inFlight = _phase != LiveAgentPhase.Generating ? null :
            type is UserInput or PlannerResponse ? created : completed ?? created;

        if (type != PlannerResponse || open || last == null) return;
        var usage = data.Message(9);
        long Count(int field)
        {
            var value = usage.Integer(field);
            return value is >= 0 and <= 10_000_000 ? value : throw new InvalidDataException("Invalid token count");
        }

        var cached = Count(5);
        var input = Count(2) + cached;
        var reasoning = Count(9);
        var output = Count(3);
        var responseOutput = Count(10);
        if (output == 0) output = reasoning + responseOutput;
        if (input + output == 0) return;

        var key = usage.Message(11).Text() ?? usage.Message(7).Text() ?? $"{conversation}:{idx}";
        var end = finished ?? chunk ?? completed;
        var start = failed || end == null || created >= end ? null : created;
        var model = _models.GetValueOrDefault(idx) ?? _executorModels.FirstOrDefault(p => p.Key >= idx).Value;
        _model = model ?? _model;
        _responses.Add(new LiveResponse($"{LiveSources.Antigravity}:{key}", LiveSources.Antigravity, path,
            conversation, model, start, end ?? last.Value, input, cached, 0, output, Math.Min(reasoning, output), null, true));
    }
}
