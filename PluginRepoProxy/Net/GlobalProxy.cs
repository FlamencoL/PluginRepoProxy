using System;
using System.Net;
using System.Net.Http;

// WebRequest is obsolete, but old plugins using WebClient/HttpWebRequest still read its default proxy.
#pragma warning disable SYSLIB0014

namespace PluginRepoProxy.Net;

/// <summary>
/// Optional, off by default: becomes the process-wide default proxy (HttpClient.DefaultProxy and
/// WebRequest.DefaultWebProxy), so other plugins' requests that match the current rules (whitelist or all-except-excluded) also leave through
/// our exit. Everything else is handed to whatever default proxy was there before (normally the
/// Windows system proxy), so non-whitelisted traffic behaves exactly as without this plugin.
///
/// Handlers capture the default proxy object on their first request and keep it, so this object
/// must stay safe after we are switched off or unloaded: when inactive it only delegates to the
/// previous proxy. That also covers the relay being down: no request is sent to a dead exit.
/// Not covered: plugins that set their own proxy or UseProxy=false, raw sockets, WebSockets that
/// do not use the default proxy, embedded browsers, and handlers that already sent a request
/// before this was installed.
/// </summary>
public sealed class GlobalProxy : IWebProxy
{
    private readonly IWebProxy? previousHttp;
    private readonly IWebProxy? previousWebRequest;
    private volatile RoutingHandler? routing;
    private volatile RequestLog? log;
    private volatile bool active;

    public GlobalProxy(RoutingHandler routing, RequestLog log)
    {
        this.routing = routing;
        this.log = log;
        previousHttp = HttpClient.DefaultProxy;
        previousWebRequest = WebRequest.DefaultWebProxy;
    }

    public bool Installed { get; private set; }

    /// <summary>True while matching requests are actually being sent to our exit.</summary>
    public bool Active => Installed && active;

    /// <summary>False if something else replaced the default proxy after we installed ourselves.</summary>
    public bool IsCurrentDefault => ReferenceEquals(HttpClient.DefaultProxy, this);

    public ICredentials? Credentials
    {
        get => routing?.CurrentProxy?.Credentials ?? previousHttp?.Credentials;
        set { }
    }

    /// <summary>Installs or removes us as the default proxy and sets whether our exit is usable.</summary>
    public void Update(bool enabled, bool exitReady)
    {
        if (enabled && !Installed)
        {
            HttpClient.DefaultProxy = this;
            WebRequest.DefaultWebProxy = this;
            Installed = true;
        }
        else if (!enabled && Installed)
        {
            Uninstall();
        }

        active = enabled && exitReady;
    }

    /// <summary>Restores the previous defaults (only where we are still the default).</summary>
    public void Uninstall()
    {
        active = false;
        if (!Installed)
            return;

        if (ReferenceEquals(HttpClient.DefaultProxy, this))
            HttpClient.DefaultProxy = previousHttp ?? new WebProxy();
        if (ReferenceEquals(WebRequest.DefaultWebProxy, this))
            WebRequest.DefaultWebProxy = previousWebRequest;
        Installed = false;
    }

    /// <summary>On plugin unload: keep delegating to the previous proxy forever, drop our references.</summary>
    public void Detach()
    {
        Uninstall();
        routing = null;
        log = null;
    }

    public Uri? GetProxy(Uri destination)
    {
        if (Ours(destination) is { } proxy)
            return proxy.ProxyUri;
        return previousHttp?.GetProxy(destination);
    }

    // SocketsHttpHandler asks IsBypassed once per request (then GetProxy if not bypassed), so this
    // is where other plugins' requests are recorded for the UI.
    public bool IsBypassed(Uri host)
    {
        var ours = Ours(host) != null;
        Record(host, ours);
        if (ours)
            return false;
        return previousHttp?.IsBypassed(host) ?? true;
    }

    private void Record(Uri destination, bool ours)
    {
        try
        {
            log?.Add(new RequestLogEntry(DateTime.Now, "-", destination.ToString(),
                ours ? Route.OtherProxy : Route.OtherDirect, 0, 0, null));
        }
        catch
        {
            // diagnostics must never affect the request
        }
    }

    private RuleProxy? Ours(Uri destination)
    {
        if (!active)
            return null;
        var proxy = routing?.CurrentProxy;
        return proxy != null && proxy.ShouldProxy(destination) ? proxy : null;
    }
}
