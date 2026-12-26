using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoiDial.Live;

namespace KoiDial.History;

/// <summary>
/// 多设备同步里一台设备的每日汇总快照。<see cref="Revision"/> 只在一台设备内部递增，
/// 用来在单设备文件重复 / 冲突时选最新的一份；跨设备不做比较。
/// 快照只带每日计数和计算后的分组峰值，不带原始日志、对话内容或本机文件游标。
/// </summary>
public sealed record UsageSyncSnapshot(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("device_name")] string DeviceName,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("updated_at_ms")] long UpdatedAtMs,
    [property: JsonPropertyName("timezone_offset_minutes")] int TimezoneOffsetMinutes,
    [property: JsonPropertyName("rows")] IReadOnlyList<DailyUsageRow> Rows,
    [property: JsonPropertyName("quota")] UsageSyncQuota? Quota = null,
    [property: JsonPropertyName("peaks")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<HistoryPeakSpeedSample>? Peaks = null);

/// <summary>
/// 逐条 Codex 响应的最小花费信息，用来在账户级 5h / 7d 窗口里合并各设备用量。
/// 只带时间、模型和 token 计数，不带请求 key、会话、项目路径或任何文本。
/// 只保留能按模型与结束分钟重新计价的结构字段。
/// </summary>
public sealed record UsageSyncQuotaSpend(
    [property: JsonPropertyName("end_ms")] long EndMs,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("input_tokens")] long InputTokens,
    [property: JsonPropertyName("cached_input_tokens")] long CachedInputTokens,
    [property: JsonPropertyName("cache_write_input_tokens")] long CacheWriteInputTokens,
    [property: JsonPropertyName("output_tokens")] long OutputTokens,
    [property: JsonPropertyName("reasoning_tokens")] long ReasoningTokens);

/// <summary>账号级的官方额度观测，跨设备合并时按时间排序并去重。</summary>
public sealed record UsageSyncQuotaObservation(
    [property: JsonPropertyName("source")] string SourceId,
    [property: JsonPropertyName("window_minutes")] int WindowMinutes,
    [property: JsonPropertyName("used_percent")] double UsedPercent,
    [property: JsonPropertyName("reset_at_ms")] long? ResetAtMs,
    [property: JsonPropertyName("observed_ms")] long ObservedMs,
    [property: JsonPropertyName("plan")] string? Plan);

/// <summary>
/// 一台设备当前 Codex 账号的配额相关数据。账号标识是账号 id 的 SHA-256，不是 token；
/// 只与 AccountKey 相同的其他设备合并，未登录或无法识别账号时为 null / 空。
/// </summary>
public sealed record UsageSyncQuota(
    [property: JsonPropertyName("account_key")] string AccountKey,
    [property: JsonPropertyName("spend")] IReadOnlyList<UsageSyncQuotaSpend> Spend,
    [property: JsonPropertyName("observations")] IReadOnlyList<UsageSyncQuotaObservation> Observations);

/// <summary>本机历史与同步配额数据之间的转换、归一化和账号隔离辅助。</summary>
public static class UsageSyncQuotaData
{
    public const int LookbackDays = 30;
    public const int MaxCachedEvents = 120_000;
    public const long StaleAfterMs = 24L * 60 * 60 * 1000;
    private const long MaxTokenCount = 1_000_000_000_000L;

    /// <summary>
    /// 远端配额快照是否超过 24 小时没有更新。快照只在内容变化时写入，所以这是一个
    /// 保守提示：旧快照仍可能包含有效的历史窗口数据，不能被直接丢弃。
    /// </summary>
    public static bool IsSnapshotStale(long updatedAtMs, long nowMs)
    {
        if (updatedAtMs <= 0) return true;
        var age = nowMs > updatedAtMs ? nowMs - updatedAtMs : 0;
        return age > StaleAfterMs;
    }

    public static string? NormalizeAccountKey(string? accountKey)
    {
        var key = (accountKey ?? string.Empty).Trim().ToLowerInvariant();
        return key.Length > 0 && key.Length <= 128 ? key : null;
    }

    /// <summary>从本机 30 天的 Codex 响应 / 额度观测中提取可同步的账号级配额数据。</summary>
    public static UsageSyncQuota? Capture(
        string? accountKey,
        IReadOnlyList<LiveResponse>? responses,
        IReadOnlyList<LiveQuotaObservation>? observations)
    {
        var key = NormalizeAccountKey(accountKey);
        if (key is null) return null;

        var spend = new List<UsageSyncQuotaSpend>();
        foreach (var response in responses ?? Array.Empty<LiveResponse>())
        {
            if (response is null || response.EndMs <= 0
                || !string.Equals(response.SourceId, LiveSources.Codex, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            spend.Add(new UsageSyncQuotaSpend(
                response.EndMs,
                string.IsNullOrWhiteSpace(response.Model) ? null : response.Model.Trim(),
                ClampTokens(response.InputTokens),
                ClampTokens(response.CachedInputTokens),
                ClampTokens(response.CacheWriteInputTokens),
                ClampTokens(response.OutputTokens),
                ClampTokens(response.ReasoningTokens)));
        }

        var quotaObservations = new List<UsageSyncQuotaObservation>();
        foreach (var observation in observations ?? Array.Empty<LiveQuotaObservation>())
        {
            if (observation is null
                || !string.Equals(observation.SourceId, LiveSources.Codex, StringComparison.OrdinalIgnoreCase)
                || observation.WindowMinutes <= 0
                || !double.IsFinite(observation.UsedPercent) || observation.UsedPercent < 0
                || observation.ResetAtMs is not > 0
                || observation.ObservedMs <= 0)
            {
                continue;
            }

            quotaObservations.Add(new UsageSyncQuotaObservation(
                LiveSources.Codex,
                observation.WindowMinutes,
                observation.UsedPercent,
                observation.ResetAtMs,
                observation.ObservedMs,
                string.IsNullOrWhiteSpace(observation.Plan) ? null : observation.Plan.Trim()));
        }

        return OrderedQuota(key, spend, quotaObservations);
    }

    public static UsageSyncQuota? Normalize(UsageSyncQuota? quota)
    {
        if (quota is null) return null;
        var key = NormalizeAccountKey(quota.AccountKey);
        if (key is null) return null;

        var spend = new List<UsageSyncQuotaSpend>(quota.Spend?.Count ?? 0);
        foreach (var item in quota.Spend ?? [])
        {
            if (item is null || item.EndMs <= 0) continue;
            var model = string.IsNullOrWhiteSpace(item.Model) ? null : item.Model.Trim();
            if (model == item.Model && Valid(item.InputTokens) && Valid(item.CachedInputTokens)
                && Valid(item.CacheWriteInputTokens) && Valid(item.OutputTokens) && Valid(item.ReasoningTokens))
            {
                spend.Add(item);
                continue;
            }

            spend.Add(new UsageSyncQuotaSpend(
                item.EndMs, model, ClampTokens(item.InputTokens), ClampTokens(item.CachedInputTokens),
                ClampTokens(item.CacheWriteInputTokens), ClampTokens(item.OutputTokens), ClampTokens(item.ReasoningTokens)));
        }

        var observations = new List<UsageSyncQuotaObservation>(quota.Observations?.Count ?? 0);
        foreach (var item in quota.Observations ?? [])
        {
            if (item is null
                || !string.Equals(item.SourceId, LiveSources.Codex, StringComparison.OrdinalIgnoreCase)
                || item.WindowMinutes <= 0
                || !double.IsFinite(item.UsedPercent) || item.UsedPercent < 0
                || item.ResetAtMs is not > 0
                || item.ObservedMs <= 0)
                continue;

            var plan = string.IsNullOrWhiteSpace(item.Plan) ? null : item.Plan.Trim();
            observations.Add(item.SourceId == LiveSources.Codex && plan == item.Plan
                ? item : item with { SourceId = LiveSources.Codex, Plan = plan });
        }

        return OrderedQuota(key, spend, observations);

        static bool Valid(long tokens) => tokens is >= 0 and <= MaxTokenCount;
    }

    // 本机采集与文件读取使用完全相同的顺序，已排序的快照只需线性检查。
    private static UsageSyncQuota OrderedQuota(string key, List<UsageSyncQuotaSpend> spend,
        List<UsageSyncQuotaObservation> observations)
    {
        SortIfNeeded(spend, static (a, b) =>
        {
            var order = a.EndMs.CompareTo(b.EndMs);
            if (order == 0) order = string.CompareOrdinal(a.Model, b.Model);
            if (order == 0) order = a.InputTokens.CompareTo(b.InputTokens);
            if (order == 0) order = a.CachedInputTokens.CompareTo(b.CachedInputTokens);
            if (order == 0) order = a.CacheWriteInputTokens.CompareTo(b.CacheWriteInputTokens);
            if (order == 0) order = a.OutputTokens.CompareTo(b.OutputTokens);
            return order != 0 ? order : a.ReasoningTokens.CompareTo(b.ReasoningTokens);
        });
        SortIfNeeded(observations, static (a, b) =>
        {
            var order = a.ObservedMs.CompareTo(b.ObservedMs);
            if (order == 0) order = a.WindowMinutes.CompareTo(b.WindowMinutes);
            if (order == 0) order = a.UsedPercent.CompareTo(b.UsedPercent);
            if (order == 0) order = Nullable.Compare(a.ResetAtMs, b.ResetAtMs);
            return order != 0 ? order : string.CompareOrdinal(a.Plan, b.Plan);
        });
        return new UsageSyncQuota(key, spend.AsReadOnly(), observations.AsReadOnly());

        static void SortIfNeeded<T>(List<T> items, Comparison<T> compare)
        {
            for (var i = 1; i < items.Count; i++)
            {
                if (compare(items[i - 1], items[i]) <= 0) continue;
                items.Sort(compare);
                break;
            }
        }
    }

    /// <summary>把同步来的配额花费还原成估算器能接收的最小 LiveResponse（无会话 / 请求标识）。</summary>
    public static IReadOnlyList<LiveResponse> ExpandResponses(UsageSyncQuota? quota)
    {
        if (quota is null) return Array.Empty<LiveResponse>();
        return quota.Spend.Select((item, index) => new LiveResponse(
            Key: "sync-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SourceId: LiveSources.Codex,
            AgentId: string.Empty,
            SessionId: null,
            Model: item.Model,
            StartMs: null,
            EndMs: item.EndMs,
            InputTokens: item.InputTokens,
            CachedInputTokens: item.CachedInputTokens,
            CacheWriteInputTokens: item.CacheWriteInputTokens,
            OutputTokens: item.OutputTokens,
            ReasoningTokens: item.ReasoningTokens,
            FirstContentMs: null,
            Final: true)).ToArray();
    }

    public static IReadOnlyList<LiveQuotaObservation> ExpandObservations(UsageSyncQuota? quota)
    {
        if (quota is null) return Array.Empty<LiveQuotaObservation>();
        return quota.Observations.Select(item => new LiveQuotaObservation(
            LiveSources.Codex,
            item.WindowMinutes,
            item.UsedPercent,
            item.ResetAtMs,
            item.ObservedMs,
            item.Plan)).ToArray();
    }

    private static long ClampTokens(long value) => value < 0 ? 0 : value > MaxTokenCount ? MaxTokenCount : value;
}

/// <summary>读取共享文件夹里所有设备快照的结果。损坏或缺字段的文件会跳过并记入 Warnings。</summary>
public sealed record UsageSyncReadResult(
    IReadOnlyList<UsageSyncSnapshot> Devices,
    IReadOnlyList<string> Warnings,
    int ScannedFiles)
{
    internal int ReusedFiles { get; init; }
}

/// <summary>把本机快照写进共享文件夹后再读回所有设备的结果。</summary>
public sealed record UsageSyncFolderWriteResult(
    UsageSyncSnapshot Local,
    bool Wrote,
    UsageSyncReadResult Read)
{
    /// <summary>内容未变时为 null。发布受阻时保留原文件，Local.Revision 不递增。</summary>
    public string? PublishError { get; init; }
}

/// <summary>把多个设备快照按「全部设备」或指定设备展平成普通日报行，交给现有报表聚合。</summary>
public static class UsageSyncRows
{
    public const string AllDevices = "all";

    /// <summary>主窗、迷你卡片和模型筛选共用同一天的记录。本机始终取最新汇总，只从快照补充其他设备。</summary>
    public static IReadOnlyList<DailyUsageRow> ForDay(
        DateOnly day,
        IReadOnlyList<DailyUsageRow> localRows,
        string localDeviceId,
        IReadOnlyList<UsageSyncSnapshot>? devices) =>
        ForRange(day, day, localRows, localDeviceId, devices);

    /// <summary>
    /// 多天合并：本机始终取最新的本地日报，其他设备只补充共享快照里的记录。
    /// 托盘用量面板和系统小组件与「现在」页共用同一份合并规则，不会把本机重复加一次。
    /// </summary>
    public static IReadOnlyList<DailyUsageRow> ForRange(
        DateOnly from,
        DateOnly to,
        IReadOnlyList<DailyUsageRow> localRows,
        string localDeviceId,
        IReadOnlyList<UsageSyncSnapshot>? devices)
    {
        if (to < from) return Array.Empty<DailyUsageRow>();
        var rows = RowsInRange(localRows, from, to);
        if (devices is null) return rows;
        foreach (var device in devices)
        {
            if (string.Equals(device.DeviceId, localDeviceId, StringComparison.OrdinalIgnoreCase)) continue;
            rows.AddRange(RowsInRange(device.Rows, from, to));
        }

        return rows;
    }

    private static List<DailyUsageRow> RowsInRange(
        IReadOnlyList<DailyUsageRow> source, DateOnly from, DateOnly to)
    {
        var rows = new List<DailyUsageRow>();
        foreach (var row in source)
        {
            if (DailyUsageTime.TryParseDay(row.Day, out var day) && day >= from && day <= to)
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    public static IReadOnlyList<DailyUsageRow> Select(
        IReadOnlyList<UsageSyncSnapshot> devices,
        string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var filter = string.IsNullOrWhiteSpace(deviceId)
                     || string.Equals(deviceId.Trim(), AllDevices, StringComparison.OrdinalIgnoreCase)
            ? null
            : deviceId.Trim();
        return devices
            .Where(device => filter is null
                             || string.Equals(device.DeviceId, filter, StringComparison.OrdinalIgnoreCase))
            .SelectMany(device => device.Rows)
            .ToArray();
    }
}

/// <summary>本机设备身份的持久化和设备名归一化。</summary>
public static class UsageSyncIdentity
{
    public const string DeviceIdFileName = "device-id.txt";

    /// <summary>
    /// 设备 id 单独存在文件里，不跟着普通设置一起改；重装应用只要数据目录还在，设备就还是同一台。
    /// 读到损坏的文件会换一个新 id；目录不可写时本次仍返回 id，不因为同步失败挡住应用启动。
    /// </summary>
    public static string LoadOrCreateDeviceId(string dataFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataFolder);
        var folder = Path.GetFullPath(dataFolder);
        var path = Path.Combine(folder, DeviceIdFileName);

        try
        {
            if (File.Exists(path))
            {
                var stored = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (Guid.TryParse(stored, out var parsed))
                {
                    return parsed.ToString("N");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Guid.NewGuid().ToString("N");
        }

        var created = Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(folder);
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, created, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 身份文件写不进去时仍然让本次运行有一个稳定 id；不能因此影响主程序启动。
        }

        return created;
    }

    /// <summary>用户填了名字就用用户的名字，否则用机器名；最多 48 个字符。</summary>
    public static string ResolveDeviceName(string? customName)
    {
        var name = customName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            name = Environment.MachineName.Trim();
        }

        return NormalizeDeviceName(name, "我的设备");
    }

    public static string NormalizeDeviceName(string? name, string fallback = "未命名设备")
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) trimmed = fallback;
        return trimmed.Length <= 48 ? trimmed : trimmed[..48];
    }
}

/// <summary>
/// 共享文件夹布局：<c>&lt;选择的目录&gt;/devices/device-&lt;uuid&gt;.json</c>。
/// 每台设备只写自己的文件，读者枚举目录并按 device_id + revision 去重。
/// 不要求目录本身叫 KoiDialSync；它是用户在 iCloud / OneDrive / Syncthing 里选的任意目录。
/// </summary>
public sealed class UsageSyncFolder
{
    public const int SchemaVersion = 1;
    public const string DevicesDirectoryName = "devices";
    internal const int MaxSnapshotBytes = 16 * 1024 * 1024;
    internal const int MaxCachedFiles = 32;
    private const long MaxCachedBytes = 2L * MaxSnapshotBytes;
    private const int HeaderBytes = 512;
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromMinutes(5);

    private readonly record struct FileStamp(long Size, DateTime Written, DateTime Created)
    {
        internal static FileStamp Read(FileStream file) => new(file.Length,
            File.GetLastWriteTimeUtc(file.SafeFileHandle), File.GetCreationTimeUtc(file.SafeFileHandle));
    }

    private sealed record CachedFile(FileStamp Stamp, byte[] Header, long CheckedAt, UsageSyncSnapshot Snapshot);
    private Dictionary<string, CachedFile> _files = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly object _gate = new();

    public UsageSyncFolder(string rootPath) : this(rootPath, TimeProvider.System)
    {
    }

    internal UsageSyncFolder(string rootPath, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        RootPath = Path.GetFullPath(rootPath);
        _clock = clock;
    }

    public string RootPath { get; }

    public string DevicesPath => Path.Combine(RootPath, DevicesDirectoryName);

    /// <summary>用户主动核对目录时强制重新解析，内容相同仍然不改写快照。</summary>
    public void InvalidateCache()
    {
        lock (_gate) _files.Clear();
    }

    /// <summary>一写一读：先把本机快照写到自己的文件，再读回所有设备。</summary>
    /// <param name="deviceId">本机 uuid；无效值会抛 <see cref="ArgumentException"/>。</param>
    /// <param name="deviceName">本机显示名。</param>
    /// <param name="rows">本机每日汇总，只应包含本机数据。</param>
    /// <param name="timezoneOffsetMinutes">本机当前 UTC 偏移，用于未来跨时区展示。</param>
    /// <param name="nowMs">快照更新时刻，Unix 毫秒。</param>
    /// <param name="forceWrite">即使内容没变也递增 revision 写一份。</param>
    /// <param name="peaks">本机按日、来源、模型计算的实测峰值；旧版调用不传时保持缺省。</param>
    public UsageSyncFolderWriteResult PublishAndRead(
        string deviceId,
        string deviceName,
        IReadOnlyList<DailyUsageRow> rows,
        int timezoneOffsetMinutes,
        long nowMs,
        bool forceWrite = false,
        UsageSyncQuota? quota = null,
        IReadOnlyList<HistoryPeakSpeedSample>? peaks = null)
    {
        var normalizedId = NormalizeDeviceId(deviceId);
        var normalizedName = UsageSyncIdentity.NormalizeDeviceName(deviceName);
        var offset = Math.Clamp(timezoneOffsetMinutes, -14 * 60, 14 * 60);

        lock (_gate)
        {
            if (!Directory.Exists(RootPath))
            {
                _files.Clear();
                throw new DirectoryNotFoundException($"同步文件夹不存在：{RootPath}");
            }

            if (forceWrite) _files.Clear();
            Directory.CreateDirectory(DevicesPath);
            var path = Path.Combine(DevicesPath, $"device-{normalizedId}.json");
            var before = ReadLocked(path, out var localFile);
            var own = before.Devices.FirstOrDefault(snapshot => snapshot.DeviceId == normalizedId);
            var previousRevision = own?.Revision ?? 0;
            var needsRecovery = localFile is null && File.Exists(path);
            if (needsRecovery)
            {
                if (new FileInfo(path).Length <= MaxSnapshotBytes)
                    throw new InvalidDataException("本机快照无法读取，已保留原文件。请确认文件下载完整后重试。");
                // 早期版本可能已写出超限文件。只检查固定大小的文件头，恢复后版本号仍要递增。
                previousRevision = Math.Max(previousRevision, ReadOversizedRevision(path, normalizedId));
            }
            else if (localFile is not null && localFile.DeviceId != normalizedId)
            {
                throw new InvalidDataException("本机快照中的设备 ID 不匹配，已保留原文件。");
            }

            var normalizedRows = own is not null && RowsEqual(own.Rows, rows) ? own.Rows : NormalizeRows(rows);
            var normalizedQuota = own is not null && QuotasEqual(own.Quota, quota)
                ? own.Quota : UsageSyncQuotaData.Normalize(quota);
            var normalizedPeaks = own is not null && PeaksEqual(own.Peaks, peaks)
                ? own.Peaks : HistoryPeakSpeedData.Normalize(peaks);
            var same = !needsRecovery && own is not null
                       && own.DeviceName == normalizedName
                       && own.TimezoneOffsetMinutes == offset
                       && RowsEqual(own.Rows, normalizedRows)
                       && QuotasEqual(own.Quota, normalizedQuota)
                       && PeaksEqual(own.Peaks, normalizedPeaks);
            if (same && !forceWrite)
            {
                return new UsageSyncFolderWriteResult(own!, false, before);
            }

            if (previousRevision == long.MaxValue)
                throw new InvalidDataException("本机快照的版本号已达上限，已保留原文件。");
            var local = new UsageSyncSnapshot(
                SchemaVersion,
                normalizedId,
                normalizedName,
                previousRevision + 1,
                Math.Max(0, nowMs),
                offset,
                normalizedRows,
                normalizedQuota,
                normalizedPeaks);
            if (!TryWriteSnapshot(local, path))
            {
                var advice = normalizedQuota is null
                    ? "缩短保留期限能减小快照，但会清除较早的本机历史。"
                    : "可在「通用 → 网络」关闭「读取 ChatGPT 配额」后重试。";
                return new UsageSyncFolderWriteResult(
                    own?.Revision == previousRevision ? own : local with { Revision = previousRevision }, false, before)
                {
                    PublishError = $"本机快照超过 16 MiB，未写入同步文件夹。{advice}"
                };
            }
            return new UsageSyncFolderWriteResult(local, true, ReadLocked());
        }
    }

    /// <summary>读取所有有效快照；同一设备有多份（冲突副本等）时取 revision 最大的一份。</summary>
    public UsageSyncReadResult Read()
    {
        lock (_gate)
        {
            return ReadLocked();
        }
    }

    /// <summary>
    /// 删除某台设备的全部快照文件（包括 OneDrive 冲突副本）。只删除带同一 device_id 的文件，
    /// 不动其他设备或用户自己的文件。返回删除的文件数。
    /// </summary>
    public int DeleteDevice(string deviceId)
    {
        var normalizedId = NormalizeDeviceId(deviceId);
        lock (_gate)
        {
            if (!Directory.Exists(DevicesPath)) return 0;
            var deleted = 0;
            foreach (var path in Directory.EnumerateFiles(DevicesPath, "*.json").ToArray())
            {
                try
                {
                    // 删除总要以当前文件为准，避免使用旧缓存删除被替换的文件。
                    _files.Remove(path);
                    var snapshot = LoadFile(path, null, out _, out _);
                    if (snapshot is null || snapshot.DeviceId != normalizedId) continue;
                    File.Delete(path);
                    deleted++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                     or JsonException or NotSupportedException)
                {
                    // 单个文件被 OneDrive 占用或暂时不可访问时继续处理其他文件。
                }
            }

            return deleted;
        }
    }

    private UsageSyncReadResult ReadLocked() => ReadLocked(null, out _);

    private UsageSyncReadResult ReadLocked(string? localPath, out UsageSyncSnapshot? localFile)
    {
        localFile = null;
        // 每轮只保留本次确认仍有效的文件。已经移走、无法读取和损坏的文件不会贡献旧数据。
        var previous = _files;
        _files = new(StringComparer.Ordinal);
        long cachedBytes = 0;
        var reused = 0;
        if (!Directory.Exists(DevicesPath))
        {
            return new UsageSyncReadResult(Array.Empty<UsageSyncSnapshot>(), Array.Empty<string>(), 0);
        }

        var warnings = new List<string>();
        var snapshots = new List<UsageSyncSnapshot>();
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(DevicesPath, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            warnings.Add("无法读取同步文件夹：" + exception.Message);
            return new UsageSyncReadResult(Array.Empty<UsageSyncSnapshot>(), warnings, 0);
        }

        foreach (var path in files)
        {
            try
            {
                previous.TryGetValue(path, out var prior);
                var snapshot = LoadFile(path, prior, out var entry, out var problem);
                if (snapshot is null)
                {
                    if (problem is not null) warnings.Add($"{Path.GetFileName(path)}：{problem}");
                    continue;
                }

                if (entry is not null && _files.Count < MaxCachedFiles && cachedBytes + entry.Stamp.Size <= MaxCachedBytes)
                {
                    _files[path] = entry;
                    cachedBytes += entry.Stamp.Size;
                }
                if (entry is not null && ReferenceEquals(entry, prior)) reused++;
                if (path == localPath) localFile = snapshot;
                snapshots.Add(snapshot);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                 or JsonException or NotSupportedException)
            {
                var reason = exception switch
                {
                    JsonException => "文件未下载完整或格式有误，请检查同步工具。",
                    UnauthorizedAccessException => "没有读取权限，请检查文件权限。",
                    IOException => "文件暂不可用，请确认已下载到本机后重试。",
                    _ => "当前版本无法读取此文件。"
                };
                warnings.Add($"{Path.GetFileName(path)} · {reason}");
            }
        }

        var devices = snapshots
            .GroupBy(snapshot => snapshot.DeviceId, StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(snapshot => snapshot.Revision)
                .ThenByDescending(snapshot => snapshot.UpdatedAtMs)
                .First())
            .OrderBy(snapshot => snapshot.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(snapshot => snapshot.DeviceId, StringComparer.Ordinal)
            .ToArray();
        return new UsageSyncReadResult(devices, warnings, files.Length) { ReusedFiles = reused };
    }

    private UsageSyncSnapshot? LoadFile(string path, CachedFile? prior, out CachedFile? entry, out string? problem)
    {
        problem = null;
        entry = null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 1);
        var stamp = FileStamp.Read(stream);
        if (stamp.Size > MaxSnapshotBytes)
        {
            problem = "文件超过 16 MiB";
            return null;
        }

        if (stamp.Size == 0)
        {
            problem = "文件为空，请确认已下载到本机。";
            return null;
        }

        // 云盘替换可能保留时间和大小。核对包括设备、revision 和更新时间的文件头；
        // 访问权限变化也会在打开文件时立即暴露。即使元数据完全相同也会定期完整核对。
        Span<byte> header = stackalloc byte[(int)Math.Min(HeaderBytes, stamp.Size)];
        stream.ReadExactly(header);
        if (prior is not null && prior.Stamp == stamp && header.SequenceEqual(prior.Header)
            && _clock.GetElapsedTime(prior.CheckedAt) < RecheckInterval)
        {
            entry = prior;
            return prior.Snapshot;
        }
        stream.Position = 0;
        var snapshot = JsonSerializer.Deserialize<UsageSyncSnapshot>(stream, JsonOptions);
        if (snapshot is null)
        {
            problem = "不是有效的快照";
            return null;
        }

        if (snapshot.SchemaVersion != SchemaVersion)
        {
            problem = $"schema {snapshot.SchemaVersion} 不受支持";
            return null;
        }

        if (!Guid.TryParse(snapshot.DeviceId, out var parsedId))
        {
            problem = "设备 id 无效";
            return null;
        }

        if (snapshot.Rows is null || snapshot.Revision < 0)
        {
            problem = "快照缺少日报或版本号无效";
            return null;
        }

        var result = new UsageSyncSnapshot(
            SchemaVersion,
            parsedId.ToString("N"),
            UsageSyncIdentity.NormalizeDeviceName(snapshot.DeviceName),
            snapshot.Revision,
            Math.Max(0, snapshot.UpdatedAtMs),
            Math.Clamp(snapshot.TimezoneOffsetMinutes, -14 * 60, 14 * 60),
            NormalizeRows(snapshot.Rows),
            UsageSyncQuotaData.Normalize(snapshot.Quota),
            HistoryPeakSpeedData.Normalize(snapshot.Peaks));
        if (FileStamp.Read(stream) != stamp)
        {
            problem = "文件正在更新，请稍后重试";
            return null;
        }
        entry = new CachedFile(stamp, header.ToArray(), _clock.GetTimestamp(), result);
        return result;
    }

    private static long ReadOversizedRevision(string path, string deviceId)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[1024];
        var count = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        var reader = new Utf8JsonReader(header[..count], isFinalBlock: false, state: default);
        var supported = false;
        var matches = false;
        while (reader.Read() && reader.CurrentDepth <= 1)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var name = reader.GetString();
            if (!reader.Read()) break;
            if (name == "schema_version" && reader.TokenType == JsonTokenType.Number)
                supported = reader.TryGetInt32(out var version) && version == SchemaVersion;
            if (name == "device_id" && reader.TokenType == JsonTokenType.String)
                matches = Guid.TryParse(reader.GetString(), out var id) && id.ToString("N") == deviceId;
            if (name == "revision" && supported && matches && reader.TokenType == JsonTokenType.Number
                && reader.TryGetInt64(out var revision) && revision >= 0)
                return revision;
        }

        throw new InvalidDataException("无法确认超限快照的设备或版本，已保留原文件。");
    }

    // 在内存里按实际序列化的字节数截断，避免每次刷新都向云盘写入无法读回的大临时文件。
    private sealed class SnapshotBuffer : MemoryStream
    {
        public bool TooLarge { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (TooLarge || Length + count > MaxSnapshotBytes) TooLarge = true;
            else base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (TooLarge || Length + buffer.Length > MaxSnapshotBytes) TooLarge = true;
            else base.Write(buffer);
        }
    }

    private bool TryWriteSnapshot(UsageSyncSnapshot snapshot, string path)
    {
        using var buffer = new SnapshotBuffer();
        JsonSerializer.Serialize(buffer, snapshot, JsonOptions);
        if (buffer.TooLarge) return false;

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                buffer.WriteTo(stream);
                stream.Flush(flushToDisk: true);
            }

            FileStamp stamp;
            using (var completed = File.OpenRead(temp)) stamp = FileStamp.Read(completed);
            File.Move(temp, path, overwrite: true);
            // 写出的对象已清洗、排序。再次枚举冲突副本时仍按新文件的实际签名核对。
            var header = buffer.GetBuffer().AsSpan(0, (int)Math.Min(HeaderBytes, stamp.Size));
            _files[path] = new CachedFile(stamp, header.ToArray(), _clock.GetTimestamp(), snapshot);
            return true;
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 临时文件清理失败不掩盖写入的原始错误。
            }

            throw;
        }
    }

    private static IReadOnlyList<DailyUsageRow> NormalizeRows(IReadOnlyList<DailyUsageRow>? rows)
    {
        if (rows is null) return Array.Empty<DailyUsageRow>();
        var cleaned = new List<DailyUsageRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row is null || !DailyUsageTime.TryParseDay(row.Day, out _)) continue;
            cleaned.Add(new DailyUsageRow(
                row.Day,
                (row.SourceId ?? string.Empty).Trim(),
                row.Model ?? string.Empty,
                NonNegative(row.Requests),
                NonNegative(row.InputTokens),
                NonNegative(row.CachedInputTokens),
                NonNegative(row.CacheWriteInputTokens),
                NonNegative(row.OutputTokens),
                NonNegative(row.ReasoningTokens),
                NonNegative(row.MeasuredOutputTokens),
                NonNegative(row.MeasuredMs),
                NonNegative(row.CostMicroUsd),
                NonNegative(row.UnpricedRequests)));
        }

        return Array.AsReadOnly(cleaned
            .OrderBy(row => row.Day, StringComparer.Ordinal)
            .ThenBy(row => row.SourceId, StringComparer.Ordinal)
            .ThenBy(row => row.Model, StringComparer.Ordinal)
            .ToArray());
    }

    private static bool RowsEqual(IReadOnlyList<DailyUsageRow> left, IReadOnlyList<DailyUsageRow> right) =>
        ReferenceEquals(left, right) || left.Count == right.Count && left.SequenceEqual(right);

    private static bool PeaksEqual(
        IReadOnlyList<HistoryPeakSpeedSample>? left, IReadOnlyList<HistoryPeakSpeedSample>? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null && left.SequenceEqual(right);

    private static bool QuotasEqual(UsageSyncQuota? left, UsageSyncQuota? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return right.Spend is not null && right.Observations is not null && left.AccountKey == right.AccountKey
               && left.Spend.SequenceEqual(right.Spend)
               && left.Observations.SequenceEqual(right.Observations);
    }

    private static long NonNegative(long value) => value < 0 ? 0 : value;

    private static string NormalizeDeviceId(string deviceId)
    {
        if (!Guid.TryParse(deviceId, out var parsed))
        {
            throw new ArgumentException("设备 id 必须是 UUID", nameof(deviceId));
        }

        return parsed.ToString("N");
    }
}
