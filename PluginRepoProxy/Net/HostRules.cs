using System;
using System.Collections.Generic;
using System.Linq;

namespace PluginRepoProxy.Net;

/// <summary>
/// Decides which destinations go through the proxy.
///  - Whitelist: only the built-in suffixes plus the user's extra ones.
///  - All: every destination except the user's excluded suffixes.
/// In both modes IP literals, loopback and LAN host names are never proxied.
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

    // Names that only resolve on the local network.
    private static readonly string[] LocalSuffixes = ["local", "lan", "home", "internal", "home.arpa", "localdomain"];

    private readonly RouteMode mode;
    private readonly string[] included;
    private readonly string[] excluded;

    public HostRules(RouteMode mode, IEnumerable<string>? extra, IEnumerable<string>? excluded)
    {
        this.mode = mode;
        included = Clean(BuiltIn.Concat(extra ?? []));
        this.excluded = Clean(excluded ?? []);
    }

    /// <summary>Whitelist of exactly these hosts (plus the built-in ones); used by the probe.</summary>
    public HostRules(IEnumerable<string> hosts) : this(RouteMode.Whitelist, hosts, null)
    {
    }

    public RouteMode Mode => mode;

    public IReadOnlyList<string> Suffixes => included;

    public IReadOnlyList<string> Excluded => excluded;

    public bool Matches(Uri uri)
    {
        if (uri.HostNameType is not UriHostNameType.Dns || uri.IsLoopback)
            return false;

        var host = uri.IdnHost.TrimEnd('.');
        if (IsLocalName(host))
            return false;

        return mode == RouteMode.All
            ? !MatchesAny(host, excluded)
            : MatchesAny(host, included);
    }

    private static bool IsLocalName(string host) =>
        !host.Contains('.') || LocalSuffixes.Any(s => SuffixMatch(host, s));

    private static bool MatchesAny(string host, string[] suffixes)
    {
        foreach (var s in suffixes)
        {
            if (SuffixMatch(host, s))
                return true;
        }

        return false;
    }

    private static bool SuffixMatch(string host, string suffix) =>
        host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
        (host.Length > suffix.Length
         && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
         && host[host.Length - suffix.Length - 1] == '.');

    private static string[] Clean(IEnumerable<string> list) =>
        list.Select(Normalize)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string Normalize(string s)
    {
        s = s.Trim().TrimStart('*').TrimStart('.').TrimEnd('/').ToLowerInvariant();
        // Accept pasted URLs too.
        if (s.Contains("://") && Uri.TryCreate(s, UriKind.Absolute, out var u))
            s = u.Host;
        return s;
    }
}
