# SmtcEnhanced

SmtcEnhanced 在一个 Windows 后台进程中桥接 Android 和 AirPlay 媒体会话，并为快速设置中的 Windows、Android 和 AirPlay 会话提供统一的自绘卡片。

## 安装与运行

从 [GitHub Releases](https://github.com/EricZhang233/SmtcEnhanced/releases) 下载并运行 `SmtcEnhanced_Setup_<版本>.exe`，然后从开始菜单启动 SmtcEnhanced。

- **Android**需要 WSA-Next。开启开发人员模式，并允许来自本机的 ADB 连接，然后在 Android 应用中播放媒体。
- **AirPlay**需要本机运行 AirPlay 接收软件并安装 [Npcap](https://npcap.com/#download)。从发送设备把媒体播放到本机的接收软件。SmtcEnhanced 读取接收端收到的媒体数据，音频仍由接收软件播放。

默认安装目录为 `%LocalAppData%\Programs\EricSoft\SmtcEnhanced`。程序使用内置的 ADB 客户端和 Android 助手，在当前用户下运行。发布桥接会话后，程序会隐藏对应的 WSA 原生媒体卡片。可用 `--runargs-keep-native-wsa-session` 保留原生卡片。

按 `Win+A` 打开快速设置，可查看当前来源的曲目、封面、进度和播控。不可用的按钮会置灰。进度条两侧提供快退、快进，下方左右分别显示已播时间和总时长。Windows 和 Android 播放器公开跳转能力时可拖动进度条，AirPlay 进度条用于显示。Android 与 AirPlay 的禁止回控按钮相互独立，按下后会拦截该来源的播放命令，媒体信息继续更新。重启后按启动参数初始化。

| 深色模式 · 嘘月 | 浅色模式 · 左右盲 |
| --- | --- |
| ![深色 Win+A 自绘卡片，显示ヨルシカ的《嘘月》与 EP《創作》的封面](docs/quick-settings-usotsuki.png) | ![浅色 Win+A 自绘卡片，显示ヨルシカ的《左右盲》与同名单曲封面](docs/quick-settings-left-right.png) |

截图使用 Windows SMTC 示例会话，曲目信息和封面取自对应的发行版本。 [《嘘月》](https://music.apple.com/jp/album/%E5%98%98%E6%9C%88/1546186120?i=1546186126) · [《左右盲》](https://music.apple.com/jp/album/%E5%B7%A6%E5%8F%B3%E7%9B%B2/1674468308?i=1674468314)

Windows 或 Android 播放器缺少原生快退或快进、但支持定位时，对应按钮会后退或前进 10 秒。

AirPlay 卡片的标题行显示发送设备名和 `AirPlay`。设备没有提供名称时，显示 `SmtcEnhanced · AirPlay`。

只要 AirPlay 控制连接仍在，暂停时也保留卡片。发送端拆除或关闭连接后才撤下会话。

点击封面会优先激活播放应用已有的窗口。没有找到对应窗口时，SmtcEnhanced 会尝试打开该应用在 Windows 注册的入口。WSA 回控开关独立于此操作。

应用和快捷方式统一注册为 `SmtcEnhanced`。其他 Windows 应用可通过 `GlobalSystemMediaTransportControlsSession.SourceAppUserModelId` 识别桥接会话。Android 默认为 `SmtcEnhanced.WSA`，回退标识为 `SmtcEnhanced`。AirPlay 为 `SmtcEnhanced.AirPlay`。打开 Android 会话对应的应用可启动 `shell:AppsFolder\SmtcEnhanced`，或调用 `SmtcEnhanced.exe --open-activity`。

快速设置集成使用 Windows 的 XAML Diagnostics，跟随系统当前选中的会话。遇到无法识别的系统模板，或同一应用有多个会话且无法确定当前会话时，会回退到系统卡片。

升级沿用已登记的安装目录。可在 Windows 设置中卸载，并选择是否保留重连设置。卸载会清除产品的登录自启项，并强制结束安装目录内仍在运行的进程或经确认占用待删除文件的进程。

## 登录自启与重连设置

首次安装默认勾选「登录 Windows 时启动」。可在安装界面取消，静默安装时可用 `--startup` 或 `--no-startup` 指定。升级默认沿用系统中现有的自启状态。

在安装目录中通过 PowerShell 运行设置命令。每次执行一项，正在运行的桥接实例继续使用它启动时的设置。

| 参数 | 作用 |
| --- | --- |
| `--setting-startup=enable` | 为当前 Windows 用户启用登录自启。 |
| `--setting-startup=disable` | 取消当前用户的登录自启。 |
| `--setting-disconnect-sec=N` | 保存最大重连退避间隔，范围为 1–3600 秒，默认 30 秒。 |

省略等号或留空等号后的值可查询设置。自启返回 `enable` 或 `disable`，重连间隔返回秒数。

~~~powershell
.\SmtcEnhanced.exe --setting-startup | Out-Default
.\SmtcEnhanced.exe --setting-disconnect-sec= | Out-Default
~~~

登录自启以 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 中的 `SmtcEnhanced` 为准。程序正常启动时会修正该项中的 EXE 路径并保留参数。重连间隔保存在 `HKCU\Software\EricSoft\SmtcEnhanced` 的 `DisconnectSeconds` 值中。

## 单次运行参数

以下参数只影响本次运行。可在安装目录运行 `SmtcEnhanced.exe` 并附加所需参数。

| 参数 | 作用 |
| --- | --- |
| `--runargs-device=PORT` | 指定本机 ADB 端口，也可写成 `--runargs-device=127.0.0.1:PORT`。默认自动发现。 |
| `--runargs-disconnect-sec=N` | 临时覆盖最大重连退避间隔。 |
| `--runargs-airplay-disconnect-sec=N` | 设置 AirPlay 会话断开判定时间，默认 5 秒。 |
| `--runargs-no-android` | 禁用 Android 桥接。 |
| `--runargs-no-airplay` | 禁用 AirPlay 桥接。 |
| `--runargs-no-control` | 关闭媒体控制回传。 |
| `--runargs-no-timeline` | 关闭进度时间轴。 |
| `--runargs-keep-native-wsa-session` | 保留 WSA 原生媒体卡片。 |
| `--runargs-resume-session` | 启动后立即尝试接入现有会话。 |
| `--runargs-stop` | 让后台实例退出并清理桥接会话。 |
| `--runargs-verbose` | 同时将诊断信息写入标准错误。 |
| `--runargs-no-dialogs` | 关闭错误对话框。 |

## 排查

- 播放后未出现媒体卡片时，确认 WSA 已运行、开发人员模式已开启，并检查 ADB 授权。WSA 偶尔会漏报原生卡片，桥接可能要等到下一次探测才显示会话。
- 媒体面板中的控制缺失或无效时，检查 Android 应用是否在其 Media Session 中公开了对应操作。
- AirPlay 卡片需要接收软件收到支持的明文 RTSP/DMAP 媒体数据。回控取决于发送设备的 DACP 支持。
- 日志和经 DPAPI 加密的 ADB 密钥放在 `%TEMP%\EricSoft\SmtcEnhanced`。清理缓存后，WSA 可能会要求重新授权 ADB。

## 源码与发布

Windows 后台程序位于 `SmtcEnhanced.cs`，AirPlay 后端位于 `AirPlayBackend.cs` 和 `AirPlaySession.cs`，Android 助手位于 `WsaAndroidMedia.java`，安装器配置位于 `installer/installer.yaml`。项目构建时会用 Java 编译器和 D8 生成并嵌入 DEX。构建环境需要 JDK 17 或更新版本，以及包含 Android 35 平台和 Build Tools 36.0.0 的 Android SDK。

应用和安装器版本由 `Version.cs` 统一定义。在 GitHub 发布与版本匹配的小写 `v<版本>` 标签对应的 Release 后，GitHub Actions 构建 Android 助手和 Windows 桥接程序，再上传 x64 Setup。上传成功后，工作流采用 `.releasenote.md` 的第一行作为 Release 标题，其余内容作为正文。

本地构建使用同一个入口。生成 Setup 还需要 PowerShell 7.3 或更新版本、Visual Studio C++ 构建工具和 Windows SDK。

```powershell
pwsh.exe -NoProfile -File .\installer\build.ps1 -DestinationDirectory .\dist
```

## 许可证

SmtcEnhanced 采用 [GNU GPL v3.0](LICENSE)，SPDX 标识为 `GPL-3.0-only`。Playhead 采用 [MIT 许可证](LICENSE.Playhead)。安装器源码与许可证位于 [installer](installer)。上游版本为 [EricSoftInstaller v1.0.0](https://github.com/EricZhang233/EricSoftInstaller/tree/8ff650f8fcbe345c71547ad5b26c95340a313953)。

Android 桥接使用 [AOSP ADB 协议](https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/android14-release/protocol.txt)。
