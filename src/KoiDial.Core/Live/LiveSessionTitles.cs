using System.Text.Json;

namespace KoiDial.Live;

/// <summary>标题来自独立的本地元数据。在读取日志之后补充，改名不需要重建索引。</summary>
internal sealed class LiveSessionTitles(LiveSourceLocations locations)
{
    private readonly record struct Stamp(long Length, long Modified);
    private Stamp? _codexStamp;
    private readonly Dictionary<string, string> _codex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Stamp Stamp, string? Title)> _dsh = new(StringComparer.Ordinal);
    private IReadOnlyList<LiveAgent>? _lastAgents;
    private IReadOnlyList<LiveAgent> _namedAgents = [];
    private long _checkedAt;

    public LiveReadResult Attach(LiveReadResult result, long nowMs)
    {
        // 即使没有新响应也要定期检查改名。半秒一次的界面刷新复用已解析的标题。
        if (!ReferenceEquals(result.Agents, _lastAgents) || nowMs - _checkedAt is < 0 or >= 3000)
        {
            _namedAgents = WithTitles(result.Agents);
            _lastAgents = result.Agents;
            _checkedAt = nowMs;
        }
        return ReferenceEquals(result.Agents, _namedAgents) ? result : result with { Agents = _namedAgents };
    }

    private IReadOnlyList<LiveAgent> WithTitles(IReadOnlyList<LiveAgent> agents)
    {
        LiveAgent[]? named = null;
        var checkedCodex = false;
        HashSet<string>? dshIds = null;
        for (var i = 0; i < agents.Count; i++)
        {
            var agent = agents[i];
            if (agent.SessionId is not { Length: > 0 } id) continue;
            string? title;
            switch (agent.SourceId)
            {
                case LiveSources.Codex:
                    if (!checkedCodex) RefreshCodex();
                    checkedCodex = true;
                    title = _codex.GetValueOrDefault(id);
                    break;
                case LiveSources.Dsh:
                    (dshIds ??= new(StringComparer.Ordinal)).Add(id);
                    title = ReadDsh(id);
                    break;
                default:
                    continue;
            }
            if (title is null) continue;
            named ??= agents.ToArray();
            named[i] = agent with { SessionTitle = title };
        }

        if (!checkedCodex)
        {
            _codex.Clear();
            _codexStamp = null;
        }
        foreach (var key in _dsh.Keys)
            if (dshIds?.Contains(key) != true) _dsh.Remove(key);
        return named ?? agents;
    }

    private void RefreshCodex()
    {
        var path = locations.CodexSessionIndex;
        try
        {
            var stamp = Inspect(path, 16 * 1024 * 1024);
            if (stamp == _codexStamp) return;
            _codex.Clear();
            _codexStamp = null;
            if (stamp is null) return;
            using var reader = new StreamReader(Open(path));
            while (reader.ReadLine() is { } line)
            {
                if (line.Length is 0 or > 64 * 1024) continue;
                try
                {
                    using var json = JsonDocument.Parse(line);
                    var root = json.RootElement;
                    if (LiveJson.String(root, "id") is not { } id) continue;
                    // 同一个 id 的改名记录追加在末尾。只认 thread_name，不用首条消息生成标题。
                    if (root.TryGetProperty("thread_name", out var name))
                    {
                        if (Clean(LiveJson.StringValue(name)) is { } title) _codex[id] = title;
                        else _codex.Remove(id);
                    }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    // 跳过损坏行和写入中的末行，保留其他会话的名称。
                }
            }
            _codexStamp = stamp;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _codex.Clear();
            _codexStamp = null;
        }
    }

    private string? ReadDsh(string id)
    {
        // id 来自日志，不能把它当成任意相对路径。
        if (id.Length > 128 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        var path = Path.Combine(locations.DshSessionCache, id + ".json");
        try
        {
            if (Inspect(path, 4 * 1024 * 1024) is not { } stamp)
            {
                _dsh.Remove(id);
                return null;
            }
            if (_dsh.TryGetValue(id, out var cached) && cached.Stamp == stamp) return cached.Title;
            using var stream = Open(path);
            using var json = JsonDocument.Parse(stream);
            var title = Clean(LiveJson.NestedString(json.RootElement, "record", "rows", "title", "val"));
            _dsh[id] = (stamp, title);
            return title;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Stamp? Inspect(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length <= maxBytes && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? new Stamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var text = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length <= 256) return text;
        return text[..(char.IsHighSurrogate(text[255]) ? 255 : 256)] + "…";
    }
}
