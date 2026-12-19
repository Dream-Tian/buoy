using System.Globalization;
using System.Text.Json.Serialization;

namespace KoiDial.History;

/// <summary>
/// 一条「本地日 × 来源 × 模型」的每日汇总。只保存计数，永远不保存 prompt、回答或请求键。
/// <para>
/// <see cref="Day"/> 是本地日界线下的日期（<c>yyyy-MM-dd</c>）；归属规则与用量历史窗口一致：
/// 按一次响应的 <c>EndMs</c> 落到结束当天。数值字段全部是非负整数；<c>cost_micro_usd</c>
/// 是扫描当时用内置 API 等价价格表算出的 pico→micro USD 合计，价格未知的请求单独计入
/// <c>unpriced_requests</c>，不会按 0 计。
/// </para>
/// </summary>
public sealed record DailyUsageRow(
    [property: JsonPropertyName("day")] string Day,
    [property: JsonPropertyName("source")] string SourceId,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("requests")] long Requests,
    [property: JsonPropertyName("input_tokens")] long InputTokens,
    [property: JsonPropertyName("cached_input_tokens")] long CachedInputTokens,
    [property: JsonPropertyName("cache_write_input_tokens")] long CacheWriteInputTokens,
    [property: JsonPropertyName("output_tokens")] long OutputTokens,
    [property: JsonPropertyName("reasoning_tokens")] long ReasoningTokens,
    [property: JsonPropertyName("measured_output_tokens")] long MeasuredOutputTokens,
    [property: JsonPropertyName("measured_ms")] long MeasuredMs,
    [property: JsonPropertyName("cost_micro_usd")] long CostMicroUsd,
    [property: JsonPropertyName("unpriced_requests")] long UnpricedRequests)
{
    /// <summary>与「平均速度」相同的口径：Σ measured output ÷ Σ measured duration；没有测速数据时为 null。</summary>
    [JsonIgnore]
    public double? AverageSpeed => MeasuredMs > 0 ? MeasuredOutputTokens * 1000d / MeasuredMs : null;
}

/// <summary>上次成功扫描时看到的一个会话文件；用来判断日志有没有变化，避免每次重读全部文件。</summary>
public sealed record HistoryFileCursor(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("source")] string SourceId,
    [property: JsonPropertyName("length")] long Length,
    [property: JsonPropertyName("mtime_ticks")] long MtimeTicks);

/// <summary>
/// <c>usage-history.json</c> 的完整内容：按日汇总 + 上次扫描的文件游标 + 落盘时的保留期限。
/// <paramref name="Files"/> 为空不一定代表没有历史，可能只是上次扫描时日志已经不在了；
/// <paramref name="Rows"/> 才是唯一的数据来源。
/// </summary>
public sealed record DailyUsageSnapshot(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("updated_at_ms")] long UpdatedAtMs,
    [property: JsonPropertyName("retention_days")] int RetentionDays,
    [property: JsonPropertyName("rows")] IReadOnlyList<DailyUsageRow> Rows,
    [property: JsonPropertyName("files")] IReadOnlyList<HistoryFileCursor> Files)
{
    public static DailyUsageSnapshot Empty(int retentionDays = 0, long updatedAtMs = 0) => new(
        DailyUsageStore.SchemaVersion,
        updatedAtMs,
        retentionDays,
        Array.Empty<DailyUsageRow>(),
        Array.Empty<HistoryFileCursor>());
}

/// <summary>一次 <see cref="DailyUsageHistory.RefreshAsync"/> 的结果。</summary>
/// <param name="ScannedLogs">这次是否执行了历史更新，可能只汇总其它视图先前已索引的事件。</param>
/// <param name="FilesScanned">本次检查的候选会话文件数，包含复用断点的文件。跳过更新时为 0。</param>
/// <param name="MalformedLines">本次扫描遇到的坏 JSON / 坏压缩帧数；跳过扫描时为 0。</param>
/// <param name="Snapshot">刷新后的完整日报表（已落盘）。</param>
public sealed record DailyUsageRefreshResult(
    bool ScannedLogs,
    int FilesScanned,
    long MalformedLines,
    DailyUsageSnapshot Snapshot)
{
    public IReadOnlyList<DailyUsageRow> Rows => Snapshot.Rows;
    /// <summary>本次读取中暂不可用的来源提示。历史仍然可用，提示不写入快照。</summary>
    public string? SourceWarning { get; init; }
}

/// <summary>
/// 本地日界线的唯一换算入口。历史窗口、聚合器和保留期限都用它，避免各算各的差一天。
/// </summary>
public static class DailyUsageTime
{
    public const string DayFormat = "yyyy-MM-dd";

    // DateTimeOffset 支持 0001-01-01T00:00:00Z … 9999-12-31T23:59:59.999Z。
    // 留两天余量，避免转本地时区后越界。
    private const long MinSafeEndMs = -62135596800000L + 2L * 86_400_000L;
    private const long MaxSafeEndMs = 253402300799999L - 2L * 86_400_000L;

    /// <summary>把 Unix 毫秒转成本地日期；时间戳超出 DateTimeOffset 可表示范围时返回 false。</summary>
    public static bool TryLocalDay(long endMs, out DateOnly day)
    {
        if (endMs < MinSafeEndMs || endMs > MaxSafeEndMs)
        {
            day = default;
            return false;
        }

        day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(endMs).LocalDateTime);
        return true;
    }

    public static string FormatDay(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);

    public static bool TryParseDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>当前时刻（Unix 毫秒）所在的本地日期。</summary>
    public static DateOnly LocalToday(long nowMs)
    {
        if (!TryLocalDay(nowMs, out var day))
        {
            // 调用方给的时间只可能来自 DateTime.Now / 测试夹具；兜底用系统时钟当前日期。
            return DateOnly.FromDateTime(DateTime.Now);
        }

        return day;
    }
}
