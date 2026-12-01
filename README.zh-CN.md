# Loch

[English](README.md) · [下载 Windows 版](https://github.com/aioo-code/loch/releases/latest) · [MIT 许可证](LICENSE)

Loch 在局域网内直连 Windows 与手机浏览器。把手机当作电脑的摄像头或麦克风，在手机上收听电脑声音，或让 Windows 上的应用与 Agent 读取已共享的摄像头和麦克风。配对和媒体传输均在局域网内完成，无需账号、云服务或中继。

## 界面截图

<table>
  <tr>
    <th scope="col">Windows 桌面端</th>
    <th scope="col">手机 PWA</th>
  </tr>
  <tr>
    <td><img src="docs/images/desktop.png" alt="Loch 在 Windows 上向已配对的演示手机共享电脑声音" width="640"></td>
    <td><img src="docs/images/phone.png" alt="手机 PWA 正在收听电脑声音，页面上还可以控制摄像头和麦克风" width="220"></td>
  </tr>
</table>

截图来自演示配对。

## 功能

- 支持扫描二维码或输入六位短码。配对会在重启后保留，任一端均可移除。一台电脑可连接多部手机，一部手机也可连接多台电脑。
- 在 Windows 上预览手机摄像头。视频使用 WebRTC H.264，支持三档画质、画面旋转、实时帧率和码率。
- 在电脑上监听手机麦克风，或在手机上收听电脑系统声音。电脑扬声器静音时也可收听，手机可为每台电脑单独调节收听音量。
- 其他 Windows 进程可通过带鉴权的本机接口，订阅正在共享的摄像头或麦克风。

## 快速开始

免安装 ZIP 适用于 **Windows 11 x64**，内含 .NET 和 Windows App SDK。若系统缺少以下组件，请先安装。 [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/) · [Microsoft Visual C++ x64 运行库](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)

1. 下载 `Loch-v*-win-x64.zip`，完整解压，在解压后的文件夹内打开 PowerShell。 [最新版本](https://github.com/aioo-code/loch/releases/latest)
2. 运行 `.\Start-Loch.ps1`。如果电脑有多个局域网 IPv4 地址，运行 `.\Start-Loch.ps1 -Address 192.168.1.10`，将示例替换为手机能访问的地址。
3. 在手机上导入并信任脚本输出路径中的公开证书 `bridge-root.cer`。iOS 还需在「证书信任设置」中启用完全信任。将 `bridge.pfx` 留在电脑上。
4. 两端接入同一局域网后，在 Loch 中点「添加设备」。手机扫码，或打开脚本输出的 HTTPS 地址并输入六位短码。若 Windows 防火墙弹出提示，允许专用网络访问。从任一端开启摄像头、麦克风或电脑声音，并在手机上确认浏览器提示。

启动脚本默认使用局域网 HTTPS 端口 `17360` 和本机 API 端口 `17361`，配对与证书保存在 `%LOCALAPPDATA%\Loch`。本地 HTTPS 叶证书七天到期。关闭 Loch 后运行 `.\Start-Loch.ps1 -RenewCertificate` 可以续发证书，随后在手机上信任新的根证书。

如果 PowerShell 阻止运行下载的脚本，先用 Release 中的 SHA-256 文件核验 ZIP，再对该文件执行 `Unblock-File -LiteralPath .\Start-Loch.ps1`。 接着运行 `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Start-Loch.ps1`，在新的 PowerShell 会话中启动 Loch。如果 iPhone 已连接却听不到声音，请检查手机的静音模式和媒体音量。

## 构建与测试

在 Windows x64 上安装 .NET 10 SDK 和 Node.js 24，然后在仓库根目录打开 PowerShell 运行以下命令。

```powershell
.\tools\Get-LibDataChannel.ps1
npm --prefix web ci
npm --prefix web run check
dotnet build src/LanDeviceBridge.Desktop -p:Platform=x64
node --test tests/sound_playback.mjs
```

运行 `.\tools\Build-Release.ps1 -Version 0.1.0` 可生成 Windows 自包含 ZIP 和校验文件。

本机 API 位于 `127.0.0.1:17361`，通过 `Authorization: Bearer <token>` 鉴权。`GET /local/v1/devices` 返回设备和共享状态。`/local/v1/devices/{deviceId}/` 下的 `video` WebSocket 提供 H.264 Annex B，`audio/voice` 提供小端 PCM16。接入应用或 Agent 时可从源码启动并设置 `BRIDGE_LOCAL_TOKEN`。 [开发、媒体协议与诊断指南](docs/development.zh-CN.md)

## 反馈与许可

反馈问题时请附上 Windows 版本、手机浏览器和复现步骤。上传日志前请移除配对数据和凭据。 [GitHub Issues](https://github.com/aioo-code/loch/issues)

Loch 源码使用 MIT 许可证，Windows 压缩包随附第三方许可证。 [MIT 许可证](LICENSE)
