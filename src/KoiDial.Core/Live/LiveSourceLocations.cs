using KoiDial.Usage;

namespace KoiDial.Live;

/// <summary>
/// 按用户目录与环境变量解析各来源的本地数据路径。HistoryLogReader 和自动检测共用这份解析，
/// 避免设置页检测到的目录与实际读取的目录不一致。
/// </summary>
internal sealed class LiveSourceLocations
{
    // 日志、会话标题和账号凭据共用一个目录。指定目录没有登录时不能回退到另一个账号。
    internal static string ResolveCodexHome(string? userHome = null, string? codexHome = null,
        Func<string, string?>? environment = null)
    {
        if (string.IsNullOrWhiteSpace(codexHome))
            codexHome = (environment ?? Environment.GetEnvironmentVariable)("CODEX_HOME");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(codexHome)
            ? Path.Combine(userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : codexHome);
    }

    public LiveSourceLocations(string? userHome = null, string? codexHome = null, string? dshHome = null,
        Func<string, string?>? environment = null)
    {
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        userHome = Path.GetFullPath(userHome);
        var getEnv = environment ?? Environment.GetEnvironmentVariable;
        UserHome = userHome;
        OpenCodeDatabasePath = OpenCodeReader.DefaultDatabasePath(userHome, getEnv);
        ZCodeDatabasePath = ZCodeReader.DefaultDatabasePath(userHome, getEnv);

        string EnvOr(string variable, string fallback)
        {
            var value = getEnv(variable);
            return Path.GetFullPath(string.IsNullOrWhiteSpace(value) ? fallback : value);
        }

        string Under(params string[] parts) => Path.GetFullPath(Path.Combine([userHome, .. parts]));

        var codex = ResolveCodexHome(userHome, codexHome, getEnv);
        var dsh = string.IsNullOrWhiteSpace(dshHome) ? EnvOr("DSH_HOME", Under(".dsh")) : Path.GetFullPath(dshHome);
        CodexSessionIndex = Path.Combine(codex, "session_index.jsonl");
        DshSessionCache = Path.Combine(dsh, "storages", "session_projcache", "sessions");
        var directories = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [LiveSources.Codex] = [Path.Combine(codex, "sessions"), Path.Combine(codex, "archived_sessions")],
            [LiveSources.Dsh] = [Path.Combine(dsh, "sessions")]
        };

        // Claude Code 和 Claude Desktop（Code 会话）写同一个 projects 目录，靠 entrypoint 字段区分，这里合并成一个来源。
        var claudeConfig = EnvOr("CLAUDE_CONFIG_DIR", Under(".claude"));
        directories[LiveSources.Claude] = [Path.Combine(claudeConfig, "projects")];

        var geminiHome = getEnv("GEMINI_CLI_HOME");
        var geminiRoot = string.IsNullOrWhiteSpace(geminiHome)
            ? Under(".gemini", "tmp")
            : Path.Combine(Path.GetFullPath(geminiHome), ".gemini", "tmp");
        directories[LiveSources.Gemini] = [geminiRoot];

        var kimiHome = EnvOr("KIMI_CODE_HOME", Under(".kimi-code"));
        directories[LiveSources.Kimi] = [Path.Combine(kimiHome, "sessions")];

        var grokHome = EnvOr("GROK_HOME", Under(".grok"));
        directories[LiveSources.Grok] = [Path.Combine(grokHome, "sessions")];

        var piAgent = EnvOr("PI_CODING_AGENT_DIR", Under(".pi", "agent"));
        var piRoots = new List<string> { Path.Combine(piAgent, "sessions") };
        var piCustom = getEnv("PI_CODING_AGENT_SESSION_DIR");
        if (string.IsNullOrWhiteSpace(piCustom))
        {
            piCustom = ReadJsonString(Path.Combine(piAgent, "settings.json"), "sessionDir");
        }

        if (!string.IsNullOrWhiteSpace(piCustom))
        {
            if (piCustom.StartsWith('~'))
            {
                piCustom = Path.Combine(userHome, piCustom.TrimStart('~', '/', '\\'));
            }

            try
            {
                piRoots.Add(Path.GetFullPath(piCustom));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 无效的自定义目录不应影响其它来源。
            }
        }

        directories[LiveSources.Pi] = piRoots.Distinct(StringComparer.Ordinal).ToArray();

        var ompRoots = new List<string> { Under(".omp", "agent", "sessions") };
        AddProfileRoots(ompRoots, Under(".omp", "profiles"), ["agent", "sessions"]);
        if (OperatingSystem.IsMacOS() &&
            getEnv("XDG_DATA_HOME") is { Length: > 0 } xdgData)
        {
            AddProfileRoots(ompRoots, Path.Combine(Path.GetFullPath(xdgData), "omp", "profiles"), ["sessions"]);
        }

        directories[LiveSources.Omp] = ompRoots.Distinct(StringComparer.Ordinal).ToArray();

        var codeBuddy = EnvOr("CODEBUDDY_CONFIG_DIR", Under(".codebuddy"));
        directories[LiveSources.CodeBuddy] = [Path.Combine(codeBuddy, "projects")];

        var qoder = EnvOr("QODER_CONFIG_DIR", Under(".qoder"));
        var qoderCn = EnvOr("QODERCN_CONFIG_DIR", Under(".qoder-cn"));
        directories[LiveSources.Qoder] = [Path.Combine(qoder, "projects"), Path.Combine(qoderCn, "projects")];

        directories[LiveSources.CommandCode] = [Under(".commandcode", "projects")];

        directories[LiveSources.WorkBuddy] =
            [Under(WorkBuddyUsageReader.Domestic.HomeFolder, "projects")];
        directories[LiveSources.WorkBuddyAi] =
            [Under(WorkBuddyUsageReader.International.HomeFolder, "projects")];
        directories[LiveSources.Antigravity] =
        [
            Under(".gemini", "antigravity", "conversations"),
            Under(".gemini", "antigravity-ide", "conversations"),
            Under(".gemini", "antigravity-cli", "conversations")
        ];

        Directories = directories;
    }

    public string UserHome { get; }
    public string CodexSessionIndex { get; }
    public string DshSessionCache { get; }
    public IReadOnlyDictionary<string, string[]> Directories { get; }
    public string OpenCodeDatabasePath { get; }
    public string ZCodeDatabasePath { get; }

    private static string? ReadJsonString(string path, string property)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > 1024 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty(property, out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void AddProfileRoots(List<string> roots, string profiles, string[] tail)
    {
        try
        {
            if (!Directory.Exists(profiles)) return;
            foreach (var directory in Directory.EnumerateDirectories(profiles))
            {
                roots.Add(Path.Combine([directory, .. tail]));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
        }
    }
}
