using KoiDial.Live;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

[Collection("ZCodeEnvironment")]
public sealed class LiveSourceDetectionTests : IDisposable
{
    private readonly LiveTestHome _home = new();

    private string MakeDirectory(params string[] parts)
    {
        var path = Path.Combine([_home.Root, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    private string MakeFile(params string[] parts)
    {
        var path = Path.Combine([_home.Root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    [Fact]
    public void Detector_finds_installed_binaries_apps_and_used_data_paths()
    {
        var bin = MakeDirectory("fake-bin");
        var codexBinary = MakeFile("fake-bin", "codex");
        var claudeBinary = MakeFile("fake-bin", "claude");
        var apps = MakeDirectory("fake-apps");
        var zcodeApp = MakeDirectory("fake-apps", "ZCode.app");
        var zcodeDb = MakeFile(".zcode", "cli", "db", "db.sqlite");
        var claudeProjects = MakeDirectory(".claude", "projects");
        var kimiSessions = MakeDirectory(".kimi-code", "sessions");
        MakeDirectory(".codebuddy"); // 只有配置文件目录，没有 projects，不算使用过。

        var detector = new LiveSourceDetector(_home.Root, bin, [apps], _ => null);
        var detections = detector.Detect().ToDictionary(item => item.SourceId, StringComparer.Ordinal);

        Assert.Equal(LiveSources.All.Count, detections.Count);
        var codex = detections[LiveSources.Codex];
        Assert.True(codex.Installed);
        Assert.False(codex.Used);
        Assert.True(codex.Detected);
        Assert.Equal(codexBinary, codex.InstallPath);
        Assert.Null(codex.DataPath);

        var claude = detections[LiveSources.Claude];
        Assert.True(claude.Installed);
        Assert.True(claude.Used);
        Assert.Equal(claudeBinary, claude.InstallPath);
        Assert.Equal(claudeProjects, claude.DataPath);

        var zcode = detections[LiveSources.ZCode];
        Assert.True(zcode.Installed);
        Assert.True(zcode.Used);
        Assert.Equal(zcodeApp, zcode.InstallPath);
        Assert.Equal(zcodeDb, zcode.DataPath);
        Assert.Equal([zcodeDb], zcode.DataRoots);

        var kimi = detections[LiveSources.Kimi];
        Assert.False(kimi.Installed);
        Assert.True(kimi.Used);
        Assert.Equal(kimiSessions, kimi.DataPath);
        Assert.True(kimi.Detected);

        Assert.False(detections[LiveSources.CodeBuddy].Detected);
        Assert.False(detections[LiveSources.OpenCode].Detected);
        Assert.False(detections[LiveSources.Qoder].Detected);
        Assert.False(detections[LiveSources.CommandCode].Detected);
    }

    [Fact]
    public void Empty_environment_detects_no_sources()
    {
        var detector = new LiveSourceDetector(_home.Root, string.Empty, [], _ => null);
        var detections = detector.Detect();
        Assert.All(detections, item => Assert.False(item.Detected));
    }

    [Fact]
    public void Detector_uses_environment_override_paths()
    {
        var customBase = MakeDirectory("custom-zcode-base");
        var db = MakeFile("custom-zcode-base", ".zcode", "cli", "db", "db.sqlite");
        var environment = new Dictionary<string, string?> { ["ZCODE_DATA_BASE_DIR"] = customBase };
        var detector = new LiveSourceDetector(_home.Root, string.Empty, [], name => environment.GetValueOrDefault(name));

        var zcode = detector.Detect().Single(item => item.SourceId == LiveSources.ZCode);
        Assert.True(zcode.Used);
        Assert.False(zcode.Installed);
        Assert.Equal(db, zcode.DataPath);
    }

    [Fact]
    public void Settings_store_applies_detection_to_legacy_defaults_and_keeps_user_overrides()
    {
        var dataFolder = Path.Combine(_home.Root, "settings");
        var apps = MakeDirectory("fake-apps");
        var zcodeApp = MakeDirectory("fake-apps", "ZCode.app");
        var claudeProjects = MakeDirectory(".claude", "projects");
        var detector = new LiveSourceDetector(_home.Root, string.Empty, [apps], _ => null);
        var store = new CrossSettingsStore(dataFolder, detector);

        var initial = store.Load();
        Assert.Equal(new[] { LiveSources.Claude, LiveSources.ZCode }, initial.EnabledLiveSources);
        Assert.False(initial.IsLiveSourceEnabled(LiveSources.Codex));
        var zcodeDetection = store.LastDetection.Single(item => item.SourceId == LiveSources.ZCode);
        Assert.Equal(zcodeApp, zcodeDetection.InstallPath);
        Assert.Null(zcodeDetection.DataPath);
        Assert.Equal(claudeProjects,
            store.LastDetection.Single(item => item.SourceId == LiveSources.Claude).DataPath);

        var changed = initial.WithLiveSource(LiveSources.Claude, false).WithLiveSource(LiveSources.Kimi, true);
        store.Save(changed);

        var loaded = new CrossSettingsStore(dataFolder, detector).Load();
        Assert.False(loaded.IsLiveSourceEnabled(LiveSources.Claude));
        Assert.True(loaded.IsLiveSourceEnabled(LiveSources.Kimi));
        Assert.True(loaded.IsLiveSourceEnabled(LiveSources.ZCode));
        Assert.Equal(new[] { LiveSources.Kimi, LiveSources.ZCode }, loaded.EnabledLiveSources);

        MakeDirectory(".codex", "sessions");
        var redetected = store.Load();
        Assert.True(redetected.IsLiveSourceEnabled(LiveSources.Codex));
        Assert.False(redetected.IsLiveSourceEnabled(LiveSources.Claude));
        Assert.True(redetected.IsLiveSourceEnabled(LiveSources.Kimi));
        Assert.True(redetected.IsLiveSourceEnabled(LiveSources.ZCode));

        // 旧版本没有显式选择列表：原来全开只是自动默认，升级后必须按当前检测结果收敛。
        File.WriteAllText(Path.Combine(dataFolder, "app-settings.json"),
            """{"CodexLiveEnabled":true,"DshLiveEnabled":true,"DisabledLiveSources":null}""");
        var legacy = store.Load();
        Assert.Equal(new[] { LiveSources.Codex, LiveSources.Claude, LiveSources.ZCode },
            legacy.EnabledLiveSources);

        File.WriteAllText(Path.Combine(dataFolder, "app-settings.json"),
            """{"CodexLiveEnabled":true,"DshLiveEnabled":true,"DisabledLiveSources":["zcode"]}""");
        var legacyDisabled = store.Load();
        Assert.Equal(new[] { LiveSources.Codex, LiveSources.Claude }, legacyDisabled.EnabledLiveSources);
    }

    public void Dispose() => _home.Dispose();
}
