namespace KoiDial;

// 小组件快照的共享数据契约：Windows 刷新和托盘链路也会构造这些对象，
// macOS 发布器只负责把它们写到本机接口和 WidgetKit 快照文件。
internal sealed record WidgetModelUsage(
    string Model,
    long Tokens,
    long Requests,
    double Share,
    double CostUsd,
    long UnpricedRequests);

internal sealed record WidgetChatGptWindow(
    double? UsedPercent,
    long? WindowSeconds,
    long? ResetAtUnixSeconds);

internal sealed record WidgetChatGptQuotaSnapshot(
    string Message,
    string? PlanName,
    WidgetChatGptWindow? PrimaryWindow,
    WidgetChatGptWindow? SecondaryWindow,
    long UpdatedAtUnixSeconds);

internal sealed record WidgetUsageSnapshot(
    long TotalTokens,
    long RequestCount,
    double AverageRpm,
    double AverageTpm,
    long UpdatedAtUnixSeconds,
    bool IsConfigured,
    bool HasError,
    IReadOnlyList<WidgetModelUsage> TopModels,
    double CostUsd,
    string RangeLabel,
    [property: System.Text.Json.Serialization.JsonPropertyName("chatgptQuota")]
    WidgetChatGptQuotaSnapshot? ChatGptQuota,
    IReadOnlyList<double>? TrendTokens,
    long InputTokens,
    long OutputTokens,
    long UnpricedRequests,
    bool IsFiltered);
