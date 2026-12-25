using KoiDial;
using KoiDial.Platform.MacOS;

namespace KoiDial.Core.Tests;

public sealed class WidgetRegistrationTests
{
    private const string App = "/Applications/KoiDial.app";
    private const string AppEx = "/Applications/KoiDial.app/Contents/PlugIns/KoiDialWidget.appex";

    [Fact]
    public void Stale_registrations_are_unregistered_but_the_installed_copy_is_kept()
    {
        var home = Path.Combine(Path.GetTempPath(), "koidial-widget-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
        var ghost = "/Volumes/OldKoiDial/KoiDial.app";
        var build = "/Users/example/Desktop/token/buoy/artifacts/KoiDial.app";
        var otherInstall = Path.Combine(home, "Applications", "KoiDial.app");
        var otherInstallEx = Path.Combine(otherInstall, "Contents", "PlugIns", "KoiDialWidget.appex");
        Directory.CreateDirectory(otherInstallEx);
        var dump = string.Join('\n', new[]
        {
            "bundle id:                  KoiDial (0x1)",
            $"path:                       {App} (0x4f1c)",
            "identifier:                 app.buoy.desktop",
            $"path:                       {ghost} (0x4f1d)",
            "identifier:                 app.buoy.desktop",
            $"path:                       {build} (0x4f1e)",
            "identifier:                 app.buoy.desktop",
            $"path:                       {otherInstall} (0x4f1f)",
            "identifier:                 app.buoy.desktop",
            $"path:                       {AppEx} (0x4f20)",
            "identifier:                 app.buoy.desktop.widget",
            "path:                       /Volumes/OldKoiDial/KoiDial.app/Contents/PlugIns/KoiDialWidget.appex (0x4f21)",
            "identifier:                 app.buoy.desktop.widget",
            $"path:                       {otherInstallEx} (0x4f22)",
            "identifier:                 app.buoy.desktop.widget",
            "path:                       /Applications/Unrelated.app (0x4f23)",
            "identifier:                 com.example.unrelated",
            "path:                       /Users/example/Desktop/token/buoy/artifacts/KoiDial.app (0x4f24)"
        });
        var stale = MacWidgetRegistration.FindStaleRegistrations(dump, App, AppEx, home);

        Assert.Equal(
            new[] { Path.GetFullPath(ghost), Path.GetFullPath(build) }.OrderBy(p => p),
            stale.Where(path => path.EndsWith("KoiDial.app", StringComparison.Ordinal) && !path.Contains("PlugIns", StringComparison.Ordinal))
                .OrderBy(p => p));
        Assert.DoesNotContain(stale, path => path == Path.GetFullPath(App));
        Assert.DoesNotContain(stale, path => path == Path.GetFullPath(AppEx));
        Assert.DoesNotContain(stale, path => path == Path.GetFullPath(otherInstall));
        Assert.DoesNotContain(stale, path => path == Path.GetFullPath(otherInstallEx));
        Assert.DoesNotContain(stale, path => path.Contains("Unrelated", StringComparison.Ordinal));
        Assert.Contains(stale, path => path.EndsWith("OldKoiDial/KoiDial.app/Contents/PlugIns/KoiDialWidget.appex", StringComparison.Ordinal)
            || path.EndsWith("OldKoiDial\\KoiDial.app\\Contents\\PlugIns\\KoiDialWidget.appex", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void Only_an_app_inside_an_Applications_folder_is_installed()
    {
        Assert.True(MacWidgetRegistration.IsInstalledBundle("/Applications/KoiDial.app", "/Users/example"));
        Assert.True(MacWidgetRegistration.IsInstalledBundle("/Users/example/Applications/KoiDial.app", "/Users/example"));
        Assert.False(MacWidgetRegistration.IsInstalledBundle("/Users/example/Desktop/token/buoy/artifacts/KoiDial.app", "/Users/example"));
        Assert.False(MacWidgetRegistration.IsInstalledBundle("/Volumes/KoiDial/KoiDial.app", "/Users/example"));
    }

    [Fact]
    public void Registration_dump_must_be_linked_to_its_bundle_id()
    {
        // LS dump 里的 infoDictionary 也含有 identifier 字样；只认行首的顶层路径 / id 对。
        var dump = string.Join('\n', new[]
        {
            "bundle id:                  Other (0x2)",
            "path:                       /Applications/Other.app (0x2a)",
            "identifier:                 com.example.other",
            "    identifier:             app.buoy.desktop",
            "path:                       /Users/example/artifacts/KoiDial.app (0x2b)",
            "identifier:                 app.buoy.desktop.widget"
        });
        var stale = MacWidgetRegistration.FindStaleRegistrations(dump, App, AppEx, "/Users/example");
        Assert.Single(stale);
        Assert.Equal(Path.GetFullPath("/Users/example/artifacts/KoiDial.app"), stale[0]);
    }
}
