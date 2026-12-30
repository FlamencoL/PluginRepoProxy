using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using Dalamud.Networking.Http;
using Dalamud.Plugin;

namespace PluginRepoProxy.Interop;

/// <summary>
/// Reflection access to the Dalamud internals we need. Verified against ottercorp/Dalamud
/// 15.0.4.3 (commit 281fc911):
///  - Service&lt;HappyHttpClient&gt;.Get().SharedHttpClient  (get-only auto property)
///      used by PluginManager.DownloadPluginAsync (plugin zips) and PluginImageCache (icons);
///  - Service&lt;PluginManager&gt;.Get().Repos  (List&lt;PluginRepository&gt;, replaced on settings change)
///      each PluginRepository has a private readonly HttpClient httpClient used for pluginmaster;
///  - PluginManager.ReloadAllReposAsync(bool force) / ReposReady.
/// Since 15.0.5.0 (commit 332ee8f4) repos no longer make their own client: their httpClient field
/// holds SharedHttpClient as it was when the repo was created. Plugin zips go through
/// PluginManager.Downloader (PluginDownloader), which keeps the SharedHttpClient it got when
/// PluginManager was created, in a private readonly field httpClient, so replacing SharedHttpClient
/// no longer reaches downloads. The downloader is optional: older builds have none.
/// Every member is resolved up front; anything missing is reported instead of throwing later.
/// </summary>
internal sealed class DalamudBridge
{
    private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly object? happyHttpClient;
    private readonly FieldInfo? sharedClientField;
    private readonly object? pluginManager;
    private readonly PropertyInfo? reposProperty;
    private readonly FieldInfo? repoClientField;
    private readonly PropertyInfo? repoUrlProperty;
    private readonly MethodInfo? reloadAllRepos;
    private readonly PropertyInfo? reposReady;
    private readonly object? downloader;
    private readonly FieldInfo? downloaderClientField;

    public DalamudBridge(IDalamudPluginInterface pluginInterface)
    {
        var asm = pluginInterface.GetType().Assembly;

        try
        {
            var service = asm.GetType("Dalamud.Service`1", throwOnError: true)!;

            happyHttpClient = GetService(asm, service, "Dalamud.Networking.Http.HappyHttpClient");
            if (happyHttpClient != null)
            {
                var t = happyHttpClient.GetType();
                sharedClientField = t.GetField("<SharedHttpClient>k__BackingField", Inst);
                HappyEyeballs = t.GetProperty("SharedHappyEyeballsCallback", Inst)?.GetValue(happyHttpClient) as HappyEyeballsCallback;
            }

            pluginManager = GetService(asm, service, "Dalamud.Plugin.Internal.PluginManager");
            if (pluginManager != null)
            {
                var t = pluginManager.GetType();
                reposProperty = t.GetProperty("Repos", Inst);
                reloadAllRepos = t.GetMethod("ReloadAllReposAsync", Inst, [typeof(bool)]);
                reposReady = t.GetProperty("ReposReady", Inst);

                downloader = t.GetProperty("Downloader", Inst)?.GetValue(pluginManager);
                downloaderClientField = downloader?.GetType().GetField("httpClient", Inst);
                if (downloader != null && downloaderClientField == null)
                    Problems.Add("PluginDownloader.httpClient 未找到（插件下载不会经代理）");
            }

            var repoType = asm.GetType("Dalamud.Plugin.Internal.Types.PluginRepository");
            repoClientField = repoType?.GetField("httpClient", Inst);
            repoUrlProperty = repoType?.GetProperty("PluginMasterUrl", Inst);
        }
        catch (Exception ex)
        {
            Problems.Add($"反射初始化失败：{ex.GetType().Name}: {ex.Message}");
        }

        Require(happyHttpClient, "Service<HappyHttpClient>");
        Require(sharedClientField, "HappyHttpClient.<SharedHttpClient>k__BackingField");
        Require(pluginManager, "Service<PluginManager>");
        Require(reposProperty, "PluginManager.Repos");
        Require(repoClientField, "PluginRepository.httpClient");
        Require(reloadAllRepos, "PluginManager.ReloadAllReposAsync(bool)");
        Require(reposReady, "PluginManager.ReposReady");
        if (HappyEyeballs == null)
            Problems.Add("HappyHttpClient.SharedHappyEyeballsCallback 未找到（直连改用 .NET 默认连接方式，不影响功能）");
    }

    /// <summary>Missing members. Non-empty means some parts will not work on this Dalamud build.</summary>
    public List<string> Problems { get; } = new();

    public HappyEyeballsCallback? HappyEyeballs { get; }

    public bool CanSwapShared => happyHttpClient != null && sharedClientField != null;

    public bool CanSwapRepos => pluginManager != null && reposProperty != null && repoClientField != null;

    public bool CanReload => pluginManager != null && reloadAllRepos != null && reposReady != null;

    public bool CanSwapDownloader => downloader != null && downloaderClientField != null;

    public HttpClient? GetDownloaderClient() => downloaderClientField?.GetValue(downloader) as HttpClient;

    public void SetDownloaderClient(HttpClient client) => downloaderClientField!.SetValue(downloader, client);

    public HttpClient? GetSharedClient() => sharedClientField?.GetValue(happyHttpClient) as HttpClient;

    public void SetSharedClient(HttpClient client) => sharedClientField!.SetValue(happyHttpClient, client);

    /// <summary>The current repo list object; its identity changes when Dalamud rebuilds repos.</summary>
    public IList? GetRepos() => reposProperty?.GetValue(pluginManager) as IList;

    public HttpClient? GetRepoClient(object repo) => repoClientField?.GetValue(repo) as HttpClient;

    public void SetRepoClient(object repo, HttpClient client) => repoClientField!.SetValue(repo, client);

    public string GetRepoUrl(object repo) => repoUrlProperty?.GetValue(repo) as string ?? "?";

    public bool ReposReady => reposReady?.GetValue(pluginManager) is true;

    public Task ReloadAllReposAsync() =>
        reloadAllRepos?.Invoke(pluginManager, [true]) as Task ?? Task.CompletedTask;

    private static object? GetService(Assembly asm, Type service, string typeName)
    {
        var type = asm.GetType(typeName);
        if (type == null)
            return null;

        return service.MakeGenericType(type)
            .GetMethod("Get", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)
            ?.Invoke(null, null);
    }

    private void Require(object? member, string name)
    {
        if (member == null)
            Problems.Add($"{name} 未找到");
    }
}
