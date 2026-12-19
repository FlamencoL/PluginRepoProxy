using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace PluginRepoProxy;

public enum ExitMode
{
    /// <summary>Bundled relay on 127.0.0.1, which connects out through this PC's own exit.</summary>
    BuiltInRelay,

    /// <summary>A proxy the user runs themselves (local, LAN or remote).</summary>
    CustomProxy,
}

// Saved as numbers in the config file: do not reorder.
public enum RelayLaunchMode
{
    /// <summary>
    /// Started via WMI, so the game is not its parent process. For accelerators that also capture
    /// the game's child processes.
    /// </summary>
    ViaSystem,

    /// <summary>
    /// Started directly by the plugin, as a child of the game process. Default: faster, and less
    /// likely to be flagged by security software. Works with accelerators that only capture the
    /// game process itself (verified with 迅游).
    /// </summary>
    Direct,
}

// Saved as numbers in the config file: do not reorder.
public enum RouteMode
{
    /// <summary>Only the built-in GitHub domains plus ExtraHosts go through the proxy.</summary>
    Whitelist,

    /// <summary>Everything goes through the proxy except ExcludedHosts.</summary>
    All,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 2;

    /// <summary>Master switch. When off, Dalamud's original HttpClients are restored.</summary>
    public bool Enabled { get; set; } = true;

    public ExitMode Exit { get; set; } = ExitMode.BuiltInRelay;

    /// <summary>Port the built-in relay listens on (127.0.0.1 only).</summary>
    public int RelayPort { get; set; } = 47891;

    public RelayLaunchMode RelayLaunch { get; set; } = RelayLaunchMode.Direct;

    /// <summary>Custom proxy: http://host:port, socks5://host:port. user:pass@ is supported.</summary>
    public string ProxyUrl { get; set; } = "http://127.0.0.1:7890";

    /// <summary>
    /// Time allowed to establish a connection through the proxy (TCP + tunnel + TLS) before
    /// falling back to the original path.
    /// </summary>
    public int ProxyConnectTimeoutSeconds { get; set; } = 8;

    /// <summary>If the proxy leg fails at the transport level, retry once on the original path.</summary>
    public bool FallbackToDirect { get; set; } = true;

    /// <summary>Extra domain suffixes to route through the proxy, in addition to the built-in GitHub list.</summary>
    public List<string> ExtraHosts { get; set; } = new();

    /// <summary>Which requests go through the proxy. IP, loopback and LAN hosts never do.</summary>
    public RouteMode Route { get; set; } = RouteMode.Whitelist;

    /// <summary>Domain suffixes that stay on the original path in <see cref="RouteMode.All"/>.</summary>
    public List<string> ExcludedHosts { get; set; } = new();

    /// <summary>
    /// Also route other plugins' requests that match the rules through our exit, by becoming the
    /// process-wide default proxy. Off by default: it affects every plugin.
    /// </summary>
    public bool ProxyOtherPlugins { get; set; }

    /// <summary>Replace main repo plugin descriptions with machine translations.</summary>
    public bool TranslateDescriptions { get; set; } = true;

    /// <summary>The proxy URL actually used by the routing handler.</summary>
    public string EffectiveProxyUrl =>
        Exit == ExitMode.BuiltInRelay ? $"http://127.0.0.1:{RelayPort}" : ProxyUrl;
}
