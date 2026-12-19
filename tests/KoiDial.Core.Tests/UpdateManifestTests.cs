using KoiDial.Updates;

namespace KoiDial.Core.Tests;

public class UpdateManifestTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string Example = """
        {
          "version": "1.6.0",
          "notes": "修复了一些问题\n第二行说明",
          "platforms": {
            "macos-arm64": {
              "url": "https://github.com/Dream-Tian/koidial/releases/download/v1.6.0/KoiDial-1.6.0-macos-arm64.zip",
              "sha256": "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
              "size": 42
            },
            "windows-x64": {
              "url": "https://github.com/Dream-Tian/koidial/releases/download/v1.6.0/KoiDial-Setup-1.6.0.exe",
              "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "size": 84
            }
          }
        }
        """;

    [Fact]
    public void Parses_the_current_platform_asset_notes_and_normalized_hash()
    {
        var manifest = UpdateManifestParser.Parse(Example, UpdateManifestParser.MacOsArm64);

        Assert.NotNull(manifest);
        Assert.Equal("1.6.0", manifest!.VersionText);
        Assert.Equal(new Version(1, 6, 0), manifest.Version);
        Assert.Equal("修复了一些问题\n第二行说明", manifest.Notes);
        Assert.EndsWith("/KoiDial-1.6.0-macos-arm64.zip", manifest.Asset.Url);
        Assert.Equal(Sha, manifest.Asset.Sha256);
        Assert.Equal(42, manifest.Asset.SizeBytes);

        var windows = UpdateManifestParser.Parse(Example, UpdateManifestParser.WindowsX64);
        Assert.NotNull(windows);
        Assert.EndsWith("/KoiDial-Setup-1.6.0.exe", windows!.Asset.Url);
        Assert.Equal(84, windows.Asset.SizeBytes);
    }

    [Fact]
    public void Rejects_missing_platform_and_malformed_or_insecure_assets()
    {
        Assert.Null(UpdateManifestParser.Parse(Example, "linux-x64"));
        Assert.Null(UpdateManifestParser.Parse(Example.Replace("https://", "file://"), UpdateManifestParser.MacOsArm64));
        Assert.Null(UpdateManifestParser.Parse(Example.Replace(Sha.ToUpperInvariant(), "not-a-hash"), UpdateManifestParser.MacOsArm64));
        Assert.Null(UpdateManifestParser.Parse("not json", UpdateManifestParser.MacOsArm64));
        Assert.Null(UpdateManifestParser.Parse(Example.Replace("\"size\": 42", "\"size\": -1"), UpdateManifestParser.MacOsArm64));
    }

    [Fact]
    public void Accepts_a_v_prefixed_version_and_missing_optional_fields()
    {
        var json = $$"""
            {
              "version": "v1.6.0",
              "platforms": {
                "windows-x64": {
                  "url": "https://example.com/KoiDial.exe",
                  "sha256": "{{Sha}}"
                }
              }
            }
            """;

        var manifest = UpdateManifestParser.Parse(json, UpdateManifestParser.WindowsX64);

        Assert.NotNull(manifest);
        Assert.Equal("1.6.0", manifest!.VersionText);
        Assert.Equal(string.Empty, manifest.Notes);
        Assert.Equal(0, manifest.Asset.SizeBytes);
    }
}
