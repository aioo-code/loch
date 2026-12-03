# Loch 开发指南

[返回项目首页](../README.md) · [下载 Windows 版](https://github.com/aioo-code/loch/releases/latest)

Loch 通过局域网直连 Windows 与手机浏览器，让配对设备共享摄像头、麦克风和电脑声音。应用与 Agent 可通过 Windows 本机接口订阅视频与麦克风。

## 共享服务与频道摄像头

Loch 窗口默认以客户端开启。从顶栏「服务管理」选择服务，首次发现唯一服务即可加入。需要在当前电脑提供服务时，点「开启本机服务」。可用同一按钮停止本机服务，关闭管理台窗口则收起到托盘。

尚未打开频道时，从工作台中央选择「加入频道」，或用左栏的「+」新建。打开频道后，可从左栏加入其他频道。在标题栏「服务管理 → 手机直播入口」查看所选服务的固定 HTTPS 二维码，手机用同一个频道号打开直播。在线设备数量在「参与者」里。手动输入的频道号为 1 至 12 位数字，保留前导零。「设置 → 新频道号位数」可选 1 到 8 位，默认 8 位，适用于本机服务自动生成的频道号。工作台可在多路直播时切换显示布局，每组最多播放四路。单路画质和旋转在「画面选项」中。右键左侧标签可关闭本机查看，通过「频道管理」可重新打开。服务暂时离线时保留服务和频道选择。

多路直播共用一个容器。两路在左右等分，三到四路时小画面在左侧纵向排列，主画面在右侧。点击小画面可与主画面交换位置。鼠标移入直播区或用键盘进入画面控件时，工具栏浮在画面内，菜单打开时保持可见。

桌面沿用 CosVisual `cosui-pages@0.20.1` 的 `w-workbench` 布局和设置区分组，左侧采用墨达 PDF `5a16d00` 的 WinUI 抽屉标签结构。Loch 使用原生 `NavigationView`、窗口主题资源和 WebView2 视频面。宽窗口的聊天栏占满频道内容区高度。频道成员头像在窗口标题栏，点开可查看成员和选择直播与通话设备。画面选项与呼叫共用画面内的半透明 Acrylic 工具栏，悬停或键盘聚焦时显示，来电或通话期间保持可见。聊天有多个可选发送对象时显示选择器。窄窗口通过「聊天」和「返回视频」切换，设置页单独滚动。手机页和桌面嵌入的远端聊天沿用 Astryx Neutral 0.7.16。

Windows 通过所选 IPv4 接口和 UDP 端口 `17362` 发现 Loch 服务。视频走所选服务的 HTTPS 与 WebSocket。开发联测可用 `BRIDGE_CHANNEL_DISCOVERY_PORT` 设置两个进程共用的发现端口。运行服务时 Windows 防火墙需允许 Loch 在目标局域网通信。

完成 Web 和 Host 的 x64 构建后，运行 `python -B tests/channel_smoke.py --address <本机局域网IPv4>`。脚本启动两个独立的服务和 Edge 合成摄像头，验证选服、同号隔离、两路订阅解码、结束共享，以及重启后服务标识保持一致。真机验收参见 [首版产品需求](product-requirements.zh-CN.md#真机验收)。

## 工作台通话

在右上角「参与者」中选中现场设备后点「呼叫」。手机可从同频道的在线管理台中选择并发起呼叫。对方接听后，两端用各自的麦克风和扬声器双向通话。任一端可静音自己的麦克风或挂断，也可在通话期间切换画面。主窗口收起到托盘时，来电走 Windows 通知。

通话在单独的 WebSocket 中处理呼叫、接听和挂断。手机端凭当前频道连接取得的临时凭据接入，管理台沿用服务指纹校验。接听后仅在双方之间传送 48 kHz 单声道 PCM16，每包 20 ms，包头带当前通话 ID。频道视频沿用独立的视频流。

构建后运行 `python -B tests/channel_call_smoke.py --address <本机局域网IPv4>` 验证桌面与手机分别发起、双向 PCM、切换视频订阅和挂断后继续看画面。此联测的麦克风和扬声器使用浏览器合成输入与测试探针，实体设备的收听效果按真机场景验收。

## 终端与连接记录

在运行 Loch 服务的桌面选择本机服务，点「连接记录」。浏览器加载频道页面时登记终端，加入频道后更新设备名称。桌面加入服务时也登记。终端标识随桌面配置或当前站点的浏览器数据保存，清除站点数据后会生成新标识。

服务保留最近接入的 512 个终端和两份约 1 MiB 的连接日志。默认文件为 `%LOCALAPPDATA%\Loch\terminals.json`、`%LOCALAPPDATA%\Loch\Logs\connections.jsonl` 及其上一份 `connections.jsonl.1`。本机接口 `GET /local/v1/terminals` 和 `GET /local/v1/connection-log` 使用本机 Bearer 令牌，后者返回最近 200 个事件。

日志记录来源 IP、时间和连接编号。出现「TLS 握手未完成」时，客户端已到达 Loch 的端口，尚未建立 HTTPS，此时只能看到来源 IP。收到网页请求后可看到路径、状态码和浏览器标识，完成登记后可关联终端和频道事件。日志不保存 URL 查询参数、终端登记凭据或媒体内容。

## 手机页面刷新与更新

手机扫码或从主屏幕打开后进入 `/join`。加入频道后进入 `/channel`，可以主动开启共享、放大本机预览和切换镜头。共享时切换镜头会短暂重建视频连接。打开 `/settings` 查看服务、修改设备名称或切换「跟随系统／浅色／深色」，当前频道与共享继续运行。设置页也可接听来电和挂断通话。新名称在下次加入时生效。已有配对记录在设置的「已有设备连接」中使用。

手机页右上角的「刷新」会重新加载当前页面。前台自动检查版本，也可在设置中点「检查更新」。下载完成后显示「Loch 有新版本可用」，点「更新并刷新」应用更新。加入频道或共享媒体期间，页面会先提示刷新将中断连接。刷新现场页会回到加入页，保留频道号和设备名称。其他打开的页面会收到更新提示，等待各自刷新。

旧版页面首次升级时，可用浏览器的刷新操作获取新控制项，或退出并重新打开主屏幕上的 Loch。开发联测可运行 `python -B tests/pwa_update_smoke.py --address <本机局域网IPv4>`，覆盖旧缓存迁移、更新提示、会话确认和离线刷新。

## Codex 频道消息

解压 Windows 构建包后运行 `.\Start-LochCodex.ps1 -Install -Address <Loch 主机 IPv4>`，再打开开始菜单「Loch - Codex」。安装保存本机启动配置并登记 `$loch-channel` 技能。启动器开启本机回环 App Server 及 Loch HTTPS 服务，使用独立的 Windows Codex 窗口连接同一 App Server。普通 Codex 窗口使用它原来的 App Server。请在 Loch Codex 窗口打开要接入的会话。共享端口默认 `127.0.0.1:45379`，局域网来宾只连接 Loch 的 HTTPS 入口。

在左侧新建频道，通过「频道管理」选择「邀请人员」或「邀请 Codex」。邀请有效 15 分钟，使用一次。人员可扫码、在手机打开链接，或在 Loch 桌面选择「加入频道 → 使用人员邀请」，聊天在右栏打开。将 Codex 加入指令粘贴到从「Loch - Codex」打开的目标会话。会话用 `$loch-channel` 兑换邀请，之后成员区会刷新接收状态。普通 Loch 服务可以建频道、邀请人员并通过「仅频道」聊天。Windows 主机保存频道和附件原文件。

聊天输入框的加号可以多选图片、文档、音视频或压缩包。一条消息最多 8 个附件，单个最大 12 MB，合计最大 24 MB。原生聊天点击文件名会调用 Windows 的对应应用。内嵌或浏览器聊天通过下载交给系统打开。向 Codex 发送时，JPEG、PNG 和 WebP 作为图片随消息投递，其他附件以 Windows 主机上的本机文件路径随消息投递。

发送给指定 Codex 会话或全部 Codex 会话时逐一记录投递。用户可用「沿用上次」追问，「仅频道」的消息会保留上一次的 Codex 接收方。普通的 Codex 本机输入留在会话本身，Loch 用自己提交的轮次 ID 回收回复。队列中尚未送达的请求保留原消息。如果写入时连接中断、结果未知，先在桌面核对历史再重发。审批继续在原 Codex 会话完成。

真机验证时先打开目标 Windows 会话，从手机发送一张 JPEG 照片和文字，核对同一条用户消息原图、文字和最终回复。加入第二个会话后分别验证点名、发送给全部，以及追问默认沿用上一次选中的会话。

## 连接与配对

WinUI 3 管理窗口生成六位配对码、二维码和配对链接。手机可扫码、粘贴链接或输入局域网地址和六位码，确认后通过 WSS 建立会话。一个页面可同时连接多台主机，一台主机可接入多个 Web 会话。本机调用方凭令牌读取设备和在线状态。短码三分钟有效，一次使用，连续输错八次后需要重新生成。

配对记录保存在 Windows 当前用户的 `%LOCALAPPDATA%\Loch\pairings.json`，可用 `BRIDGE_PAIRING_STORE` 指定其他本地文件。Windows 保存设备信息和凭据哈希，手机浏览器在当前 Loch HTTPS 地址的网站数据中保存配对凭据。电脑重启、浏览器重开或网络恢复后可自动重连。主动断开会保留配对，之后可手动重连。任一端移除配对会撤销凭据。若在手机端离线移除，手机立即清除该连接，撤销操作会在手机页面再次连得上电脑时送达。

配对并保持连接后，Windows 和手机都可开启或停止对应设备的摄像头、麦克风和电脑声音。手机页面在前台时可接收 Windows 发起的操作。浏览器首次要求摄像头、麦克风权限或播放操作时，在手机上完成确认，对应通道即可继续。连接断开后会停止媒体传输，重连后可重新开启。

## 摄像头共享

已有设备可以在 Windows「旧设备管理」中开启手机摄像头，也可在手机为指定电脑点击「共享摄像头」。一份采集可同时发送给多台已选电脑，每条连接可独立停止。停止最后一条共享时，浏览器释放摄像头。

视频使用 WebRTC H.264。Windows 通过 WSS 交换连接描述，媒体通过局域网 UDP 直连。运行时使用本机构建产物与局域网地址。

Windows 窗口中的「摄像头预览」会读取正在共享的视频流。多台 Web 设备同时共享时可选择预览设备。预览右上角的「旋转 90°」每次顺时针旋转预览画面，窗口打开期间会记住各设备的角度。预览使用本机 WebView2 解码，局域网视频同时可供其他本机调用方订阅。

右侧工作区显示当前选择的摄像头。预览下方每秒更新本机解码帧率和收到的 H.264 视频码率。画面可旋转或放大。

桌面预览限制等待处理的帧数。预览解码积压或失败时，通过已有的 WebRTC 连接请求关键帧并恢复画面。

在 Windows 侧栏选中设备后，可在预览右上角设置画质。三档的目标分辨率和编码码率上限分别为流畅 480p／1.2 Mbps、清晰 720p／3.5 Mbps、高清 1080p／8 Mbps。默认清晰，共享期间可以切档。实际画幅显示在预览标题下，受摄像头、浏览器和网络影响。同一个 Web 页面连多台电脑时，各连接的档位独立设置。

支持起始码率提示的浏览器从档位对应的估值启动，并持续按连接状况调整。流畅、清晰、高清三档的起始估值分别是 0.75、1.5、2.2 Mbps。

桌面采用左侧摄像头列表和主预览区。窗口较窄时，左上角按钮可展开或收起列表。底栏显示服务地址和当前可见设备的在线数。

设备行右键、行末「⋯」和工作区顶部「连接操作」均可管理该设备。手机打开连接卡片的「⋯」可执行相同操作。「断开连接」结束当前会话及媒体传输，保留配对和画质设置，可在手机页面点「重连」。「移除配对」需要确认，会撤销凭据，再次使用时需要重新扫码。

## 双向音频

- **语音**　在 Windows「语音」页开启手机麦克风，或在手机点「共享麦克风」。接通后 Windows 开始播放，应用和 Agent 仍可同时订阅。
- **声音**　在 Windows「声音」页点「共享电脑声音」，或在手机点「收听电脑声音」。Windows 开始采集并传给这一部手机，采集会排除 Loch 自己的监听回放。

使用 Windows 主扬声器静音时，仍可在手机收听继续播放的应用音频。各电脑连接可在手机独立设置「手机收听音量」，范围为 0–400%，默认 200%。音量设置随配对保存在当前手机浏览器，输出峰值由手机播放端压缩器控制。

如果 iPhone 已接通但听不到声音，先在电脑上播放一段音频，再检查 iPhone 的静音模式和媒体音量。在 iPhone 的 Edge 隐私标签中，已实测关闭手机静音模式后恢复播放。

手机的声音缓冲从 60 毫秒开始，遇到欠载时逐步增加，目标上限 120 毫秒。重新接上音频时做短淡入淡出。配对连接共享声音期间，本机设备接口的 `soundDiagnostics` 提供采集包数、输入满幅包数、手机欠载和丢弃次数及最近的播放缓冲状态。诊断信息只包含统计量。

两条音频连接各自开启、停止，可与摄像头同时使用。Windows 工作区顶部标明正在监听或共享声音的设备，切换设备或选项卡后仍可停止对应通道。手机连接卡片会显示声音的开启、等待、静音和有信号状态。音频在同一台 Loch 的局域网 TLS WebSocket 内传送，使用 48 kHz PCM16，语音为单声道，电脑声音为立体声，每包 20 ms。Windows 采集和播放使用 NAudio.Wasapi 3.3.0。 [NAudio.Wasapi](https://www.nuget.org/packages/NAudio.Wasapi/3.3.0)

应用与 Agent 可凭本机令牌从 `ws://127.0.0.1:17361/local/v1/devices/{设备 ID}/audio/voice` 订阅正在共享的麦克风。首条文本消息为 `audio-ready` 格式描述，后续每条二进制消息是一包小端有符号 PCM16。`GET /local/v1/devices` 中的 `voiceActive` 和 `soundEnabled` 表示当前音频状态。

## 构建和试用

从源码构建需要 .NET 10 SDK、Node.js 24 和 Windows x64。完整媒体功能已在 Windows 11 x64 上验证。直接运行构建输出时，系统需要 .NET 10 Runtime、ASP.NET Core 10 Runtime、WebView2 和 Visual C++ x64 运行库。 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) · [Visual C++ 运行库](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)

从仓库根目录运行：

~~~powershell
& ./tools/Get-LibDataChannel.ps1
npm --prefix web ci
npm --prefix web run check
dotnet build src/LanDeviceBridge.Desktop -p:Platform=x64
~~~

摄像头依赖 [libdatachannel v0.25.0](https://github.com/paullouisageneau/libdatachannel/releases/tag/v0.25.0) 的 Windows x64 发布包。准备脚本校验固定 SHA-256，构建时把 DLL 和许可文件放入运行产物。首次准备依赖需要能获取发布包。

首次局域网试用从同一支 PowerShell 启动。把示例 IP 改为本机实际的局域网 IPv4 地址。生成的是短期开发证书，供显式试用。手机只导入并信任公开的 `bridge-root.cer`，PFX 文件和密码留在电脑本机。

~~~powershell
$env:BRIDGE_ADDRESS = '192.168.1.10'
$env:BRIDGE_CERTIFICATE_PASSWORD = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$env:BRIDGE_LOCAL_TOKEN = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet run --project src/LanDeviceBridge.Host -- certificate .runtime
$env:BRIDGE_CERTIFICATE = (Resolve-Path .runtime/bridge.pfx).Path
& './src/LanDeviceBridge.Desktop/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/LanDeviceBridge.Desktop.exe'
~~~

开发证书七天到期。如需复建，请使用另一个证书输出目录。设备访问的地址必须与证书签发地址一致。局域网 HTTPS 默认端口为 17360，本机 API 默认端口为 17361。第二台 Windows 用 `BRIDGE_WEB_ORIGIN` 指定手机 PWA 的首页来源。在同一个 PWA 中粘贴第二台电脑复制的配对链接，也可以填写地址和配对码。首次浏览器信任流程由使用者完成。

本机接口在 `127.0.0.1` 提供 `GET /local/v1/devices`。需要接入调用方时，在启动前给 `BRIDGE_LOCAL_TOKEN` 配置高熵令牌，并通过 `Authorization: Bearer` 头传入。测试也使用本机 `POST /local/v1/invitation` 创建邀请。

## 本机应用读取摄像头

完成共享后，`GET /local/v1/devices` 的 `videoActive` 表示该设备已开放视频会话。以同一个本机令牌连接 `ws://127.0.0.1:17361/local/v1/devices/{设备 ID}/video`。首条文本消息声明 `codec: h264` 和 `format: annex-b`，后续每条二进制消息是一份 H.264 access unit。订阅从关键帧开始。共享结束时，流连接结束。使用同一 `BRIDGE_LOCAL_TOKEN` 的独立进程可并行订阅。

示例连接第一台正在共享摄像头的设备，读取 30 帧并写入新文件。与宿主使用同一环境变量令牌。

~~~powershell
$headers = @{ Authorization = "Bearer $env:BRIDGE_LOCAL_TOKEN" }
$device = Invoke-RestMethod 'http://127.0.0.1:17361/local/v1/devices' -Headers $headers |
    Where-Object videoActive | Select-Object -First 1
if (-not $device) { throw '请先在 Web 端共享摄像头。' }
dotnet run --file tools/ReceiveVideo.cs -- 17361 $device.id .runtime/sample.h264 30
~~~

## 验收

### 视频诊断

共享摄像头时，Loch 每两秒把手机采集和编码、Windows 收流、桌面解码统计记录到 `%LOCALAPPDATA%\Loch\Logs\video-*.jsonl`。日志按视频会话标记，包含可用码率、浏览器报告的限制、收到的丢包与往返时间数据，以及预览清队列、解码错误和关键帧请求计数。旧版手机页面或浏览器未提供的指标会保留为空。日志内容是统计量和会话随机编号。

在仓库根目录运行 `pwsh -File tools/Analyze-VideoLog.ps1`。默认分析最近的日志，支持通过 `-Path` 指定文件和 `-Last` 调整显示的样本数。报告按连续样本提示掉帧阶段，浏览器的带宽限制可以进一步结合反馈协商、实际丢包和时延判断。可在启动前用 `BRIDGE_VIDEO_LOG_DIR` 指定其他本机目录。

### 联测

~~~powershell
python -B tests/pairing_smoke.py
python -B tests/pairing_smoke.py --video
node --test tests/sound_playback.mjs
~~~

脚本使用前述构建产物、Python Playwright、Edge 和 Git for Windows 随附的 OpenSSL。创建两个独立 Kestrel 进程和两个浏览器页面，核验 TLS 证书、拒绝未授权访问、拒绝重用邀请、两个方向的多连接，以及结束主机 A 后主机 B 的会话仍在线。运行目录位于 `.runtime/`，含 390px 实际页面截图。手机使用 Astryx Neutral 0.7.16 的实际组件。

视频联测使用 Edge 合成画面，经 WebRTC 发送至两个本机通道。两个独立订阅同时读取其中一台通道，另一台也能读取。用 Edge 解码本机订阅程序写出的 H.264 数据，并验证停止一条共享后另一条继续收到画面。测试保留 390px 页面截图。

桌面本机离屏验证覆盖 200% 显示缩放、深浅主题、宽窗与窄窗侧栏、二维码使用后收起，以及选择两路合成摄像头时 WebView2 解码出对应的画幅。旋转测试核对了每个直角方向、横竖窗口内完整显示画面和切换设备时恢复各自的角度。此前的预览版本已在一台真实手机和一台 Windows 上确认摄像头画面。安装态 PWA、两台物理 Windows 联测和真机双向音频待复验。

用 Edge 合成 1080p 摄像头测试了 Windows 实时切档并解码 720p、1080p 和 480p。通过未选中设备的右键菜单断开后，该设备的共享结束，另一设备持续在线。被断开的设备可使用原配对重连。

从 Edge 向 WinUI 发送合成视频，核对帧率和码率实时出现、切换三个选项卡保持预览订阅、停止共享后清空统计。

音频联测用浏览器合成麦克风验证 Windows 监听和本机 PCM 订阅，用独立的 Windows 合成音源验证 WASAPI 采集及浏览器播放。测试覆盖声音授权前的拒绝和停止共享后的连接释放。

## 许可证

Loch 源码使用 [MIT 许可证](../LICENSE)。第三方依赖遵循各自的许可条款。
