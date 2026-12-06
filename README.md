# NexDesk — 开源高刷远控与 AI 原生远程操控平台

> 对标网易 UU 远程的画质/跟手/虚拟屏体验（复用 Apollo + Moonlight/Artemis 串流底座），并原生内置「IPv6 优先自动选路」与「本机 AI 通过 CLI / MCP 直接操控远端电脑」的双平面架构。

## 架构总览

```text
packages/protocol       共享强类型协议契约（信令帧、权限模型、RPC、文件分片、高危护栏、串流编排）
apps/signaling-server   轻量信令与协调中心（自有域名部署、设备注册、IPv6/EasyTier 选路交换、9位临时协助码、控路兜底中转）
apps/agent              Windows 被控端守护进程（自有/临时协助双模式、PowerShell/CMD 执行、文件传输、安全护栏、Apollo/虚拟屏编排）
native/NexDesk.WinBridge C# (.NET 6 WindowsDesktop) 原生桌面控制桥（截屏、UIA 控件树、键鼠、剪贴板、授权弹窗、置顶急停条）
apps/cli-mcp            本机 CLI (`nexdesk`) 与标准 MCP Server (`nexdesk-mcp`)，直接接入本机 AI 工具
apps/desktop-ui         一体化桌面控制与协助端前端（设备矩阵、一键串流、临时协助码、AI 操控实时审计、MCP 一键配置）
```

## 快速启动（开发模式）

```bash
pnpm install
pnpm build

# 1. 启动本地信令服（支持 IPv6 + IPv4 双栈）
pnpm --filter @nexdesk/signaling-server dev

# 2. 启动本机被控 Agent（自有模式或临时协助模式）
pnpm --filter @nexdesk/agent dev -- --mode assist

# 3. 使用 CLI 或 MCP 操控远端电脑
pnpm --filter @nexdesk/cli-mcp cli -- devices
pnpm --filter @nexdesk/cli-mcp mcp
```

## 安全与授权双模式

1. **自有设备模式 (`owned`)**：绑定自有 Token/密钥，适合自己名下多台电脑无人值守直连。
2. **临时协助模式 (`assist`)**：发给外部朋友/客户运行，生成 **9 位一次性协助码 + 6 位动态 PIN**，对方必须显式勾选授权项（画面/键鼠与文件/AI 终端自动化），屏幕顶部常驻置顶状态条，随时点击「立即断开」秒级切断并销毁临时会话凭证。
