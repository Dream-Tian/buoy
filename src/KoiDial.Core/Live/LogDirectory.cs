using System.Collections.Concurrent;
using KoiDial.History;

namespace KoiDial.Live;

internal sealed record LogFile(HistoryFileCursor Cursor, long CreatedTicks);

/// <summary>
/// 每个来源单独监听。系统回调只记录路径，文件 I/O 在串行读取器上进行。
/// 目录变动、通知溢出及周期兜底重新枚举，普通追加只检查发生变化的路径。
/// </summary>
internal sealed class LogDirectory(string source, string[] roots, Action? changed,
    Func<string, string, bool>? accept = null) : IDisposable
{
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LogFile> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Length, long Mtime)> _walFiles = new(StringComparer.Ordinal);
    private long _nextWalCheck;
    private long _nextScan;
    private int _reset = 1;
    internal bool Exists { get; private set; }
    internal bool IsDirty
    {
        get
        {
            CheckWalFiles();
            return !_pending.IsEmpty || Volatile.Read(ref _reset) != 0;
        }
    }
    internal bool NeedsCheck => IsDirty || changed == null || Environment.TickCount64 >= _nextScan;
    internal int Scans { get; private set; }

    private bool Candidate(string path, string? root = null)
    {
        if (source == LiveSources.Antigravity)
        {
            return path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _);
        }

        var jsonl = path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        var compressed = (source is LiveSources.Codex or LiveSources.Dsh)
            && (path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase));
        if (!jsonl && !compressed)
        {
            return false;
        }

        return accept is null || root is null || accept(root, path);
    }

    private bool Accepted(string path) => roots.Any(root =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        && Candidate(path, root));

    private void Notify(string path)
    {
        if (source == LiveSources.Antigravity)
        {
            // WAL 追加、截断和移除都可能改变可见内容，-shm 锁变动无需重读。
            if (path.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
            if (Candidate(path)) _pending[path] = 0;
            else if (roots.Contains(path)) Interlocked.Exchange(ref _reset, 1);
            else return;
            changed?.Invoke();
            return;
        }

        // 通知里只知道完整路径，接受规则按每个 root 再查一次的成本太高；
        // 只要扩展名可能相关就排队，Collect 时会用真正的 root 规则再过滤。
        if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase))
        {
            _pending[path] = 0;
        }
        else
        {
            Interlocked.Exchange(ref _reset, 1);
        }

        changed?.Invoke();
    }

    private static bool IsIo(Exception e) => e is IOException or UnauthorizedAccessException
        or NotSupportedException or System.Security.SecurityException;

    // macOS 上 SQLite 持续打开 WAL 时，文件通知可能一直延迟到关闭。实时页每秒只核对
    // 已有 WAL 的大小和修改时间，无变化时沿用内存快照，不打开数据库或重新枚举目录。
    private void CheckWalFiles()
    {
        if (_walFiles.Count == 0 || Environment.TickCount64 < _nextWalCheck) return;
        _nextWalCheck = Environment.TickCount64 + 1000;
        foreach (var (path, last) in _walFiles)
        {
            try
            {
                var wal = new FileInfo(path + "-wal");
                if (!wal.Exists || wal.Length != last.Length || wal.LastWriteTimeUtc.Ticks != last.Mtime)
                    _pending[path] = 0;
            }
            catch (Exception e) when (IsIo(e)) { _pending[path] = 0; }
        }
    }

    private void Watch(string root)
    {
        if (changed == null || _watchers.ContainsKey(root)) return;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = source != LiveSources.Antigravity,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime
            };
            watcher.Changed += (_, e) =>
            {
                if (source == LiveSources.Antigravity || Candidate(e.FullPath)) Notify(e.FullPath);
            };
            watcher.Created += (_, e) => Notify(e.FullPath);
            watcher.Deleted += (_, e) => Notify(e.FullPath);
            watcher.Renamed += (_, e) => { Notify(e.OldFullPath); Notify(e.FullPath); };
            watcher.Error += (_, _) => Notify(root);
            watcher.EnableRaisingEvents = true;
            _watchers.Add(root, watcher);
        }
        catch (Exception error) when (IsIo(error) || error is ArgumentException)
        {
            watcher?.Dispose();
        }
    }

    internal IEnumerable<LogFile> Collect(bool force, CancellationToken ct)
    {
        var reset = Interlocked.Exchange(ref _reset, 0) != 0;
        if (force || reset || changed == null || Environment.TickCount64 >= _nextScan)
        {
            Scans++;
            _pending.Clear();
            _files.Clear();
            _walFiles.Clear();
            Exists = false;
            var fallback = false;
            foreach (var root in roots)
            {
                if (reset || !Directory.Exists(root))
                {
                    if (_watchers.Remove(root, out var stale)) stale.Dispose();
                    if (!Directory.Exists(root)) continue;
                }
                Exists = true;
                Watch(root);
                fallback |= !_watchers.ContainsKey(root);
                try
                {
                    foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = source != LiveSources.Antigravity, IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
                    }))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Candidate(path, root)) Stat(path);
                    }
                }
                catch (Exception e) when (IsIo(e)) { fallback = true; }
                catch (OperationCanceledException) { Interlocked.Exchange(ref _reset, 1); throw; }
            }
            _nextScan = Environment.TickCount64 + (fallback ? 3000 : 30000);
        }
        else
        {
            CheckWalFiles();
            foreach (var path in _pending.Keys)
                if (_pending.TryRemove(path, out _) && Accepted(path)) Stat(path);
        }
        return _files.Values;
    }

    private void Stat(string path)
    {
        _files.Remove(path);
        _walFiles.Remove(path);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & (FileAttributes.Hidden | FileAttributes.System |
                    FileAttributes.ReparsePoint)) != 0) return;
            var length = info.Length;
            var modified = info.LastWriteTimeUtc.Ticks;
            if (source == LiveSources.Antigravity)
            {
                var wal = new FileInfo(path + "-wal");
                if (wal.Exists)
                {
                    if ((wal.Attributes & FileAttributes.ReparsePoint) != 0) return;
                    _walFiles[path] = (wal.Length, wal.LastWriteTimeUtc.Ticks);
                    length += wal.Length;
                    modified = Math.Max(modified, wal.LastWriteTimeUtc.Ticks);
                }
            }
            _files[path] = new LogFile(new HistoryFileCursor(path, source, length, modified), info.CreationTimeUtc.Ticks);
        }
        catch (Exception e) when (IsIo(e)) { }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        _watchers.Clear();
    }
}
