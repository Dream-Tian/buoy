using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KoiDial.History;

/// <summary>仅记录最近一次完整检查，供离线启动时提示。这个本机文件不参与设备合并或版本号判定。</summary>
public sealed class UsageSyncCheckpoint(string dataFolder)
{
    private readonly string _path = Path.Combine(dataFolder, "usage-sync-status.json");
    private readonly object _gate = new();
    private sealed record Entry(string FolderKey, long CheckedAtMs);
    private Entry? _saved;

    private static string Key(string folder, string deviceId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId + "\n" + folder)));

    public long Load(string folder, string deviceId, long nowMs)
    {
        lock (_gate)
        {
            try
            {
                if (_saved is null && new FileInfo(_path) is { Exists: true, Length: <= 1024 })
                    _saved = JsonSerializer.Deserialize<Entry>(File.ReadAllText(_path));
                return _saved is { CheckedAtMs: > 0 } saved && saved.CheckedAtMs <= nowMs
                    && saved.FolderKey == Key(folder, deviceId) ? saved.CheckedAtMs : 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return 0;
            }
        }
    }

    // 常规同步最多每小时落盘一次。进入异常状态或退出时补记最后一次成功时间。
    public void Save(string folder, string deviceId, long checkedAtMs, bool flush = false)
    {
        if (checkedAtMs <= 0) return;
        lock (_gate)
        {
            var entry = new Entry(Key(folder, deviceId), checkedAtMs);
            if (_saved == entry || (!flush && _saved?.FolderKey == entry.FolderKey
                && checkedAtMs - _saved.CheckedAtMs is >= 0 and < 3_600_000)) return;
            var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(entry));
                File.Move(temp, _path, overwrite: true);
                _saved = entry;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 状态记录失败不能把本轮有效的共享快照标为失败。
                try { File.Delete(temp); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
