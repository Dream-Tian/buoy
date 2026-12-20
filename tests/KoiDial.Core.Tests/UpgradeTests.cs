using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Settings;
using KoiDial.Updates;

namespace KoiDial.Core.Tests;

public sealed class UpgradeTests
{
    [Fact]
    public void Live_columns_default_to_visible_and_persist_every_combination()
    {
        using var home = new LiveTestHome();
        var store = new CrossSettingsStore(home.Root, new LiveSourceDetector(home.Root, "", [], _ => null));
        File.WriteAllText(Path.Combine(home.Root, "app-settings.json"), """{"UseDarkTheme":true}""");
        var initial = store.Load();
        Assert.True(initial.ShowLiveInputTpm && initial.ShowLiveOutputSpeed
            && initial.ShowLiveTodayOutput && initial.ShowLiveCacheHitRate);
        for (var mask = 0; mask < 16; mask++)
        {
            store.Save(initial with
            {
                ShowLiveInputTpm = (mask & 1) != 0,
                ShowLiveOutputSpeed = (mask & 2) != 0,
                ShowLiveTodayOutput = (mask & 4) != 0,
                ShowLiveCacheHitRate = (mask & 8) != 0
            });
            var saved = store.Load();
            Assert.Equal((mask & 1) != 0, saved.ShowLiveInputTpm);
            Assert.Equal((mask & 2) != 0, saved.ShowLiveOutputSpeed);
            Assert.Equal((mask & 4) != 0, saved.ShowLiveTodayOutput);
            Assert.Equal((mask & 8) != 0, saved.ShowLiveCacheHitRate);
            Assert.True(saved.UseDarkTheme);
        }
    }

    [Fact]
    public void Lightweight_mode_defaults_off_and_persists_in_settings()
    {
        using var home = new LiveTestHome();
        var store = new CrossSettingsStore(home.Root, new LiveSourceDetector(home.Root, "", [], _ => null));
        File.WriteAllText(Path.Combine(home.Root, "app-settings.json"), """{"UseDarkTheme":true}""");
        Assert.False(store.Load().LightweightMode);

        store.Save(store.Load() with { LightweightMode = true });
        var enabled = store.Load();
        Assert.True(enabled.LightweightMode);
        Assert.True(enabled.UseDarkTheme);

        store.Save(enabled with { LightweightMode = false });
        Assert.False(store.Load().LightweightMode);
    }

    [Theory]
    [InlineData("app-settings.json")]
    [InlineData("usage-history.sqlite3")]
    [InlineData("usage-history.json")]
    [InlineData("device-id.txt")]
    public void Existing_profile_stays_together_and_an_empty_new_directory_does_not_hide_it(string marker)
    {
        using var home = new LiveTestHome();
        var current = Path.Combine(home.Root, "KoiDial");
        var legacy = Path.Combine(home.Root, "Buoy");
        Assert.Equal(current, AppDataPaths.Resolve(home.Root));
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(current, "crash.log"), "test");
        File.WriteAllText(Path.Combine(legacy, marker), "legacy");
        Assert.Equal(legacy, AppDataPaths.Resolve(home.Root));
        File.WriteAllText(Path.Combine(current, "app-settings.json"), "{}");
        Assert.Equal(current, AppDataPaths.Resolve(home.Root));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(legacy, marker)));
    }

    [Theory]
    [InlineData("https://example.org/custom.json", "https://example.org/custom.json")]
    [InlineData("https://github.com/Dream-Tian/buoy/releases/latest/download/update-manifest.json",
        "https://github.com/Dream-Tian/koidial/releases/latest/download/update-manifest.json")]
    [InlineData("https://github.com/Dream-Tian/buoy/releases/download/test/custom.json",
        "https://github.com/Dream-Tian/buoy/releases/download/test/custom.json")]
    [InlineData("https://github.com/Dream-Tian/TokenFloat/releases/latest/download/manifest.json", null)]
    public void Buoy_settings_device_identity_and_existing_sync_folder_survive_upgrade(string url, string? expected)
    {
        using var home = new LiveTestHome();
        var legacy = Directory.CreateDirectory(Path.Combine(home.Root, "Buoy")).FullName;
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(legacy, "device-id.txt"), id);
        File.WriteAllText(Path.Combine(legacy, "app-settings.json"), $$"""
            {"UseDarkTheme":true,"ManifestUrl":"{{url}}","UsageSyncEnabled":true,
             "UsageSyncFolder":"OneDrive/BuoySync","DeviceName":"测试机","HistoryRetentionDays":90}
            """);
        var store = new CrossSettingsStore(AppDataPaths.Resolve(home.Root),
            new LiveSourceDetector(home.Root, "", [], _ => null));
        var settings = store.Load();
        Assert.Equal(expected ?? new CrossAppSettings().ManifestUrl, settings.ManifestUrl);
        Assert.Equal("OneDrive/BuoySync", settings.UsageSyncFolder);
        Assert.True(settings.UseDarkTheme && settings.HasUsageSync);
        Assert.Equal(90, settings.HistoryRetentionDays);
        Assert.Equal("测试机", settings.DeviceName);
        Assert.Equal(id, UsageSyncIdentity.LoadOrCreateDeviceId(store.DataFolder));
        store.Save(settings);
        Assert.False(Directory.Exists(Path.Combine(home.Root, "KoiDial")));
    }

    // 1.5.0 持有 FileShare.None 时又打开同一文件，下载完成后校验必然失败。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Download_reaches_hash_verification_and_rejects_corrupt_packages(bool valid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var bytes = Encoding.UTF8.GetBytes("KoiDial update fixture");
        var sha = valid ? Convert.ToHexString(SHA256.HashData(bytes)) : new string('0', 64);
        var version = new Version(1, 6, port);
        var manifest = new UpdateManifest(version.ToString(), version, "",
            new UpdateAsset($"http://127.0.0.1:{port}/KoiDial.zip", sha, bytes.Length));

        var download = UpdateService.DownloadAsync(manifest, cancellationToken: timeout.Token);
        using var client = await server.AcceptTcpClientAsync(timeout.Token);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
        await stream.WriteAsync(bytes, timeout.Token);
        if (!valid)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => download);
            Assert.Contains("SHA-256", error.Message);
            return;
        }
        var path = await download;
        try
        {
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
