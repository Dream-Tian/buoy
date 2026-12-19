using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using KoiDial.Platform;
using KoiDial.Updates;

namespace KoiDial;

internal sealed record UpdateCheckResult(
    UpdateManifest Manifest,
    bool IsNewer,
    Version CurrentVersion);

internal sealed record UpdateDownloadProgress(long Received, long Total, double? Percent);

/// <summary>
/// 应用内更新：读取清单、下载并校验 SHA-256，然后交给当前平台完成替换和重启。
/// 未签名的构建只依赖 GitHub HTTPS 清单里的哈希，不会修改系统安全设置。
/// </summary>
internal static class UpdateService
{
    private const string LsRegister =
        "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister";

    /// <summary>由 App 启动时设置：返回设置页里的本地代理地址；为空时跟随系统代理。</summary>
    public static Func<string?> ProxyAddressProvider { get; set; } = static () => null;

    private static readonly object HttpGate = new();
    private static HttpClient? _http;
    private static string _httpProxyKey = "\0";

    /// <summary>
    /// 设置页改了本地代理后，下一次请求自动换用新代理；留空时仍跟随系统代理。
    /// </summary>
    private static HttpClient Http
    {
        get
        {
            var key = ProxyAddressProvider() ?? string.Empty;
            lock (HttpGate)
            {
                if (_http is not null && string.Equals(_httpProxyKey, key, StringComparison.Ordinal))
                {
                    return _http;
                }

                _http?.Dispose();
                _http = CreateHttpClient(key);
                _httpProxyKey = key;
                return _http;
            }
        }
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    public static async Task<UpdateCheckResult> CheckAsync(
        string manifestUrl,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(manifestUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("更新清单地址需要是完整的 HTTP(S) 网址。");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"更新清单请求失败（HTTP {(int)response.StatusCode}）。");
        }

        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        var platform = UpdateManifestParser.CurrentPlatformKey();
        var manifest = UpdateManifestParser.Parse(json, platform)
            ?? throw new InvalidOperationException($"更新清单里没有当前平台（{platform}）的安装包。");
        var current = CurrentVersion;
        return new UpdateCheckResult(manifest, manifest.Version > current, current);
    }

    public static async Task<string> DownloadAsync(
        UpdateManifest manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var asset = manifest.Asset;
        var uri = new Uri(asset.Url);
        var directory = Path.Combine(Path.GetTempPath(), "KoiDialUpdates");
        Directory.CreateDirectory(directory);
        var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (extension is not (".zip" or ".exe")) extension = ".bin";
        var path = Path.Combine(directory, $"KoiDial-{manifest.VersionText}{extension}");

        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"更新包下载失败（HTTP {(int)response.StatusCode}）。");
            }

            var total = asset.SizeBytes > 0 ? asset.SizeBytes : response.Content.Headers.ContentLength ?? 0;
            progress?.Report(new UpdateDownloadProgress(0, total, total > 0 ? 0 : null));
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 81920, useAsync: true);

            var buffer = new byte[81920];
            long received = 0;
            var clock = Stopwatch.StartNew();
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                if (clock.ElapsedMilliseconds < 120 && received < total) continue;
                clock.Restart();
                progress?.Report(new UpdateDownloadProgress(
                    received,
                    total,
                    total > 0 ? Math.Min(100, received * 100d / total) : null));
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (asset.SizeBytes > 0 && received != asset.SizeBytes)
            {
                throw new InvalidDataException($"下载文件大小不符（清单 {asset.SizeBytes} 字节，实际 {received} 字节）。");
            }

            // 用独占的下载流回读磁盘内容。另开一个读句柄会与 FileShare.None 冲突。
            output.Position = 0;
            var hash = await SHA256.HashDataAsync(output, cancellationToken).ConfigureAwait(false);
            var actualSha = Convert.ToHexString(hash);
            if (!string.Equals(actualSha, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("下载文件的 SHA-256 校验失败。");
            }

            progress?.Report(new UpdateDownloadProgress(received, total, 100));
            return path;
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    /// <summary>
    /// 启动平台安装器。调用方在成功后应立即退出应用；Windows 安装器会重新启动新版，
    /// macOS 会等当前进程退出后替换 .app 并重新打开。
    /// </summary>
    public static bool StartInstall(string packagePath, UpdateManifest manifest, out string error)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                StartWindowsInstaller(packagePath);
                error = string.Empty;
                return true;
            }

            if (OperatingSystem.IsMacOS())
            {
                StartMacInstaller(packagePath, manifest);
                error = string.Empty;
                return true;
            }

            error = "当前平台不支持应用内自动安装。";
            return false;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static void StartWindowsInstaller(string packagePath)
    {
        if (!packagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Windows 更新包不是安装器。");
        }

        var start = new ProcessStartInfo(packagePath)
        {
            UseShellExecute = true,
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
            WorkingDirectory = Path.GetDirectoryName(packagePath) ?? Path.GetTempPath()
        };
        if (Process.Start(start) is null)
        {
            throw new InvalidOperationException("无法启动 Windows 安装器。");
        }
    }

    private static void StartMacInstaller(string packagePath, UpdateManifest manifest)
    {
        if (!packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("macOS 更新包不是 zip 压缩包。");
        }

        var app = FindCurrentAppBundle()
            ?? throw new InvalidOperationException("当前不是从 KoiDial.app 启动，无法自动替换应用；请下载 DMG 手动安装。");
        var parent = Path.GetDirectoryName(app)
            ?? throw new InvalidOperationException("找不到应用所在目录。");
        var staging = Path.Combine(parent, ".KoiDial-update-" + Guid.NewGuid().ToString("N"));
        var script = Path.Combine(Path.GetTempPath(), "koidial-update-" + Guid.NewGuid().ToString("N") + ".sh");
        try
        {
            Directory.CreateDirectory(staging);
            RunCaptured("/usr/bin/ditto", new[] { "-x", "-k", packagePath, staging },
                "解压 macOS 更新包失败");
            var newApp = Directory.EnumerateDirectories(staging, "*.app", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(candidate => File.Exists(Path.Combine(candidate, "Contents", "MacOS", "KoiDial")))
                ?? throw new InvalidDataException("更新包里没有 KoiDial.app。");
            ValidateMacBundle(newApp, manifest.VersionText);

            File.WriteAllText(script, BuildMacInstallScript(app, newApp, staging, Environment.ProcessId),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var start = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(script);
            if (Process.Start(start) is null)
            {
                throw new InvalidOperationException("无法启动 macOS 更新脚本。");
            }
        }
        catch
        {
            TryDeleteDirectory(staging);
            TryDeleteFile(script);
            throw;
        }
    }

    private static string? FindCurrentAppBundle()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) return null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(executable));
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (directory.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(directory, "Contents", "Info.plist")))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private static void ValidateMacBundle(string app, string expectedVersion)
    {
        var infoPath = Path.Combine(app, "Contents", "Info.plist");
        var info = File.ReadAllText(infoPath);
        if (!info.Contains("<string>app.buoy.desktop</string>", StringComparison.Ordinal))
        {
            throw new InvalidDataException("更新包不是 KoiDial 应用。");
        }

        if (!info.Contains($"<string>{expectedVersion}</string>", StringComparison.Ordinal))
        {
            throw new InvalidDataException("更新包的版本号与清单不一致。");
        }
    }

    private static string BuildMacInstallScript(
        string appPath,
        string newAppPath,
        string stagingPath,
        int processId)
    {
        var backup = appPath + ".update-backup";
        var appexPath = Path.Combine(appPath, "Contents", "PlugIns", "KoiDialWidget.appex");
        var lines = new[]
        {
            "#!/bin/sh",
            "set -u",
            $"while kill -0 {processId} 2>/dev/null; do sleep 0.2; done",
            $"/bin/rm -rf {ShellQuote(backup)}",
            $"if /bin/mv {ShellQuote(appPath)} {ShellQuote(backup)}; then",
            $"  if /bin/mv {ShellQuote(newAppPath)} {ShellQuote(appPath)}; then",
            $"    /bin/rm -rf {ShellQuote(backup)}",
            $"    /bin/rm -rf {ShellQuote(stagingPath)}",
            // 旧小组件进程还映射着被换掉的扩展，结束它；重新登记当前包，chronod 才会用新扩展。
            $"    /usr/bin/pkill -f {ShellQuote("KoiDialWidget.appex/Contents/MacOS/KoiDialWidget")} >/dev/null 2>&1 || true",
            $"    {ShellQuote(LsRegister)} -f {ShellQuote(appPath)} >/dev/null 2>&1 || true",
            $"    [ -d {ShellQuote(appexPath)} ] && /usr/bin/pluginkit -a {ShellQuote(appexPath)} >/dev/null 2>&1 || true",
            $"    /usr/bin/open {ShellQuote(appPath)}",
            "    exit 0",
            "  fi",
            $"  /bin/mv {ShellQuote(backup)} {ShellQuote(appPath)}",
            "fi",
            $"/usr/bin/open {ShellQuote(appPath)}",
            "exit 1"
        };
        return string.Join('\n', lines) + "\n";
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static void RunCaptured(string fileName, IReadOnlyList<string> arguments, string errorPrefix)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"{errorPrefix}。");
        var errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var error = errorTask.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException(errorPrefix + (error.Length > 0 ? "：" + error : "。"));
        }
    }

    private static HttpClient CreateHttpClient(string proxyAddress)
    {
        var client = OutboundNetwork.CreateClient(proxyAddress, Timeout.InfiniteTimeSpan);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KoiDial");
        return client;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理失败不覆盖原始下载错误。
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理失败不覆盖原始更新错误。
        }
    }
}
