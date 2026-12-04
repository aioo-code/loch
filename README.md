# Loch

[English](README.en.md) · [下载 Windows 版](https://github.com/aioo-code/loch/releases/latest) · [MIT 许可证](LICENSE)

Loch 是面向 Windows 和手机的局域网频道工作台。一台 Windows 电脑运行服务，手机通过浏览器加入，其他 Windows 电脑也可加入同一频道。成员可以共看多路直播、发起一对一语音通话、聊天和分享文件。基础频道功能无需账号或云服务。

## 功能

- **多路直播。** Windows 可切换单路与多路。两路并排，三路及以上时可点小画面切换主画面。画面浮动工具栏提供旋转、全屏和实时帧率、码率。视频采用 WebRTC H.264。
- **双向语音通话。** Windows 可呼叫选中的手机，手机也可呼叫频道内在线的管理台。切换摄像头时通话继续。管理台收起到托盘时，Windows 会显示来电通知。
- **频道聊天和附件。** 桌面与手机可发送文字、图片、文档、音视频和压缩包。桌面聊天栏铺满右侧内容区，点文件名可交给 Windows 关联应用打开。
- **手机浏览器和主屏幕入口。** 扫码即可加入频道、预览本机画面并切换镜头。手机端是可添加到主屏幕的 PWA，也可在页面内应用更新。
- **共享服务。** 关闭服务电脑的管理台窗口时，Loch 收起到托盘，服务继续运行。所选服务恢复在线后，管理台会自动重连。

## 快速开始

**Windows 11 x64** 提供 MSI 安装包与免安装 ZIP，两个版本均内含 .NET 和 Windows App SDK。若系统缺少以下组件，请先安装。 [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/) · [Microsoft Visual C++ x64 运行库](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)

- **MSI**。运行 `Loch-v*-win-x64.msi`，安装后从开始菜单打开 **Loch**。 [最新版本](https://github.com/aioo-code/loch/releases/latest)
- **免安装 ZIP**。完整解压 `Loch-v*-win-x64.zip`，在该目录用 PowerShell 运行 `.\Start-Loch.ps1`。电脑有多个局域网 IPv4 地址时，传入 `-Address 192.168.1.10`，将示例替换为手机能访问的地址。 [最新版本](https://github.com/aioo-code/loch/releases/latest)

1. 在手机上导入并信任服务电脑上的公开证书 `bridge-root.cer`。启动脚本会打印路径。MSI 安装版的证书可在 `%LOCALAPPDATA%\Loch\Portable` 下按服务电脑的 IPv4 地址找到。iOS 还需在「证书信任设置」中启用完全信任。将 `bridge.pfx` 留在服务电脑上。
2. 在「服务管理」加入已有的 Loch 服务，也可以在提供服务的电脑上点「开启本机服务」。若 Windows 防火墙弹出提示，允许目标局域网访问。
3. 在 Windows 工作台选择「加入频道」并输入频道号，或用左侧栏的「+」新建频道。在「服务管理 → 手机直播入口」打开二维码并用手机扫码。在手机上加入同一频道，点「开始共享」并允许相机访问。共享时请让手机上的 Loch 保持在前台。
4. 在 Windows 点标题栏的成员头像，选择直播或通话设备。鼠标悬停在画面上可打开工具栏。需要对讲时，从任一端发起呼叫，在另一端接听。

新建频道号默认 8 位，可在「设置」中调整为 1–8 位。

启动脚本默认使用局域网 HTTPS 端口 `17360` 和本机 API 端口 `17361`，配对与证书保存在 `%LOCALAPPDATA%\Loch`。本地 HTTPS 叶证书七天到期。关闭 Loch 后运行 `.\Start-Loch.ps1 -RenewCertificate` 可以续发证书，随后在手机上信任新的根证书。

如果 PowerShell 阻止运行下载的脚本，先用 Release 中的 SHA-256 文件核验 ZIP，再对启动脚本执行 `Unblock-File -LiteralPath .\Start-Loch.ps1`。接着运行 `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Start-Loch.ps1`，在新的 PowerShell 会话中启动 Loch。如果 iPhone 已连接却听不到声音，请检查手机的静音模式和媒体音量。

## Codex 频道消息

Windows 安装并登录 Codex 后，在 Loch 解压目录运行 `.\Start-LochCodex.ps1 -Install`。有多个网卡时传入 `-Address <局域网 IPv4>`。如果已经从普通入口启用了 Loch 服务，请先在 Loch 停止本机服务。安装后使用开始菜单「Loch - Codex」打开共享 App Server 和独立 Codex 窗口。

从左侧「频道管理」为人员生成链接和二维码，或为 Codex 复制加入指令。人员可在手机打开邀请，也可从桌面「加入频道 → 使用人员邀请」加入。成员的头像显示在窗口标题栏，点击可查看成员与会话状态。将 Codex 指令粘贴到从「Loch - Codex」打开的目标会话，也可以通过 `$loch-channel` 创建或加入频道。

发送时可选择「仅频道」或目标 Codex 会话。Codex 的回复自动回到频道，追问可沿用上次的接收方。JPEG、PNG 和 WebP 随消息作为图片投递，其他附件以 Windows 服务主机上的文件路径随消息投递。 [局域网接入与验证](docs/development.zh-CN.md#codex-频道消息) · [架构定案](docs/adr/0003-shared-codex-channel.md)

## 已有设备连接

已配对的设备仍可将手机麦克风共享给 Windows，或在手机上收听 Windows 系统声音。Windows 上的入口是「旧设备管理」，手机上的入口是设置中的「已有设备连接」。

## 构建与测试

在 Windows x64 上安装 .NET 10 SDK 和 Node.js 24，然后在仓库根目录打开 PowerShell 运行以下命令。

```powershell
.\tools\Get-LibDataChannel.ps1
npm.cmd --prefix web ci
npm.cmd --prefix web run check
dotnet build src/LanDeviceBridge.Desktop -p:Platform=x64
node --test tests/sound_playback.mjs
```

运行 `.\tools\Build-Release.ps1 -Version 0.3.0` 可生成 Windows 自包含 ZIP 和 SHA-256 校验文件。安装 Python 3 后，可运行 `.\tools\Build-Msi.ps1 -Version 0.3.0` 用 Windows 自带的打包工具从该 ZIP 生成 MSI 和对应校验文件。

## 本机 API

Windows 应用与 Agent 可访问 `127.0.0.1:17361`，通过 `Authorization: Bearer <token>` 鉴权。`GET /local/v1/devices` 返回已配对设备及其共享状态。`/local/v1/devices/{deviceId}/` 下的 `video` WebSocket 提供 H.264 Annex B，`audio/voice` 提供小端 PCM16。从源码启动 Loch 进行 API 开发时，可设置 `BRIDGE_LOCAL_TOKEN`。 [开发、媒体协议与诊断指南](docs/development.zh-CN.md)

## 反馈与许可

反馈问题时请附上 Windows 版本、手机浏览器和复现步骤。上传日志前请移除配对数据和凭据。 [GitHub Issues](https://github.com/aioo-code/loch/issues)

Loch 源码使用 MIT 许可证，Windows 压缩包随附第三方许可证。 [MIT 许可证](LICENSE)
