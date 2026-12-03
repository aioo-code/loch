# Loch 频道与 Codex 共用 App Server

日期：2026-12-03

频道由 Loch 服务管理。现场成员使用 NI 邀请加入，既有 Codex 会话通过技能加入。同一会话在同一时间只加入一个活跃频道。Loch 按消息和接收会话保存各自的投递、轮次及回复。

Windows 的目标会话可能处于打开状态。独立 CLI 进程恢复它时会争用会话写入锁，文字队列也只支持文字。桌面 MCP 面板经过定向与手机回传验证，但实际落入 Codex 的用户消息是工具输入提示语。共享 App Server 允许桌面与 Loch 在同一个运行时中通过 `turn/start` 提交文字及 `localImage`，并按同一会话和轮次读取回复。 [Codex 协议](https://learn.chatgpt.com/docs/app-server#turns)

首版在同一台 Windows 上运行 Loch 服务、Codex App Server 和 Codex 桌面。启动器以本机回环 WebSocket 连接共享服务器，并带独立桌面配置目录启动 Codex。手机和 NI 桌面通过现有 Loch 局域网 HTTPS 入口加入。实际输送的照片文件保留在 Loch 服务主机，因为 Codex 的 `localImage` 消息引用该绝对路径。

`CODEX_APP_SERVER_WS_URL` 用作当前 Windows 版本的一次性启动接入。应用升级后应重新验证当前桌面会话已在目标 App Server 加载、图文在同一条用户消息显示，以及手机自动收到同会话的追问回复。
