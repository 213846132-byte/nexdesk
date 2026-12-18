# NexDesk 路线 B 推进日志

- **2026-12-18 21:32**：完成路线 B 完整架构蓝图（[PLAN.md](PLAN.md)）、DeepSeek 自动化执行与 5 小时限额唤醒 SOP（[WORKFLOW-SOP.md](WORKFLOW-SOP.md)）、工单模板（[TASK-TEMPLATE.md](TASK-TEMPLATE.md)）、断点账本（[STATE.json](STATE.json)）及限额计算脚本（[route-b-quota-guard.ps1](../../scripts/route-b-quota-guard.ps1)）。准备派发 **WP-01**（`NexDesk.Stream.Core` + `NexDesk.Stream.Tests`）给 `opencode-go/deepseek-v4.1-flash`。
- **2026-12-18 22:16**：**WP-01** 实现完成（99/99 单测全绿，原生输入环回 P50 68µs / P99 123µs，64KB 视频+FEC 环回单帧 P50 1.1ms / P99 1.98ms，5% 丢包可恢复帧 100% 恢复）。已派发独立复核单 **WP-01-R** 重点审查 2K/4K 大 IDR 帧 306KB 上限、热路径内存分配与并发安全。
- **2026-12-18 22:29**：独立复核 **WP-01-R** 给出 `BLOCKED`（抓出实战大雷：分片索引 `byte` 导致 >244.8KB 校验片回绕、>306KB 抛异常，以及 Host 重放迁移 Peer、接收路径每包 ~424B 分配、`OnFrameDropped` 异常漏缓冲、输入微乱序丢点击 4 个 Major）。已立刻派发 **WP-01-FIX** 一次性彻底修净并补全回归测试。
- **2026-12-18 23:07**：**WP-01-R2** 抓出 3 个收尾 Major（`SafeSocketHandle` 保护 `sendto`、Windows 原生 `recvfrom` 实现接收 0 分配、跨包乱序防粘键），已精准修复并全绿通过 **113/113** 单测。实测收发双端均 **0.00 B/pkt**，输入环回 P99 **118 µs**，64KB 视频环回吞吐 **44.12 MiB/s**（单帧 P99 1.45 ms），1.5MB 大帧 20% 丢包 328/328 精确恢复。**M0 正式结案**，转入 **M1（WP-02）**。
