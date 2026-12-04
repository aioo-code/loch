# Loch

[简体中文](README.md) · [Download for Windows](https://github.com/aioo-code/loch/releases/latest) · [MIT license](LICENSE)

Loch is a LAN channel workbench for Windows and phones. One Windows PC runs the service, and phones join from their browsers. Members on the same channel can watch multiple live cameras, make one-to-one voice calls, chat, and share files. The core channel features work without an account or a cloud service.

## What you can do

- **Watch multiple live cameras.** Switch between a single feed and a split view. Two feeds sit side by side. With three or more, select a smaller view to make it the main view. The floating toolbar offers rotation, full screen, frame rate, and bitrate. Video uses WebRTC H.264.
- **Call from either end.** A Windows user can call the selected phone, and a phone user can call an online desktop in the channel. A call stays connected when you switch cameras. Windows shows incoming call notifications when Loch is in the system tray.
- **Chat and share attachments.** Send text, images, documents, audio, video, and archives from Windows or a phone. The desktop chat fills the right side. Select a file to open it with its associated Windows app.
- **Use the phone in a browser or from the home screen.** Open the QR link to join a channel, preview the camera, and switch lenses. You can add the progressive web app (PWA) to the home screen and apply updates from the app.
- **Run a shared service.** Closing the host window sends Loch to the system tray and leaves the service running. Desktops reconnect to the selected service when it comes back online.

## Get started

**Windows 11 x64** is available as an MSI installer and a portable ZIP. Both include .NET and the Windows App SDK. Install the system runtimes if they are missing. [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/) · [Microsoft Visual C++ x64 Redistributable](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)

- **MSI**. Run `Loch-v*-win-x64.msi`, then open **Loch** from the Start menu. [Latest release](https://github.com/aioo-code/loch/releases/latest)
- **Portable ZIP**. Extract all of `Loch-v*-win-x64.zip` and run `.\Start-Loch.ps1` from that folder. If the PC has multiple private IPv4 addresses, pass `-Address 192.168.1.10` with the address your phone can reach. [Latest release](https://github.com/aioo-code/loch/releases/latest)

1. On your phone, import and trust the public `bridge-root.cer` from the host PC. The launcher prints the certificate path. For the MSI install, look under `%LOCALAPPDATA%\Loch\Portable` in the directory for the host's IPv4 address. On iOS, also enable full trust for the installed root in Certificate Trust Settings. Keep `bridge.pfx` on the host PC.
2. In **服务管理** (Service Management), join an existing service or select **开启本机服务** (Start local service) on the PC that will host it. If Windows Firewall prompts, allow access on the LAN you are using.
3. Select **加入频道** (Join channel) in the Windows workbench or use **+** in the sidebar to create a channel. In **服务管理** (Service management), select **手机直播入口** (Phone live video) and scan the QR code. Join the same channel on the phone, select **开始共享** (Start sharing), and allow camera access. Keep Loch in the foreground while sharing.
4. Select the member avatars in the Windows title bar to choose a video or call device. Hover over the video to reveal its toolbar. Call from either device and accept the call on the other.

New channel numbers have eight digits by default. You can set their length from one to eight digits in **设置** (Settings).

The launcher uses HTTPS port `17360` on the LAN and API port `17361` on loopback. It stores pairings and certificates under `%LOCALAPPDATA%\Loch`. The local HTTPS leaf certificate expires after seven days. To renew it, close Loch, run `.\Start-Loch.ps1 -RenewCertificate`, and trust the new root on the phone.

If PowerShell blocks the downloaded script, verify the ZIP with the SHA-256 file from the release, then run `Unblock-File -LiteralPath .\Start-Loch.ps1` for that file. Then run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Start-Loch.ps1` to start Loch in a new PowerShell session. If an iPhone connects but plays no sound, check its silent mode and media volume.

## Existing device connections

Previously paired devices can still share the phone microphone with Windows or play Windows system audio on the phone. Find them under **旧设备管理** (Legacy Devices) on Windows and **已有设备连接** (Existing Device Connections) in the phone settings.

## Codex channel messages

Install Codex and sign in on Windows. In the extracted Loch folder, run `.\Start-LochCodex.ps1 -Install`. Pass `-Address <LAN IPv4>` if Windows has several adapters. If Loch is already running its local service from the regular entry point, stop that service in Loch. Use the **Loch - Codex** Start menu entry to launch a dedicated desktop window on the shared App Server.

Use **频道管理** (Manage channels) in the sidebar to invite people with a link or QR code, or to copy an instruction for the target chat in the **Loch - Codex** window. On Windows, select the avatars in the title bar to see the member list and the status of connected Codex sessions.

Send a message to the channel or to selected Codex sessions. Replies return to the channel, and you can reuse the same recipients for follow-ups. JPEG, PNG, and WebP are delivered as images. Other attachments are referenced by their file paths on the Windows host. [Setup and verification](docs/development.zh-CN.md#codex-频道消息)

## Build and test

Install the .NET 10 SDK and Node.js 24 on Windows x64. From the repository root, run these commands in PowerShell.

```powershell
.\tools\Get-LibDataChannel.ps1
npm.cmd --prefix web ci
npm.cmd --prefix web run check
dotnet build src/LanDeviceBridge.Desktop -p:Platform=x64
node --test tests/sound_playback.mjs
```

To build the self-contained Windows ZIP and its SHA-256 checksum, run `.\tools\Build-Release.ps1 -Version 0.3.0`. With Python 3 installed, run `.\tools\Build-Msi.ps1 -Version 0.3.0` to build a standalone MSI and checksum from the verified ZIP using the Windows packaging tools.

## Local API

Windows applications and agents can use the loopback API at `127.0.0.1:17361` with `Authorization: Bearer <token>`. `GET /local/v1/devices` lists paired devices and their sharing state. Under `/local/v1/devices/{deviceId}/`, the `video` WebSocket delivers H.264 Annex B and `audio/voice` delivers little-endian PCM16. Set `BRIDGE_LOCAL_TOKEN` when launching the source build for API development. [Development guide and diagnostics in Chinese](docs/development.zh-CN.md)

## Support and license

Report issues with your Windows version, phone browser, and steps to reproduce. Remove pairing data and credentials before attaching logs. [GitHub Issues](https://github.com/aioo-code/loch/issues)

Loch source code is MIT-licensed. The Windows archive includes third-party license notices. [MIT license](LICENSE)
