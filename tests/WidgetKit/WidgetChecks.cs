using System.Text.Json;
using KoiDial;
using KoiDial.Platform.MacOS;

var now = new DateTimeOffset(DateTime.Today.AddHours(12));
var quota = new WidgetChatGptQuotaSnapshot("", "Plus", new(40, 18_000, now.ToUnixTimeSeconds() + 300), null, 1);
var snapshot = new WidgetUsageSnapshot(23, 1, 1, 23, now.ToUnixTimeSeconds(), true, false,
    [new WidgetModelUsage("Codex · Test", 23, 1, 1, 0, 1)], 0, "今日", quota, null, 21, 2, 1, true);
var policy = new WidgetReloadPolicy();

void Check(WidgetUsageSnapshot data, WidgetKind kind, int seconds, bool expected, bool force = false)
{
    if (policy.ShouldReload(data, kind, force, now.AddSeconds(seconds)) != expected)
        throw new InvalidOperationException($"意外的刷新决策 {kind} +{seconds}s");
}

Check(snapshot, WidgetKind.Usage, 0, true);
Check(snapshot, WidgetKind.Quota, 0, true);
Check(snapshot with { ChatGptQuota = quota with { UpdatedAtUnixSeconds = 2 } }, WidgetKind.Quota, 10, false);
Check(snapshot with { ChatGptQuota = null }, WidgetKind.Quota, 11, true);
Check(snapshot with { ChatGptQuota = null }, WidgetKind.Quota, 12, false);
Check(snapshot with { UpdatedAtUnixSeconds = 2, AverageRpm = 0.9 }, WidgetKind.Usage, 60, false);
var changed = snapshot with { RequestCount = 2 };
Check(changed, WidgetKind.Usage, 61, true);
Check(snapshot, WidgetKind.Usage, 62, false);
Check(snapshot, WidgetKind.Usage, 121, true);
Check(snapshot, WidgetKind.Usage, 122, true, force: true);
Check(snapshot with { HasError = true }, WidgetKind.Usage, 123, true);
Check(snapshot, WidgetKind.Usage, 124, true);
Check(snapshot with { RangeLabel = "本周" }, WidgetKind.Usage, 125, true);

// 让 Swift 检查实际发布的字段名和可空字段。
File.WriteAllBytes(args[0], JsonSerializer.SerializeToUtf8Bytes(snapshot,
    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
