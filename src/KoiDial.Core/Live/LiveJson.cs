using System.Globalization;
using System.Text.Json;

namespace KoiDial.Live;

/// <summary>只读、容错的 JSON 字段提取；绝不把字符串内容交给调用方展示。</summary>
internal static class LiveJson
{
    public const long MaxTokens = 1_000_000_000_000;

    public static bool IsBlank(ReadOnlySpan<byte> line)
    {
        foreach (var value in line)
        {
            if (value is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    public static string? String(JsonElement parent, string name)
    {
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value)
            ? StringValue(value)
            : null;
    }

    public static string? StringValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Trim();
    }

    public static string? NestedString(JsonElement parent, params string[] path)
    {
        var current = parent;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
            {
                return null;
            }
        }

        return StringValue(current);
    }

    public static bool TryObject(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    public static bool TryArray(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        value = default;
        return false;
    }

    public static long Count(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return CountValue(value);
    }

    public static long CountValue(JsonElement value)
    {
        long number;
        if (value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (value.TryGetInt64(out var integer))
        {
            number = integer;
        }
        else if (value.TryGetDouble(out var real) && double.IsFinite(real))
        {
            if (real <= 0)
            {
                return 0;
            }

            if (real >= MaxTokens)
            {
                return MaxTokens;
            }

            number = (long)Math.Truncate(real);
        }
        else
        {
            return 0;
        }

        return Math.Clamp(number, 0, MaxTokens);
    }

    public static long AddSaturating(long left, long right)
    {
        if (left >= MaxTokens || right >= MaxTokens || left > MaxTokens - right)
        {
            return MaxTokens;
        }

        return left + right;
    }

    /// <summary>只接受 RFC 3339 / ISO 8601 且带时区的字符串（秒的小数最多按解析器精度截断）。</summary>
    public static bool TryTimestamp(JsonElement value, out long ms)
    {
        ms = 0;
        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = value.GetString();
        if (string.IsNullOrEmpty(text) || text.Length > 64)
        {
            return false;
        }

        var timeStart = text.IndexOfAny(new[] { 'T', 't', ' ' });
        if (timeStart < 0)
        {
            return false;
        }

        var timeTail = text.Substring(timeStart + 1);
        var hasZone = timeTail.IndexOfAny(new[] { 'Z', 'z', '+', '-' }) >= 0;
        if (!hasZone)
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return false;
        }

        ms = parsed.ToUnixTimeMilliseconds();
        return true;
    }

    /// <summary>DSH 的 time/createdAt 是 Unix 毫秒数字（也接受可转成毫秒的有限浮点数）。</summary>
    public static bool TryNumberMs(JsonElement value, out long ms)
    {
        ms = 0;
        if (value.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        if (value.TryGetInt64(out var integer))
        {
            ms = integer;
            return true;
        }

        if (!value.TryGetDouble(out var real) || !double.IsFinite(real)
            || real > 9.0e15 || real < -9.0e15)
        {
            return false;
        }

        ms = (long)Math.Truncate(real);
        return true;
    }

    /// <summary>Codex 的 ordinal 必须是 0..2^63-1 的整数字面量；小数、指数、负数、字符串都不算。</summary>
    public static long? Ordinal(JsonElement parent)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty("ordinal", out var value))
        {
            return null;
        }

        return OrdinalValue(value);
    }

    public static long? OrdinalValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        var raw = value.GetRawText();
        if (raw.Length == 0 || raw[0] == '-' || raw[0] == '+'
            || raw.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0)
        {
            return null;
        }

        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) && ordinal >= 0
            ? ordinal
            : null;
    }

    /// <summary>取路径最后一段：同时按 `/` 与 `\` 拆，macOS 上也能正确显示 Windows 路径的项目名。</summary>
    public static string? ProjectName(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }

        var parts = cwd.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : parts[^1];
    }

    public static bool HasDirectoryComponent(string path, string component)
    {
        foreach (var part in path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part, component, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
