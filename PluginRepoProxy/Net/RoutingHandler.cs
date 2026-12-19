using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Networking.Http;
using Dalamud.Plugin.Services;

namespace PluginRepoProxy.Net;

/// <summary>
/// The handler behind every HttpClient we hand to Dalamud.
///  - whitelisted hosts (GitHub) go through the proxy leg;
///  - everything else goes through the direct leg, which behaves like Dalamud's own handler
///    (same HappyEyeballs connect callback), i.e. unchanged;
///  - if the proxy leg fails at the transport level, a retryable request is re-sent once on the
///    direct leg, so the worst case equals not having the plugin at all.
/// </summary>
public sealed class RoutingHandler : HttpMessageHandler
{
    private static readonly TimeSpan RetiredLegDisposeDelay = TimeSpan.FromMinutes(2);

    private readonly Configuration config;
    private readonly RequestLog log;
    private readonly IPluginLog pluginLog;
    private readonly HappyEyeballsCallback? happyEyeballs;
    private readonly HttpMessageInvoker direct;

    private volatile ProxyLeg? proxyLeg;

    public RoutingHandler(Configuration config, HappyEyeballsCallback? happyEyeballs, RequestLog log, IPluginLog pluginLog)
    {
        this.config = config;
        this.happyEyeballs = happyEyeballs;
        this.log = log;
        this.pluginLog = pluginLog;

        direct = CreateDirectInvoker();

        Reconfigure();
    }

    /// <summary>Human-readable problem with the current proxy settings, or null if OK.</summary>
    public string? ConfigError { get; private set; }

    /// <summary>The whitelist currently in effect (null if the proxy URL is invalid).</summary>
    public HostRules? Rules => proxyLeg != null ? rulesSnapshot : null;

    private HostRules? rulesSnapshot;

    /// <summary>The current whitelist + exit (null if the proxy URL is invalid).</summary>
    public RuleProxy? CurrentProxy => proxyLeg?.Proxy;

    /// <summary>Rebuilds the proxy leg from the current configuration.</summary>
    public void Reconfigure()
    {
        var old = proxyLeg;

        if (!RuleProxy.TryParse(config.EffectiveProxyUrl, out var proxyUri, out var error))
        {
            ConfigError = error;
            proxyLeg = null;
        }
        else
        {
            ConfigError = null;
            rulesSnapshot = new HostRules(config.Route, config.ExtraHosts, config.ExcludedHosts);
            var ruleProxy = new RuleProxy(proxyUri, rulesSnapshot, webPortsOnly: config.Exit == ExitMode.BuiltInRelay);
            proxyLeg = new ProxyLeg(ruleProxy, CreateProxyInvoker(ruleProxy));
        }

        if (old != null)
            RetireLater(old.Invoker);
    }

    /// <summary>
    /// Creates a replacement for one of Dalamud's HttpClients, carrying over the settings the
    /// original had (default headers such as User-Agent/Accept, timeout, version policy).
    /// <paramref name="handler"/> may put another handler in front of this one.
    /// </summary>
    public HttpClient CreateClientLike(HttpClient original, HttpMessageHandler? handler = null)
    {
        var client = new HttpClient(handler ?? this, disposeHandler: false)
        {
            Timeout = original.Timeout,
            DefaultRequestVersion = original.DefaultRequestVersion,
            DefaultVersionPolicy = original.DefaultVersionPolicy,
            MaxResponseContentBufferSize = original.MaxResponseContentBufferSize,
        };

        foreach (var header in original.DefaultRequestHeaders)
            client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);

        return client;
    }

    /// <summary>
    /// Probes one route from inside the game process, bypassing the whitelist, so the result shows
    /// what the accelerator really does. Both routes get a brand-new connection pool, and two HEAD
    /// requests are sent: the first pays for TCP + tunnel + TLS, the second reuses the connection.
    /// </summary>
    public async Task<ProbeResult> ProbeAsync(Uri url, bool viaProxy, CancellationToken ct)
    {
        HttpMessageInvoker invoker;
        if (viaProxy)
        {
            if (!RuleProxy.TryParse(config.EffectiveProxyUrl, out var proxyUri, out var error))
                return new ProbeResult(0, null, null, error);

            // Force-proxy the probe target regardless of the whitelist.
            invoker = CreateProxyInvoker(new RuleProxy(proxyUri, new HostRules([url.Host])));
        }
        else
        {
            invoker = CreateDirectInvoker();
        }

        using (invoker)
        {
            long? first = null;
            var status = 0;
            var sw = Stopwatch.StartNew();
            try
            {
                status = await HeadAsync(invoker, url, ct).ConfigureAwait(false);
                first = sw.ElapsedMilliseconds;

                sw.Restart();
                status = await HeadAsync(invoker, url, ct).ConfigureAwait(false);
                return new ProbeResult(status, first, sw.ElapsedMilliseconds, null);
            }
            catch (Exception ex)
            {
                return new ProbeResult(status, first, null, $"{(first == null ? "首次" : "复用")}请求失败（{sw.ElapsedMilliseconds} ms）：{Describe(ex)}");
            }
        }
    }

    private static async Task<int> HeadAsync(HttpMessageInvoker invoker, Uri url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await invoker.SendAsync(request, ct).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri;
        var leg = config.Enabled ? proxyLeg : null;
        var useProxy = leg != null && uri != null && leg.Proxy.ShouldProxy(uri);

        if (!useProxy)
            return await SendLogged(direct, request, Route.Direct, ct).ConfigureAwait(false);

        // Clone before sending: the handler chain may mutate the original.
        var backup = config.FallbackToDirect && CanRetry(request) ? Clone(request) : null;

        var sw = Stopwatch.StartNew();
        try
        {
            var response = await leg!.Invoker.SendAsync(request, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired && backup != null)
            {
                response.Dispose();
                throw new HttpRequestException("代理要求认证 (407)，请在代理地址里填写 user:pass@");
            }

            Log(request, uri!, Route.Proxy, (int)response.StatusCode, sw.ElapsedMilliseconds, null);
            backup?.Dispose();
            return response;
        }
        catch (Exception ex) when (backup != null && !ct.IsCancellationRequested && IsTransportFailure(ex))
        {
            Log(request, uri!, Route.Proxy, 0, sw.ElapsedMilliseconds, Describe(ex));
            pluginLog.Warning($"[PluginRepoProxy] 代理请求失败，改走原路径重试：{uri} ({Describe(ex)})");
            return await SendLogged(direct, backup, Route.Fallback, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            backup?.Dispose();
            Log(request, uri!, Route.Proxy, 0, sw.ElapsedMilliseconds, Describe(ex));
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            direct.Dispose();
            proxyLeg?.Invoker.Dispose();
            proxyLeg = null;
        }

        base.Dispose(disposing);
    }

    private HttpMessageInvoker CreateDirectInvoker()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (happyEyeballs != null)
            handler.ConnectCallback = happyEyeballs.ConnectCallback;
        return new HttpMessageInvoker(handler, disposeHandler: true);
    }

    private HttpMessageInvoker CreateProxyInvoker(RuleProxy ruleProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = ruleProxy,
            AutomaticDecompression = DecompressionMethods.All,
            // Covers TCP to the proxy, the CONNECT tunnel and the TLS handshake: a dead or slow
            // proxy fails in time for the fallback to fit inside Dalamud's 20 s repo timeout.
            ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(config.ProxyConnectTimeoutSeconds, 2, 15)),
        };

        // Non-whitelisted redirect hops leave this handler direct; keep Dalamud's connect behaviour.
        if (happyEyeballs != null)
            handler.ConnectCallback = happyEyeballs.ConnectCallback;

        return new HttpMessageInvoker(handler, disposeHandler: true);
    }

    private async Task<HttpResponseMessage> SendLogged(HttpMessageInvoker invoker, HttpRequestMessage request, Route route, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var response = await invoker.SendAsync(request, ct).ConfigureAwait(false);
            Log(request, request.RequestUri, route, (int)response.StatusCode, sw.ElapsedMilliseconds, null);
            return response;
        }
        catch (Exception ex)
        {
            Log(request, request.RequestUri, route, 0, sw.ElapsedMilliseconds, Describe(ex));
            throw;
        }
    }

    private void Log(HttpRequestMessage request, Uri? uri, Route route, int status, long ms, string? error)
    {
        try
        {
            log.Add(new RequestLogEntry(DateTime.Now, request.Method.Method, uri?.ToString() ?? "?", route, status, ms, error));
        }
        catch
        {
            // diagnostics must never affect the request
        }
    }

    private static void RetireLater(HttpMessageInvoker invoker)
    {
        // In-flight requests may still be using the old leg; give them time to finish.
        _ = Task.Delay(RetiredLegDisposeDelay).ContinueWith(_ => invoker.Dispose(), TaskScheduler.Default);
    }

    private static bool CanRetry(HttpRequestMessage request) =>
        request.Content == null && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);

    private static bool IsTransportFailure(Exception ex) => ex switch
    {
        HttpRequestException => true,
        IOException => true,
        SocketException => true,
        // A connect timeout surfaces as cancellation while the caller's token is still live.
        OperationCanceledException => true,
        _ => false,
    };

    private static HttpRequestMessage Clone(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };

        foreach (var header in request.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

        foreach (var option in request.Options)
            ((System.Collections.Generic.IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;

        return clone;
    }

    private static string Describe(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException != null)
            inner = inner.InnerException;

        return ReferenceEquals(inner, ex)
            ? $"{ex.GetType().Name}: {ex.Message}"
            : $"{ex.GetType().Name}: {ex.Message} -> {inner.GetType().Name}: {inner.Message}";
    }

    private sealed record ProxyLeg(RuleProxy Proxy, HttpMessageInvoker Invoker);
}

/// <summary>Result of <see cref="RoutingHandler.ProbeAsync"/>. Times in milliseconds.</summary>
public sealed record ProbeResult(int Status, long? FirstMs, long? ReusedMs, string? Error);
