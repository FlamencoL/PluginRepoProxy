using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;
using PluginRepoProxy.Interop;
using PluginRepoProxy.Net;
using PluginRepoProxy.Relay;

namespace PluginRepoProxy.Windows;

internal sealed class ConfigWindow : Window
{
    // The CN client's default third-party repo, hosted on raw.githubusercontent.com: the exact kind
    // of request this plugin exists for.
    private static readonly Uri ProbeUrl =
        new("https://raw.githubusercontent.com/Dalamud-DailyRoutines/PluginDistD17/main/pluginmaster.json");

    private readonly Plugin plugin;
    private readonly RoutingHandler routing;
    private readonly ClientHijacker hijacker;
    private readonly RelayManager relay;

    private string proxyUrl;
    private string extraHosts;
    private string excludedHosts;
    private int relayPort;
    private int timeoutSeconds;
    private volatile string probeProxy = "未测试";
    private volatile string probeDirect = "未测试";
    private int probing;

    public ConfigWindow(Plugin plugin, RoutingHandler routing, ClientHijacker hijacker, RelayManager relay)
        : base("PluginRepoProxy###PluginRepoProxyConfig")
    {
        this.plugin = plugin;
        this.routing = routing;
        this.hijacker = hijacker;
        this.relay = relay;

        var cfg = plugin.Configuration;
        proxyUrl = cfg.ProxyUrl;
        extraHosts = string.Join("\n", cfg.ExtraHosts);
        excludedHosts = string.Join("\n", cfg.ExcludedHosts);
        relayPort = cfg.RelayPort;
        timeoutSeconds = cfg.ProxyConnectTimeoutSeconds;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(600, 480),
            MaximumSize = new Vector2(2000, 2000),
        };
    }

    public override void Draw()
    {
        DrawStatus();
        ImGui.Separator();
        DrawExit();
        ImGui.Separator();
        DrawRouting();
        ImGui.Separator();
        DrawTranslation();
        ImGui.Separator();
        DrawProbe();
        ImGui.Separator();
        DrawLog();
    }

    private void DrawStatus()
    {
        var cfg = plugin.Configuration;

        var enabled = cfg.Enabled;
        if (ImGui.Checkbox("启用", ref enabled))
        {
            cfg.Enabled = enabled;
            plugin.SaveAndApply(reloadRepos: enabled);
        }

        ImGui.SameLine();
        if (plugin.Conflict != null)
            ImGui.TextColored(ImGuiColors.DalamudRed, plugin.Conflict);
        else if (!cfg.Enabled)
            ImGui.TextColored(ImGuiColors.DalamudGrey, "已关闭：Dalamud 使用原始 HttpClient");
        else if (routing.ConfigError != null)
            ImGui.TextColored(ImGuiColors.DalamudRed, "代理地址无效：" + routing.ConfigError);
        else if (hijacker.Active)
            ImGui.TextColored(ImGuiColors.HealerGreen,
                $"已接管：插件仓库 {hijacker.HijackedRepoCount} 个，插件下载 {(hijacker.SharedHijacked ? "是" : "否")}");
        else if (cfg.Exit == ExitMode.BuiltInRelay && !relay.IsRunning)
            ImGui.TextColored(ImGuiColors.DalamudYellow, "等待中转程序就绪…");
        else
            ImGui.TextColored(ImGuiColors.DalamudYellow, "等待接管…");

        if (hijacker.LastReload is { } t)
            ImGui.TextUnformatted($"最近一次由本插件触发的仓库刷新：{t:HH:mm:ss}");

        foreach (var problem in plugin.Bridge.Problems)
            ImGui.TextColored(ImGuiColors.DalamudYellow, "兼容性：" + problem);
    }

    private void DrawExit()
    {
        var cfg = plugin.Configuration;
        ImGui.TextUnformatted("出口");

        if (ImGui.RadioButton("本机直连（内置中转程序）", cfg.Exit == ExitMode.BuiltInRelay))
        {
            cfg.Exit = ExitMode.BuiltInRelay;
            plugin.SaveAndApply(reloadRepos: true);
        }

        ImGui.SameLine();
        if (ImGui.RadioButton("自定义代理", cfg.Exit == ExitMode.CustomProxy))
        {
            cfg.Exit = ExitMode.CustomProxy;
            plugin.SaveAndApply(reloadRepos: true);
        }

        ImGui.Indent();
        if (cfg.Exit == ExitMode.BuiltInRelay)
            DrawRelay();
        else
            DrawCustomProxy();
        ImGui.Unindent();

        ImGui.SetNextItemWidth(120);
        if (ImGui.InputInt("连接代理超时（秒）", ref timeoutSeconds))
            timeoutSeconds = Math.Clamp(timeoutSeconds, 2, 15);
        if (ImGui.IsItemDeactivatedAfterEdit() && timeoutSeconds != cfg.ProxyConnectTimeoutSeconds)
        {
            cfg.ProxyConnectTimeoutSeconds = timeoutSeconds;
            plugin.SaveAndApply(reloadRepos: false);
        }

        var fallback = cfg.FallbackToDirect;
        if (ImGui.Checkbox("代理失败时改走原路径重试一次", ref fallback))
        {
            cfg.FallbackToDirect = fallback;
            plugin.SaveAndApply(reloadRepos: false);
        }
    }

    private void DrawRelay()
    {
        var cfg = plugin.Configuration;

        switch (relay.State)
        {
            case RelayState.Running:
                var how = relay.Adopted ? "沿用已运行的实例" : relay.LaunchedWith == RelayLaunchMode.Direct ? "直接启动" : "由系统代为启动";
                ImGui.TextColored(ImGuiColors.HealerGreen, $"中转程序运行中：127.0.0.1:{relay.Port}，pid {relay.Pid}，{how}");
                break;
            case RelayState.Starting:
                ImGui.TextColored(ImGuiColors.DalamudYellow, "中转程序启动中…");
                break;
            case RelayState.Failed:
                ImGui.TextColored(ImGuiColors.DalamudRed, "中转程序未运行：" + relay.LastError);
                break;
            default:
                ImGui.TextColored(ImGuiColors.DalamudGrey, "中转程序未启动");
                break;
        }

        ImGui.TextUnformatted("启动方式：");
        ImGui.SameLine();
        if (ImGui.RadioButton("直接启动（推荐）", cfg.RelayLaunch == RelayLaunchMode.Direct))
        {
            cfg.RelayLaunch = RelayLaunchMode.Direct;
            plugin.SaveAndApply(reloadRepos: false);
            relay.Restart();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("中转程序作为游戏的子进程启动。启动快，也不容易被安全软件误报。");

        ImGui.SameLine();
        if (ImGui.RadioButton("由系统代为启动", cfg.RelayLaunch == RelayLaunchMode.ViaSystem))
        {
            cfg.RelayLaunch = RelayLaunchMode.ViaSystem;
            plugin.SaveAndApply(reloadRepos: false);
            relay.Restart();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("通过系统（WMI）启动，中转程序不是游戏的子进程。\n有的加速器会连游戏的子进程一起接管：测试时经代理失败，或请求记录一直显示“回退”，就改用这个方式。");

        ImGui.SetNextItemWidth(120);
        ImGui.InputInt("端口", ref relayPort, 0);
        ImGui.SameLine();
        if (ImGui.Button("应用端口") && relayPort is > 1024 and < 65536 && relayPort != cfg.RelayPort)
        {
            cfg.RelayPort = relayPort;
            plugin.SaveAndApply(reloadRepos: true);
        }

        ImGui.SameLine();
        if (ImGui.Button("重启中转程序"))
            relay.Restart();

        ImGui.TextColored(ImGuiColors.DalamudGrey, "日志：" + relay.LogPath);
    }

    private void DrawCustomProxy()
    {
        var cfg = plugin.Configuration;

        ImGui.SetNextItemWidth(320);
        ImGui.InputText("代理地址", ref proxyUrl, 512);
        ImGui.SameLine();
        if (ImGui.Button("应用"))
        {
            cfg.ProxyUrl = proxyUrl.Trim();
            plugin.SaveAndApply(reloadRepos: true);
        }

        ImGui.TextColored(ImGuiColors.DalamudGrey,
            "例：http://127.0.0.1:7890  socks5://127.0.0.1:7891  http://user:pass@192.168.1.2:3128");
    }

    private void DrawRouting()
    {
        var cfg = plugin.Configuration;

        ImGui.TextUnformatted("走出口的请求：");
        ImGui.SameLine();
        if (ImGui.RadioButton("只代理白名单域名（推荐）", cfg.Route == RouteMode.Whitelist))
        {
            cfg.Route = RouteMode.Whitelist;
            plugin.SaveAndApply(reloadRepos: true);
        }

        ImGui.SameLine();
        if (ImGui.RadioButton("代理全部请求", cfg.Route == RouteMode.All))
        {
            cfg.Route = RouteMode.All;
            plugin.SaveAndApply(reloadRepos: true);
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("插件仓库、插件下载和图标请求全部经出口发出，排除列表里的域名除外。\n" +
                             "放在国内服务器上的仓库经出口可能反而更慢，可以把它们加进排除列表。");

        if (cfg.Route == RouteMode.Whitelist)
        {
            if (ImGui.CollapsingHeader("白名单"))
            {
                ImGui.TextUnformatted("内置（含所有子域名）：" + string.Join("、", HostRules.BuiltIn));
                ImGui.TextUnformatted("额外域名，每行一个（含子域名）：");
                ImGui.InputTextMultiline("##extraHosts", ref extraHosts, 4096, new Vector2(-1, 80));
                if (ImGui.Button("保存白名单"))
                {
                    cfg.ExtraHosts = SplitLines(extraHosts);
                    plugin.SaveAndApply(reloadRepos: true);
                }
            }
        }
        else if (ImGui.CollapsingHeader("排除列表"))
        {
            ImGui.TextUnformatted("这些域名（含子域名）不经出口，按原路径发送，每行一个：");
            ImGui.InputTextMultiline("##excludedHosts", ref excludedHosts, 4096, new Vector2(-1, 80));
            if (ImGui.Button("保存排除列表"))
            {
                cfg.ExcludedHosts = SplitLines(excludedHosts);
                plugin.SaveAndApply(reloadRepos: true);
            }
        }

        ImGui.TextColored(ImGuiColors.DalamudGrey, "localhost、局域网主机名和 IP 地址始终按原路径发送。");

        var others = cfg.ProxyOtherPlugins;
        if (ImGui.Checkbox("其他插件的请求也按此规则绕过加速器（实验性）", ref others))
        {
            cfg.ProxyOtherPlugins = others;
            plugin.SaveAndApply(reloadRepos: false);
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(
                "把本插件设为整个游戏进程的默认代理：其他插件的请求按上面的规则决定是否经同一个出口发出；\n" +
                "不经出口的请求照旧交给系统原来的代理设置。影响所有插件，默认关闭。\n" +
                "不覆盖：自己指定代理或不用代理的插件、WebSocket/内置浏览器等不走默认代理的连接、\n" +
                "开启前已经发过请求的连接（重新加载那个插件或重启游戏后生效）。\n" +
                "其他插件的请求在请求记录里显示为“其他→代理”或“其他→原路径”（没有状态码和耗时）。");

        if (cfg.ProxyOtherPlugins)
        {
            ImGui.SameLine();
            var g = plugin.GlobalProxy;
            if (g.Installed && !g.IsCurrentDefault)
                ImGui.TextColored(ImGuiColors.DalamudRed, "默认代理已被其他程序替换，未生效");
            else if (g.Active)
                ImGui.TextColored(ImGuiColors.HealerGreen, "生效中（其他插件的请求显示在请求记录里）");
            else if (g.Installed)
                ImGui.TextColored(ImGuiColors.DalamudYellow, "出口未就绪，暂按原样发送");
            else
                ImGui.TextColored(ImGuiColors.DalamudGrey, "未生效");

            if (cfg.Route == RouteMode.All)
                ImGui.TextColored(ImGuiColors.DalamudYellow,
                    "注意：现在游戏进程里所有插件的 HTTP 请求（排除列表、局域网和 IP 地址除外）都会经出口发出。");
        }

        if (ImGui.Button("立即刷新插件仓库"))
            plugin.ReloadRepos();
    }

    private static System.Collections.Generic.List<string> SplitLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void DrawTranslation()
    {
        var cfg = plugin.Configuration;
        var t = plugin.Translations;

        var translate = cfg.TranslateDescriptions;
        if (ImGui.Checkbox("翻译主库插件简介（机翻）", ref translate))
        {
            cfg.TranslateDescriptions = translate;
            plugin.SaveAndApply(reloadRepos: true);
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("把主库插件的简介和说明换成中文机翻，说明末尾保留原文。\n原文改动后、重新翻译之前，该插件显示英文。\n只在本插件接管时生效。");

        if (!cfg.TranslateDescriptions)
            return;

        ImGui.SameLine();
        if (t.LastError != null)
            ImGui.TextColored(ImGuiColors.DalamudYellow, t.LastError + (t.Count > 0 ? $"（使用缓存：{t.Count} 个插件）" : ""));
        else if (t.LoadedAt is { } at)
            ImGui.TextColored(ImGuiColors.DalamudGrey, $"{t.Count} 个插件，{at:MM-dd HH:mm} 获取");
        else
            ImGui.TextColored(ImGuiColors.DalamudGrey, "尚未获取");
    }

    private void DrawProbe()
    {
        ImGui.TextUnformatted("连通性测试（在游戏进程内发出，结果反映加速器的实际影响）");
        if (ImGui.Button(Volatile.Read(ref probing) == 1 ? "测试中…" : "测试") && Interlocked.Exchange(ref probing, 1) == 0)
        {
            probeProxy = probeDirect = "…";
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var viaProxy = routing.ProbeAsync(ProbeUrl, viaProxy: true, cts.Token);
                    var viaDirect = routing.ProbeAsync(ProbeUrl, viaProxy: false, cts.Token);
                    probeProxy = Format(await viaProxy);
                    probeDirect = Format(await viaDirect);
                }
                finally
                {
                    Interlocked.Exchange(ref probing, 0);
                }
            });
        }

        ImGui.TextUnformatted("目标：" + ProbeUrl.Host);
        ImGui.TextUnformatted("经代理：" + probeProxy);
        ImGui.TextUnformatted("原路径（经加速器）：" + probeDirect);
        ImGui.TextColored(ImGuiColors.DalamudGrey, "首次 = 新建连接（含 TCP、隧道、TLS）；复用 = 同一连接上的第二个请求");
    }

    private void DrawLog()
    {
        ImGui.TextUnformatted("请求记录（Dalamud 插件仓库/下载/图标；开启“其他插件”开关后也包括其他插件）");
        ImGui.SameLine();
        if (ImGui.SmallButton("清空"))
            plugin.RequestLog.Clear();

        var entries = plugin.RequestLog.Snapshot();
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY |
                                      ImGuiTableFlags.Resizable;
        if (!ImGui.BeginTable("##log", 5, flags, new Vector2(-1, -1)))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, 60);
        ImGui.TableSetupColumn("路径", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("耗时", ImGuiTableColumnFlags.WidthFixed, 60);
        ImGui.TableSetupColumn("URL", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        foreach (var e in entries)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(e.Time.ToString("HH:mm:ss"));
            ImGui.TableNextColumn();
            ImGui.TextColored(RouteColor(e.Route), RouteName(e.Route));
            ImGui.TableNextColumn();
            var other = e.Route is Route.OtherProxy or Route.OtherDirect;
            if (e.Error != null)
                ImGui.TextColored(ImGuiColors.DalamudRed, "失败");
            else
                ImGui.TextUnformatted(other ? "-" : e.Status.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(other ? "-" : $"{e.ElapsedMs} ms");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(e.Url);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(e.Error == null ? e.Url : e.Url + "\n" + e.Error);
        }

        ImGui.EndTable();
    }

    private static string Format(ProbeResult r)
    {
        if (r.Error != null)
            return r.FirstMs is { } f ? $"首次 {f} ms，之后{r.Error}" : "失败：" + r.Error;

        return $"HTTP {r.Status}，首次 {r.FirstMs} ms，复用 {r.ReusedMs} ms";
    }

    private static string RouteName(Route r) => r switch
    {
        Route.Proxy => "代理",
        Route.Fallback => "回退",
        Route.OtherProxy => "其他→代理",
        Route.OtherDirect => "其他→原路径",
        _ => "原路径",
    };

    private static System.Numerics.Vector4 RouteColor(Route r) => r switch
    {
        Route.Proxy or Route.OtherProxy => ImGuiColors.HealerGreen,
        Route.Fallback => ImGuiColors.DalamudYellow,
        _ => ImGuiColors.DalamudGrey,
    };
}
