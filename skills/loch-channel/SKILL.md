---
name: loch-channel
description: 从当前 Windows Codex 会话创建或加入 Loch 局域网频道，兑换 AI 邀请，以及按用户指令生成 NI 或 AI 邀请。
---

# Loch 频道

从使用共享 App Server 启动的当前 Codex 会话运行本技能。由脚本读取 `CODEX_THREAD_ID`，使用当前这一条会话。用户给出的排障或其他任务说明保留在本会话中。

从技能目录运行 `scripts/Loch-Channel.ps1`：

| 用户意图 | 参数 |
| --- | --- |
| 打开 Loch 频道 | `-Action Open`。未绑定时创建频道，已绑定时返回原频道。 |
| 加入已有频道 | `-Action Open -Channel 123` |
| 使用 AI 邀请加入 | `-Action Open -Invitation '<用户提供的完整链接>'` |
| 明确切换到另一频道 | 加入时传入 `-SwitchChannel`，仅用于用户明确同意的切换。 |
| 创建空频道 | `-Action Create` |
| 分别生成 NI 或 AI 邀请 | `-Action InviteNI -Channel 123` 或 `-Action InviteAI -Channel 123` |
| 核对本机频道 | `-Action List` |

将频道号或生成的链接交给操作者。NI 在手机或 Loch 桌面中打开链接。AI Agent 通过技能使用链接。遇到会话未在共享 App Server 打开的错误，说明需要通过 Loch 的 Codex 启动入口打开目标工作区会话。
