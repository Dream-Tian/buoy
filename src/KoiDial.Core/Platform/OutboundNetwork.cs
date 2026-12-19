using System.Net;

namespace KoiDial.Platform;

/// <summary>
/// KoiDial 自己发出的 HTTP 请求（ChatGPT 配额、更新检查）使用的网络设置。
/// 没有配置本地代理时沿用系统代理；配置后只影响 KoiDial 进程，不会修改系统代理。
/// 只支持 HTTP 代理（Clash / Mihomo 等的混合端口同时接受 HTTP 代理）。
/// </summary>
public static class OutboundNetwork
{
    public const string OfficialChatGptBaseUrl = "https://chatgpt.com";
    public const string UsagePath = "/backend-api/wham/usage";

    /// <summary>把用户输入的代理地址（主机:端口 或 http://主机:端口）规范成带 scheme 的地址。</summary>
    public static bool TryNormalizeProxy(string? input, out string proxy, out string error)
    {
        proxy = string.Empty;
        error = string.Empty;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return true;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
        {
            error = "代理地址格式不对，请填写 主机:端口，例如 127.0.0.1:7890。";
            return false;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            error = "本地代理只支持 HTTP 代理地址（例如 http://127.0.0.1:7890）。";
            return false;
        }

        if (uri.Port is <= 0 or > 65535)
        {
            error = "代理地址的端口不正确，请填写 主机:端口，例如 127.0.0.1:7890。";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "暂不支持带用户名密码的代理地址，请填写本机代理（例如 127.0.0.1:7890）。";
            return false;
        }

        proxy = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    /// <summary>
    /// 把 ChatGPT 接口地址规范成源站：留空表示官方地址；用户可能从 Codex 配置里
    /// 直接粘贴带 /backend-api/codex 的地址，这里只保留 scheme + host。
    /// </summary>
    public static bool TryNormalizeChatGptBaseUrl(string? input, out string baseUrl, out string error)
    {
        baseUrl = string.Empty;
        error = string.Empty;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return true;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Host.Length == 0
            || uri.Scheme is not ("http" or "https"))
        {
            error = "配额接口地址格式不对，请填写完整网址，例如 https://xxxx.fast1.fly。";
            return false;
        }

        baseUrl = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    public static string BuildUsageUrl(string? chatGptBaseUrl)
    {
        var root = string.IsNullOrWhiteSpace(chatGptBaseUrl)
            ? OfficialChatGptBaseUrl
            : chatGptBaseUrl.Trim().TrimEnd('/');
        return root + UsagePath;
    }

    /// <summary>
    /// 创建 HttpClient。proxyAddress 为空时与原来一样使用 HttpClient.DefaultProxy
    /// （macOS 读系统代理）；配置了本地代理时强制走这个 HTTP 代理。
    /// </summary>
    public static HttpClient CreateClient(string? proxyAddress, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(proxyAddress))
        {
            return new HttpClient { Timeout = timeout };
        }

        if (!TryNormalizeProxy(proxyAddress, out var normalized, out _))
        {
            // 设置文件被手改成非法地址时退回系统代理，别让配额读取崩掉。
            return new HttpClient { Timeout = timeout };
        }

        var handler = new HttpClientHandler
        {
            Proxy = new WebProxy(new Uri(normalized, UriKind.Absolute)),
            UseProxy = true
        };
        return new HttpClient(handler) { Timeout = timeout };
    }
}
