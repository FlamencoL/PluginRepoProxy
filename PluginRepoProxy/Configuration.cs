using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace PluginRepoProxy;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Master switch. When off, Dalamud's original HttpClients are restored.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Upstream proxy: http://host:port, socks5://host:port. user:pass@ is supported.</summary>
    public string ProxyUrl { get; set; } = "http://127.0.0.1:7890";

    /// <summary>If the proxy leg fails at the transport level, retry once on the original (direct) path.</summary>
    public bool FallbackToDirect { get; set; } = true;

    /// <summary>Extra domain suffixes to route through the proxy, in addition to the built-in GitHub list.</summary>
    public List<string> ExtraHosts { get; set; } = new();
}
