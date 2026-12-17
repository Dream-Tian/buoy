namespace Buoy.Live;

/// <summary>
/// 只读地发现并增量读取 Codex / DSH 的本机会话文件，返回可供 <see cref="LiveSpeedEngine"/> 计算的快照。
/// </summary>
/// <remarks>
/// <para>线程约定：<see cref="RefreshAsync"/> 用信号量把内部状态串行化，内部文件 I/O 在 thread pool 上执行；
/// 返回的列表是一次性快照。UI 可以每 0.5 秒调用一次，仍建议只保留一个未完成的读取（重复调用会排队）。</para>
/// <para>只读结构字段：token 数、时间、模型、来源阶段与项目名；不保存也不输出 prompt / 对话 / 工具内容。</para>
/// <para>目录：<c>codexHome</c> 默认 <c>$CODEX_HOME</c> 或 <c>~/.codex</c>，下面读 <c>sessions</c> 与
/// <c>archived_sessions</c>；<c>dshHome</c> 默认 <c>$DSH_HOME</c> 或 <c>~/.dsh</c>，下面读 <c>sessions</c>。
/// 只发现最近 2 天内修改过的文件；未变更的文件不重新读取。</para>
/// </remarks>
public sealed class LiveSessionReader
{
    private const long RecentFileWindowMs = 2L * 24 * 60 * 60 * 1000;
    private const long MaxWholeDecompressedBytes = LiveZstd.MaxWholeFileDecompressedBytes;

    private readonly string _codexHome;
    private readonly string _dshHome;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, TrackedFile> _files = new(StringComparer.Ordinal);
    private readonly LiveDedupe _dedupe = new();

    public LiveSessionReader(string? codexHome = null, string? dshHome = null)
    {
        _codexHome = ResolveHome(codexHome, "CODEX_HOME", ".codex");
        _dshHome = ResolveHome(dshHome, "DSH_HOME", ".dsh");
    }

    /// <summary>
    /// 读取当前可用的响应（今日 ∪ 最近 30 分钟，endMs 升序）与全部追踪到的 agent 状态。
    /// <paramref name="nowMs"/> 是调用方捕获的 Unix 毫秒；本地日界线由 <see cref="LiveTime"/> 按同一时钟计算。
    /// </summary>
    public async Task<LiveReadResult> RefreshAsync(
        long nowMs,
        bool codexEnabled,
        bool dshEnabled,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => RefreshCore(nowMs, codexEnabled, dshEnabled, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private LiveReadResult RefreshCore(long nowMs, bool codexEnabled, bool dshEnabled, CancellationToken cancellationToken)
    {
        var todayStartMs = LiveTime.LocalDayStartMs(nowMs);
        var cutoffMs = Math.Min(todayStartMs, nowMs - LiveSpeedEngine.FallbackWindowMs);

        var discovered = new List<DiscoveredFile>();
        if (codexEnabled)
        {
            discovered.AddRange(Discover(LiveSources.Codex, nowMs, cancellationToken));
        }

        if (dshEnabled)
        {
            discovered.AddRange(Discover(LiveSources.Dsh, nowMs, cancellationToken));
        }

        // 先读修改时间更早的文件：跨文件重复 key 的归属因此确定，同 mtime 用路径 ordinal 破平。
        discovered.Sort(static (a, b) =>
        {
            var byTime = a.MtimeMs.CompareTo(b.MtimeMs);
            return byTime != 0 ? byTime : string.CompareOrdinal(a.Path, b.Path);
        });

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            seenPaths.Add(file.Path);
            try
            {
                UpdateFile(file, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or NotSupportedException or System.Security.SecurityException)
            {
                // 单个文件读失败不影响其它来源；下次刷新仍会重试它。
            }
        }

        var responses = new List<LiveResponse>();
        var agents = new List<LiveAgent>();
        var responseKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in _files.Values)
        {
            if (!state.Initialized || !seenPaths.Contains(state.Path) || !IsEnabled(state.SourceId, codexEnabled, dshEnabled))
            {
                continue;
            }

            foreach (var response in state.Responses.Values)
            {
                if (response.EndMs >= cutoffMs && responseKeys.Add(response.Key))
                {
                    responses.Add(response);
                }
            }

            agents.Add(state.Parser.Snapshot());
        }

        responses.Sort(static (a, b) =>
        {
            var byEnd = a.EndMs.CompareTo(b.EndMs);
            return byEnd != 0 ? byEnd : string.CompareOrdinal(a.Key, b.Key);
        });
        agents.Sort(static (a, b) =>
        {
            var bySource = string.CompareOrdinal(a.SourceId, b.SourceId);
            return bySource != 0 ? bySource : string.CompareOrdinal(a.Id, b.Id);
        });

        var statuses = new[]
        {
            BuildStatus(LiveSources.Codex, codexEnabled, discovered, seenPaths, responses, agents),
            BuildStatus(LiveSources.Dsh, dshEnabled, discovered, seenPaths, responses, agents)
        };

        return new LiveReadResult(responses.ToArray(), agents.ToArray(), statuses);
    }

    private LiveSourceStatus BuildStatus(
        string sourceId,
        bool enabled,
        List<DiscoveredFile> discovered,
        HashSet<string> seenPaths,
        List<LiveResponse> responses,
        List<LiveAgent> agents)
    {
        var fileCount = 0;
        long malformed = 0;
        foreach (var file in discovered)
        {
            if (!string.Equals(file.SourceId, sourceId, StringComparison.Ordinal))
            {
                continue;
            }

            fileCount++;
            if (_files.TryGetValue(file.Path, out var state))
            {
                malformed += state.ZstdMalformed + state.Parser.MalformedLines;
            }
        }

        var responseCount = 0;
        foreach (var response in responses)
        {
            if (string.Equals(response.SourceId, sourceId, StringComparison.Ordinal))
            {
                responseCount++;
            }
        }

        var agentCount = 0;
        foreach (var agent in agents)
        {
            if (string.Equals(agent.SourceId, sourceId, StringComparison.Ordinal))
            {
                agentCount++;
            }
        }

        var rootExists = sourceId == LiveSources.Codex
            ? Directory.Exists(Path.Combine(_codexHome, "sessions"))
              || Directory.Exists(Path.Combine(_codexHome, "archived_sessions"))
            : Directory.Exists(Path.Combine(_dshHome, "sessions"));

        return new LiveSourceStatus(sourceId, enabled, rootExists, fileCount, responseCount, agentCount, malformed);
    }

    private static bool IsEnabled(string sourceId, bool codexEnabled, bool dshEnabled) => sourceId switch
    {
        LiveSources.Codex => codexEnabled,
        LiveSources.Dsh => dshEnabled,
        _ => false
    };

    private IEnumerable<DiscoveredFile> EnumerateSource(string sourceId, long nowMs, CancellationToken cancellationToken)
    {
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

            IEnumerable<string> paths;
            try
            {
                paths = Directory.EnumerateFiles(root, "*", options);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            IEnumerator<string> enumerator;
            try
            {
                enumerator = paths.GetEnumerator();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            using (enumerator)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool moved;
                    try
                    {
                        moved = enumerator.MoveNext();
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        break;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    var path = enumerator.Current;
                    if (!IsCandidate(sourceId, path) || !seen.Add(path))
                    {
                        continue;
                    }

                    FileInfo info;
                    try
                    {
                        info = new FileInfo(path);
                        if (!info.Exists)
                        {
                            continue;
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    long mtimeMs;
                    long length;
                    try
                    {
                        mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        length = info.Length;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    if (mtimeMs < nowMs - RecentFileWindowMs)
                    {
                        continue;
                    }

                    yield return new DiscoveredFile(path, sourceId, length, mtimeMs);
                }
            }
        }
    }

    private List<DiscoveredFile> Discover(string sourceId, long nowMs, CancellationToken cancellationToken)
    {
        var result = new List<DiscoveredFile>();
        try
        {
            result.AddRange(EnumerateSource(sourceId, nowMs, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 整个目录暂时不可读时，当作没有文件；UI 会显示「未找到」或旧数据。
        }

        return result;
    }

    private static bool IsCandidate(string sourceId, string path)
    {
        var name = Path.GetFileName(path);
        if (sourceId == LiveSources.Codex)
        {
            return name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);
        }

        if (sourceId == LiveSources.Dsh)
        {
            return name.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private void UpdateFile(DiscoveredFile file, CancellationToken cancellationToken)
    {
        if (!_files.TryGetValue(file.Path, out var state))
        {
            state = CreateState(file.Path, file.SourceId);
            _files.Add(file.Path, state);
        }

        if (!state.Initialized)
        {
            ReadInitial(state, file, cancellationToken);
            return;
        }

        if (file.Length == state.LastLength && file.MtimeMs == state.LastMtimeMs)
        {
            return;
        }

        if (state.IsCompressedCodex
            || file.Length < state.LastLength
            || file.Length < state.Offset)
        {
            ResetTrackedFile(state);
            ReadInitial(state, file, cancellationToken);
            return;
        }

        if (file.Length > state.Offset)
        {
            var bytes = ReadRangeShared(state.Path, state.Offset, file.Length - state.Offset);
            if (state.IsDshZstd)
            {
                var consumed = LiveZstd.ScanFrameStream(
                    bytes,
                    decoded => FeedLines(state, decoded),
                    ref state.ZstdMalformed,
                    cancellationToken);
                state.Offset += consumed;
            }
            else
            {
                FeedLines(state, bytes);
                state.Offset += bytes.Length;
            }
        }

        if (state.IsDshZstd)
        {
            // 不完整帧的尾巴留在 Offset 之前；只要文件没变就不重复扫描。
            state.LastLength = file.Length;
            state.LastMtimeMs = file.MtimeMs;
        }
        else
        {
            state.LastLength = state.Offset;
            state.LastMtimeMs = file.MtimeMs;
        }
    }

    private TrackedFile CreateState(string path, string sourceId)
    {
        var state = new TrackedFile(path, sourceId);
        state.Parser = sourceId == LiveSources.Codex
            ? new CodexSessionParser(path, key => _dedupe.TryClaim(key, path))
            : new DshSessionParser(path, key => _dedupe.TryClaim(key, path));
        return state;
    }

    private void ResetTrackedFile(TrackedFile state)
    {
        _dedupe.ReleaseOwner(state.Path);
        state.Parser.Reset();
        state.Responses.Clear();
        state.Lines.Reset();
        state.Offset = 0;
        state.LastLength = -1;
        state.LastMtimeMs = -1;
        state.ZstdMalformed = 0;
        state.Initialized = false;
    }

    private void ReadInitial(TrackedFile state, DiscoveredFile file, CancellationToken cancellationToken)
    {
        try
        {
            state.Initialized = true;
            state.LastLength = file.Length;
            state.LastMtimeMs = file.MtimeMs;
            state.Offset = 0;

            var bytes = ReadAllBytesShared(state.Path);
            if (state.IsCompressedCodex)
            {
                if (LiveZstd.TryDecompressWhole(bytes, MaxWholeDecompressedBytes, out var decoded))
                {
                    FeedLines(state, decoded);
                }
                else
                {
                    state.ZstdMalformed++;
                }

                state.Offset = bytes.Length;
            }
            else if (state.IsDshZstd)
            {
                state.Offset = LiveZstd.ScanFrameStream(
                    bytes,
                    decoded => FeedLines(state, decoded),
                    ref state.ZstdMalformed,
                    cancellationToken);
            }
            else
            {
                FeedLines(state, bytes);
                state.Offset = bytes.Length;
            }

            // 以发现时的长度为准：如果读取期间文件又增长，下一轮会从当前 Offset 继续追加读取，
            // 不会把刚读到的内容误判成缩小/替换而重置。
            state.LastLength = file.Length;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ResetTrackedFile(state);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or NotSupportedException or System.Security.SecurityException)
        {
            ResetTrackedFile(state);
            throw;
        }
    }

    private static void FeedLines(TrackedFile state, ReadOnlySpan<byte> bytes)
    {
        state.Lines.Append(bytes, line => state.Parser.ApplyLine(line, response => state.Responses[response.Key] = response));
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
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

    private static byte[] ReadRangeShared(string path, long offset, long count)
    {
        if (count <= 0)
        {
            return Array.Empty<byte>();
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(offset, SeekOrigin.Begin);
        var length = (int)Math.Min(count, int.MaxValue);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var got = stream.Read(buffer, read, length - read);
            if (got <= 0)
            {
                break;
            }

            read += got;
        }

        if (read != length)
        {
            Array.Resize(ref buffer, read);
        }

        return buffer;
    }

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

    private sealed class TrackedFile
    {
        public TrackedFile(string path, string sourceId)
        {
            Path = path;
            SourceId = sourceId;
            Parser = null!;
        }

        public string Path { get; }
        public string SourceId { get; }
        public ILiveSessionParser Parser { get; set; }
        public LiveLineAccumulator Lines { get; } = new();
        public Dictionary<string, LiveResponse> Responses { get; } = new(StringComparer.Ordinal);
        public long Offset;
        public long LastLength = -1;
        public long LastMtimeMs = -1;
        public bool Initialized;
        public long ZstdMalformed;

        public bool IsCompressedCodex =>
            SourceId == LiveSources.Codex && Path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);

        public bool IsDshZstd =>
            SourceId == LiveSources.Dsh && (Path.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase)
                                             || Path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase));
    }

    private readonly record struct DiscoveredFile(string Path, string SourceId, long Length, long MtimeMs);
}
