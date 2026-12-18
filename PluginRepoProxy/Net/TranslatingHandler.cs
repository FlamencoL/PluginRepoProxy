using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;

namespace PluginRepoProxy.Net;

/// <summary>
/// Sits in front of the routing handler on the repo clients only (pluginmaster fetches) and
/// replaces plugin descriptions with their translations before Dalamud parses the list.
/// Any failure leaves the response untouched.
/// </summary>
public sealed class TranslatingHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker inner;
    private readonly Translations translations;
    private readonly Configuration config;
    private readonly IPluginLog log;

    public TranslatingHandler(HttpMessageHandler inner, Translations translations, Configuration config, IPluginLog log)
    {
        // Not ours to dispose: the routing handler is shared.
        this.inner = new HttpMessageInvoker(inner, disposeHandler: false);
        this.translations = translations;
        this.config = config;
        this.log = log;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await inner.SendAsync(request, ct).ConfigureAwait(false);

        if (!config.TranslateDescriptions || translations.Count == 0 ||
            request.Method != HttpMethod.Get || !response.IsSuccessStatusCode)
            return response;

        try
        {
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var translated = json.TrimStart().StartsWith('[') ? translations.Apply(json) : null;
            if (translated != null)
            {
                response.Content.Dispose();
                response.Content = new StringContent(translated, Encoding.UTF8, "application/json");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // HttpClient buffers the body, so Dalamud can still read the original content.
            log.Warning($"[PluginRepoProxy] 翻译插件简介失败：{request.RequestUri} ({ex.GetType().Name}: {ex.Message})");
        }

        return response;
    }
}
