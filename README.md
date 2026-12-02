# Loch

[English](README.en.md) · [下载 Windows 版](https://github.com/aioo-code/loch/releases/latest) · [MIT 许可证](LICENSE)

Loch 让 Windows 用户通过局域网查看手机摄像头画面，并与现场人员对讲。一台 Windows 电脑运行 Loch 服务，手机通过浏览器加入，其他 Windows 电脑也可加入同一频道，共看现场画面并发起一对一语音通话。Loch 在局域网内运行，无需账号或云服务。

## 功能

- **共看摄像头。** 多台 Windows 管理台可以同时查看同一路手机画面。在摄像头工作台可切换设备、旋转画面，并查看实时帧率和码率。视频采用 WebRTC H.264。
- **双向语音通话。** Windows 可呼叫选中的手机，手机也可呼叫频道内在线的管理台。切换摄像头时通话继续。管理台收起到托盘时，Windows 会显示来电通知。
- **手机浏览器和主屏幕入口。** 扫码即可加入频道、预览本机画面并切换镜头。手机端是可添加到主屏幕的 PWA，也可在页面内应用更新。
- **共享服务。** 关闭服务电脑的管理台窗口时，Loch 收起到托盘，服务继续运行。所选服务恢复在线后，管理台会自动重连。

## 快速开始

免安装 ZIP 适用于 **Windows 11 x64**，内含 .NET 和 Windows App SDK。若系统缺少以下组件，请先安装。 [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/) · [Microsoft Visual C++ x64 运行库](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)

1. 下载 `Loch-v*-win-x64.zip`，完整解压，在解压后的文件夹内打开 PowerShell。 [最新版本](https://github.com/aioo-code/loch/releases/latest)
2. 运行 `.\Start-Loch.ps1`。如果电脑有多个局域网 IPv4 地址，运行 `.\Start-Loch.ps1 -Address 192.168.1.10`，将示例替换为手机能访问的地址。
3. 在手机上导入并信任服务电脑上的公开证书 `bridge-root.cer`。服务电脑的启动脚本会打印证书路径。iOS 还需在「证书信任设置」中启用完全信任。将 `bridge.pfx` 留在服务电脑上。
4. 在「服务管理」加入已有的 Loch 服务，也可以在提供服务的电脑上点「开启本机服务」。若 Windows 防火墙弹出提示，允许目标局域网访问。
5. 在 Windows 上点「手机加入」，用手机扫描二维码。在各设备上输入同一个频道号并选择「加入频道」。在手机上点「开始共享」并允许相机访问。共享时请让手机上的 Loch 保持在前台。
6. 在 Windows 的摄像头列表选择手机即可查看画面。需要对讲时，从任一端发起呼叫，在另一端接听。

启动脚本默认使用局域网 HTTPS 端口 `17360` 和本机 API 端口 `17361`，配对与证书保存在 `%LOCALAPPDATA%\Loch`。本地 HTTPS 叶证书七天到期。关闭 Loch 后运行 `.\Start-Loch.ps1 -RenewCertificate` 可以续发证书，随后在手机上信任新的根证书。

如果 PowerShell 阻止运行下载的脚本，先用 Release 中的 SHA-256 文件核验 ZIP，再对启动脚本执行 `Unblock-File -LiteralPath .\Start-Loch.ps1`。接着运行 `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Start-Loch.ps1`，在新的 PowerShell 会话中启动 Loch。如果 iPhone 已连接却听不到声音，请检查手机的静音模式和媒体音量。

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

运行 `.\tools\Build-Release.ps1 -Version 0.2.0` 可生成 Windows 自包含 ZIP 和校验文件。

## 本机 API

Windows 应用与 Agent 可访问 `127.0.0.1:17361`，通过 `Authorization: Bearer <token>` 鉴权。`GET /local/v1/devices` 返回已配对设备及其共享状态。`/local/v1/devices/{deviceId}/` 下的 `video` WebSocket 提供 H.264 Annex B，`audio/voice` 提供小端 PCM16。从源码启动 Loch 进行 API 开发时，可设置 `BRIDGE_LOCAL_TOKEN`。 [开发、媒体协议与诊断指南](docs/development.zh-CN.md)

## 反馈与许可

反馈问题时请附上 Windows 版本、手机浏览器和复现步骤。上传日志前请移除配对数据和凭据。 [GitHub Issues](https://github.com/aioo-code/loch/issues)

Loch 源码使用 MIT 许可证，Windows 压缩包随附第三方许可证。 [MIT 许可证](LICENSE)
