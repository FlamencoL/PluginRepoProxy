using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using PluginRepoProxy.Net;

namespace PluginRepoProxy.Interop;

/// <summary>
/// Swaps Dalamud's plugin-repo and plugin-download HttpClients for ours, keeps them swapped when
/// Dalamud rebuilds its repo list, and puts the originals back on disable/unload.
///
/// Timing (from PluginManager.LoadAndStartLoadSyncPlugins): Dalamud starts fetching repos *before*
/// any plugin is loaded, so the first fetch always goes out on the original clients. After taking
/// over we therefore wait for that refresh to finish and force one more. The same applies when the
/// user edits the repo list: Dalamud creates new PluginRepository objects and fetches immediately,
/// before we can see them.
/// Auto-update runs 10 s after login using already-fetched repo data, so refreshing at the title
/// screen is in time.
/// </summary>
internal sealed class ClientHijacker : IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);

    private readonly DalamudBridge bridge;
    private readonly RoutingHandler routing;
    // In front of the routing handler for repo clients only: translates main repo descriptions.
    private readonly HttpMessageHandler repoHandler;
    private readonly IPluginLog log;

    // ours -> original, so we only ever restore what we replaced.
    private readonly Dictionary<HttpClient, HttpClient> originals = new(ReferenceEqualityComparer.Instance);
    // original -> ours, so one original always maps to one wrapper. Two maps, because since
    // Dalamud 15.0.5.0 repos hold the same client as SharedHttpClient/the downloader, but only
    // repo requests go through the translating handler.
    private readonly Dictionary<HttpClient, HttpClient> plainWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<HttpClient, HttpClient> repoWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<HttpClient> ourRepoClients = new(ReferenceEqualityComparer.Instance);

    private HttpClient? ourShared;
    private HttpClient? ourDownloader;
    private IList? lastRepos;
    private bool pendingReload;
    private Task? reloadTask;
    private DateTime nextTick;
    private bool sharedConflictReported;

    public ClientHijacker(DalamudBridge bridge, RoutingHandler routing, HttpMessageHandler repoHandler, IPluginLog log)
    {
        this.bridge = bridge;
        this.routing = routing;
        this.repoHandler = repoHandler;
        this.log = log;
    }

    public bool Active { get; private set; }

    public int HijackedRepoCount { get; private set; }

    public bool SharedHijacked => ourShared != null && ReferenceEquals(bridge.GetSharedClient(), ourShared);

    public string? Conflict { get; private set; }

    public DateTime? LastReload { get; private set; }

    /// <summary>Called every framework tick; does real work at most every 500 ms.</summary>
    public void Tick(bool shouldBeActive, string? blockReason)
    {
        if (DateTime.UtcNow < nextTick)
            return;
        nextTick = DateTime.UtcNow + TickInterval;

        Conflict = blockReason;
        if (!shouldBeActive || blockReason != null)
        {
            Deactivate();
            return;
        }

        try
        {
            if (!Active)
            {
                Active = true;
                pendingReload = true;
                log.Information("[PluginRepoProxy] 开始接管插件仓库与插件下载的 HttpClient");
            }

            SwapShared();
            SwapDownloader();
            SwapRepos();
            MaybeReload();
        }
        catch (Exception ex)
        {
            log.Error(ex, "[PluginRepoProxy] 接管 HttpClient 时出错");
        }
    }

    /// <summary>Asks for a repo refresh as soon as Dalamud is idle (e.g. after settings change).</summary>
    public void RequestReload() => pendingReload = true;

    public void Dispose() => Deactivate();

    private void SwapShared()
    {
        if (!bridge.CanSwapShared)
            return;

        var current = bridge.GetSharedClient();
        if (current == null || ReferenceEquals(current, ourShared))
            return;

        if (ourShared != null)
        {
            // We had swapped it, and now it is something else: another plugin (e.g. FastDalamudCN)
            // replaced it. Do not fight over it.
            if (!sharedConflictReported)
            {
                sharedConflictReported = true;
                log.Warning("[PluginRepoProxy] SharedHttpClient 被其他插件替换，不再接管插件下载");
            }

            return;
        }

        ourShared = Wrap(current, translate: false);
        bridge.SetSharedClient(ourShared);
        log.Debug("[PluginRepoProxy] 已接管 HappyHttpClient.SharedHttpClient（插件下载/图标）");
    }

    private void SwapDownloader()
    {
        if (!bridge.CanSwapDownloader)
            return;

        var current = bridge.GetDownloaderClient();
        if (current == null || originals.ContainsKey(current))
            return;

        ourDownloader = Wrap(current, translate: false);
        bridge.SetDownloaderClient(ourDownloader);
        log.Debug("[PluginRepoProxy] 已接管 PluginDownloader（插件下载）");
    }

    private void SwapRepos()
    {
        if (!bridge.CanSwapRepos)
            return;

        var repos = bridge.GetRepos();
        if (repos == null)
            return;

        var listChanged = !ReferenceEquals(repos, lastRepos);
        var swapped = 0;
        var count = 0;

        foreach (var repo in repos.Cast<object>())
        {
            var current = bridge.GetRepoClient(repo);
            if (current == null)
                continue;

            if (ourRepoClients.Contains(current))
            {
                count++;
                continue;
            }

            // A repo created after we took over SharedHttpClient already holds our plain wrapper;
            // give it the translating one for the same original instead.
            var original = originals.TryGetValue(current, out var o) ? o : current;
            bridge.SetRepoClient(repo, Wrap(original, translate: true));
            swapped++;
            count++;
            log.Debug($"[PluginRepoProxy] 已接管仓库：{bridge.GetRepoUrl(repo)}");
        }

        HijackedRepoCount = count;

        if (listChanged)
        {
            // A new list was created and Dalamud already started fetching it with the old clients.
            if (lastRepos != null && swapped > 0)
                pendingReload = true;

            lastRepos = repos;
            PruneStaleWrappers(repos);
        }
    }

    private void MaybeReload()
    {
        if (!pendingReload || !bridge.CanReload)
            return;
        if (reloadTask is { IsCompleted: false })
            return;

        // Wait for whatever refresh Dalamud is running (on the old clients) to finish first;
        // ReloadAllReposAsync would otherwise just join it.
        if (!bridge.ReposReady)
            return;

        pendingReload = false;
        LastReload = DateTime.Now;
        log.Information("[PluginRepoProxy] 重新拉取插件仓库");
        reloadTask = bridge.ReloadAllReposAsync().ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                    log.Error(t.Exception!, "[PluginRepoProxy] 重新拉取插件仓库失败");
            },
            TaskScheduler.Default);
    }

    private HttpClient Wrap(HttpClient original, bool translate)
    {
        var map = translate ? repoWrappers : plainWrappers;
        if (!map.TryGetValue(original, out var ours))
        {
            ours = routing.CreateClientLike(original, translate ? repoHandler : null);
            map[original] = ours;
            originals[ours] = original;
            if (translate)
                ourRepoClients.Add(ours);
        }

        return ours;
    }

    private void PruneStaleWrappers(IList currentRepos)
    {
        var live = new HashSet<HttpClient>(ReferenceEqualityComparer.Instance);
        if (ourShared != null)
            live.Add(ourShared);
        if (ourDownloader != null)
            live.Add(ourDownloader);
        foreach (var repo in currentRepos.Cast<object>())
        {
            if (bridge.GetRepoClient(repo) is { } c)
                live.Add(c);
        }

        foreach (var ours in originals.Keys.Where(k => !live.Contains(k)).ToList())
        {
            var map = ourRepoClients.Remove(ours) ? repoWrappers : plainWrappers;
            map.Remove(originals[ours]);
            originals.Remove(ours);
            ours.Dispose(); // disposeHandler:false, so the shared RoutingHandler survives
        }
    }

    private void Deactivate()
    {
        if (!Active)
            return;

        try
        {
            if (ourShared != null && ReferenceEquals(bridge.GetSharedClient(), ourShared))
                bridge.SetSharedClient(originals[ourShared]);

            if (ourDownloader != null && ReferenceEquals(bridge.GetDownloaderClient(), ourDownloader))
                bridge.SetDownloaderClient(originals[ourDownloader]);

            if (bridge.GetRepos() is { } repos)
            {
                foreach (var repo in repos.Cast<object>())
                {
                    if (bridge.GetRepoClient(repo) is { } c && originals.TryGetValue(c, out var original))
                        bridge.SetRepoClient(repo, original);
                }
            }

            log.Information("[PluginRepoProxy] 已还原 Dalamud 原始 HttpClient");
        }
        catch (Exception ex)
        {
            log.Error(ex, "[PluginRepoProxy] 还原 HttpClient 失败");
        }

        // Our wrappers are not disposed here: an in-flight request may still hold one.
        originals.Clear();
        plainWrappers.Clear();
        repoWrappers.Clear();
        ourRepoClients.Clear();
        ourShared = null;
        ourDownloader = null;
        lastRepos = null;
        HijackedRepoCount = 0;
        sharedConflictReported = false;
        pendingReload = false;
        Active = false;
    }
}
