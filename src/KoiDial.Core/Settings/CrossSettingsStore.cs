using System.Diagnostics;
using System.Text.Json;
using KoiDial.History;
using KoiDial.Live;

namespace KoiDial.Settings;

public sealed record CrossAppSettings(
    bool UseDarkTheme = false,
    int RefreshIntervalSeconds = 30,
    bool RefreshOnlyWhenVisible = false,
    bool KeepWindowOnTop = false,
    bool AutoUpdateCheck = true,
    string ManifestUrl = "https://github.com/Dream-Tian/koidial/releases/latest/download/update-manifest.json",
    DateTimeOffset? UpdateLastCheckedUtc = null,
    bool LaunchAtLogin = false,
    bool MiniMode = false,
    string FontStyle = "system",
    string WidgetRange = "today",
    IReadOnlyList<string>? ModelFilter = null,
    bool VibrancyEnabled = true,
    string WindowCorner = "none",
    int WindowCornerRadius = 18,
    double WindowOpacity = 1.0,
    string BackgroundColor = "",
    string TextColor = "",
    bool CodexLiveEnabled = true,
    bool DshLiveEnabled = true,
    int HistoryRetentionDays = 0,
    IReadOnlyList<string>? DisabledLiveSources = null,
    bool GlassInteractionEnabled = true,
    IReadOnlyList<string>? ExplicitlyEnabledLiveSources = null,
    IReadOnlyList<string>? DetectedLiveSources = null,
    string? UsageSyncFolder = null,
    bool UsageSyncEnabled = false,
    string? DeviceName = null,
    bool ShowLiveInputTpm = true,
    bool ShowLiveOutputSpeed = true,
    bool ShowLiveTodayOutput = true,
    bool ShowLiveCacheHitRate = true,
    bool LocalProxyEnabled = false,
    string LocalProxyAddress = "",
    string ChatGptBaseUrl = "",
    string ApprovedChatGptOrigin = "",
    bool ChatGptQuotaEnabled = true,
    bool LightweightMode = false)
{
    /// <summary>贴边设置是否启用；none 表示窗口可以自由摆放。</summary>
    public bool HasWindowCorner => WindowCorner is not "none";

    /// <summary>「现在」页的实时速度是否至少有一个本机会话来源。</summary>
    public bool HasEnabledLiveSource => LiveSources.All.Any(IsLiveSourceEnabled);

    /// <summary>已开启且选了同步文件夹时才会读写共享设备快照。</summary>
    public bool HasUsageSync => UsageSyncEnabled && !string.IsNullOrWhiteSpace(UsageSyncFolder);

    /// <summary>规范化后的同步目录；未设置时为空字符串。</summary>
    public string NormalizedUsageSyncFolder =>
        string.IsNullOrWhiteSpace(UsageSyncFolder) ? string.Empty : UsageSyncFolder.Trim();

    /// <summary>
    /// 当前启用的实时来源。用户显式关闭的来源不再启用；用户显式开启的来源始终启用；
    /// 其余来源只在自动检测到已安装或使用过时启用。<see cref="DetectedLiveSources"/> 是运行时
    /// 检测结果，不写入配置文件。Codex / DSH 仍沿用原来的两个 Bool 字段作为总开关。
    /// </summary>
    public IReadOnlyList<string> EnabledLiveSources =>
        LiveSources.All.Where(IsLiveSourceEnabled).ToArray();

    public bool IsLiveSourceEnabled(string sourceId)
    {
        var id = LiveSources.Normalize(sourceId);
        if (id == LiveSources.Codex)
        {
            return CodexLiveEnabled && IsDetectedOrExplicitlyEnabled(id);
        }

        if (id == LiveSources.Dsh)
        {
            return DshLiveEnabled && IsDetectedOrExplicitlyEnabled(id);
        }

        return !ContainsSource(DisabledLiveSources, id) && IsDetectedOrExplicitlyEnabled(id);
    }

    private bool IsDetectedOrExplicitlyEnabled(string id) =>
        ContainsSource(ExplicitlyEnabledLiveSources, id) || ContainsSource(DetectedLiveSources, id);

    private static bool ContainsSource(IReadOnlyList<string>? ids, string id) =>
        ids is { Count: > 0 }
        && ids.Any(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>用本次自动检测结果更新运行时可用来源；未知 id 会被忽略。</summary>
    public CrossAppSettings WithDetectedLiveSources(IEnumerable<string>? sourceIds)
    {
        var cleaned = CleanSourceIds(sourceIds)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        return this with { DetectedLiveSources = cleaned.Length == 0 ? null : cleaned };
    }

    /// <summary>切换一个实时来源；返回新设置。未知来源返回原设置。</summary>
    public CrossAppSettings WithLiveSource(string sourceId, bool enabled)
    {
        var id = LiveSources.Normalize(sourceId);
        if (!LiveSources.IsKnown(id))
        {
            return this;
        }

        var explicitEnabled = CleanSourceIds(ExplicitlyEnabledLiveSources).ToList();
        if (id == LiveSources.Codex)
        {
            explicitEnabled.RemoveAll(item => item == id);
            if (enabled) explicitEnabled.Add(id);
            explicitEnabled.Sort(StringComparer.Ordinal);
            return this with
            {
                CodexLiveEnabled = enabled,
                ExplicitlyEnabledLiveSources = ToSourceArray(explicitEnabled)
            };
        }

        if (id == LiveSources.Dsh)
        {
            explicitEnabled.RemoveAll(item => item == id);
            if (enabled) explicitEnabled.Add(id);
            explicitEnabled.Sort(StringComparer.Ordinal);
            return this with
            {
                DshLiveEnabled = enabled,
                ExplicitlyEnabledLiveSources = ToSourceArray(explicitEnabled)
            };
        }

        var disabled = CleanDisabledSources(DisabledLiveSources);
        explicitEnabled.RemoveAll(item => item == id);
        disabled.RemoveAll(item => item == id);
        if (!enabled)
        {
            disabled.Add(id);
        }
        else
        {
            explicitEnabled.Add(id);
        }

        disabled.Sort(StringComparer.Ordinal);
        explicitEnabled.Sort(StringComparer.Ordinal);
        return this with
        {
            DisabledLiveSources = ToSourceArray(disabled),
            ExplicitlyEnabledLiveSources = ToSourceArray(explicitEnabled)
        };
    }

    private static List<string> CleanDisabledSources(IReadOnlyList<string>? ids) =>
        CleanSourceIds(ids).Where(item => item != LiveSources.Codex && item != LiveSources.Dsh).ToList();

    private static IEnumerable<string> CleanSourceIds(IEnumerable<string>? ids) =>
        (ids ?? []).Select(LiveSources.Normalize).Where(LiveSources.IsKnown).Distinct(StringComparer.Ordinal);

    private static string[]? ToSourceArray(IEnumerable<string> ids)
    {
        var result = ids.Distinct(StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal).ToArray();
        return result.Length == 0 ? null : result;
    }

    /// <summary>每日汇总保留的本地日数；0 表示永久。读设置时已经归一化。</summary>
    public int NormalizedHistoryRetentionDays => DailyUsageRetention.Normalize(HistoryRetentionDays);

    public int NormalizedRefreshSeconds =>
        RefreshIntervalSeconds is 10 or 30 or 60 or 300 ? RefreshIntervalSeconds : 30;

    /// <summary>窗口圆角，0 到 32 之间；默认 18，迷你卡片会再收一点。</summary>
    public int NormalizedCornerRadius => Math.Clamp(WindowCornerRadius, 0, 32);

    /// <summary>主窗口整体不透明度，范围 30% 到 100%。</summary>
    public double NormalizedOpacity => Math.Clamp(WindowOpacity, 0.3, 1.0);

    /// <summary>
    /// 只统计这些模型；空列表表示统计全部模型。
    /// </summary>
    public IReadOnlyList<string> SelectedModels => ModelFilter ?? [];

    public bool HasModelFilter => ModelFilter is { Count: > 0 };

    /// <summary>实际交给 HttpClient 的本地代理地址；未开启时为空，沿用系统代理。</summary>
    public string EffectiveProxyAddress => LocalProxyEnabled ? LocalProxyAddress.Trim() : string.Empty;
}

/// <summary>
/// 把配置放在各系统的本地应用数据目录；不保存任何远程服务凭据。
/// </summary>
public sealed class CrossSettingsStore
{
    private readonly string _path;
    private readonly LiveSourceDetector _sourceDetector;

    public CrossSettingsStore(string? dataFolder = null, LiveSourceDetector? sourceDetector = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var folder = dataFolder is null ? AppDataPaths.Current : Path.GetFullPath(dataFolder);
        var legacy = Path.Combine(local, "TokenFloatCross", "app-settings.json");
        Directory.CreateDirectory(folder);
        var settingsPath = Path.Combine(folder, "app-settings.json");
        if (dataFolder is null && !File.Exists(settingsPath) && File.Exists(legacy))
        {
            File.Copy(legacy, settingsPath);
        }

        _path = settingsPath;
        DataFolder = folder;
        _sourceDetector = sourceDetector ?? new LiveSourceDetector();
    }

    public string DataFolder { get; }

    /// <summary>最近一次自动检测的完整结果，供设置页显示安装 / 数据路径。</summary>
    public IReadOnlyList<LiveSourceDetection> LastDetection { get; private set; } = [];

    /// <summary>重新检测本机来源；设置窗口打开时会调用，安装新工具后无需重启。</summary>
    public IReadOnlyList<LiveSourceDetection> DetectSources()
    {
        LastDetection = _sourceDetector.Detect();
        return LastDetection;
    }

    private CrossAppSettings ApplyDetection(CrossAppSettings settings) =>
        settings.WithDetectedLiveSources(DetectSources().Where(item => item.Detected).Select(item => item.SourceId));

    public CrossAppSettings Load()
    {
        try
        {
            CrossAppSettings settings;
            if (!File.Exists(_path))
            {
                settings = ImportTokenFloatSettings() ?? new CrossAppSettings();
            }
            else
            {
                var json = File.ReadAllText(_path);
                var stored = JsonSerializer.Deserialize<StoredSettings>(json);
                settings = stored is null
                    ? ImportTokenFloatSettings() ?? new CrossAppSettings()
                    : FromStored(stored);
            }

            return ApplyDetection(settings);
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return ApplyDetection(new CrossAppSettings());
        }
    }

    public void Save(CrossAppSettings settings)
    {
        var stored = new StoredSettings
        {
            UseDarkTheme = settings.UseDarkTheme,
            RefreshIntervalSeconds = settings.NormalizedRefreshSeconds,
            RefreshOnlyWhenVisible = settings.RefreshOnlyWhenVisible,
            KeepWindowOnTop = settings.KeepWindowOnTop,
            AutoUpdateCheck = settings.AutoUpdateCheck,
            ManifestUrl = settings.ManifestUrl.Trim(),
            UpdateLastCheckedUtc = settings.UpdateLastCheckedUtc,
            LaunchAtLogin = settings.LaunchAtLogin,
            MiniMode = settings.MiniMode,
            LightweightMode = settings.LightweightMode,
            FontStyle = NormalizeFont(settings.FontStyle),
            WidgetRange = NormalizeRange(settings.WidgetRange),
            ModelFilter = NormalizeModels(settings.ModelFilter)?.ToArray(),
            VibrancyEnabled = settings.VibrancyEnabled,
            GlassInteractionEnabled = settings.GlassInteractionEnabled,
            ShowLiveInputTpm = settings.ShowLiveInputTpm,
            ShowLiveOutputSpeed = settings.ShowLiveOutputSpeed,
            ShowLiveTodayOutput = settings.ShowLiveTodayOutput,
            ShowLiveCacheHitRate = settings.ShowLiveCacheHitRate,
            WindowCorner = NormalizeWindowCorner(settings.WindowCorner),
            WindowCornerRadius = settings.NormalizedCornerRadius,
            WindowOpacity = settings.NormalizedOpacity,
            BackgroundColor = settings.BackgroundColor?.Trim() ?? string.Empty,
            TextColor = settings.TextColor?.Trim() ?? string.Empty,
            CodexLiveEnabled = settings.CodexLiveEnabled,
            DshLiveEnabled = settings.DshLiveEnabled,
            HistoryRetentionDays = settings.NormalizedHistoryRetentionDays,
            DisabledLiveSources = NormalizeDisabledLiveSources(settings.DisabledLiveSources),
            ExplicitlyEnabledLiveSources = NormalizeSourceIds(settings.ExplicitlyEnabledLiveSources),
            UsageSyncFolder = settings.NormalizedUsageSyncFolder,
            UsageSyncEnabled = settings.UsageSyncEnabled,
            DeviceName = string.IsNullOrWhiteSpace(settings.DeviceName) ? null : settings.DeviceName.Trim(),
            LocalProxyEnabled = settings.LocalProxyEnabled,
            LocalProxyAddress = settings.LocalProxyAddress?.Trim() ?? string.Empty,
            ChatGptBaseUrl = settings.ChatGptBaseUrl?.Trim() ?? string.Empty,
            ApprovedChatGptOrigin = settings.ApprovedChatGptOrigin,
            ChatGptQuotaEnabled = settings.ChatGptQuotaEnabled
        };
        // 写盘失败（目录只读、磁盘满、被安全软件挡住）不该让整个应用崩掉：
        // 内存里的设置照样生效，只是这次没落盘。
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Trace.WriteLine($"KoiDial settings save failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// 读取已安装的 Windows 版 TokenFloat 配置，沿用窗口和外观偏好。
    /// </summary>
    private static CrossAppSettings? ImportTokenFloatSettings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TokenFloat",
            "app-settings.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(path));
            if (stored is null)
            {
                return null;
            }

            return FromStored(stored);
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    private static CrossAppSettings FromStored(StoredSettings stored) => new(
        stored.UseDarkTheme,
        stored.RefreshIntervalSeconds is 10 or 30 or 60 or 300 ? stored.RefreshIntervalSeconds : 30,
        stored.RefreshOnlyWhenVisible,
        stored.KeepWindowOnTop,
        stored.AutoUpdateCheck,
        NormalizeManifestUrl(stored.ManifestUrl),
        stored.UpdateLastCheckedUtc,
        stored.LaunchAtLogin,
        stored.MiniMode,
        NormalizeFont(stored.FontStyle),
        NormalizeRange(stored.WidgetRange),
        NormalizeModels(stored.ModelFilter),
        stored.VibrancyEnabled,
        NormalizeWindowCorner(stored.WindowCorner),
        Math.Clamp(stored.WindowCornerRadius, 0, 32),
        Math.Clamp(stored.WindowOpacity, 0.3, 1.0),
        stored.BackgroundColor ?? string.Empty,
        stored.TextColor ?? string.Empty,
        stored.CodexLiveEnabled,
        stored.DshLiveEnabled,
        DailyUsageRetention.Normalize(stored.HistoryRetentionDays),
        NormalizeDisabledLiveSources(stored.DisabledLiveSources),
        stored.GlassInteractionEnabled,
        NormalizeSourceIds(stored.ExplicitlyEnabledLiveSources),
        null,
        string.IsNullOrWhiteSpace(stored.UsageSyncFolder) ? null : stored.UsageSyncFolder.Trim(),
        stored.UsageSyncEnabled,
        string.IsNullOrWhiteSpace(stored.DeviceName) ? null : stored.DeviceName.Trim(),
        stored.ShowLiveInputTpm,
        stored.ShowLiveOutputSpeed,
        stored.ShowLiveTodayOutput,
        stored.ShowLiveCacheHitRate,
        stored.LocalProxyEnabled,
        stored.LocalProxyAddress?.Trim() ?? string.Empty,
        stored.ChatGptBaseUrl?.Trim() ?? string.Empty,
        stored.ApprovedChatGptOrigin ?? string.Empty,
        stored.ChatGptQuotaEnabled,
        stored.LightweightMode);

    private static string[]? NormalizeSourceIds(IEnumerable<string>? ids)
    {
        if (ids is null)
        {
            return null;
        }

        var cleaned = ids
            .Select(LiveSources.Normalize)
            .Where(LiveSources.IsKnown)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string[]? NormalizeDisabledLiveSources(IReadOnlyList<string>? ids)
    {
        if (ids is null)
        {
            return null;
        }

        var cleaned = ids
            .Select(LiveSources.Normalize)
            .Where(item => LiveSources.IsKnown(item) && item != LiveSources.Codex && item != LiveSources.Dsh)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private sealed class StoredSettings
    {
        public bool UseDarkTheme { get; set; }

        public int RefreshIntervalSeconds { get; set; } = 30;

        public bool RefreshOnlyWhenVisible { get; set; }

        public bool KeepWindowOnTop { get; set; }

        public bool AutoUpdateCheck { get; set; } = true;

        public string? ManifestUrl { get; set; }

        public DateTimeOffset? UpdateLastCheckedUtc { get; set; }

        public bool LaunchAtLogin { get; set; }

        public bool MiniMode { get; set; }

        public bool LightweightMode { get; set; }

        public string? FontStyle { get; set; }

        public string? WidgetRange { get; set; }

        public string[]? ModelFilter { get; set; }

        public bool VibrancyEnabled { get; set; } = true;

        public bool GlassInteractionEnabled { get; set; } = true;

        public bool ShowLiveInputTpm { get; set; } = true;
        public bool ShowLiveOutputSpeed { get; set; } = true;
        public bool ShowLiveTodayOutput { get; set; } = true;
        public bool ShowLiveCacheHitRate { get; set; } = true;

        public string? WindowCorner { get; set; }

        public int WindowCornerRadius { get; set; } = 18;

        public double WindowOpacity { get; set; } = 1.0;

        public string? BackgroundColor { get; set; }

        public string? TextColor { get; set; }

        public bool CodexLiveEnabled { get; set; } = true;

        public bool DshLiveEnabled { get; set; } = true;

        public int HistoryRetentionDays { get; set; }

        public string[]? DisabledLiveSources { get; set; }

        public string[]? ExplicitlyEnabledLiveSources { get; set; }

        public string? UsageSyncFolder { get; set; }

        public bool UsageSyncEnabled { get; set; }

        public string? DeviceName { get; set; }

        public bool LocalProxyEnabled { get; set; }

        public string? LocalProxyAddress { get; set; }

        public string? ChatGptBaseUrl { get; set; }

        public string? ApprovedChatGptOrigin { get; set; }

        public bool ChatGptQuotaEnabled { get; set; } = true;
    }

    /// <summary>
    /// 迁移 Buoy 的默认更新地址和已归档的 TokenFloat 清单，保留用户自定义的更新源。
    /// </summary>
    private static string NormalizeManifestUrl(string? url)
    {
        const string buoyManifest = "https://github.com/Dream-Tian/buoy/releases/latest/download/update-manifest.json";
        url = url?.Trim();
        if (string.IsNullOrWhiteSpace(url) ||
            url.Equals(buoyManifest, StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://github.com/Dream-Tian/TokenFloat/", StringComparison.OrdinalIgnoreCase))
        {
            return new CrossAppSettings().ManifestUrl;
        }

        return url;
    }

    public static string NormalizeFont(string? key) =>
        key is "rounded" or "song" or "source-serif" or "source-sans" or "kai" or "mono" ? key : "system";

    public static string NormalizeRange(string? key) =>
        key is "week" or "month" or "7d" or "30d" ? key : "today";

    public static string NormalizeWindowCorner(string? key) =>
        key is "top-left" or "top-right" or "bottom-left" or "bottom-right" ? key : "none";

    /// <summary>去空白、去重；空集合按「不筛选」处理，存成 null。</summary>
    public static IReadOnlyList<string>? NormalizeModels(IReadOnlyList<string>? models)
    {
        if (models is null)
        {
            return null;
        }

        // 旧版把来源全称保存在模型筛选中，缩短显示名后仍要保留原来的勾选。
        const string oldDshPrefix = "DSH（DeepSeek Harness） · ";
        var cleaned = models
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Select(item => item.StartsWith(oldDshPrefix, StringComparison.Ordinal)
                ? DailyUsageReports.QualifiedModelName(LiveSources.Dsh, item[oldDshPrefix.Length..])
                : item)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return cleaned.Length == 0 ? null : cleaned;
    }
}
