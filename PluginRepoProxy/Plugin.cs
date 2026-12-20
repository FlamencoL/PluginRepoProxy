using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using PluginRepoProxy.Interop;
using PluginRepoProxy.Net;
using PluginRepoProxy.Relay;
using PluginRepoProxy.Windows;

namespace PluginRepoProxy;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/pluginrepoproxy";

    // Plugins that also replace these HttpClients. Running both makes them fight over the same fields.
    private static readonly string[] ConflictingPlugins = ["FuckDalamudCN", "FastDalamudCN", "ProxyPlugin"];
    private static readonly TimeSpan ConflictCheckInterval = TimeSpan.FromSeconds(3);

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("PluginRepoProxy");
    private readonly ConfigWindow configWindow;
    private readonly RoutingHandler routing;
    private readonly ClientHijacker hijacker;
    private readonly RelayManager relay;

    private static readonly TimeSpan TranslationRefreshInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan TranslationRetryInterval = TimeSpan.FromMinutes(5);

    private DateTime nextConflictCheck;
    private string? conflict;
    private DateTime nextTranslationRefresh;
    private Task? translationTask;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        RequestLog = new RequestLog();
        Bridge = new DalamudBridge(PluginInterface);
        foreach (var problem in Bridge.Problems)
            Log.Warning($"[PluginRepoProxy] {problem}");

        routing = new RoutingHandler(Configuration, Bridge.HappyEyeballs, RequestLog, Log);
        Translations = new Translations(PluginInterface.GetPluginConfigDirectory());
        Translations.LoadCache();
        var translating = new TranslatingHandler(routing, Translations, Configuration, Log);
        hijacker = new ClientHijacker(Bridge, routing, translating, Log);
        GlobalProxy = new GlobalProxy(routing, RequestLog);
        // Take over the default proxy right away (passing everything through until our exit is
        // ready), so plugins loaded after us capture it on their first request.
        conflict = FindConflict();
        GlobalProxy.Update(Configuration.ProxyOtherPlugins && Configuration.Enabled && conflict == null, false);
        relay = new RelayManager(
            Configuration,
            PluginInterface.AssemblyLocation.Directory!.FullName,
            PluginInterface.GetPluginConfigDirectory(),
            Log);

        configWindow = new ConfigWindow(this, routing, hijacker, relay);
        windowSystem.AddWindow(configWindow);

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += configWindow.Toggle;
        PluginInterface.UiBuilder.OpenMainUi += configWindow.Toggle;
        Framework.Update += OnFrameworkUpdate;

        CommandManager.AddHandler(CommandName, new CommandInfo((_, _) => configWindow.Toggle())
        {
            HelpMessage = "打开 PluginRepoProxy 设置与诊断窗口",
        });
    }

    public Configuration Configuration { get; }

    public RequestLog RequestLog { get; }

    public Translations Translations { get; }

    public GlobalProxy GlobalProxy { get; }

    internal DalamudBridge Bridge { get; }

    public string? Conflict => conflict;

    /// <summary>Persists settings and applies them; optionally refetches repos through the new route.</summary>
    public void SaveAndApply(bool reloadRepos)
    {
        PluginInterface.SavePluginConfig(Configuration);
        routing.Reconfigure();
        if (reloadRepos)
            hijacker.RequestReload();
    }

    public void ReloadRepos() => hijacker.RequestReload();

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        CommandManager.RemoveHandler(CommandName);
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= configWindow.Toggle;
        PluginInterface.UiBuilder.OpenMainUi -= configWindow.Toggle;
        windowSystem.RemoveAllWindows();

        // Restore Dalamud's clients first. The routing handler is intentionally not disposed:
        // a request already in flight may still be running through it.
        hijacker.Dispose();
        // Other plugins' handlers may keep our proxy object; from now on it only delegates to the
        // previous default proxy.
        GlobalProxy.Detach();
        relay.Dispose();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (DateTime.UtcNow >= nextConflictCheck)
        {
            nextConflictCheck = DateTime.UtcNow + ConflictCheckInterval;
            conflict = FindConflict();
        }

        var useRelay = Configuration.Enabled && Configuration.Exit == ExitMode.BuiltInRelay && conflict == null;
        relay.Tick(useRelay);

        // Only take over once the exit is ready; until then Dalamud keeps its original path.
        var exitReady = Configuration.Exit == ExitMode.CustomProxy || relay.IsRunning;
        var shouldBeActive = Configuration.Enabled && routing.ConfigError == null && exitReady;
        hijacker.Tick(shouldBeActive, conflict);

        // Installed as the default proxy while the option is on; sends whitelisted requests to our
        // exit only while it is ready, otherwise passes everything to the previous default proxy.
        GlobalProxy.Update(
            Configuration.ProxyOtherPlugins && Configuration.Enabled && conflict == null,
            shouldBeActive);

        MaybeRefreshTranslations();
    }

    private void MaybeRefreshTranslations()
    {
        // Download only once our route is up, so the request goes through the relay/proxy.
        if (!Configuration.TranslateDescriptions || !hijacker.Active ||
            DateTime.UtcNow < nextTranslationRefresh || translationTask is { IsCompleted: false })
            return;

        nextTranslationRefresh = DateTime.UtcNow + TranslationRefreshInterval;
        translationTask = Task.Run(async () =>
        {
            var changed = await Translations.RefreshAsync(routing, CancellationToken.None).ConfigureAwait(false);
            if (Translations.LastError != null)
            {
                Log.Warning($"[PluginRepoProxy] 插件简介翻译：{Translations.LastError}");
                nextTranslationRefresh = DateTime.UtcNow + TranslationRetryInterval;
            }
            else if (changed)
            {
                Log.Information($"[PluginRepoProxy] 插件简介翻译已更新：{Translations.Count} 个插件");
                hijacker.RequestReload();
            }
        });
    }

    private static string? FindConflict()
    {
        try
        {
            var loaded = PluginInterface.InstalledPlugins
                .Where(p => p.IsLoaded && ConflictingPlugins.Contains(p.InternalName, StringComparer.OrdinalIgnoreCase))
                .Select(p => p.Name)
                .ToList();

            return loaded.Count == 0
                ? null
                : $"检测到 {string.Join("、", loaded)} 已启用，它也会改动 Dalamud 的插件仓库/下载请求，两者会互相干扰。请先禁用它，PluginRepoProxy 才会接管。";
        }
        catch
        {
            return null;
        }
    }
}
