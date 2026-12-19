using System.Net;
using System.Text;
using System.Text.Json;
using KoiDial.Live;
using KoiDial.Platform;

namespace KoiDial.Core.Tests;

public sealed class ChatGptQuotaClientTests
{
    // 这些测试只操作临时文件，所有 HTTP 请求由进程内的处理器响应。
    private const string Login = """
        {"tokens":{"access_token":"old","refresh_token":"refresh","account_id":"account-a"},"other":42}
        """;
    private const string NewLogin = """
        {"tokens":{"access_token":"new","refresh_token":"new-refresh","account_id":"account-b"}}
        """;
    private const string Usage = """
        {"plan_type":"plus","rate_limit":{"primary_window":{"used_percent":23,"limit_window_seconds":18000,"reset_at":1800000000}}}
        """;

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public void Codex_home_and_authentication_follow_the_same_override_without_cross_directory_fallback()
    {
        using var home = new LiveTestHome();
        string? Env(string name) => name == "CODEX_HOME" ? home.CodexHome : null;
        var locations = new LiveSourceLocations(home.Root, environment: Env);
        var custom = LiveSourceLocations.ResolveCodexHome(home.Root, environment: Env);
        Assert.Equal(Path.Combine(custom, "sessions"), locations.Directories[LiveSources.Codex][0]);
        Assert.Equal(Path.Combine(custom, "session_index.jsonl"), locations.CodexSessionIndex);
        Assert.Equal(home.CodexHome, custom);

        var fallback = LiveSourceLocations.ResolveCodexHome(home.Root, environment: _ => " ");
        Assert.Equal(Path.Combine(home.Root, ".codex"), fallback);
        Directory.CreateDirectory(fallback);
        File.WriteAllText(Path.Combine(fallback, "auth.json"), Login);
        var auth = Path.Combine(custom, "auth.json");
        Assert.Null(ChatGptQuotaClient.ReadAuthTokens(auth));
        File.WriteAllText(auth, NewLogin);
        Assert.Equal("account-b", ChatGptQuotaClient.ReadAuthTokens(auth)?.AccountId);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("""{"tokens":[]}""")]
    [InlineData("""{"tokens":{"access_token":123}}""")]
    [InlineData("""{"OPENAI_API_KEY":"example"}""")]
    public async Task Malformed_or_api_key_only_login_does_not_start_any_request(string content)
    {
        using var home = new LiveTestHome();
        var path = Path.Combine(home.CodexHome, "auth.json");
        File.WriteAllText(path, content);
        var client = new ChatGptQuotaClient(path, _ => throw new InvalidOperationException("unexpected request"));
        Assert.False((await client.ReadAsync()).LoggedIn);
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void Account_id_fallback_accepts_base64url_and_ignores_non_object_payloads()
    {
        var bytes = Encoding.UTF8.GetBytes("""{"https://api.openai.com/auth":{"chatgpt_account_id":"id"},"a":"~~~???"}""");
        var encoded = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Contains('-', encoded);
        Assert.Contains('_', encoded);
        Assert.Equal("id", ChatGptQuotaClient.AccountIdFromJwt($"example.{encoded}.example"));
        Assert.Null(ChatGptQuotaClient.AccountIdFromJwt("example.W10.example"));
    }

    [Fact]
    public async Task Legacy_or_changed_quota_hosts_are_blocked_before_any_request()
    {
        using var home = new LiveTestHome();
        var path = Path.Combine(home.CodexHome, "auth.json");
        File.WriteAllText(path, Login);
        var client = new ChatGptQuotaClient(path, _ => throw new InvalidOperationException("unexpected request"));
        Assert.False((await client.ReadAsync("http://example.invalid", null)).LoggedIn);
        Assert.False((await client.ReadAsync("https://example.invalid", null)).LoggedIn);
        Assert.False((await client.ReadAsync("https://other.invalid", null, approvedOrigin: "https://example.invalid")).LoggedIn);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_login_change_during_usage_discards_the_response_and_skips_refresh(HttpStatusCode status)
    {
        using var home = new LiveTestHome();
        var path = Path.Combine(home.CodexHome, "auth.json");
        File.WriteAllText(path, Login);
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            File.WriteAllText(path, NewLogin);
            return status == HttpStatusCode.OK ? Json(Usage) : new HttpResponseMessage(status);
        }));
        var client = new ChatGptQuotaClient(path, _ => http);
        var result = await client.ReadAsync();
        Assert.False(result.LoggedIn);
        Assert.Null(result.AccountKey);
        Assert.Null(result.Primary);
        Assert.Equal(NewLogin, File.ReadAllText(path));
    }

    [Fact]
    public async Task Changing_network_settings_cancels_queued_queries_and_skips_the_retry_after_a_token_rotation()
    {
        using var home = new LiveTestHome();
        var path = Path.Combine(home.CodexHome, "auth.json");
        File.WriteAllText(path, Login);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        Task<ChatGptQuotaSnapshot>? queued = null;
        ChatGptQuotaClient client = null!;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            if (calls == 1)
            {
                queued = client.ReadAsync(cancellation.Token);
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
            Assert.Equal("auth.openai.com", request.RequestUri!.Host);
            cancellation.Cancel();
            return Json("""{"access_token":"updated","refresh_token":"rotated"}""");
        }));
        client = new ChatGptQuotaClient(path, _ => http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(cancellation.Token));
        Assert.NotNull(queued);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(2, calls);
        Assert.Equal("rotated", ChatGptQuotaClient.ReadAuthTokens(path)?.RefreshToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_preserves_unrelated_fields_and_never_overwrites_a_changed_login(bool changeLogin)
    {
        using var home = new LiveTestHome();
        var path = Path.Combine(home.CodexHome, "auth.json");
        File.WriteAllText(path, Login);
        const string custom = "https://example.invalid";
        var calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            if (calls == 2)
            {
                Assert.Equal("https://auth.openai.com/oauth/token", request.RequestUri!.AbsoluteUri);
                Assert.Null(request.Headers.Authorization);
                if (changeLogin) File.WriteAllText(path, NewLogin);
                return Json("""{"access_token":"updated","refresh_token":"rotated"}""");
            }
            Assert.Equal(custom + OutboundNetwork.UsagePath, request.RequestUri!.AbsoluteUri);
            Assert.Equal("account-a", Assert.Single(request.Headers.GetValues("ChatGPT-Account-Id")));
            Assert.Equal(calls == 1 ? "old" : "updated", request.Headers.Authorization?.Parameter);
            return calls == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Json(Usage);
        }));
        var client = new ChatGptQuotaClient(path, _ => http);
        var result = await client.ReadAsync(custom, null, approvedOrigin: custom);
        Assert.Empty(Directory.GetFiles(home.CodexHome, "auth.json.tmp*"));
        if (changeLogin)
        {
            Assert.Equal(2, calls);
            Assert.False(result.LoggedIn);
            Assert.Null(result.AccountKey);
            Assert.Equal(NewLogin, File.ReadAllText(path));
            return;
        }
        Assert.Equal(3, calls);
        Assert.Equal("Plus", result.PlanName);
        Assert.Equal(23d, result.Primary?.UsedPercent);
        Assert.Equal(ChatGptQuotaClient.AccountKeyFor("account-a"), result.AccountKey);
        Assert.Equal("rotated", ChatGptQuotaClient.ReadAuthTokens(path)?.RefreshToken);
        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(42, saved.RootElement.GetProperty("other").GetInt32());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }
}
