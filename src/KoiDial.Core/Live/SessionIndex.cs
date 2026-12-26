using System.Text.Json;
using KoiDial.History;
using KoiDial.Usage;
using Microsoft.Data.Sqlite;

namespace KoiDial.Live;

/// <summary>
/// 一个读取器独占连接，所有访问由 HistoryLogReader 串行化。磁盘索引用请求标识的摘要去重。
/// 事件、断点、受影响的日期在同一个事务提交。JSON 日报表可随时从索引重新生成。
/// </summary>
internal sealed partial class SessionIndex : IDisposable
{
    private readonly SqliteConnection _connection;
    private SqliteTransaction? _transaction;
    private readonly bool _persistent;
    private Dictionary<string, HistoryFileCursor> _oldFiles = new(StringComparer.Ordinal);
    private long _importedAt;
    private Dictionary<string, LogCheckpoint>? _checkpoints;
    private long _dataVersion;
    private string _cutoff = "";

    internal SessionIndex(DailyUsageStore? store)
    {
        _persistent = store != null;
        var path = store == null ? ":memory:" : Path.ChangeExtension(store.Path, ".sqlite3");
        if (store != null) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            _connection.Open();
            var version = Convert.ToInt32(Scalar("PRAGMA user_version"));
            if (version > 1) throw new InvalidDataException("不支持的用量索引版本");
            if (version == 0) Initialize(store);
            ReloadMetadata();
            _dataVersion = Convert.ToInt64(Scalar("PRAGMA data_version"));
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public void Dispose() => _connection.Dispose();

    private void Initialize(DailyUsageStore? store)
    {
        Write(() =>
        {
            if (Convert.ToInt32(Scalar("PRAGMA user_version")) != 0) return;
            var old = DailyUsageSnapshot.Empty();
            if (store is { Exists: true })
            {
                // 完成备份后才允许更新兼容 JSON。迁移中断后再启动也不覆盖原始备份。
                var backup = store.Path + ".pre-sqlite.bak";
                if (!File.Exists(backup))
                {
                    var temp = backup + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.Copy(store.Path, temp);
                        File.Move(temp, backup);
                    }
                    finally { File.Delete(temp); }
                }
                old = store.LoadForMigration();
            }

            Execute("""
                CREATE TABLE metadata (name TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE files (path TEXT PRIMARY KEY, checkpoint TEXT NOT NULL);
                CREATE TABLE events (
                    path TEXT NOT NULL, kind INTEGER NOT NULL, id TEXT NOT NULL,
                    ts INTEGER NOT NULL, day TEXT NOT NULL, data TEXT NOT NULL,
                    PRIMARY KEY(path,kind,id));
                CREATE INDEX by_time ON events(kind,ts);
                CREATE INDEX by_day ON events(day,kind);
                CREATE INDEX by_id ON events(kind,id);
                CREATE TABLE dirty (day TEXT PRIMARY KEY);
                CREATE TABLE legacy (day TEXT PRIMARY KEY, rows_json TEXT NOT NULL);
                CREATE TABLE matched (id TEXT PRIMARY KEY, day TEXT NOT NULL, data TEXT NOT NULL);
                CREATE INDEX matched_day ON matched(day);
                CREATE TABLE daily (day TEXT PRIMARY KEY, rows_json TEXT NOT NULL);
                PRAGMA user_version = 1;
                """);
            Set("legacy_files", JsonSerializer.Serialize(old.Files));
            Set("imported_at", old.Rows.Count == 0 ? "0" : Math.Max(1, old.UpdatedAtMs).ToString());
            foreach (var group in old.Rows.GroupBy(row => row.Day))
            {
                var json = JsonSerializer.Serialize(group);
                Execute("INSERT INTO legacy VALUES($0,$1); INSERT INTO daily VALUES($0,$1)", group.Key, json);
            }
            Set("snapshot", JsonSerializer.Serialize(old));
        }, CancellationToken.None);
    }

    private void ReloadMetadata()
    {
        _snapshot = null;
        _checkpoints = null;
        _cutoff = Get("cutoff") ?? "";
        _oldFiles = (JsonSerializer.Deserialize<HistoryFileCursor[]>(Get("legacy_files") ?? "[]") ?? [])
            .DistinctBy(f => f.Path).ToDictionary(f => f.Path, StringComparer.Ordinal);
        long.TryParse(Get("imported_at"), out _importedAt);
    }

    internal void Write(Action action, CancellationToken ct)
    {
        using var transaction = _connection.BeginTransaction();
        _transaction = transaction;
        try
        {
            var version = Convert.ToInt64(Scalar("PRAGMA data_version"));
            if (_dataVersion != 0 && version != _dataVersion) ReloadMetadata();
            _dataVersion = version;
            action();
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            _transaction = null;
            if (Convert.ToInt32(Scalar("PRAGMA user_version")) == 1) ReloadMetadata();
            throw;
        }
        finally { _transaction = null; }
    }

    private SqliteCommand Command(string sql, params object[] values)
    {
        var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.CommandText = sql;
        for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$" + i, values[i]);
        return cmd;
    }

    private object? Scalar(string sql, params object[] values)
    {
        using var cmd = Command(sql, values);
        return cmd.ExecuteScalar();
    }

    private void Execute(string sql, params object[] values)
    {
        using var cmd = Command(sql, values);
        cmd.ExecuteNonQuery();
    }

    private IEnumerable<string> Strings(string sql, params object[] values)
    {
        using var command = Command(sql, values);
        using var rows = command.ExecuteReader();
        while (rows.Read()) yield return rows.GetString(0);
    }

    private string? Get(string name) => Scalar("SELECT value FROM metadata WHERE name=$0", name) as string;
    private void Set(string name, string value) =>
        Execute("INSERT OR REPLACE INTO metadata VALUES ($0,$1)", name, value);

    internal Dictionary<string, LogCheckpoint> Checkpoints() =>
        _checkpoints ??= Strings("SELECT checkpoint FROM files").Select(x => JsonSerializer.Deserialize<LogCheckpoint>(x)!)
            .ToDictionary(x => x.File.Path, StringComparer.Ordinal);

    internal void RemoveFile(string path)
    {
        // 文件消失时保留贡献。只有同路径改写或明确重建时才移除此路径的旧记录。
        Execute("""
            INSERT OR IGNORE INTO dirty SELECT DISTINCT day FROM events WHERE path=$0 AND kind=0;
            INSERT OR IGNORE INTO dirty SELECT DISTINCT day FROM events WHERE kind=0 AND id IN
                (SELECT id FROM events WHERE path=$0 AND kind=0);
            DELETE FROM events WHERE path=$0;
            DELETE FROM files WHERE path=$0;
            """, path);
    }

    internal LogCheckpoint? IndexFile(HistoryFileCursor file, long created, LogCheckpoint? previous,
        LogFileReader reader, CancellationToken ct)
    {
        _transaction!.Save("single_file");
        try
        {
            var next = reader.Read(file, created, previous, this, ct);
            Execute("INSERT OR REPLACE INTO files VALUES ($0,$1)", file.Path, JsonSerializer.Serialize(next));
            _transaction.Release("single_file");
            Checkpoints()[file.Path] = next;
            return next;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or System.Security.SecurityException)
        {
            // 读失败不能让一半事件或错误的偏移量进入数据库。
            _transaction.Rollback("single_file");
            _transaction.Release("single_file");
            return null;
        }
    }

    internal void SaveCheckpoint(HistoryFileCursor file, LogCheckpoint checkpoint)
    {
        Execute("INSERT OR REPLACE INTO files VALUES ($0,$1)", file.Path, JsonSerializer.Serialize(checkpoint));
        Checkpoints()[file.Path] = checkpoint;
    }

    internal EventWriter CreateWriter(HistoryFileCursor file, bool resume) =>
        new(this, file, resume, _importedAt > 0 && !Checkpoints().ContainsKey(file.Path));

    internal sealed class EventWriter : IDisposable
    {
        private readonly SessionIndex _db;
        private readonly HistoryFileCursor _file;
        private readonly SqliteCommand _insert;
        private SqliteCommand? _upsert;
        private readonly SqliteCommand? _seen;
        private readonly HashSet<string> _claims = new(StringComparer.Ordinal);
        private readonly HashSet<string> _days = new(StringComparer.Ordinal);
        private readonly bool _import;

        public EventWriter(SessionIndex db, HistoryFileCursor file, bool resume, bool import)
        {
            _db = db;
            _file = file;
            _import = import;
            _insert = db.Command("INSERT OR IGNORE INTO events VALUES ($0,$1,$2,$3,$4,$5)",
                file.Path, 0, "", 0L, "", "");
            if (resume)
                _seen = db.Command("SELECT 1 FROM events WHERE path=$0 AND kind=0 AND id=$1", file.Path, "");
        }

        public void Dispose()
        {
            _insert.Dispose();
            _upsert?.Dispose();
            _seen?.Dispose();
        }

        private string Identity(string key) => _db._persistent ? LogFileReader.Hash(key) : key;

        public bool Claim(string key)
        {
            if (!_claims.Add(key)) return false;
            if (_seen == null) return true;
            _seen.Parameters[1].Value = Identity(key);
            return _seen.ExecuteScalar() == null;
        }

        public void AddResponse(LiveResponse response, long lineEnd, bool upsert = false)
        {
            var safe = response with { Key = Identity(response.Key) };
            var data = JsonSerializer.Serialize(safe);
            var day = Add(0, safe.Key, safe.EndMs, data, upsert);
            if (day == null) return;
            if (_days.Add(day)) _db.Execute("INSERT OR IGNORE INTO dirty VALUES ($0)", day);

            // 已在旧汇总中的前缀只抵扣一次。后续追加和改写不会移动这条分界线。
            if (_import && (_db._oldFiles.TryGetValue(_file.Path, out var old)
                    ? lineEnd <= old.Length : safe.EndMs <= _db._importedAt))
            {
                _db.Execute("""
                    INSERT OR IGNORE INTO matched SELECT $0,$1,$2
                    WHERE EXISTS(SELECT 1 FROM legacy WHERE day=$1)
                    """, safe.Key, day, data);
            }
        }

        public void AddObservation(LiveQuotaObservation observation)
        {
            var data = JsonSerializer.Serialize(observation);
            Add(1, LogFileReader.Hash(data), observation.ObservedMs, data);
        }

        public void AddWorkBuddy(TokenUsageEvent item)
        {
            var safe = item with { Id = Identity(item.Id) };
            Add(2, safe.Id, item.Timestamp.ToUnixTimeMilliseconds(), JsonSerializer.Serialize(safe));
        }

        private string? Add(int kind, string key, long time, string data, bool upsert = false)
        {
            if (!DailyUsageTime.TryLocalDay(time, out var date)) return null;
            var day = DailyUsageTime.FormatDay(date);
            if (string.CompareOrdinal(day, _db._cutoff) < 0) return null;
            var command = _insert;
            if (upsert)
            {
                if (_upsert is null)
                {
                    _upsert = _db.Command(
                        "INSERT INTO events VALUES ($0,$1,$2,$3,$4,$5) ON CONFLICT(path,kind,id) DO UPDATE SET ts=excluded.ts, day=excluded.day, data=excluded.data",
                        _file.Path, 0, "", 0L, "", "");
                }

                // 同一个 key 的最后一行可能落在另一天：旧日也要重算日报表。
                if (_db.Scalar("SELECT day FROM events WHERE path=$0 AND kind=$1 AND id=$2", _file.Path, kind, key) is string oldDay
                    && _days.Add(oldDay))
                {
                    _db.Execute("INSERT OR IGNORE INTO dirty VALUES ($0)", oldDay);
                }

                command = _upsert;
            }

            command.Parameters[1].Value = kind;
            command.Parameters[2].Value = key;
            command.Parameters[3].Value = time;
            command.Parameters[4].Value = day;
            command.Parameters[5].Value = data;
            command.ExecuteNonQuery();
            return day;
        }
    }

    // 由 by_time 索引查找。其它来源的未来事件最多让配额缓存提前失效，不参与实际查询。
    internal long NextEventAfter(int kind, long now) =>
        Scalar("SELECT ts FROM events WHERE kind=$0 AND ts>$1 ORDER BY ts LIMIT 1", kind, now) is long ts
            ? ts : long.MaxValue;

    // 返回指定路径集合的投影。没有启用的来源和已删除的文件不会出现在实时页。
    internal IReadOnlyList<T> Read<T>(int kind, long from, long to, IReadOnlyList<HistoryFileCursor> files)
    {
        if (files.Count == 0) return [];
        // 先确定启用路径中每个键的第一份记录，再过滤日期。避免复制的请求跨日期重复计入。
        var paths = JsonSerializer.Serialize(files.Select(f => f.Path));
        return Strings("""
            WITH active AS MATERIALIZED (SELECT value AS path FROM json_each($3))
            SELECT e.data FROM events e
            WHERE e.kind=$0 AND e.ts>=$1 AND e.ts<$2 AND e.path IN (SELECT path FROM active)
              AND NOT EXISTS (
                SELECT 1 FROM events other
                WHERE other.kind=e.kind AND other.id=e.id AND other.rowid<e.rowid
                  AND other.path IN (SELECT path FROM active))
            """, kind, from, to, paths).Select(data => JsonSerializer.Deserialize<T>(data)!).ToArray();
    }

    /// <summary>本机历史上全部可用的原始响应，同一请求只保留首次入库的那条。</summary>
    internal LiveResponse[] ReadHistoricalResponses() =>
        Strings("""
            SELECT e.data FROM events e
            WHERE e.kind=0 AND NOT EXISTS (
                SELECT 1 FROM events other
                WHERE other.kind=e.kind AND other.id=e.id AND other.rowid<e.rowid)
            ORDER BY e.ts, e.id
            """).Select(data => JsonSerializer.Deserialize<LiveResponse>(data)!).ToArray();

    /// <summary>
    /// 用一个数据库来源的完整快照替换它上次留下的事件（OpenCode 这类不在磁盘逐行追加的来源）。
    /// 旧日期会标脏，让日报表按新快照重算。
    /// </summary>
    internal void ReplaceSourceEvents(string pathPrefix, IReadOnlyList<LiveResponse> responses)
    {
        Execute("INSERT OR IGNORE INTO dirty SELECT DISTINCT day FROM events WHERE kind=0 AND substr(path,1,length($0))=$0",
            pathPrefix);
        Execute("DELETE FROM events WHERE substr(path,1,length($0))=$0", pathPrefix);
        using var insert = Command(
            "INSERT OR REPLACE INTO events VALUES ($0,0,$1,$2,$3,$4)", "", "", 0L, "", "");
        foreach (var response in responses)
        {
            if (!DailyUsageTime.TryLocalDay(response.EndMs, out var date)) continue;
            var day = DailyUsageTime.FormatDay(date);
            if (string.CompareOrdinal(day, _cutoff) < 0) continue;
            var key = _persistent ? LogFileReader.Hash(response.Key) : response.Key;
            insert.Parameters[0].Value = response.AgentId;
            insert.Parameters[1].Value = key;
            insert.Parameters[2].Value = response.EndMs;
            insert.Parameters[3].Value = day;
            insert.Parameters[4].Value = JsonSerializer.Serialize(response with { Key = key });
            insert.ExecuteNonQuery();
            Execute("INSERT OR IGNORE INTO dirty VALUES ($0)", day);
        }
    }
}
