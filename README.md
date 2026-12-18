# PluginRepoProxy

在国外玩国服、开着加速器时，让卫月（Dalamud CN）的插件仓库和插件下载链接中，白名单域名的请求走你指定的代理，绕开加速器，其他请求保持原样。

## 为什么需要它

Dalamud 运行在游戏进程 `ffxiv_dx11.exe` 里。加速器按进程接管流量，所以 Dalamud 访问 GitHub 的请求也会被送到国内节点，经常失败。在进程内部绕不开加速器，只能把请求交给进程外的一个代理出口。

## 安装

在卫月的 `/xlsettings` → 实验性 → 自定义插件仓库里添加：

```
https://raw.githubusercontent.com/FlamencoL/FFXIVDalamudPlugins/main/pluginmaster.json
```

保存后，在 `/xlplugins` 里搜索 PluginRepoProxy 安装。

这个插件源本身也在 GitHub 上。如果开着加速器时连首次安装都失败，可以先关掉加速器装好；或者从本仓库的 Releases 下载 `PluginRepoProxy.zip`，解压后作为开发插件加载。装好之后，它自己的更新也会经过中转程序。

## 做了什么

- **只接管 Dalamud 的两类 HttpClient**（通过反射替换，不用 Harmony）：
  - `HappyHttpClient.SharedHttpClient`：插件 zip 下载、插件图标；
  - 每个 `PluginRepository.httpClient`：拉取 pluginmaster。
- **内置本机出口**：插件自带一个中转程序 `relay\PluginRepoProxy.Relay.exe`，只监听 `127.0.0.1`。它是独立进程，不会被按进程接管的加速器接管，所以从本机原出口直接访问目标。插件负责启动、检查和关闭它，游戏退出时它也会自动退出。也可以改用自定义代理。
- **两种启动方式**：
  - 直接启动（默认）：中转程序作为游戏的子进程启动，启动快，也不容易被安全软件误报。适用于只接管游戏进程本身的加速器（已在迅游上验证）。
  - 由系统代为启动：通过 WMI 启动，中转程序不是游戏的子进程。适用于会连游戏的子进程一起接管的加速器。
- **只有白名单域名走代理**：`github.com`、`githubusercontent.com`、`github.io` 及其子域名，可以在设置里追加。其他请求，包括国服域名、IP、局域网地址、localhost，一律按原路径发送。
- **代理失败时自动回退**：代理连不上、超时或拒绝时，GET 请求会改走原路径重试一次，最坏情况和没装这个插件一样。
- **处理启动时序**：Dalamud 在加载任何插件之前就开始拉取仓库，所以本插件接管后，会等这次拉取结束，再强制刷新一次。修改仓库列表后也一样。
- **处理冲突**：检测到 FastDalamudCN（FuckDalamudCN）或 ProxyPlugin 已启用时，本插件不接管。
- **卸载或关闭时还原**：把 Dalamud 原来的 HttpClient 放回去。

以上行为按 ottercorp/Dalamud `15.0.4.3`（commit `281fc911`）的源码编写。如果内部字段在新版本里改了名，窗口里会显示"兼容性"提示。

## 编译

每次推送到 `main`，GitHub Actions 都会自动编译（见 `.github/workflows/build.yml`）。编译产物在对应运行的 Artifacts 里：

- `PluginRepoProxy-<commit>`：解压后就是开发插件目录；
- `PluginRepoProxy-latest-zip-<commit>`：DalamudPackager 打包的 `latest.zip`。

CI 使用 goatcorp 公开发布的 Dalamud 作为编译引用，它的版本与卫月相同（15.0.4.3）。

### 发布新版本

推送 `v` 开头的四位版本标签，例如：

```powershell
git tag v0.2.0.1
git push origin v0.2.0.1
```

CI 会用标签里的版本号编译（插件和中转程序同一版本），把 `latest.zip` 和清单条目发布到插件源仓库 [FlamencoL/FFXIVDalamudPlugins](https://github.com/FlamencoL/FFXIVDalamudPlugins)，并在本仓库创建 Release。版本号必须比上一次大，卫月才会提示更新。

发布到插件源需要本仓库有 secret `PLUGIN_REPO_DEPLOY_KEY`：插件源仓库 Deploy key（勾选写权限）的私钥。

中转程序用 NativeAOT 编译成独立的 exe，不依赖 .NET 运行时。编译插件时会自动发布到输出目录的 `relay\` 里，并一起打进 `latest.zip`。

本地编译需要 .NET 10 SDK，以及 NativeAOT 所需的 Visual Studio C++ 生成工具：

```powershell
cd PluginRepoProxy
dotnet build -c Release
```

工程会优先使用环境变量 `DALAMUD_HOME`；没有设置时，自动使用 `%AppData%\XIVLauncherCN\addon\Hooks\dev\`。

编译产物在 `PluginRepoProxy\bin\` 下的 Release 目录里。在卫月的 `/xlsettings` → 实验性 → 开发插件路径里，填入其中的 `PluginRepoProxy.dll`，然后到 `/xlplugins` → 开发工具里启用。

## 使用和验证

1. 输入 `/pluginrepoproxy` 打开窗口。出口默认是"本机直连（内置中转程序）"，不需要额外准备代理。
   - 想改用自己的代理（本机、局域网或其他能连通的代理），选"自定义代理"，填写地址后点"应用"。
2. 确认中转程序状态显示"运行中"。如果启动失败，窗口里会显示原因；中转程序的日志路径也在窗口里。
3. 点"测试"。这个测试在游戏进程内发出，结果能反映加速器的实际影响；两条路径都会显示"首次"（新建连接）和"复用"（同一连接上的第二个请求）的耗时：
   - **经代理成功**：方案可行；
   - **经代理失败**：到出口的连接被加速器接管了，或者出口本身不可用。用内置中转程序时，把"启动方式"换成"由系统代为启动"再试：有的加速器会连游戏的子进程一起接管。请求记录里一直显示黄色的"回退"，也是同样的原因。
4. 状态显示"已接管：插件仓库 N 个，插件下载 是"后，看请求记录：白名单域名请求的路径应该是绿色的"代理"，状态码 200。
5. 在插件安装器里刷新、更新插件，确认第三方库能正常加载。

## 已知限制（原型阶段）

- 只覆盖 Dalamud 自己的插件仓库、下载和图标请求。其他插件自己发出的网络请求不处理，这是有意的。
- 下载中途断线不会回退，只有建立连接阶段的失败才会回退。
- 每次启动，第一次仓库拉取仍然走原路径（发生在插件加载之前）；本插件随后会补一次刷新。
- 中转程序是未签名的 exe，可能被杀毒软件误报。它的源码在 `PluginRepoProxy.Relay\`，由 CI 编译。
