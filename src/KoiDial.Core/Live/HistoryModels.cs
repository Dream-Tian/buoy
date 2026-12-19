using KoiDial.History;

namespace KoiDial.Live;

/// <summary>
/// Codex 的 token_count 行里 rate_limits 的一个额度窗口快照。
/// 只是厂商给的「已用百分比」，不是额度上限；上限估算由上层完成。
/// </summary>
/// <param name="SourceId">目前恒为 <see cref="LiveSources.Codex"/>。</param>
/// <param name="WindowMinutes">日志原样给出的窗口长度（常见 300 = 5 小时、10080 = 7 天）。</param>
/// <param name="UsedPercent">厂商给出的已用百分比，保留原值（可能大于 100）。</param>
/// <param name="ResetAtMs">窗口重置时间（Unix 毫秒）；日志没有给出时为 null。</param>
/// <param name="ObservedMs">读到这行 token_count 的时间（Unix 毫秒）。</param>
/// <param name="Plan">rate_limits.plan_type，例如 plus / free；未提供时为 null。</param>
public sealed record LiveQuotaObservation(
    string SourceId,
    int WindowMinutes,
    double UsedPercent,
    long? ResetAtMs,
    long ObservedMs,
    string? Plan);

/// <summary>
/// 全量历史读取结果。
/// <paramref name="Responses"/> 按 EndMs 升序；只包含 EndMs 落在 [fromMs, toMs) 内的响应。
/// <paramref name="QuotaObservations"/> 按 ObservedMs 升序；同样只包含落在时间范围内的观测。
/// <paramref name="FilesScanned"/> 是本次发现的候选会话文件数（含使用缓存的文件）。
/// <paramref name="MalformedLines"/> 是这些文件里的坏 JSON 行 + 坏压缩帧数。
/// <paramref name="Files"/> 是本次成功读取（或命中解析缓存）的会话文件（路径、长度、mtime）。
/// 读失败的文件不在里面，每日汇总下次刷新会因游标不一致而重试它。
/// </summary>
public sealed record HistoryReadResult(
    IReadOnlyList<LiveResponse> Responses,
    IReadOnlyList<LiveQuotaObservation> QuotaObservations,
    int FilesScanned,
    long MalformedLines,
    IReadOnlyList<HistoryFileCursor> Files);
