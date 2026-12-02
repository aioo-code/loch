# Loch

[简体中文](README.zh-CN.md) · [Download for Windows](https://github.com/aioo-code/loch/releases/latest) · [MIT license](LICENSE)

Loch lets Windows users view cameras shared from phone browsers and talk with the people on site. One PC runs a Loch service on the local network. Phones and other Windows PCs join the same numbered channel to share camera views and make one-to-one voice calls. Loch runs on the LAN without an account or a cloud service.

## What you can do

- **Watch cameras together.** Multiple Windows workstations can watch the same phone camera. Switch between cameras in the desktop workbench, rotate the selected view, and check its frame rate and bitrate. Video uses WebRTC H.264.
- **Call from either end.** A Windows user can call the selected phone, and a phone user can call an online desktop in the channel. A call stays connected when you switch cameras. Windows shows incoming call notifications when Loch is in the system tray.
- **Use the phone in a browser or from the home screen.** Open the QR link to join a channel, preview the camera, and switch lenses. You can add the progressive web app (PWA) to the home screen and apply updates from the app.
- **Run a shared service.** Closing the host window sends Loch to the system tray and leaves the service running. Desktops reconnect to the selected service when it comes back online.

## Get started

Use the portable ZIP on **Windows 11 x64**. It includes .NET and the Windows App SDK. Install the system runtimes if they are missing. [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/) · [Microsoft Visual C++ x64 Redistributable](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)

1. Download `Loch-v*-win-x64.zip`, extract the entire archive, and open PowerShell in the extracted folder. [Latest release](https://github.com/aioo-code/loch/releases/latest)
2. Run `.\Start-Loch.ps1`. If the PC has multiple private IPv4 addresses, run `.\Start-Loch.ps1 -Address 192.168.1.10` with the address your phone can reach.
3. On your phone, import and trust the public `bridge-root.cer` from the PC that hosts the service. The launcher on that PC prints the certificate path. On iOS, also enable full trust for the installed root in Certificate Trust Settings. Keep `bridge.pfx` on the host PC.
4. In **服务管理** (Service Management), join an existing service or select **开启本机服务** (Start local service) on the PC that will host it. If Windows Firewall prompts, allow access on the LAN you are using.
5. Select **手机加入** (Join from a phone) on Windows and scan the QR code on the phone. Enter the same channel number on each device and select **加入频道** (Join channel). On the phone, tap **开始共享** (Start sharing) and allow camera access. Keep Loch in the foreground while sharing.
6. Select the phone in the Windows camera list to watch it. To talk, call from either device and accept the call on the other device.

The launcher uses HTTPS port `17360` on the LAN and API port `17361` on loopback. It stores pairings and certificates under `%LOCALAPPDATA%\Loch`. The local HTTPS leaf certificate expires after seven days. To renew it, close Loch, run `.\Start-Loch.ps1 -RenewCertificate`, and trust the new root on the phone.

If PowerShell blocks the downloaded script, verify the ZIP with the SHA-256 file from the release, then run `Unblock-File -LiteralPath .\Start-Loch.ps1` for that file. Then run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Start-Loch.ps1` to start Loch in a new PowerShell session. If an iPhone connects but plays no sound, check its silent mode and media volume.

## Existing device connections

Previously paired devices can still share the phone microphone with Windows or play Windows system audio on the phone. Find them under **旧设备管理** (Legacy Devices) on Windows and **已有设备连接** (Existing Device Connections) in the phone settings.

## Build and test

Install the .NET 10 SDK and Node.js 24 on Windows x64. From the repository root, run these commands in PowerShell.

```powershell
.\tools\Get-LibDataChannel.ps1
npm.cmd --prefix web ci
npm.cmd --prefix web run check
dotnet build src/LanDeviceBridge.Desktop -p:Platform=x64
node --test tests/sound_playback.mjs
```

To build the self-contained Windows ZIP and checksum, run `.\tools\Build-Release.ps1 -Version 0.2.0`.

## Local API

Windows applications and agents can use the loopback API at `127.0.0.1:17361` with `Authorization: Bearer <token>`. `GET /local/v1/devices` lists paired devices and their sharing state. Under `/local/v1/devices/{deviceId}/`, the `video` WebSocket delivers H.264 Annex B and `audio/voice` delivers little-endian PCM16. Set `BRIDGE_LOCAL_TOKEN` when launching the source build for API development. [Development guide and diagnostics in Chinese](docs/development.zh-CN.md)

## Support and license

Report issues with your Windows version, phone browser, and steps to reproduce. Remove pairing data and credentials before attaching logs. [GitHub Issues](https://github.com/aioo-code/loch/issues)

Loch source code is MIT-licensed. The Windows archive includes third-party license notices. [MIT license](LICENSE)
