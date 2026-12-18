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

    private string proxyUrl;
    private string extraHosts;
    private volatile string probeProxy = "未测试";
    private volatile string probeDirect = "未测试";
    private int probing;

    public ConfigWindow(Plugin plugin, RoutingHandler routing, ClientHijacker hijacker)
        : base("PluginRepoProxy###PluginRepoProxyConfig")
    {
        this.plugin = plugin;
        this.routing = routing;
        this.hijacker = hijacker;
        proxyUrl = plugin.Configuration.ProxyUrl;
        extraHosts = string.Join("\n", plugin.Configuration.ExtraHosts);

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 420),
            MaximumSize = new Vector2(2000, 2000),
        };
    }

    public override void Draw()
    {
        DrawStatus();
        ImGui.Separator();
        DrawSettings();
        ImGui.Separator();
        DrawProbe();
        ImGui.Separator();
        DrawLog();
    }

    private void DrawStatus()
    {
        var cfg = plugin.Configuration;

        if (plugin.Conflict != null)
            ImGui.TextColored(ImGuiColors.DalamudRed, plugin.Conflict);
        else if (!cfg.Enabled)
            ImGui.TextColored(ImGuiColors.DalamudGrey, "已关闭：Dalamud 使用原始 HttpClient");
        else if (routing.ConfigError != null)
            ImGui.TextColored(ImGuiColors.DalamudRed, "代理地址无效：" + routing.ConfigError);
        else if (hijacker.Active)
            ImGui.TextColored(ImGuiColors.HealerGreen,
                $"已接管：插件仓库 {hijacker.HijackedRepoCount} 个，插件下载 {(hijacker.SharedHijacked ? "是" : "否")}");
        else
            ImGui.TextColored(ImGuiColors.DalamudYellow, "等待接管…");

        if (hijacker.LastReload is { } t)
            ImGui.TextUnformatted($"最近一次由本插件触发的仓库刷新：{t:HH:mm:ss}");

        foreach (var problem in plugin.Bridge.Problems)
            ImGui.TextColored(ImGuiColors.DalamudYellow, "兼容性：" + problem);
    }

    private void DrawSettings()
    {
        var cfg = plugin.Configuration;

        var enabled = cfg.Enabled;
        if (ImGui.Checkbox("启用", ref enabled))
        {
            cfg.Enabled = enabled;
            plugin.SaveAndApply(reloadRepos: enabled);
        }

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

        var fallback = cfg.FallbackToDirect;
        if (ImGui.Checkbox("代理失败时改走原路径重试一次", ref fallback))
        {
            cfg.FallbackToDirect = fallback;
            plugin.SaveAndApply(reloadRepos: false);
        }

        if (ImGui.CollapsingHeader("走代理的域名"))
        {
            ImGui.TextUnformatted("内置（含所有子域名）：" + string.Join("、", HostRules.BuiltIn));
            ImGui.TextUnformatted("额外域名，每行一个（含子域名）：");
            ImGui.InputTextMultiline("##extraHosts", ref extraHosts, 4096, new Vector2(-1, 80));
            if (ImGui.Button("保存域名"))
            {
                cfg.ExtraHosts = extraHosts
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                plugin.SaveAndApply(reloadRepos: true);
            }
        }

        if (ImGui.Button("立即刷新插件仓库"))
            plugin.ReloadRepos();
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
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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
    }

    private void DrawLog()
    {
        ImGui.TextUnformatted("请求记录（仅 Dalamud 插件仓库/下载/图标）");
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
        ImGui.TableSetupColumn("路径", ImGuiTableColumnFlags.WidthFixed, 60);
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
            if (e.Error != null)
                ImGui.TextColored(ImGuiColors.DalamudRed, "失败");
            else
                ImGui.TextUnformatted(e.Status.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{e.ElapsedMs} ms");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(e.Url);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(e.Error == null ? e.Url : e.Url + "\n" + e.Error);
        }

        ImGui.EndTable();
    }

    private static string Format((int Status, long Ms, string? Error) r) =>
        r.Error != null ? $"失败（{r.Ms} ms）：{r.Error}" : $"HTTP {r.Status}，{r.Ms} ms";

    private static string RouteName(Route r) => r switch
    {
        Route.Proxy => "代理",
        Route.Fallback => "回退",
        _ => "原路径",
    };

    private static Vector4 RouteColor(Route r) => r switch
    {
        Route.Proxy => ImGuiColors.HealerGreen,
        Route.Fallback => ImGuiColors.DalamudYellow,
        _ => ImGuiColors.DalamudGrey,
    };
}
