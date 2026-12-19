using System.Net;
using System.Net.Sockets;
using System.Text;
using KoiDial.Live;
using KoiDial.Platform;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

public sealed class OutboundNetworkTests
{
    [Theory]
    [InlineData("127.0.0.1:7890", "http://127.0.0.1:7890")]
    [InlineData(" http://127.0.0.1:7890/ ", "http://127.0.0.1:7890")]
    [InlineData("localhost:7890", "http://localhost:7890")]
    [InlineData("", "")]
    public void Proxy_address_is_normalized_to_an_http_url(string input, string expected)
    {
        Assert.True(OutboundNetwork.TryNormalizeProxy(input, out var proxy, out var error), error);
        Assert.Equal(expected, proxy);
    }

    [Theory]
    [InlineData("socks5://127.0.0.1:7891")]
    [InlineData("http://user:pass@127.0.0.1:7890")]
    [InlineData("127.0.0.1:0")]
    [InlineData("http://")]
    public void Unsupported_proxy_addresses_are_rejected(string input)
    {
        Assert.False(OutboundNetwork.TryNormalizeProxy(input, out _, out var error));
        Assert.NotEqual(string.Empty, error);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("https://s8kx24.fast1.fly", "https://s8kx24.fast1.fly")]
    [InlineData("https://s8kx24.fast1.fly/", "https://s8kx24.fast1.fly")]
    [InlineData("https://s8kx24.fast1.fly/backend-api/codex", "https://s8kx24.fast1.fly")]
    [InlineData("s8kx24.fast1.fly", "https://s8kx24.fast1.fly")]
    public void ChatGpt_base_url_keeps_only_the_origin(string input, string expected)
    {
        Assert.True(OutboundNetwork.TryNormalizeChatGptBaseUrl(input, out var value, out var error), error);
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("ftp://s8kx24.fast1.fly")]
    [InlineData("http://example.invalid")]
    [InlineData("https://example.invalid:0")]
    [InlineData("https://name:password@example.invalid")]
    [InlineData("http://")]
    public void Unsupported_chatgpt_base_urls_are_rejected(string input)
    {
        Assert.False(OutboundNetwork.TryNormalizeChatGptBaseUrl(input, out _, out var error));
        Assert.NotEqual(string.Empty, error);
        Assert.Throws<ArgumentException>(() => OutboundNetwork.BuildUsageUrl(input));
    }

    [Fact]
    public void Approval_is_bound_to_the_exact_normalized_origin()
    {
        const string trusted = "https://example.invalid";
        Assert.True(OutboundNetwork.TryAuthorizeQuotaHost("https://CHATGPT.COM:443", null, out _, out _));
        Assert.True(OutboundNetwork.TryAuthorizeQuotaHost("EXAMPLE.invalid/backend-api", trusted, out var origin, out _));
        Assert.Equal(trusted, origin);
        Assert.False(OutboundNetwork.TryAuthorizeQuotaHost(trusted, null, out _, out _));
        Assert.False(OutboundNetwork.TryAuthorizeQuotaHost(trusted + ":8443", trusted, out _, out _));
        Assert.False(OutboundNetwork.TryAuthorizeQuotaHost("https://chatgpt.com.example.invalid", trusted, out _, out _));
    }

    [Fact]
    public void Usage_url_uses_official_host_unless_overridden()
    {
        Assert.Equal("https://chatgpt.com/backend-api/wham/usage", OutboundNetwork.BuildUsageUrl(null));
        Assert.Equal("https://chatgpt.com/backend-api/wham/usage", OutboundNetwork.BuildUsageUrl("  "));
        Assert.Equal("https://s8kx24.fast1.fly/backend-api/wham/usage",
            OutboundNetwork.BuildUsageUrl("https://s8kx24.fast1.fly/"));
    }

    [Fact]
    public void Proxy_address_is_only_used_when_enabled()
    {
        var defaults = new CrossAppSettings();
        Assert.False(defaults.LocalProxyEnabled);
        Assert.Equal(string.Empty, defaults.EffectiveProxyAddress);

        var enabled = defaults with { LocalProxyEnabled = true, LocalProxyAddress = " http://127.0.0.1:7890 " };
        Assert.Equal("http://127.0.0.1:7890", enabled.EffectiveProxyAddress);
        Assert.Equal(string.Empty, (enabled with { LocalProxyEnabled = false }).EffectiveProxyAddress);
    }

    [Fact]
    public void Network_settings_round_trip_through_the_settings_file()
    {
        using var home = new LiveTestHome();
        var store = new CrossSettingsStore(home.Root, new LiveSourceDetector(home.Root, "", [], _ => null));
        var initial = store.Load();
        Assert.Equal(string.Empty, initial.ChatGptBaseUrl);
        Assert.True(initial.ChatGptQuotaEnabled);
        Assert.Empty(initial.ApprovedChatGptOrigin);

        store.Save(initial with
        {
            LocalProxyEnabled = true,
            LocalProxyAddress = " 127.0.0.1:7890 ",
            ChatGptBaseUrl = " https://s8kx24.fast1.fly "
        });
        var saved = store.Load();
        Assert.True(saved.LocalProxyEnabled);
        Assert.Equal("127.0.0.1:7890", saved.LocalProxyAddress);
        Assert.Equal("127.0.0.1:7890", saved.EffectiveProxyAddress);
        Assert.Equal("https://s8kx24.fast1.fly", saved.ChatGptBaseUrl);

        Assert.Empty(saved.ApprovedChatGptOrigin);
        store.Save(saved with
        {
            LocalProxyEnabled = false, ChatGptQuotaEnabled = false, ApprovedChatGptOrigin = saved.ChatGptBaseUrl
        });
        Assert.Equal(string.Empty, store.Load().EffectiveProxyAddress);
        Assert.Equal("https://s8kx24.fast1.fly", store.Load().ChatGptBaseUrl);
        Assert.Equal(saved.ChatGptBaseUrl, store.Load().ApprovedChatGptOrigin);
        Assert.False(store.Load().ChatGptQuotaEnabled);
    }

    [Fact]
    public async Task Configured_proxy_carries_the_http_request()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = listener.AcceptTcpClientAsync();
        using var client = OutboundNetwork.CreateClient($"127.0.0.1:{port}", TimeSpan.FromSeconds(10));

        var pending = client.GetStringAsync("http://koidial.invalid/hello?x=1");
        using var connection = await accepted.WaitAsync(TimeSpan.FromSeconds(10));
        var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        var requestLine = await reader.ReadLineAsync();
        Assert.Equal("GET http://koidial.invalid/hello?x=1 HTTP/1.1", requestLine);
        while (await reader.ReadLineAsync() is { Length: > 0 })
        {
        }

        const string body = "proxied";
        var response = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        await stream.WriteAsync(response);
        Assert.Equal(body, await pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
