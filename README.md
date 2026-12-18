# PluginRepoProxy

在国外玩国服、开着加速器时，让卫月（Dalamud CN）访问插件仓库和下载插件的请求绕开加速器。

## 为什么需要它

Dalamud 运行在游戏进程 `ffxiv_dx11.exe` 里。加速器按进程接管流量，所以 Dalamud 访问 GitHub 的请求也会被送到国内节点，经常失败。在进程内部绕不开加速器，只能把请求交给进程外的一个出口。

## 安装

在 `/xlsettings` → 实验性 → 自定义插件仓库里添加：

```
https://raw.githubusercontent.com/FlamencoL/FFXIVDalamudPlugins/main/pluginmaster.json
```

然后在 `/xlplugins` 里搜索 PluginRepoProxy 安装。

如果开着加速器连首次安装都失败，先关掉加速器装好即可。之后它自己的更新也会绕开加速器。

## 工作方式

- 插件自带一个中转程序 `PluginRepoProxy.Relay.exe`，只监听 `127.0.0.1`。它是独立进程，不会被加速器接管，从本机原出口访问 GitHub。插件负责启动和关闭它，游戏退出时它也会退出。
- 只有白名单域名（默认 `github.com`、`githubusercontent.com`、`github.io` 及其子域名，可追加）的请求经过中转程序，其他请求不变。
- 只接管卫月自己的插件仓库、插件下载和图标请求，不影响其他插件的网络请求。
- 中转程序连不上时自动按原路径重试，最坏情况和没装这个插件一样。
- 也可以不用中转程序，改填自己的代理（HTTP 或 SOCKS）。

## 使用

输入 `/pluginrepoproxy` 打开设置窗口。默认设置即可使用，状态显示"已接管"就说明生效了。

- 点"测试"可以比较经中转和原路径的耗时。
- 请求记录里白名单域名应显示绿色的"代理"。如果一直显示黄色的"回退"，把启动方式换成"由系统代为启动"：有的加速器会连游戏的子进程一起接管。

## 已知限制

- 每次启动时，卫月在插件加载之前就会拉取一次仓库，这一次仍走加速器；插件加载后会自动再刷新一次。
- 只有建立连接阶段的失败会回退，下载中途断线不会。
- 按卫月 `15.0.4.3` 的内部结构编写，卫月更新后如果不兼容，设置窗口里会显示提示。
- 中转程序是未签名的 exe，可能被杀毒软件误报。源码在 `PluginRepoProxy.Relay\`，由 GitHub Actions 编译。

## 编译和发布

推送到 `main` 时 GitHub Actions 自动编译，产物 `PluginRepoProxy-<commit>` 解压后就是开发插件目录。

推送 `v` 开头的四位版本标签（如 `v0.2.0.1`）会发布新版本：更新 [FFXIVDalamudPlugins](https://github.com/FlamencoL/FFXIVDalamudPlugins) 的插件源并创建 Release。这需要本仓库的 secret `PLUGIN_REPO_DEPLOY_KEY`（插件源仓库的可写 Deploy key 私钥）。

本地编译需要 .NET 10 SDK 和 Visual Studio C++ 生成工具（中转程序用 NativeAOT 编译）：

```powershell
cd PluginRepoProxy
dotnet build -c Release
```

Dalamud 引用优先取环境变量 `DALAMUD_HOME`，否则使用 `%AppData%\XIVLauncherCN\addon\Hooks\dev\`。

## 致谢

- [Loskh/ProxyPlugin](https://github.com/Loskh/ProxyPlugin)：为 Dalamud 设置代理的插件，本项目的出发点。
- [decorwdyun/FuckDalamudCN](https://github.com/decorwdyun/FuckDalamudCN)：替换卫月内部 HttpClient 的思路参考了它。

## 许可证

本仓库代码以 [AGPL-3.0](LICENSE) 许可证发布。
