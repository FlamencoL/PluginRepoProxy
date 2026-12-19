using System;
using System.Net;

namespace PluginRepoProxy.Net;

/// <summary>
/// Per-destination proxy decision. SocketsHttpHandler asks this for every hop, including redirect
/// targets, so a github.com -> release-assets.githubusercontent.com redirect stays on the proxy and
/// a redirect to a non-GitHub host goes direct.
/// </summary>
public sealed class RuleProxy : IWebProxy
{
    private readonly HostRules rules;
    private readonly bool webPortsOnly;

    /// <param name="webPortsOnly">
    /// The built-in relay only tunnels to ports 443 and 80; other ports stay on the original path
    /// instead of being refused by the relay.
    /// </param>
    public RuleProxy(Uri proxyUri, HostRules rules, bool webPortsOnly = false)
    {
        ProxyUri = proxyUri;
        this.rules = rules;
        this.webPortsOnly = webPortsOnly;

        if (!string.IsNullOrEmpty(proxyUri.UserInfo))
        {
            var parts = proxyUri.UserInfo.Split(':', 2);
            Credentials = new NetworkCredential(
                Uri.UnescapeDataString(parts[0]),
                parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty);
        }
    }

    public Uri ProxyUri { get; }

    public ICredentials? Credentials { get; set; }

    public bool ShouldProxy(Uri destination) =>
        (!webPortsOnly || destination.Port is 443 or 80) && rules.Matches(destination);

    public Uri? GetProxy(Uri destination) => ShouldProxy(destination) ? ProxyUri : null;

    public bool IsBypassed(Uri host) => !ShouldProxy(host);

    /// <summary>Parses and validates a user-entered proxy URL.</summary>
    public static bool TryParse(string? text, out Uri uri, out string error)
    {
        uri = null!;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "代理地址为空";
            return false;
        }

        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed))
        {
            error = "代理地址格式不对，例：http://127.0.0.1:7890";
            return false;
        }

        if (parsed.Scheme is not ("http" or "socks5" or "socks4" or "socks4a"))
        {
            error = $"不支持的协议 {parsed.Scheme}，可用：http / socks5 / socks4";
            return false;
        }

        uri = parsed;
        return true;
    }
}
