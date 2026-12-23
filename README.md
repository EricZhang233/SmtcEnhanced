<div align="center">

<img src="ico.png" width="64" height="64" alt="SmtcEnhanced 图标" />
<h1>SmtcEnhanced</h1>
<p><strong>Windows 控制中心媒体卡片</strong></p>
<p>
<a href="https://github.com/EricZhang233/SmtcEnhanced/releases/latest"><img alt="version" src="https://img.shields.io/github/v/release/EricZhang233/SmtcEnhanced?label=version&amp;color=512BD4" /></a>
<a href="https://github.com/EricZhang233/SmtcEnhanced/releases/latest"><img alt="downloads" src="https://img.shields.io/github/downloads/EricZhang233/SmtcEnhanced/total?label=downloads&amp;color=0078D4" /></a>
<a href="https://github.com/EricZhang233/SmtcEnhanced/stargazers"><img alt="stars" src="https://img.shields.io/github/stars/EricZhang233/SmtcEnhanced?label=stars&amp;color=E3B341" /></a>
</p>
<p>
<a href="https://www.microsoft.com/windows"><img alt="Windows 11 x64" src="https://img.shields.io/badge/Windows-11%20x64-0078D4?logo=microsoft" /></a>
<img alt="实现：Windows Native" src="https://img.shields.io/badge/Implementation-Windows%20Native-0078D4?logo=windows" />
<a href="LICENSE"><img alt="GPL v3" src="https://img.shields.io/badge/License-GPLv3-blue.svg?logo=gnu" /></a>
</p>
<p>
<a href="#卡片功能">卡片功能</a> • <a href="#快速开始">快速开始</a> • <a href="#跨端扩展">跨端扩展</a> • <a href="#设置与卸载">设置与卸载</a> • <a href="#常见问题">常见问题</a>
</p>

<img src=".github/readme_res/banner.png" width="80%" alt="SmtcEnhanced 宣传头图，展示统一播控、进度调节、应用唤醒和跨端桥接" />

</div>

---

SmtcEnhanced 为 Windows 11 控制中心提供统一的自绘媒体卡片。平时用浏览器或播放器听歌、看视频，只要应用将播放信息发布给 Windows，启动 SmtcEnhanced 后就能使用新版卡片。Android 和 AirPlay 扩展还能把其他来源的播放会话接进控制中心。

## 卡片功能

- **查看播放信息**：左侧显示封面，右侧显示曲名、歌手、专辑、已播时间和总时长。卡片跟随 Windows 浅色与深色主题。
- **直接控制播放**：支持播放、暂停、上下曲、快退和快进。播放器支持定位时可以拖动进度条。支持定位但未提供快退或快进时，相应按钮会跳转 10 秒。不可用的操作会置灰。
- **在应用间切换**：有多个媒体会话时，用卡片右上角的按钮切换。不同来源共用相同布局。
- **返回播放窗口**：点击 Windows 或 Android 会话的封面，优先激活已有窗口。找不到对应窗口时，会尝试打开应用在 Windows 注册的入口。

<p align="center">
<img src=".github/readme_res/quick-settings-usotsuki.png" width="45%" alt="深色控制中心媒体卡片，显示ヨルシカ的《嘘月》与 EP《創作》的封面" />
<img src=".github/readme_res/quick-settings-left-right.png" width="45%" alt="浅色控制中心媒体卡片，显示ヨルシカ的《左右盲》与同名单曲封面" />
</p>

截图使用 Windows SMTC 示例会话，曲目信息和封面取自对应的发行版本。 [《嘘月》](https://music.apple.com/jp/album/%E5%98%98%E6%9C%88/1546186120?i=1546186126) · [《左右盲》](https://music.apple.com/jp/album/%E5%B7%A6%E5%8F%B3%E7%9B%B2/1674468308?i=1674468314)

## 快速开始

1. 在 **Windows 11 x64** 上，从 [GitHub Releases](https://github.com/EricZhang233/SmtcEnhanced/releases/latest) 下载并运行 `SmtcEnhanced_Setup_<版本>.exe`。
2. 从开始菜单启动 SmtcEnhanced。程序在后台运行。
3. 用平时的 Windows 播放器或浏览器播放媒体，按 `Win+A` 打开控制中心。

完成这三步即可使用 Windows 媒体卡片。想把 Android 或 AirPlay 播放也接进来，可以按下方说明启用对应扩展。

## 后台更新

安装版启动后会检查 GitHub 最新正式版，之后每 6 小时检查一次。发现新版本时，Windows 11 通知中心会显示版本号和 Release 标题。只有点击「立即更新」才会下载安装包。应用核对版本、文件大小、SHA-256 和安装包信息后静默升级并重新启动。

选择「稍后提醒」会将这个版本的提醒推迟 24 小时，之后在下一次后台检查时提醒。选择「忽略此版本」不会影响后续版本。通知按钮和命令行共用同一份设置。运行 `SmtcEnhanced.exe -help` 查看更新命令。

提醒记录保存在 `%TEMP%\EricSoft\SmtcEnhanced\update-reminder.yaml`。清理该文件后，下次检查时会重新提醒可用版本。

下载、校验或安装失败时，由 SmtcEnhanced 显示失败通知。安装程序退出并报告失败后，更新助手会唤醒仍在运行的应用，或重新启动已登记的应用。通知会显示安装程序返回的错误码，点击「重试」可重新检查并更新。安装包在安装程序退出后清理，后台检查也会清理上次中断遗留的安装包和更新助手。

## 跨端扩展

### Android

在 WSA-Next 中开启开发人员模式，允许来自本机的 ADB 连接，然后用 Android 应用播放媒体。卡片显示容器内的应用图标和名称，并标注 `Android`。播放器支持时，可以拖动进度条或点封面返回应用。

### AirPlay

在电脑上运行 AirPlay 接收软件并安装 [Npcap](https://npcap.com/#download)，然后从发送设备选择电脑上的接收器。音频继续由接收软件播放，SmtcEnhanced 将曲目信息显示在控制中心。卡片标注 `AirPlay` 并优先显示发送设备名。进度条用于查看进度，回控取决于发送设备的支持。

## 设置与卸载

- **登录自启**：首次安装默认勾选「登录 Windows 时启动」，可在安装界面取消。升级沿用原有选择。
- **升级**：运行新版安装包，会继续使用原安装目录。默认位置为 `%LocalAppData%\Programs\EricSoft\SmtcEnhanced`。
- **卸载**：在「设置 → 应用 → 已安装的应用」中卸载 SmtcEnhanced，可选择是否保留重连设置。

<details>
<summary>命令行设置与运行参数</summary>

在安装目录运行以下命令。设置项一次执行一项，启动参数只影响本次运行。静默安装时可用 `--startup` 或 `--no-startup` 指定登录自启。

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

用 `SmtcEnhanced.exe` 启动时还可以附加以下参数。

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

</details>

## 常见问题

- **登录 Windows 后没有自动启动**：在安装目录打开 PowerShell，运行 `./SmtcEnhanced.exe --setting-startup=enable`，为当前用户开启登录自启。
- **控制中心没有媒体卡片**：确认 SmtcEnhanced 已启动，并检查播放器是否会向 Windows 提供媒体会话。可以先用另一个播放器或浏览器测试。
- **有时仍看到系统卡片**：当当前 Windows 模板无法识别，或同一应用的多个会话无法准确区分时，会保留系统卡片。
- **Android 没出现**：确认 WSA-Next 正在运行，开发人员模式和本机 ADB 授权已开启。WSA 偶尔会延迟报告会话。
- **AirPlay 有声音，卡片无信息或无法回控**：卡片需要接收端能提供支持的媒体数据，能否回控也取决于发送端。
- **需要查看日志**：日志位于 `%TEMP%\EricSoft\SmtcEnhanced`。清理该目录后，WSA 可能会要求重新授权 ADB。

## 许可证

SmtcEnhanced 采用 [GNU GPL v3.0](LICENSE)，SPDX 标识为 `GPL-3.0-only`。Playhead 采用 [MIT 许可证](LICENSE.Playhead)。[打包脚本](installer/build.ps1) 使用 Git 拉取 [EricSoftInstaller v1.0.1](https://github.com/EricZhang233/EricSoftInstaller/tree/v1.0.1)，安装器采用 [MIT 许可证](https://github.com/EricZhang233/EricSoftInstaller/blob/v1.0.1/LICENSE)。

Android 桥接使用 [AOSP ADB 协议](https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/android14-release/protocol.txt)。
