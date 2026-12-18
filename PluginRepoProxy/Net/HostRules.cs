using System;
using System.Collections.Generic;
using System.Linq;

namespace PluginRepoProxy.Net;

/// <summary>
/// Whitelist of domain suffixes that should go through the proxy. Everything else, including IP
/// literals, loopback and LAN hosts, is never proxied.
/// </summary>
public sealed class HostRules
{
    /// <summary>
    /// Built-in list. Suffix match: "github.com" covers github.com, api.github.com, codeload.github.com,
    /// gist.github.com; "githubusercontent.com" covers raw., objects., release-assets., avatars. ...
    /// </summary>
    public static readonly IReadOnlyList<string> BuiltIn =
    [
        "github.com",
        "githubusercontent.com",
        "github.io",
    ];

    private readonly string[] suffixes;

    public HostRules(IEnumerable<string>? extra)
    {
        suffixes = BuiltIn
            .Concat(extra ?? [])
            .Select(Normalize)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<string> Suffixes => suffixes;

    public bool Matches(Uri uri)
    {
        if (uri.HostNameType is not UriHostNameType.Dns || uri.IsLoopback)
            return false;

        var host = uri.IdnHost;
        foreach (var s in suffixes)
        {
            if (host.Equals(s, StringComparison.OrdinalIgnoreCase))
                return true;
            if (host.Length > s.Length
                && host.EndsWith(s, StringComparison.OrdinalIgnoreCase)
                && host[host.Length - s.Length - 1] == '.')
                return true;
        }

        return false;
    }

    private static string Normalize(string s)
    {
        s = s.Trim().TrimStart('*').TrimStart('.').TrimEnd('/').ToLowerInvariant();
        // Accept pasted URLs too.
        if (s.Contains("://") && Uri.TryCreate(s, UriKind.Absolute, out var u))
            s = u.Host;
        return s;
    }
}
