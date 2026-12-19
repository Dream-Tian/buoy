using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KoiDial.Live;

namespace KoiDial.Platform;

public sealed record ChatGptQuotaWindow(double? UsedPercent, long? WindowSeconds, long? ResetAtUnixSeconds);

public sealed record ChatGptQuotaSnapshot(
    string Message,
    string? PlanName,
    bool LoggedIn,
    ChatGptQuotaWindow? Primary,
    ChatGptQuotaWindow? Secondary)
{
    // 绑定发起请求时的账号，避免响应到达后用另一个账号的同步数据估算。
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AccountKey { get; init; }
}

/// <summary>
/// 通过 Codex 的官方 ChatGPT 登录读取额度：凭据在 CODEX_HOME 下的 auth.json，
/// 额度接口是 chatgpt.com/backend-api/wham/usage（5 小时窗口 + 周窗口）。
/// 自定义 NewAPI 或纯 API Key 登录拿不到这些数据。
/// </summary>
public sealed class ChatGptQuotaClient
{
    private const string TokenUrl = "https://auth.openai.com/oauth/token";
    private const string OAuthClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly string _authFilePath;
    private readonly Func<string, HttpClient> _createClient;
    private HttpClient? _httpClient;
    private string _httpProxyKey = string.Empty;

    public ChatGptQuotaClient() : this(AuthFilePath, proxy =>
        OutboundNetwork.CreateClient(proxy, TimeSpan.FromSeconds(10), allowAutoRedirect: false))
    {
    }

    internal ChatGptQuotaClient(string authFilePath, Func<string, HttpClient> createClient)
    {
        _authFilePath = authFilePath;
        _createClient = createClient;
    }

    /// <summary>
    /// 本机是否存在 Codex 的 ChatGPT 官方登录。纯 API Key 登录不算官方 ChatGPT 登录。
    /// </summary>
    public static bool HasOfficialLogin => ReadAuthTokens() is not null;

    /// <summary>
    /// 当前 Codex 官方登录的账号指纹（账号 id 的 SHA-256），用于多设备配额估算时只合并
    /// 同一个 ChatGPT 账号的数据。原始账号 id 和 token 都不进入同步快照。
    /// </summary>
    public static string? CurrentAccountKey => AccountKeyFor(ReadAuthTokens()?.AccountId);

    public static string? AccountKeyFor(string? accountId)
    {
        var normalized = (accountId ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0) return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public Task<ChatGptQuotaSnapshot> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(null, null, cancellationToken);

    /// <summary>
    /// 读取官方 ChatGPT 配额。<paramref name="chatGptBaseUrl"/> 可以换成加速站为
    /// chatgpt.com 生成的地址（留空用官方）；<paramref name="proxyAddress"/> 是设置页
    /// 的本地 HTTP 代理（留空跟随系统代理）。token 刷新仍请求 auth.openai.com，不经过加速地址。
    /// </summary>
    public async Task<ChatGptQuotaSnapshot> ReadAsync(
        string? chatGptBaseUrl,
        string? proxyAddress,
        CancellationToken cancellationToken = default,
        string? approvedOrigin = null)
    {
        if (!OutboundNetwork.TryAuthorizeQuotaHost(chatGptBaseUrl, approvedOrigin, out var origin, out var error))
            return new ChatGptQuotaSnapshot(error, null, false, null, null);

        // 手动刷新与定时刷新共用一个客户端，避免并发使用同一份 refresh token。
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 等待期间若取消与信号量释放同时发生，WaitAsync 仍可能成功取得锁。
            cancellationToken.ThrowIfCancellationRequested();
            return await ReadLockedAsync(origin, proxyAddress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<ChatGptQuotaSnapshot> ReadLockedAsync(
        string chatGptBaseUrl, string? proxyAddress, CancellationToken cancellationToken)
    {
        if (ReadAuthTokens(_authFilePath) is not { } credentials)
        {
            return new ChatGptQuotaSnapshot("未找到官方登录。请在 Codex 里用 ChatGPT 账号登录（codex login）。", null, false, null, null);
        }

        var (accessToken, accountId, refreshToken) = credentials;
        var accountKey = AccountKeyFor(accountId);
        cancellationToken.ThrowIfCancellationRequested();
        var usage = await TryUsageAsync(accessToken, accountId, chatGptBaseUrl, proxyAddress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadAuthTokens(_authFilePath) != credentials) return LoginChanged();
        if (usage is { Snapshot: not null })
        {
            return usage.Snapshot with { AccountKey = accountKey };
        }

        if (usage is not { AuthRejected: true } || refreshToken is null)
        {
            return new ChatGptQuotaSnapshot(
                usage is { AuthRejected: true } ? "登录已过期，请在 Codex 里重新登录 ChatGPT 账号。" : "ChatGPT 额度接口暂时不可用",
                null, false, null, null);
        }

        // 刷新令牌可能被服务端轮换。已发往官方的刷新请求完成后先安全写回，再决定是否继续查询。
        var refreshed = await TryRefreshAsync(refreshToken, proxyAddress, CancellationToken.None);
        if (refreshed is null)
        {
            return new ChatGptQuotaSnapshot("登录已过期，请在 Codex 里重新登录 ChatGPT 账号。", null, false, null, null);
        }

        if (!PersistTokens(_authFilePath, credentials, refreshed.Value))
            return ReadAuthTokens(_authFilePath) != credentials ? LoginChanged()
                : new ChatGptQuotaSnapshot("无法保存登录更新，请在 Codex 中检查登录。", null, false, null, null);

        cancellationToken.ThrowIfCancellationRequested();
        usage = await TryUsageAsync(refreshed.Value.accessToken, accountId, chatGptBaseUrl, proxyAddress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadAuthTokens(_authFilePath) is not { } current || current.AccountId != accountId
            || current.AccessToken != refreshed.Value.accessToken) return LoginChanged();
        return usage is { Snapshot: not null } ? usage.Snapshot with { AccountKey = accountKey }
            : new ChatGptQuotaSnapshot("ChatGPT 额度接口没有返回可用数据", null, true, null, null) { AccountKey = accountKey };
    }

    private static ChatGptQuotaSnapshot LoginChanged() =>
        new("Codex 登录已变更，请刷新配额。", null, false, null, null);

    private async Task<(ChatGptQuotaSnapshot? Snapshot, bool AuthRejected)> TryUsageAsync(
        string accessToken,
        string? accountId,
        string? chatGptBaseUrl,
        string? proxyAddress,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, OutboundNetwork.BuildUsageUrl(chatGptBaseUrl));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);
            }

            using var response = await HttpClientFor(proxyAddress).SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return (null, true);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return (Parse(document.RootElement), false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or TaskCanceledException or FormatException)
        {
            return (null, false);
        }
    }

    private async Task<(string accessToken, string? refreshToken, string? idToken)?> TryRefreshAsync(
        string refreshToken,
        string? proxyAddress,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = OAuthClientId,
                    ["refresh_token"] = refreshToken
                })
            };
            using var response = await HttpClientFor(proxyAddress).SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var access = Text(document.RootElement, "access_token");
            if (access is null)
            {
                return null;
            }

            return (access, Text(document.RootElement, "refresh_token") ?? refreshToken, Text(document.RootElement, "id_token"));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// 代理设置变化后重建客户端。HttpClient 在构造时固定了代理，不能直接改。
    /// </summary>
    private HttpClient HttpClientFor(string? proxyAddress)
    {
        var key = proxyAddress?.Trim() ?? string.Empty;
        if (_httpClient is null || !string.Equals(_httpProxyKey, key, StringComparison.Ordinal))
        {
            _httpClient?.Dispose();
            _httpClient = _createClient(key);
            _httpProxyKey = key;
        }
        return _httpClient;
    }

    /// <summary>
    /// 刷新成功后把新 token 写回 auth.json，保持 Codex 自己的文件可用（老 refresh token 可能被轮换作废）。
    /// </summary>
    private static bool PersistTokens(string path,
        (string AccessToken, string? AccountId, string? RefreshToken) expected,
        (string accessToken, string? refreshToken, string? idToken) refreshed)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var original = File.ReadAllText(path);
            if (ParseAuthTokens(original) != expected
                || JsonNode.Parse(original) is not JsonObject node || node["tokens"] is not JsonObject tokens)
                return false;

            tokens["access_token"] = refreshed.accessToken;
            if (refreshed.refreshToken is not null) tokens["refresh_token"] = refreshed.refreshToken;
            if (refreshed.idToken is not null) tokens["id_token"] = refreshed.idToken;
            node["last_refresh"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(output, node);
                output.Flush(flushToDisk: true);
            }

            // 等待网络或落盘期间，Codex 可能刚切换账号或更新了自己的凭据。
            if (File.ReadAllText(path) != original) return false;
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static (string AccessToken, string? AccountId, string? RefreshToken)? ReadAuthTokens(string? path = null)
    {
        try
        {
            path ??= AuthFilePath;
            return File.Exists(path) ? ParseAuthTokens(File.ReadAllText(path)) : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            return null;
        }
    }

    private static (string AccessToken, string? AccountId, string? RefreshToken)? ParseAuthTokens(string json)
    {
        using var document = JsonDocument.Parse(json);
        // 仅 API Key、写到一半的文件和非对象根节点都不属于可用的官方登录。
        if (Property(document.RootElement, "tokens") is not { ValueKind: JsonValueKind.Object } tokens
            || Property(tokens, "access_token") is not { ValueKind: JsonValueKind.String } token
            || string.IsNullOrWhiteSpace(token.GetString())) return null;
        var accountId = Text(tokens, "account_id") ?? AccountIdFromJwt(Text(tokens, "id_token"));
        return (token.GetString()!, accountId, Text(tokens, "refresh_token"));
    }

    /// <summary>
    /// account_id 缺失时从 id_token 的 https://api.openai.com/auth 声明里取。
    /// </summary>
    internal static string? AccountIdFromJwt(string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            return null;
        }

        var parts = idToken.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            var payload = Convert.FromBase64String(encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '='));
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(payload));
            if (Property(document.RootElement, "https://api.openai.com/auth") is { ValueKind: JsonValueKind.Object } claim)
            {
                return Text(claim, "chatgpt_account_id");
            }
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }

        return null;
    }

    internal static ChatGptQuotaSnapshot Parse(JsonElement root)
    {
        var plan = Text(root, "plan_type");
        var planName = plan is null ? null : plan switch
        {
            "plus" => "Plus",
            "pro" => "Pro",
            "free" => "Free",
            "team" => "Team",
            "enterprise" => "Enterprise",
            _ => plan
        };
        if (Property(root, "rate_limit") is not { } rateLimit)
        {
            return new ChatGptQuotaSnapshot("ChatGPT 返回未包含额度信息", planName, true, null, null);
        }

        var primary = Window(Property(rateLimit, "primary_window"));
        var secondary = Window(Property(rateLimit, "secondary_window"));
        if (primary is null && secondary is null)
        {
            return new ChatGptQuotaSnapshot("ChatGPT 返回未包含额度窗口", planName, true, null, null);
        }

        return new ChatGptQuotaSnapshot("配额已读取", planName, true, primary, secondary);
    }

    private static ChatGptQuotaWindow? Window(JsonElement? parent)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } window)
        {
            return null;
        }

        var used = Decimal(window, "used_percent");
        double? usedPercent = used is null ? null : (double)Math.Clamp(used.Value, 0m, 100m);
        return new ChatGptQuotaWindow(
            usedPercent,
            Long(window, "limit_window_seconds"),
            Long(window, "reset_at"));
    }

    private static string AuthFilePath => Path.Combine(LiveSourceLocations.ResolveCodexHome(), "auth.json");

    private static JsonElement? Property(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var property) ? property : null;

    private static string? Text(JsonElement parent, string name)
    {
        if (Property(parent, name) is not { } property)
        {
            return null;
        }

        var text = property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static decimal? Decimal(JsonElement parent, string name)
    {
        var text = Text(parent, name);
        return text is not null && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static long? Long(JsonElement parent, string name)
    {
        var text = Text(parent, name);
        return text is not null && long.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }
}
