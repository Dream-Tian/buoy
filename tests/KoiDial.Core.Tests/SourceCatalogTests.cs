using KoiDial.Live;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

public class SourceCatalogTests
{
    [Fact]
    public void Catalog_has_unique_ids_colors_and_path_hints_for_every_source()
    {
        Assert.Equal(LiveSources.All.Count, LiveSources.All.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(LiveSources.All.Count, LiveSources.Catalog.Count);
        Assert.Equal(LiveSources.All, LiveSources.Catalog.Select(item => item.Id).ToArray());
        Assert.Equal(LiveSources.Codex, LiveSources.All[0]);
        Assert.Equal(LiveSources.Dsh, LiveSources.All[1]);
        Assert.Contains("claude", LiveSources.All);
        Assert.Contains("gemini", LiveSources.All);
        Assert.Contains("opencode", LiveSources.All);
        Assert.All(LiveSources.Catalog, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(item.BrushKey));
            Assert.False(string.IsNullOrWhiteSpace(item.LocationHint));
        });
        Assert.Equal("Claude Code", LiveSources.DisplayName("claude"));
        Assert.True(LiveSources.IsKnown("OPENCODE"));
        Assert.False(LiveSources.IsKnown("unknown-agent"));
        Assert.Equal("unknown-agent", LiveSources.DisplayName("unknown-agent"));
    }

    [Fact]
    public void Engine_returns_a_frame_per_source_in_catalog_order_and_credits_the_new_source()
    {
        var now = 1_800_000_000_000L;
        var today = LiveTime.LocalDayStartMs(now);
        var response = new LiveResponse("claude:k1", "claude", "agent-1", "s1", "claude-opus-5-5",
            now - 3_000, now, 100, 20, 5, 300, 10, null, true);
        var frame = new LiveSpeedEngine().Compute([response], [], now, today);

        Assert.Equal(LiveSources.All, frame.Sources.Select(source => source.SourceId).ToArray());
        var claude = frame.Sources.Single(source => source.SourceId == "claude");
        Assert.Equal(100, claude.OutputSpeed, 6);
        Assert.Equal(300, claude.OutputTokensToday);
        Assert.Equal(100, claude.AverageToday!.Value, 6);
        Assert.Equal(100, frame.OutputSpeed, 6);
        Assert.All(frame.Sources.Where(source => source.SourceId != "claude"), source =>
        {
            Assert.Equal(0, source.OutputSpeed);
            Assert.Equal(0, source.OutputTokensToday);
            Assert.Null(source.AverageToday);
        });
    }

    [Fact]
    public void Settings_enable_only_detected_sources_unless_user_overrides()
    {
        var defaults = new CrossAppSettings();
        Assert.False(defaults.HasEnabledLiveSource);
        Assert.Empty(defaults.EnabledLiveSources);

        var detected = defaults.WithDetectedLiveSources(["claude", "opencode", "codex"]);
        Assert.True(detected.HasEnabledLiveSource);
        Assert.Equal(new[] { "codex", "claude", "opencode" }, detected.EnabledLiveSources);
        Assert.True(detected.IsLiveSourceEnabled("claude"));
        Assert.True(detected.IsLiveSourceEnabled("opencode"));
        Assert.False(detected.IsLiveSourceEnabled("gemini"));

        var off = detected.WithLiveSource("claude", false).WithLiveSource("gemini", true);
        Assert.False(off.IsLiveSourceEnabled("claude"));
        Assert.True(off.IsLiveSourceEnabled("gemini"));
        Assert.True(off.IsLiveSourceEnabled("codex"));
        Assert.DoesNotContain("claude", off.EnabledLiveSources);
        Assert.Contains("gemini", off.EnabledLiveSources);
        Assert.DoesNotContain("kimi", off.EnabledLiveSources);

        var redetected = off.WithDetectedLiveSources(["claude", "opencode", "codex"]);
        Assert.False(redetected.IsLiveSourceEnabled("claude"));
        Assert.True(redetected.IsLiveSourceEnabled("gemini"));
        Assert.True(redetected.IsLiveSourceEnabled("opencode"));

        var back = off.WithLiveSource("claude", true);
        Assert.True(back.IsLiveSourceEnabled("claude"));
        Assert.True(back.IsLiveSourceEnabled("gemini"));
        Assert.Equal(new[] { "codex", "claude", "gemini", "opencode" },
            back.WithDetectedLiveSources(["claude", "opencode", "codex"]).EnabledLiveSources);

        var withDsh = defaults.WithDetectedLiveSources([LiveSources.Codex, LiveSources.Dsh]);
        var legacyDshOff = withDsh.WithLiveSource(LiveSources.Dsh, false);
        Assert.False(legacyDshOff.DshLiveEnabled);
        Assert.True(legacyDshOff.CodexLiveEnabled);
        Assert.DoesNotContain("dsh", legacyDshOff.EnabledLiveSources);

        var legacyCodexOnly = new CrossAppSettings(CodexLiveEnabled: true, DshLiveEnabled: false,
            DetectedLiveSources: [LiveSources.Codex, LiveSources.Dsh, LiveSources.Claude]);
        Assert.True(legacyCodexOnly.IsLiveSourceEnabled(LiveSources.Codex));
        Assert.False(legacyCodexOnly.IsLiveSourceEnabled("dsh"));
        Assert.True(legacyCodexOnly.IsLiveSourceEnabled("claude"));
        Assert.False(legacyCodexOnly.WithLiveSource("claude", false).IsLiveSourceEnabled("claude"));
        Assert.Equal(new[] { "codex", "dsh" }, LiveSources.LegacySelection(true, true));
        Assert.Equal(new[] { "codex" }, LiveSources.LegacySelection(true, false));
        Assert.Empty(LiveSources.LegacySelection(false, false));
    }

    [Fact]
    public async Task Legacy_bool_reader_overload_only_reads_the_original_two_sources()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = Path.Combine(home.Root, ".claude/projects/-p/s.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllLinesAsync(path,
        [
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["type"] = "user", ["timestamp"] = LiveTestHome.Iso(t), ["cwd"] = "/Users/test/p"
            }),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["type"] = "assistant", ["timestamp"] = LiveTestHome.Iso(t + 1_000),
                ["message"] = new Dictionary<string, object?>
                {
                    ["id"] = "m1", ["model"] = "claude-opus-5-5", ["content"] = Array.Empty<object>(),
                    ["stop_reason"] = "end_turn",
                    ["usage"] = new Dictionary<string, object?> { ["input_tokens"] = 10, ["output_tokens"] = 5 }
                }
            })
        ]);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(home.Now).UtcDateTime);

        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome, userHome: home.Root);
        var legacy = await reader.ReadLiveAsync(home.Now, codexEnabled: false, dshEnabled: false);
        Assert.Empty(legacy.Responses);
        Assert.False(legacy.Sources.Single(s => s.SourceId == "claude").Enabled);

        var selected = await reader.ReadLiveAsync(home.Now, ["claude"]);
        Assert.Single(selected.Responses);
        Assert.True(selected.Sources.Single(s => s.SourceId == "claude").Enabled);
        Assert.False(selected.Sources.Single(s => s.SourceId == "codex").Enabled);
    }
}
