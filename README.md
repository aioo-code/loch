# Loch

[简体中文](README.zh-CN.md) · [Download for Windows](https://github.com/aioo-code/loch/releases/latest) · [MIT license](LICENSE)

Loch pairs a Windows PC with a phone browser over your local network. Use the phone as a camera or microphone, listen to PC audio on the phone, or connect a local application or agent to the shared camera and microphone. Pairing and media work directly on the LAN with no account, cloud service, or relay.

## Screenshots

<table>
  <tr>
    <th scope="col">Windows desktop</th>
    <th scope="col">Phone PWA</th>
  </tr>
  <tr>
    <td><img src="docs/images/desktop.png" alt="Loch for Windows sharing PC audio with a paired demo phone" width="640"></td>
    <td><img src="docs/images/phone.png" alt="Loch phone PWA receiving PC audio and displaying camera and microphone controls" width="220"></td>
  </tr>
</table>

The screenshots show a demo pairing in the current Chinese-language interface.

## What you can do

- Join a shared Loch service from multiple desktops and watch cameras in the same numbered channel.
- Existing device connections survive restarts and can be removed from the device list.
- View the phone camera on Windows over WebRTC H.264 with three quality presets, preview rotation, live frame rate, and bitrate.
- Listen to the phone microphone on Windows, or listen to Windows system audio on the phone, including while the PC speakers are muted. The phone can set a separate listening volume for each PC.
- Subscribe to a shared camera or microphone from another process through the authenticated Windows loopback API.

## Get started

Use the portable ZIP on **Windows 11 x64**. It includes .NET and the Windows App SDK. Install the system runtimes if they are missing. [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/) · [Microsoft Visual C++ x64 Redistributable](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)

1. Download `Loch-v*-win-x64.zip`, extract the entire archive, and open PowerShell in the extracted folder. [Latest release](https://github.com/aioo-code/loch/releases/latest)
2. Run `.\Start-Loch.ps1`. If the PC has multiple private IPv4 addresses, run `.\Start-Loch.ps1 -Address 192.168.1.10` with the address your phone can reach.
3. On your phone, import and trust the public `bridge-root.cer` at the path printed by the script. On iOS, also enable full trust for the installed root in Certificate Trust Settings. Keep `bridge.pfx` on the PC.
4. On one PC, select **开启本机服务** (Start local service). On additional desktops, join that same Loch service. If Windows Firewall prompts, allow access on the LAN you are using.
5. Select **打开手机端** (Open phone page). Scan the QR code on the phone, enter the same channel number on both ends, and choose **共享到频道** (Share to channel) on the phone. Existing device connections can continue to use microphone and PC audio sharing.

The launcher uses HTTPS port `17360` on the LAN and API port `17361` on loopback. It stores pairings and certificates under `%LOCALAPPDATA%\Loch`. The local HTTPS leaf certificate expires after seven days. To renew it, close Loch, run `.\Start-Loch.ps1 -RenewCertificate`, and trust the new root on the phone.

If PowerShell blocks the downloaded script, verify the ZIP with the SHA-256 file from the release, then run `Unblock-File -LiteralPath .\Start-Loch.ps1` for that file. Then run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Start-Loch.ps1` to start Loch in a new PowerShell session. If an iPhone connects but plays no sound, check its silent mode and media volume.

## Build and test

Install the .NET 10 SDK and Node.js 24 on Windows x64. From the repository root, run these commands in PowerShell.

```powershell
.\tools\Get-LibDataChannel.ps1
npm --prefix web ci
npm --prefix web run check
dotnet build src/LanDeviceBridge.Desktop -p:Platform=x64
node --test tests/sound_playback.mjs
```

To build the self-contained Windows ZIP and checksum, run `.\tools\Build-Release.ps1 -Version 0.1.0`.

The loopback API accepts `Authorization: Bearer <token>` at `127.0.0.1:17361`. `GET /local/v1/devices` lists devices and sharing state. The `video` WebSocket delivers H.264 Annex B and `audio/voice` delivers little-endian PCM16 under `/local/v1/devices/{deviceId}/`. Use `BRIDGE_LOCAL_TOKEN` when launching the source build for API development. [Development guide and diagnostics in Chinese](docs/development.zh-CN.md)

## Support and license

Report issues with your Windows version, phone browser, and steps to reproduce. Remove pairing data and credentials before attaching logs. [GitHub Issues](https://github.com/aioo-code/loch/issues)

Loch source code is MIT-licensed. The Windows archive includes third-party license notices. [MIT license](LICENSE)
