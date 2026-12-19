using System.Runtime.InteropServices;
using System.Text.Json;

namespace KoiDial.Updates;

public sealed record UpdateAsset(string Url, string Sha256, long SizeBytes);

public sealed record UpdateManifest(
    string VersionText,
    Version Version,
    string Notes,
    UpdateAsset Asset);

/// <summary>
/// 读取跨平台更新清单。清单只包含版本、说明和当前平台的下载地址与校验值；
/// 真正的下载与安装由 Desktop 完成。
/// </summary>
public static class UpdateManifestParser
{
    public const string MacOsArm64 = "macos-arm64";
    public const string MacOsX64 = "macos-x64";
    public const string WindowsX64 = "windows-x64";
    public const string WindowsArm64 = "windows-arm64";

    public static string CurrentPlatformKey()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsWindows())
        {
            return architecture switch
            {
                Architecture.X64 => WindowsX64,
                Architecture.Arm64 => WindowsArm64,
                _ => "windows-" + architecture.ToString().ToLowerInvariant()
            };
        }

        if (OperatingSystem.IsMacOS())
        {
            return architecture switch
            {
                Architecture.Arm64 => MacOsArm64,
                Architecture.X64 => MacOsX64,
                _ => "macos-" + architecture.ToString().ToLowerInvariant()
            };
        }

        return "unknown";
    }

    public static UpdateManifest? Parse(string json, string platformKey)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(platformKey))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var versionText = ReadString(root, "version")?.Trim();
            if (string.IsNullOrEmpty(versionText)) return null;
            if (versionText.StartsWith('v') || versionText.StartsWith('V'))
            {
                versionText = versionText[1..];
            }

            if (!Version.TryParse(versionText, out var version)) return null;
            if (!TryGetProperty(root, "platforms", out var platforms)
                || platforms.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!TryGetProperty(platforms, platformKey, out var asset)
                || asset.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var url = ReadString(asset, "url")?.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                return null;
            }

            var sha256 = NormalizeSha256(ReadString(asset, "sha256"));
            if (sha256 is null) return null;

            long size = 0;
            if (TryGetProperty(asset, "size", out var sizeElement))
            {
                if (sizeElement.ValueKind != JsonValueKind.Number
                    || !sizeElement.TryGetInt64(out size)
                    || size < 0)
                {
                    return null;
                }
            }

            return new UpdateManifest(
                versionText,
                version,
                ReadString(root, "notes")?.Trim() ?? string.Empty,
                new UpdateAsset(uri.AbsoluteUri, sha256, size));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? NormalizeSha256(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length != 64) return null;
        foreach (var character in normalized)
        {
            if (!char.IsAsciiHexDigit(character))
            {
                return null;
            }
        }

        return normalized;
    }
}
