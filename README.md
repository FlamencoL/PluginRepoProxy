# PluginRepoProxy

在国外玩国服、开着加速器时，让卫月（Dalamud CN）的插件仓库和插件下载链接中，白名单域名的请求走你指定的代理，绕开加速器，其他请求保持原样。

## 为什么需要它

Dalamud 运行在游戏进程 `ffxiv_dx11.exe` 里。加速器按进程接管流量，所以 Dalamud 访问 GitHub 的请求也会被送到国内节点，经常失败。在进程内部绕不开加速器，只能把请求交给进程外的一个代理出口。

## 做了什么

- **只接管 Dalamud 的两类 HttpClient**（通过反射替换，不用 Harmony）：
  - `HappyHttpClient.SharedHttpClient`：插件 zip 下载、插件图标；
  - 每个 `PluginRepository.httpClient`：拉取 pluginmaster。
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

本地编译需要 .NET 10 SDK：

```powershell
cd PluginRepoProxy
dotnet build -c Release
```

工程会优先使用环境变量 `DALAMUD_HOME`；没有设置时，自动使用 `%AppData%\XIVLauncherCN\addon\Hooks\dev\`。

编译产物在 `PluginRepoProxy\bin\` 下的 Release 目录里。在卫月的 `/xlsettings` → 实验性 → 开发插件路径里，填入其中的 `PluginRepoProxy.dll`，然后到 `/xlplugins` → 开发工具里启用。

## 使用和验证

1. 先准备代理：
   - 本机代理（推荐），例如 Clash，监听 `127.0.0.1:7890`。代理软件本身的出站不能被加速器接管；
   - 局域网代理，例如 `http://192.168.x.x:port`；
   - 其他能连通的代理也可以。
2. 输入 `/pluginrepoproxy` 打开窗口，填写代理地址，点"应用"。
3. 点"测试"。这个测试在游戏进程内发出，结果能反映加速器的实际影响：
   - **经代理成功**：游戏进程能连上代理，方案可行；
   - **经代理失败**：到代理的连接可能被加速器接管了，或者代理本身不可用。用的不是本机代理的话，可以在本机跑一个转发程序，改用 `127.0.0.1` 再试。
4. 状态显示"已接管：插件仓库 N 个，插件下载 是"后，看请求记录：白名单域名请求的路径应该是绿色的"代理"，状态码 200。
5. 在插件安装器里刷新、更新插件，确认第三方库能正常加载。

## 已知限制（原型阶段）

- 只覆盖 Dalamud 自己的插件仓库、下载和图标请求。其他插件自己发出的网络请求不处理，这是有意的。
- 下载中途断线不会回退，只有建立连接阶段的失败才会回退。
- 每次启动，第一次仓库拉取仍然走原路径（发生在插件加载之前）；本插件随后会补一次刷新。
- 还没有自带本地转发程序，需要你自己准备代理。
