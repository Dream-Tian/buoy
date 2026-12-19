using System.Text.Json;

namespace KoiDial.Live;

/// <summary>
/// 从 Codex 的 event_msg/token_count 行抽取 rate_limits（QUOTAS 3）。
/// 只处理额度观测，不产出响应；响应由同一个文件里的 CodexSessionParser 负责。
/// </summary>
internal sealed class CodexQuotaLineScanner(CodexSessionParser session)
{
    private const long CopiedHistoryToleranceMs = 2000;

    public void Apply(ReadOnlySpan<byte> line, List<LiveQuotaObservation> output)
    {
        // 不相关的大多数行直接跳过，避免为了额度再解析所有行。
        if (line.IndexOf("rate_limits"u8) < 0)
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray(), new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException)
        {
            // 坏行由 CodexSessionParser 计入 MalformedLines，这里不重复计数。
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!root.TryGetProperty("timestamp", out var timestampValue)
                || !LiveJson.TryTimestamp(timestampValue, out var ts))
            {
                return;
            }

            var type = LiveJson.String(root, "type");
            if (session.FileCreatedMs is { } created && ts < created - CopiedHistoryToleranceMs)
            {
                return;
            }

            if (session.SubagentStartOrdinal is { } start
                && LiveJson.Ordinal(root) is { } ordinal
                && ordinal < start)
            {
                return;
            }

            if (!string.Equals(type, "event_msg", StringComparison.Ordinal)
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !string.Equals(LiveJson.String(payload, "type"), "token_count", StringComparison.Ordinal)
                || !payload.TryGetProperty("rate_limits", out var limits)
                || limits.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (limits.TryGetProperty("limit_id", out var limitId))
            {
                if (limitId.ValueKind == JsonValueKind.Null)
                {
                    // null / 缺省：只按旧的 codex 桶处理。
                }
                else if (limitId.ValueKind != JsonValueKind.String
                         || !string.Equals(limitId.GetString(), "codex", StringComparison.Ordinal))
                {
                    return;
                }
            }

            var plan = LiveJson.String(limits, "plan_type");
            if (plan is not null)
            {
                plan = plan.Trim();
                if (plan.Length == 0)
                {
                    plan = null;
                }
            }

            // 两个窗口同类时只保留 primary（QUOTAS 3）。
            var seenKinds = new HashSet<int>();
            foreach (var name in new[] { "primary", "secondary" })
            {
                if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryNumber(window, "used_percent", out var usedPercent)
                    || !TryNumber(window, "window_minutes", out var windowMinutes)
                    || windowMinutes <= 0
                    || windowMinutes > int.MaxValue)
                {
                    continue;
                }

                var minutes = (int)Math.Round(windowMinutes);
                if (minutes <= 0 || !seenKinds.Add(WindowKind(minutes)))
                {
                    continue;
                }

                output.Add(new LiveQuotaObservation(
                    LiveSources.Codex,
                    minutes,
                    usedPercent,
                    ReadResetAtMs(window, ts),
                    ts,
                    plan));
            }
        }
    }

    private static int WindowKind(int windowMinutes) => windowMinutes switch
    {
        >= 290 and <= 310 => 300,
        >= 10000 and <= 10160 => 10080,
        _ => windowMinutes
    };

    private static bool TryNumber(JsonElement parent, string name, out double value)
    {
        value = 0;
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        if (!element.TryGetDouble(out value) || !double.IsFinite(value))
        {
            value = 0;
            return false;
        }

        return true;
    }

    private static long? ReadResetAtMs(JsonElement window, long observedMs)
    {
        if (TryNumber(window, "resets_at", out var resetAt))
        {
            return SafeUnixMs(resetAt * 1000d);
        }

        if (TryNumber(window, "resets_in_seconds", out var resetsIn))
        {
            return SafeUnixMs(observedMs + resetsIn * 1000d);
        }

        return null;
    }

    private static long? SafeUnixMs(double value)
    {
        if (!double.IsFinite(value))
        {
            return null;
        }

        const double Max = long.MaxValue;
        const double Min = long.MinValue;
        return (long)Math.Truncate(Math.Clamp(value, Min, Max));
    }
}
