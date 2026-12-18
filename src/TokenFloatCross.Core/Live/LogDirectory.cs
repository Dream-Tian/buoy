using System.Collections.Concurrent;
using Buoy.History;

namespace Buoy.Live;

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
    private long _nextScan;
    private int _reset = 1;
    internal bool Exists { get; private set; }
    internal bool IsDirty => !_pending.IsEmpty || Volatile.Read(ref _reset) != 0;
    internal bool NeedsCheck => IsDirty || changed == null || Environment.TickCount64 >= _nextScan;
    internal int Scans { get; private set; }

    private bool Candidate(string path, string? root = null)
    {
        var jsonl = path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        var compressed = (source is LiveSources.Codex or LiveSources.Dsh)
            && (path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase));
        if (!jsonl && !compressed)
        {
            return false;
        }

        return accept is null || (root is not null && accept(root, path));
    }

    private bool Accepted(string path) => roots.Any(root =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        && Candidate(path, root));

    private void Notify(string path)
    {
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

    private void Watch(string root)
    {
        if (changed == null || _watchers.ContainsKey(root)) return;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime
            };
            watcher.Changed += (_, e) => { if (Candidate(e.FullPath)) Notify(e.FullPath); };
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
                        RecurseSubdirectories = true, IgnoreInaccessible = true,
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
            foreach (var path in _pending.Keys)
                if (_pending.TryRemove(path, out _) && Accepted(path)) Stat(path);
        }
        return _files.Values;
    }

    private void Stat(string path)
    {
        _files.Remove(path);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & (FileAttributes.Hidden | FileAttributes.System |
                    FileAttributes.ReparsePoint)) != 0) return;
            _files[path] = new LogFile(new HistoryFileCursor(path, source, info.Length,
                info.LastWriteTimeUtc.Ticks), info.CreationTimeUtc.Ticks);
        }
        catch (Exception e) when (IsIo(e)) { }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        _watchers.Clear();
    }
}
