using System.Text.Json;

namespace Buoy.Usage;

/// <summary>
/// 从 WorkBuddy 的本地会话记录里读 token 用量。每条 assistant 消息在
/// providerData.usage 里带 inputTokens / outputTokens / requests，时间戳是毫秒。
///
/// 国际版和国内版是两个独立安装，数据目录不同，分开统计：
///   国际版 ~/.workbuddy-ai/projects → 来源名「WorkBuddy AI」
///   国内版 ~/.workbuddy/projects    → 来源名「WorkBuddy」
///
/// 只读文件，不改动任何东西，也不读对话正文。
/// </summary>
public static class WorkBuddyUsageReader
{
    /// <summary>一个数据来源：显示用的名字 + 用户目录下的文件夹名。</summary>
    public sealed record Source(string Provider, string HomeFolder);

    public static readonly Source International = new("WorkBuddy AI", ".workbuddy-ai");
    public static readonly Source Domestic = new("WorkBuddy", ".workbuddy");

    // 桌面应用复用 App.HistoryReader。保留同步 API 供独立调用者使用。
    private static readonly Lazy<Live.HistoryLogReader> Reader = new(() => new());

    public static IReadOnlyList<TokenUsageEvent> ReadRecent(DateTime since, bool international, bool domestic) =>
        Reader.Value.ReadWorkBuddyAsync(since, international, domestic).GetAwaiter().GetResult();

    internal static TokenUsageEvent? ParseLine(ReadOnlySpan<byte> line, string session, long lineNumber, Source source)
    {
        if (line.Length < 40 || line.IndexOf("\"usage\""u8) < 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("providerData", out var provider) ||
                provider.ValueKind != JsonValueKind.Object ||
                !provider.TryGetProperty("usage", out var usage) ||
                usage.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var input = ReadLong(usage, "inputTokens");
            var output = ReadLong(usage, "outputTokens");
            if (input <= 0 && output <= 0)
            {
                return null;
            }

            if (!root.TryGetProperty("timestamp", out var stampElement) ||
                stampElement.ValueKind != JsonValueKind.Number ||
                !stampElement.TryGetInt64(out var stamp) ||
                stamp <= 0)
            {
                return null;
            }

            var model = provider.TryGetProperty("model", out var modelElement) && modelElement.ValueKind == JsonValueKind.String
                ? modelElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(model))
            {
                model = "unknown";
            }

            // 用 messageId 当身份，同一条消息在多种事件里重复出现时只算一次。
            // 前缀用来源文件夹名，两个来源之间不会互相去重。
            var messageId = provider.TryGetProperty("messageId", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            var identity = string.IsNullOrWhiteSpace(messageId)
                ? $"{source.HomeFolder}:{session}:{lineNumber}"
                : $"{source.HomeFolder}:{messageId}";

            return new TokenUsageEvent(
                identity,
                source.Provider,
                DateTimeOffset.FromUnixTimeMilliseconds(stamp).ToLocalTime(),
                input,
                output,
                model,
                Quota: 0,
                RequestCount: Math.Max(1, ReadLong(usage, "requests")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long ReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : 0;
}
