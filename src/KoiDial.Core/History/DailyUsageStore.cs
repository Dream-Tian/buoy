using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace KoiDial.History;

/// <summary>
/// 本机 <c>usage-history.json</c> 的读写。文件只含每日汇总（按日 × 来源 × 模型）与上次
/// 扫描的文件游标，不含任何请求 / 对话正文。
/// <para>
/// 写盘是「同目录临时文件 → 原子替换」，成功后才算落盘；读到缺失、损坏或 schema 版本不认识的
/// 文件会安静地当成空历史（下次刷新再按现有日志重建），不会让历史窗口打不开。
/// </para>
/// </summary>
public sealed class DailyUsageStore
{
    public const int SchemaVersion = 1;
    public const string DefaultFileName = "usage-history.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly object _ioGate = new();

    public DailyUsageStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
    }

    /// <summary>汇总文件的完整路径。</summary>
    public string Path { get; }

    public bool Exists => File.Exists(Path);

    /// <summary>读取汇总；文件不存在、损坏、版本不认识时返回空快照。</summary>
    public DailyUsageSnapshot Load() => Load(false);

    // 文件暂不可访问时不能把空白快照当成已经成功迁移的历史。
    internal DailyUsageSnapshot LoadForMigration() => Load(true);

    private DailyUsageSnapshot Load(bool strictIo)
    {
        lock (_ioGate)
        {
            if (!File.Exists(Path))
            {
                return DailyUsageSnapshot.Empty();
            }

            try
            {
                var json = File.ReadAllText(Path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return DailyUsageSnapshot.Empty();
                }

                var snapshot = JsonSerializer.Deserialize<DailyUsageSnapshot>(json, JsonOptions);
                if (snapshot is null || snapshot.SchemaVersion != SchemaVersion)
                {
                    Trace.WriteLine(
                        $"KoiDial usage history ignored: schema {snapshot?.SchemaVersion.ToString() ?? "null"} != {SchemaVersion}");
                    return DailyUsageSnapshot.Empty();
                }

                return Sanitize(snapshot);
            }
            catch (Exception exception) when (exception is JsonException || (!strictIo &&
                exception is IOException or UnauthorizedAccessException or NotSupportedException))
            {
                Trace.WriteLine($"KoiDial usage history load failed: {exception.GetType().Name}: {exception.Message}");
                return DailyUsageSnapshot.Empty();
            }
        }
    }

    /// <summary>原子写入：先写同目录临时文件，再替换正式文件。写失败时保持旧文件不动。</summary>
    public void Save(DailyUsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_ioGate)
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = Path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, snapshot, JsonOptions);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temp, Path, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception cleanupException) when (cleanupException is IOException
                                                             or UnauthorizedAccessException)
                {
                    // 临时文件清不掉不掩盖原始异常。
                }

                throw;
            }
        }
    }

    /// <summary>删除汇总文件（没有文件时什么也不做）。原始会话日志不受影响。</summary>
    public void Delete()
    {
        lock (_ioGate)
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }

    private static DailyUsageSnapshot Sanitize(DailyUsageSnapshot snapshot)
    {
        var rows = new List<DailyUsageRow>(snapshot.Rows?.Count ?? 0);
        if (snapshot.Rows is not null)
        {
            foreach (var row in snapshot.Rows)
            {
                if (row is null || !DailyUsageTime.TryParseDay(row.Day, out _))
                {
                    continue;
                }

                rows.Add(row with
                {
                    SourceId = (row.SourceId ?? string.Empty).Trim(),
                    Model = row.Model ?? string.Empty,
                    Requests = NonNegative(row.Requests),
                    InputTokens = NonNegative(row.InputTokens),
                    CachedInputTokens = NonNegative(row.CachedInputTokens),
                    CacheWriteInputTokens = NonNegative(row.CacheWriteInputTokens),
                    OutputTokens = NonNegative(row.OutputTokens),
                    ReasoningTokens = NonNegative(row.ReasoningTokens),
                    MeasuredOutputTokens = NonNegative(row.MeasuredOutputTokens),
                    MeasuredMs = NonNegative(row.MeasuredMs),
                    CostMicroUsd = NonNegative(row.CostMicroUsd),
                    UnpricedRequests = NonNegative(row.UnpricedRequests)
                });
            }
        }

        var files = new List<HistoryFileCursor>(snapshot.Files?.Count ?? 0);
        if (snapshot.Files is not null)
        {
            foreach (var file in snapshot.Files)
            {
                if (file is null || string.IsNullOrWhiteSpace(file.Path))
                {
                    continue;
                }

                files.Add(file with
                {
                    SourceId = file.SourceId ?? string.Empty,
                    Length = NonNegative(file.Length),
                    MtimeTicks = NonNegative(file.MtimeTicks)
                });
            }
        }

        return snapshot with
        {
            RetentionDays = DailyUsageRetention.Normalize(snapshot.RetentionDays),
            Rows = rows,
            Files = files
        };
    }

    private static long NonNegative(long value) => value < 0 ? 0 : value;
}
