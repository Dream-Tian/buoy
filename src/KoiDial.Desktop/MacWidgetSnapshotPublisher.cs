using KoiDial.Settings;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace KoiDial;

/// <summary>
/// 把最新用量同时发布给原生 WidgetKit 扩展：本机 HTTP 接口提供数据，
/// 原生桥按组件类型通知 WidgetKit 重载时间线。
/// </summary>
internal static class MacWidgetSnapshotPublisher
{
    public const int Port = 47821;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly string SnapshotPath = Path.Combine(
        AppDataPaths.Current,
        "widget-snapshot.json");

    private static readonly object Gate = new();
    private static readonly WidgetReloadPolicy ReloadPolicy = new();
    private static string _latestJson = "{}";
    private static WidgetUsageSnapshot? _latestSnapshot;
    private static bool _bridgeUnavailable;
    private static bool _serverStarted;

    /// <summary>
    /// 最近一次已经发布的小组件数据。轻量模式下没有主窗口，托盘刷新也要能复用其中的配额快照，
    /// 不能因为发布用量就把小组件的配额信息覆盖成空。
    /// </summary>
    public static WidgetUsageSnapshot? LatestUsageSnapshot
    {
        get
        {
            lock (Gate)
            {
                return _latestSnapshot;
            }
        }
    }

    static MacWidgetSnapshotPublisher()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(MacWidgetSnapshotPublisher).Assembly, ResolveBridge);
    }

    public static void StartServer()
    {
        if (!OperatingSystem.IsMacOS() || _serverStarted)
        {
            return;
        }

        _serverStarted = true;
        LoadLatestFromDisk();
        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            listener.Start();
            _ = Task.Run(() => AcceptLoopAsync(listener));
        }
        catch (Exception exception) when (exception is HttpListenerException or InvalidOperationException)
        {
            // 端口被占用时扩展仍可读取快照文件。
            _serverStarted = false;
        }
    }

    public static void Publish(WidgetUsageSnapshot snapshot, WidgetKind kind, bool force)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        string json;
        try
        {
            json = JsonSerializer.Serialize(snapshot, JsonOptions);
        }
        catch (Exception)
        {
            return;
        }

        lock (Gate)
        {
            _latestJson = json;
            _latestSnapshot = snapshot;
        }

        // 再落一份文件，主程序没开时小组件可以读到最后一次快照。
        try
        {
            var folder = Path.GetDirectoryName(SnapshotPath)!;
            Directory.CreateDirectory(folder);
            var temp = SnapshotPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, SnapshotPath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 写缓存失败不影响界面。
        }

        if (_bridgeUnavailable || !ReloadPolicy.ShouldReload(snapshot, kind, force, DateTimeOffset.UtcNow))
        {
            return;
        }

        try
        {
            // WidgetKit 以 kind 识别已添加到桌面的小组件，改名时要保留。
            ReloadWidget(kind == WidgetKind.Usage ? "BuoyUsageWidget" : "BuoyChatGptWidget");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _bridgeUnavailable = true;
        }
    }

    /// <summary>
    /// 不管刷新节流，立刻让 WidgetKit 重新取这个小组件的时间线。启动时修完
    /// LaunchServices 登记后，用它把一个空白的旧小组件重新拉起来。
    /// </summary>
    public static void ReloadNow(WidgetKind kind)
    {
        if (!OperatingSystem.IsMacOS() || _bridgeUnavailable)
        {
            return;
        }

        try
        {
            ReloadWidget(kind == WidgetKind.Usage ? "BuoyUsageWidget" : "BuoyChatGptWidget");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _bridgeUnavailable = true;
            Trace.WriteLine($"KoiDial widget bridge unavailable: {exception.Message}");
        }
    }

    private static async Task AcceptLoopAsync(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            _ = Task.Run(() => RespondAsync(context));
        }
    }

    /// <summary>先读盘上的上一份快照：轻量模式冷启动时、第一次刷新完成前，接口也能返回旧数据与配额。</summary>
    private static void LoadLatestFromDisk()
    {
        try
        {
            if (!File.Exists(SnapshotPath)) return;
            var json = File.ReadAllText(SnapshotPath);
            var snapshot = JsonSerializer.Deserialize<WidgetUsageSnapshot>(json, JsonOptions);
            if (snapshot is null) return;
            lock (Gate)
            {
                _latestSnapshot = snapshot;
                _latestJson = json;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or JsonException or NotSupportedException)
        {
            // 缓存不可读时等下一条新快照即可，不影响主流程。
        }
    }

    private static async Task RespondAsync(HttpListenerContext context)
    {
        try
        {
            string json;
            lock (Gate)
            {
                json = _latestJson;
            }

            var bytes = Encoding.UTF8.GetBytes(json);
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception)
        {
            // 客户端提前断开，忽略。
        }
    }

    private static IntPtr ResolveBridge(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != "KoiDialWidgetBridge")
        {
            return IntPtr.Zero;
        }

        var path = Path.Combine(AppContext.BaseDirectory, "libKoiDialWidgetBridge.dylib");
        return NativeLibrary.Load(path);
    }

    [DllImport("KoiDialWidgetBridge", EntryPoint = "KoiDialWidgetReload", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ReloadWidget([MarshalAs(UnmanagedType.LPUTF8Str)] string kind);
}

internal enum WidgetKind { Usage, Quota }

// 每轮先出用量再出配额。两者独立请求刷新，不能让时间戳和每分钟均值的变化
// 在每次轮询都耗费 WidgetKit 刷新预算。接口和磁盘始终保留最新值。
internal sealed class WidgetReloadPolicy
{
    private WidgetUsageSnapshot? _usage;
    private DateTimeOffset _usageReloadAt;
    private WidgetChatGptQuotaSnapshot? _quota;
    private bool _quotaLoaded;

    public bool ShouldReload(WidgetUsageSnapshot snapshot, WidgetKind kind, bool force, DateTimeOffset now)
    {
        if (kind == WidgetKind.Quota)
        {
            var quota = snapshot.ChatGptQuota;
            var content = quota is null ? null : quota with { UpdatedAtUnixSeconds = 0 };
            if (!force && _quotaLoaded && _quota == content) return false;
            _quota = content;
            _quotaLoaded = true;
            return true;
        }

        if (!force && _usage is { } last && last.HasError == snapshot.HasError
            && last.IsConfigured == snapshot.IsConfigured && last.RangeLabel == snapshot.RangeLabel
            && last.IsFiltered == snapshot.IsFiltered && _usageReloadAt.LocalDateTime.Date == now.LocalDateTime.Date)
        {
            if (now - _usageReloadAt < TimeSpan.FromMinutes(1)) return false;
            if (last.RequestCount == snapshot.RequestCount && last.TotalTokens == snapshot.TotalTokens
                && last.InputTokens == snapshot.InputTokens && last.CostUsd == snapshot.CostUsd
                && last.UnpricedRequests == snapshot.UnpricedRequests && last.TopModels.SequenceEqual(snapshot.TopModels)
                && (last.TrendTokens ?? []).SequenceEqual(snapshot.TrendTokens ?? [])) return false;
        }

        _usage = snapshot;
        _usageReloadAt = now;
        return true;
    }
}

internal sealed record WidgetModelUsage(
    string Model,
    long Tokens,
    long Requests,
    double Share,
    double CostUsd,
    long UnpricedRequests);

internal sealed record WidgetChatGptWindow(
    double? UsedPercent,
    long? WindowSeconds,
    long? ResetAtUnixSeconds);

internal sealed record WidgetChatGptQuotaSnapshot(
    string Message,
    string? PlanName,
    WidgetChatGptWindow? PrimaryWindow,
    WidgetChatGptWindow? SecondaryWindow,
    long UpdatedAtUnixSeconds);

internal sealed record WidgetUsageSnapshot(
    long TotalTokens,
    long RequestCount,
    double AverageRpm,
    double AverageTpm,
    long UpdatedAtUnixSeconds,
    bool IsConfigured,
    bool HasError,
    IReadOnlyList<WidgetModelUsage> TopModels,
    double CostUsd,
    string RangeLabel,
    [property: System.Text.Json.Serialization.JsonPropertyName("chatgptQuota")]
    WidgetChatGptQuotaSnapshot? ChatGptQuota,
    IReadOnlyList<double>? TrendTokens,
    long InputTokens,
    long OutputTokens,
    long UnpricedRequests,
    bool IsFiltered);
