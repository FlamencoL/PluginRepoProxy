# PluginRepoProxy

让卫月访问插件仓库和下载插件的请求绕开加速器。

在国外玩国服需要开加速器，而加速器按进程接管流量，运行在游戏进程里的卫月访问 GitHub 时也会被送到国内节点，插件仓库经常刷新失败、插件下载不下来。这个插件自带一个独立的中转程序（只监听 `127.0.0.1`，游戏退出时自动退出），把白名单域名（默认为 GitHub 相关域名，可追加）的请求交给它，从本机原出口访问；其他请求不受影响，默认也不影响其他插件的网络请求。中转不通时自动按原路径重试。也可以改用自己的 HTTP 或 SOCKS 代理。

也可以在设置中改为"代理全部请求"，并用排除列表把不想经出口的域名留在原路径；localhost、局域网和 IP 地址始终按原路径发送。

设置中还有一个实验性开关（默认关闭）：让其他插件的请求也按同样的规则经出口发出。它会影响整个游戏进程的默认代理，只对使用默认代理的插件有效。

插件还会把主库插件的简介和说明换成中文机翻，说明末尾保留原文，可在设置中关闭。译文由本仓库的定时任务用 Gemini 生成，存放在 [translations.json](translations.json)，原文改动后自动重新翻译。

默认设置即可使用。输入 `/pluginrepoproxy` 打开设置窗口，状态显示"已接管"即为生效。如果请求记录中一直显示"回退"，将启动方式改为"由系统代为启动"（部分加速器会连同游戏的子进程一起接管）。

中转程序是未签名的 exe，可能被杀毒软件误报。

## 开发与发布

插件本体在 [PluginRepoProxy](PluginRepoProxy)，中转程序在 [PluginRepoProxy.Relay](PluginRepoProxy.Relay)，用 NativeAOT 编译为不依赖 .NET 运行时的 exe，随插件一起打包。

推送 `v` 开头的四位版本标签（如 `v0.2.0.1`）时，自动发布到插件源并创建 Release。插件和中转程序使用同一个版本号，取自标签，发布时不需要改代码。

翻译任务在 [scripts/translate.py](scripts/translate.py)，每天运行一次，需要 secret `TRANSLATE_API_KEY`（Gemini API key）。提示词和国服译名对照表在 [scripts/translate-prompt.md](scripts/translate-prompt.md)。

## 致谢

- [Loskh/ProxyPlugin](https://github.com/Loskh/ProxyPlugin)：为卫月设置代理的插件，本项目的出发点。
- [decorwdyun/FuckDalamudCN](https://github.com/decorwdyun/FuckDalamudCN)：替换卫月内部 HttpClient、翻译主库插件简介的思路参考了它。

## 许可证

本仓库代码以 [AGPL-3.0](LICENSE) 许可证发布。

## 免责声明

本插件为第三方工具，与 Square Enix 及游戏运营方无关，使用风险自负。
