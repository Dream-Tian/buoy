using System.Security;
using System.Text.Json;
using Buoy.History;

namespace Buoy.Live;

/// <summary>
/// 按需读取 Codex / DSH 的<b>全部</b>本地会话历史，供用量历史页面使用。
///
/// 和 <see cref="LiveSessionReader"/> 的区别：
/// - 不限制「最近 2 天修改」或「今日 ∪ 最近 30 分钟」，而是扫描所有会话文件；
/// - 返回完整的 <see cref="LiveResponse"/> 列表（调用方按 EndMs 再按本地日界线聚合）；
/// - 顺带收集 Codex token_count 行里 rate_limits 的额度观测值（不算 cap）。
///
/// 同一个实例会缓存每个文件上一次解析后的结果，按 (Length, LastWriteTimeUtc) 失效；
/// 日期区间变化时不需要重新读盘。建议 UI 复用一个实例。线程安全：内部用信号量串行化。
/// </summary>
public sealed class HistoryLogReader
{
    private readonly string _codexHome;
    private readonly string _dshHome;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CachedFile> _cache = new(StringComparer.Ordinal);

    public HistoryLogReader(string? codexHome = null, string? dshHome = null)
    {
        _codexHome = ResolveHome(codexHome, "CODEX_HOME", ".codex");
        _dshHome = ResolveHome(dshHome, "DSH_HOME", ".dsh");
    }

    /// <summary>
    /// 读取结束时间在 [fromMs, toMs) 内的所有响应，以及同一时间范围内观察到的 Codex 额度快照。
    /// 返回的列表按时间升序；响应在整个扫描结果上去重（先读到的文件拥有 Key）。
    /// </summary>
    public async Task<HistoryReadResult> ReadAsync(
        long fromMs,
        long toMs,
        bool codexEnabled = true,
        bool dshEnabled = true,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadCore(fromMs, toMs, codexEnabled, dshEnabled, ct), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 只枚举当前候选会话文件（不解析内容），返回路径、来源、长度与 mtime。
    /// 每日汇总用这份游标和上次扫描结果比较：完全一致就不必重新读盘。
    /// </summary>
    public async Task<IReadOnlyList<HistoryFileCursor>> ListFilesAsync(
        bool codexEnabled = true,
        bool dshEnabled = true,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => DiscoverAll(codexEnabled, dshEnabled, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>读取全部历史（不设时间范围），供每日汇总首次回填使用。</summary>
    public Task<HistoryReadResult> ReadAllAsync(
        bool codexEnabled = true,
        bool dshEnabled = true,
        CancellationToken ct = default) =>
        ReadAsync(long.MinValue, long.MaxValue, codexEnabled, dshEnabled, ct);

    private HistoryReadResult ReadCore(long fromMs, long toMs, bool codexEnabled, bool dshEnabled,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (toMs <= fromMs)
        {
            return new HistoryReadResult(
                Array.Empty<LiveResponse>(),
                Array.Empty<LiveQuotaObservation>(),
                0,
                0,
                Array.Empty<HistoryFileCursor>());
        }

        var discovered = DiscoverAll(codexEnabled, dshEnabled, ct);

        var responses = new List<LiveResponse>();
        var observations = new List<LiveQuotaObservation>();
        var readableFiles = new List<HistoryFileCursor>(discovered.Count);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenObservations = new HashSet<ObservationKey>();
        long malformed = 0;
        var filesScanned = 0;

        foreach (var file in discovered)
        {
            ct.ThrowIfCancellationRequested();
            filesScanned++;

            if (!_cache.TryGetValue(file.Path, out var cached)
                || cached.Length != file.Length
                || cached.MtimeTicks != file.MtimeTicks)
            {
                try
                {
                    cached = ParseFile(file, ct);
                    _cache[file.Path] = cached;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (IsExpectedIoFailure(exception))
                {
                    // 单个文件读失败不影响其它文件。它不进入 Files 游标，所以下次刷新
                    // 仍会因游标不一致而重试，不会把「没读到的文件」当成已扫描。
                    continue;
                }
            }

            readableFiles.Add(file);
            malformed += cached.MalformedLines;
            foreach (var response in cached.Responses)
            {
                // 先占 Key 再按时间过滤：跨文件重复即使一份落在范围外也不能算第二份。
                if (!seenKeys.Add(response.Key))
                {
                    continue;
                }

                if (response.EndMs >= fromMs && response.EndMs < toMs)
                {
                    responses.Add(response);
                }
            }

            foreach (var observation in cached.QuotaObservations)
            {
                if (observation.ObservedMs < fromMs || observation.ObservedMs >= toMs)
                {
                    continue;
                }

                // 同一行被复制到多个文件时，完全相同的观测只留一份。
                var key = new ObservationKey(
                    observation.SourceId,
                    observation.WindowMinutes,
                    observation.UsedPercent,
                    observation.ResetAtMs,
                    observation.ObservedMs,
                    observation.Plan);
                if (seenObservations.Add(key))
                {
                    observations.Add(observation);
                }
            }
        }

        responses.Sort(static (left, right) =>
        {
            var byEnd = left.EndMs.CompareTo(right.EndMs);
            return byEnd != 0 ? byEnd : string.CompareOrdinal(left.Key, right.Key);
        });
        observations.Sort(static (left, right) =>
        {
            var byObserved = left.ObservedMs.CompareTo(right.ObservedMs);
            if (byObserved != 0)
            {
                return byObserved;
            }

            var bySource = string.CompareOrdinal(left.SourceId, right.SourceId);
            if (bySource != 0)
            {
                return bySource;
            }

            var byWindow = left.WindowMinutes.CompareTo(right.WindowMinutes);
            return byWindow != 0 ? byWindow : left.UsedPercent.CompareTo(right.UsedPercent);
        });

        return new HistoryReadResult(
            responses.ToArray(),
            observations.ToArray(),
            filesScanned,
            malformed,
            readableFiles);
    }

    private CachedFile ParseFile(HistoryFileCursor file, CancellationToken ct)
    {
        var bytes = ReadAllBytesShared(file.Path);
        var responsesByKey = new Dictionary<string, LiveResponse>(StringComparer.Ordinal);
        var observations = new List<LiveQuotaObservation>();
        var dedupe = new LiveDedupe();
        ILiveSessionParser parser = file.SourceId == LiveSources.Codex
            ? new CodexSessionParser(file.Path, key => dedupe.TryClaim(key, file.Path))
            : new DshSessionParser(file.Path, key => dedupe.TryClaim(key, file.Path));
        var quotaScanner = file.SourceId == LiveSources.Codex ? new CodexQuotaLineScanner() : null;
        var lines = new LiveLineAccumulator();

        void HandleLine(ReadOnlySpan<byte> line)
        {
            ct.ThrowIfCancellationRequested();
            parser.ApplyLine(line, response => responsesByKey[response.Key] = response);
            quotaScanner?.Apply(line, observations);
        }

        long malformedFrames = 0;
        if (IsZstdFile(file.Path) && file.SourceId == LiveSources.Codex)
        {
            if (LiveZstd.TryDecompressWhole(bytes, LiveZstd.MaxWholeFileDecompressedBytes, out var decoded))
            {
                lines.Append(decoded, HandleLine);
            }
            else
            {
                malformedFrames++;
            }
        }
        else if (IsZstdFile(file.Path))
        {
            // DSH 的 zstd 是逐帧追加的流。
            LiveZstd.ScanFrameStream(
                bytes,
                decoded => lines.Append(decoded, HandleLine),
                ref malformedFrames,
                ct);
        }
        else
        {
            lines.Append(bytes, HandleLine);
        }

        // 若文件（或最后一个 zstd 帧）不以换行结尾，把残留在累加器里的最后一行也吐出来。
        lines.Append("\n"u8, HandleLine);

        return new CachedFile(
            file.Length,
            file.MtimeTicks,
            responsesByKey.Values.ToArray(),
            observations.ToArray(),
            parser.MalformedLines + malformedFrames);
    }

    private List<HistoryFileCursor> DiscoverAll(bool codexEnabled, bool dshEnabled, CancellationToken ct)
    {
        var discovered = new List<HistoryFileCursor>();
        if (codexEnabled)
        {
            discovered.AddRange(Discover(LiveSources.Codex, ct));
        }

        if (dshEnabled)
        {
            discovered.AddRange(Discover(LiveSources.Dsh, ct));
        }

        // 与 LiveSessionReader 相同：修改时间更早的文件先读，跨文件重复 Key 由先读者拥有。
        discovered.Sort(static (left, right) =>
        {
            var byTime = left.MtimeTicks.CompareTo(right.MtimeTicks);
            return byTime != 0 ? byTime : string.CompareOrdinal(left.Path, right.Path);
        });
        return discovered;
    }

    private List<HistoryFileCursor> Discover(string sourceId, CancellationToken ct)
    {
        var result = new List<HistoryFileCursor>();
        var home = sourceId == LiveSources.Codex ? _codexHome : _dshHome;
        var roots = sourceId == LiveSources.Codex
            ? new[] { Path.Combine(home, "sessions"), Path.Combine(home, "archived_sessions") }
            : new[] { Path.Combine(home, "sessions") };
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            string[] paths;
            try
            {
                paths = Directory.GetFiles(root, "*", options);
            }
            catch (Exception exception) when (IsExpectedIoFailure(exception))
            {
                continue;
            }

            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsCandidate(sourceId, path) || !seen.Add(path))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    result.Add(new HistoryFileCursor(path, sourceId, info.Length, info.LastWriteTimeUtc.Ticks));
                }
                catch (Exception exception) when (IsExpectedIoFailure(exception))
                {
                    // 文件在枚举期间消失或无权访问时不纳入本次结果。
                }
            }
        }

        return result;
    }

    private static bool IsCandidate(string sourceId, string path)
    {
        var name = Path.GetFileName(path);
        if (sourceId == LiveSources.Codex)
        {
            return name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase);
        }

        if (sourceId == LiveSources.Dsh)
        {
            return name.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsZstdFile(string path) =>
        path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase);

    private static bool IsExpectedIoFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or NotSupportedException
            or SecurityException or FileNotFoundException or DirectoryNotFoundException;

    private static string ResolveHome(string? specified, string environmentVariable, string defaultFolder)
    {
        var value = !string.IsNullOrWhiteSpace(specified)
            ? specified
            : Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return Path.GetFullPath(value);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            userProfile = Environment.GetEnvironmentVariable("HOME") ?? string.Empty;
        }

        return Path.Combine(userProfile, defaultFolder);
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length > int.MaxValue)
        {
            throw new IOException("session file is too large");
        }

        var buffer = new byte[(int)length];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = stream.Read(buffer, read, buffer.Length - read);
            if (count <= 0)
            {
                break;
            }

            read += count;
        }

        if (read != buffer.Length)
        {
            Array.Resize(ref buffer, read);
        }

        return buffer;
    }

    private sealed record CachedFile(
        long Length,
        long MtimeTicks,
        IReadOnlyList<LiveResponse> Responses,
        IReadOnlyList<LiveQuotaObservation> QuotaObservations,
        long MalformedLines);

    private readonly record struct ObservationKey(
        string SourceId,
        int WindowMinutes,
        double UsedPercent,
        long? ResetAtMs,
        long ObservedMs,
        string? Plan);
}

/// <summary>
/// 从 Codex 的 event_msg/token_count 行抽取 rate_limits（QUOTAS 3）。
/// 只处理额度观测，不产出响应；响应由同一个文件里的 CodexSessionParser 负责。
/// </summary>
internal sealed class CodexQuotaLineScanner
{
    private const long CopiedHistoryToleranceMs = 2000;

    private long? _fileCreatedMs;
    private long? _subagentStartOrdinal;

    public void Apply(ReadOnlySpan<byte> line, List<LiveQuotaObservation> output)
    {
        // 不相关的大多数行直接跳过，避免为了额度再解析所有行。
        if (line.IndexOf("rate_limits"u8) < 0 && line.IndexOf("session_meta"u8) < 0)
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray(), new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException)
        {
            // 坏行由 CodexSessionParser 计入 MalformedLines，这里不重复计数。
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!root.TryGetProperty("timestamp", out var timestampValue)
                || !LiveJson.TryTimestamp(timestampValue, out var ts))
            {
                return;
            }

            var type = LiveJson.String(root, "type");
            if (string.Equals(type, "session_meta", StringComparison.Ordinal))
            {
                ApplySessionMeta(root, ts);
                return;
            }

            if (_fileCreatedMs is { } created && ts < created - CopiedHistoryToleranceMs)
            {
                return;
            }

            if (_subagentStartOrdinal is { } start
                && LiveJson.Ordinal(root) is { } ordinal
                && ordinal < start)
            {
                return;
            }

            if (!string.Equals(type, "event_msg", StringComparison.Ordinal)
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !string.Equals(LiveJson.String(payload, "type"), "token_count", StringComparison.Ordinal)
                || !payload.TryGetProperty("rate_limits", out var limits)
                || limits.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (limits.TryGetProperty("limit_id", out var limitId))
            {
                if (limitId.ValueKind == JsonValueKind.Null)
                {
                    // null / 缺省：只按旧的 codex 桶处理。
                }
                else if (limitId.ValueKind != JsonValueKind.String
                         || !string.Equals(limitId.GetString(), "codex", StringComparison.Ordinal))
                {
                    return;
                }
            }

            var plan = LiveJson.String(limits, "plan_type");
            if (plan is not null)
            {
                plan = plan.Trim();
                if (plan.Length == 0)
                {
                    plan = null;
                }
            }

            // 两个窗口同类时只保留 primary（QUOTAS 3）。
            var seenKinds = new HashSet<int>();
            foreach (var name in new[] { "primary", "secondary" })
            {
                if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryNumber(window, "used_percent", out var usedPercent)
                    || !TryNumber(window, "window_minutes", out var windowMinutes)
                    || windowMinutes <= 0
                    || windowMinutes > int.MaxValue)
                {
                    continue;
                }

                var minutes = (int)Math.Round(windowMinutes);
                if (minutes <= 0 || !seenKinds.Add(WindowKind(minutes)))
                {
                    continue;
                }

                output.Add(new LiveQuotaObservation(
                    LiveSources.Codex,
                    minutes,
                    usedPercent,
                    ReadResetAtMs(window, ts),
                    ts,
                    plan));
            }
        }
    }

    private void ApplySessionMeta(JsonElement root, long ts)
    {
        if (_fileCreatedMs is not null
            || !root.TryGetProperty("payload", out var payload)
            || payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        _fileCreatedMs = ts;
        if (payload.TryGetProperty("subagent_history_start_ordinal", out var startOrdinal))
        {
            _subagentStartOrdinal = LiveJson.OrdinalValue(startOrdinal);
        }
    }

    private static int WindowKind(int windowMinutes) => windowMinutes switch
    {
        >= 290 and <= 310 => 300,
        >= 10000 and <= 10160 => 10080,
        _ => windowMinutes
    };

    private static bool TryNumber(JsonElement parent, string name, out double value)
    {
        value = 0;
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        if (!element.TryGetDouble(out value) || !double.IsFinite(value))
        {
            value = 0;
            return false;
        }

        return true;
    }

    private static long? ReadResetAtMs(JsonElement window, long observedMs)
    {
        if (TryNumber(window, "resets_at", out var resetAt))
        {
            return SafeUnixMs(resetAt * 1000d);
        }

        if (TryNumber(window, "resets_in_seconds", out var resetsIn))
        {
            return SafeUnixMs(observedMs + resetsIn * 1000d);
        }

        return null;
    }

    private static long? SafeUnixMs(double value)
    {
        if (!double.IsFinite(value))
        {
            return null;
        }

        const double Max = long.MaxValue;
        const double Min = long.MinValue;
        return (long)Math.Truncate(Math.Clamp(value, Min, Max));
    }
}
