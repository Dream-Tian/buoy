namespace KoiDial.Live;

/// <summary>一个本机会话来源的自动检测结果。</summary>
/// <param name="Installed">在 PATH、常见安装目录或应用目录中找到可执行文件 / 应用。</param>
/// <param name="Used">默认数据目录或数据库文件已经存在。</param>
/// <param name="InstallPath">检测到的安装路径（可执行文件或 macOS 应用）。</param>
/// <param name="DataPath">检测到的第一个已存在数据路径。</param>
public sealed record LiveSourceDetection(
    string SourceId,
    bool Installed,
    bool Used,
    string? InstallPath,
    string? DataPath,
    IReadOnlyList<string> DataRoots)
{
    /// <summary>已安装或已经产生过本地数据，即可默认启用。</summary>
    public bool Detected => Installed || Used;
}

/// <summary>
/// 检测每个会话来源是否已安装或使用过。数据路径与 <see cref="HistoryLogReader"/> 共用
/// <see cref="LiveSourceLocations"/>，安装路径则检查 PATH / 常见包管理器目录和 macOS 应用目录。
/// 用户显式开启或关闭的来源由 <see cref="KoiDial.Settings.CrossAppSettings"/> 覆盖，不会被重新覆盖。
/// </summary>
public sealed class LiveSourceDetector
{
    private readonly string _userHome;
    private readonly string? _searchPath;
    private readonly IReadOnlyList<string> _appDirectories;
    private readonly Func<string, string?> _environment;

    /// <param name="userHome">用于解析默认数据目录；null 使用当前用户目录。</param>
    /// <param name="searchPath">可执行文件的搜索目录；null 使用当前环境与常见安装目录。</param>
    /// <param name="appDirectories">应用搜索目录；null 使用平台常见的安装目录。</param>
    /// <param name="environment">环境变量读取函数；null 使用当前进程环境。</param>
    public LiveSourceDetector(string? userHome = null, string? searchPath = null,
        IEnumerable<string>? appDirectories = null, Func<string, string?>? environment = null)
    {
        _userHome = Path.GetFullPath(userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _searchPath = searchPath;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _appDirectories = appDirectories is null
            ? DefaultAppDirectories(_userHome, _environment)
            : appDirectories.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<LiveSourceDetection> Detect()
    {
        var locations = new LiveSourceLocations(_userHome, environment: _environment);
        var searchDirectories = _searchPath is null
            ? DefaultSearchDirectories(_userHome, _environment)
            : SplitPath(_searchPath);
        var result = new List<LiveSourceDetection>(LiveSources.All.Count);
        foreach (var sourceId in LiveSources.All)
        {
            var roots = DataRoots(locations, sourceId);
            var dataPath = roots.FirstOrDefault(root =>
                sourceId is LiveSources.OpenCode or LiveSources.ZCode ? File.Exists(root) : DirectoryExists(root));
            var installPath = FindApplication(sourceId) ?? FindExecutable(sourceId, searchDirectories);
            result.Add(new LiveSourceDetection(sourceId, installPath is not null, dataPath is not null,
                installPath, dataPath, roots));
        }

        return result;
    }

    private static IReadOnlyList<string> DataRoots(LiveSourceLocations locations, string sourceId) =>
        sourceId switch
        {
            LiveSources.OpenCode => [locations.OpenCodeDatabasePath],
            LiveSources.ZCode => [locations.ZCodeDatabasePath],
            _ => locations.Directories.TryGetValue(sourceId, out var roots) ? roots : []
        };

    private string? FindApplication(string sourceId)
    {
        if (_appDirectories.Count == 0) return null;
        foreach (var appName in AppBundleNames(sourceId))
        {
            foreach (var directory in _appDirectories)
            {
                var path = Path.Combine(directory, appName + ".app");
                if (DirectoryExists(path)) return path;
                if (!OperatingSystem.IsWindows()) continue;
                foreach (var executable in new[]
                         {
                             Path.Combine(directory, appName, appName + ".exe"),
                             Path.Combine(directory, appName + ".exe")
                         })
                {
                    if (FileExists(executable)) return executable;
                }
            }
        }

        return null;
    }

    private static string? FindExecutable(string sourceId, IReadOnlyList<string> directories)
    {
        var names = ExecutableNames(sourceId);
        if (names.Length == 0) return null;
        var suffixes = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", ".com", "" }
            : [""];
        foreach (var name in names)
        {
            foreach (var directory in directories)
            {
                foreach (var suffix in suffixes)
                {
                    var candidate = Path.Combine(directory, name + suffix);
                    if (!FileExists(candidate)) continue;
                    return ResolveExecutable(candidate);
                }
            }
        }

        return null;
    }

    private static string ResolveExecutable(string path)
    {
        try
        {
            var target = File.ResolveLinkTarget(path, returnFinalTarget: true);
            return target is { Exists: true } ? target.FullName : path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    private static string[] ExecutableNames(string sourceId) => sourceId switch
    {
        LiveSources.Codex => ["codex"],
        LiveSources.Dsh => ["dsh", "deepseek-harness"],
        LiveSources.Claude => ["claude"],
        LiveSources.Gemini => ["gemini"],
        LiveSources.OpenCode => ["opencode"],
        LiveSources.Kimi => ["kimi", "kimi-code"],
        LiveSources.Grok => ["grok", "grok-build"],
        LiveSources.Pi => ["pi"],
        LiveSources.Omp => ["omp", "oh-my-pi"],
        LiveSources.CodeBuddy => ["codebuddy", "codebuddy-code", "cbc"],
        LiveSources.Qoder => ["qodercli", "qoderclicn", "qoder"],
        LiveSources.CommandCode => OperatingSystem.IsWindows()
            ? ["cmdc", "command-code", "commandcode"]
            : ["cmd", "cmdc", "command-code", "commandcode"],
        LiveSources.WorkBuddy => ["workbuddy"],
        LiveSources.WorkBuddyAi => ["workbuddy-ai"],
        LiveSources.Antigravity => ["agy", "antigravity"],
        LiveSources.ZCode => ["zcode"],
        _ => []
    };

    private static string[] AppBundleNames(string sourceId) => sourceId switch
    {
        LiveSources.Codex => ["Codex"],
        LiveSources.Dsh => ["DeepSeek Harness"],
        LiveSources.Claude => ["Claude"],
        LiveSources.WorkBuddy => ["WorkBuddy"],
        LiveSources.WorkBuddyAi => ["WorkBuddy AI", "WorkBuddyAI"],
        LiveSources.Antigravity => ["Antigravity", "Antigravity IDE"],
        LiveSources.ZCode => ["ZCode"],
        _ => []
    };

    private static IReadOnlyList<string> DefaultAppDirectories(string userHome,
        Func<string, string?> environment)
    {
        if (OperatingSystem.IsMacOS())
        {
            return new[]
            {
                Path.Combine(Path.GetPathRoot(userHome) ?? "/", "Applications"),
                Path.Combine(userHome, "Applications")
            }.Distinct(StringComparer.Ordinal).ToArray();
        }

        if (!OperatingSystem.IsWindows()) return [];
        var directories = new List<string>();
        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path)) AddCandidate(directories, path);
        }

        var local = environment("LOCALAPPDATA")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = environment("APPDATA")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programs = environment("ProgramFiles")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programsX86 = environment("ProgramFiles(x86)")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(local)) Add(Path.Combine(local, "Programs"));
        if (!string.IsNullOrWhiteSpace(roaming)) Add(Path.Combine(roaming, "Programs"));
        Add(programs);
        Add(programsX86);
        Add(local);
        return directories.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> DefaultSearchDirectories(string userHome,
        Func<string, string?> environment)
    {
        var directories = new List<string>();
        AddPathList(directories, environment("PATH"));
        AddCandidate(directories, Path.Combine(userHome, ".local", "bin"));
        AddCandidate(directories, Path.Combine(userHome, "bin"));
        AddCandidate(directories, Path.Combine(userHome, ".bun", "bin"));
        AddCandidate(directories, Path.Combine(userHome, ".cargo", "bin"));
        AddCandidate(directories, Path.Combine(userHome, ".volta", "bin"));
        AddCandidate(directories, Path.Combine(userHome, ".asdf", "shims"));
        AddCandidate(directories, Path.Combine(userHome, ".local", "share", "mise", "shims"));
        AddNvmDirectories(directories, userHome);

        if (OperatingSystem.IsMacOS())
        {
            AddCandidate(directories, "/opt/homebrew/bin");
            AddCandidate(directories, "/usr/local/bin");
            AddCandidate(directories, "/usr/bin");
            AddCandidate(directories, Path.Combine(userHome, "Library", "pnpm"));
        }
        else if (OperatingSystem.IsWindows())
        {
            var appData = environment("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = environment("LOCALAPPDATA")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programFiles = environment("ProgramFiles")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            AddCandidate(directories, Path.Combine(appData, "npm"));
            AddCandidate(directories, Path.Combine(localAppData, "pnpm"));
            AddCandidate(directories, Path.Combine(localAppData, "Microsoft", "WindowsApps"));
            AddCandidate(directories, Path.Combine(appData, "npm", "node_modules", ".bin"));
            AddCandidate(directories, Path.Combine(programFiles, "nodejs"));
        }
        else
        {
            AddCandidate(directories, "/usr/local/bin");
            AddCandidate(directories, "/usr/bin");
            AddCandidate(directories, "/snap/bin");
        }

        return directories.Distinct(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    }

    private static void AddNvmDirectories(List<string> directories, string userHome)
    {
        AddNodeVersionBins(directories, Path.Combine(userHome, ".nvm", "versions", "node"), "bin");
        AddNodeVersionBins(directories, Path.Combine(userHome, ".local", "share", "fnm", "node-versions"),
            Path.Combine("installation", "bin"));
    }

    private static void AddNodeVersionBins(List<string> directories, string versions, string tail)
    {
        try
        {
            if (!Directory.Exists(versions)) return;
            foreach (var version in Directory.EnumerateDirectories(versions))
            {
                AddCandidate(directories, Path.Combine(version, tail));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
        }
    }

    private static IReadOnlyList<string> SplitPath(string path)
    {
        var directories = new List<string>();
        AddPathList(directories, path);
        return directories;
    }

    private static void AddPathList(List<string> directories, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            AddCandidate(directories, entry.Trim().Trim('"'));
        }
    }

    private static void AddCandidate(List<string> directories, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            directories.Add(Path.GetFullPath(path));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
    }

    private static bool DirectoryExists(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool FileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
