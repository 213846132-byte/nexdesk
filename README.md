# NexDesk

开源 Windows 统一远程控制、AI 原生操控与异地游戏联机（虚拟局域网）平台。

- **统一桌面客户端（`NexDesk.exe`）**：远程控制、长期信任免码直连、异地游戏联机与 AI/MCP 接管合为一体，托盘常驻、跨权限单实例唤醒。
- **开箱即用远程控制**：首页直接展示 9 位设备识别码与 6 位验证码，支持单框粘贴整段文字自动识别连接；连上即开连续实时互动桌面（左/右/双击、滚轮、键盘、快捷键、中文输入、双向剪贴板、多屏切换、全屏），也可一键切至 Apollo + Moonlight/Artemis 4K/144Hz 电竞串流与隐私黑屏。
- **长期信任免发码连接**：被控端可在授权弹窗勾选「记住此设备」或在会话中一键固定长期信任，重启后主控端可免发码直连；被控端随时可一键撤销并立即断联。
- **内置异地游戏联机（EasyTier）**：面向异地局域网游戏（Minecraft、泰拉瑞亚、星露谷、饥荒、魔兽争霸 3、帝国时代、英灵神殿、幻兽帕鲁等），内置一键开房、`NXM1-` 邀请码、WinDivert 局域网广播转发、KCP 抗丢包、延迟优先路由、自动网卡跃点置 1 与防火墙放行，以及冲突检测与一键修复（失效中继清理、Clash Verge 直连规则写入、虚拟网卡管理）。
- **AI 原生控制面（CLI + 25 个 MCP 工具）**：标准 `nexdesk-mcp` 服务与 `nexdesk` CLI，支持远程 Shell、文件分片传输、截屏、UIA 控件树、键鼠、WOL 远程开机、串流编排与本地联机状态查询，内置高危命令护栏与完整审计流。

---

## 快速使用（Windows 零依赖便携包）

前往 [Releases](https://github.com/213846132-byte/nexdesk/releases) 下载 `NexDesk-Unified-win-x64.zip`（内置 .NET 6 Desktop Runtime、Node.js、EasyTier 与 WinBridge）：

1. 完整解压后双击 **`NexDesk.exe`**（创建虚拟网卡与局域网广播转发需要管理员权限）。
2. **远程控制**：左侧查看本机识别码与验证码，右侧直接粘贴对方识别码与验证码即可连接。
3. **异地游戏联机**：切到「异地游戏联机」创建房间，复制 `NXM1-` 邀请码发给好友粘贴入房。

---

## 仓库结构

```text
native/NexDesk.App         .NET 6 WPF + WebView2 统一桌面客户端（托盘、单实例、无黑窗服务托管、内嵌 EasyTier API）
native/NexDesk.WinBridge   .NET 6 原生 Windows 桥（截屏、UIA 树、SendInput、剪贴板、授权弹窗、置顶急停条）
native/NexDesk.Mesh        EasyTier 核心引擎封装、局域网调优、游戏指南、网络体检与独立端源码
packages/protocol          共享强类型协议契约（信令帧、长期信任、权限范围、RPC、高危护栏、串流编排）
apps/signaling-server      轻量信令与协调中心（双栈直连票据、长期绑定存储、WOL 代发、9 位协助码、审计持久化）
apps/agent                 Windows 被控端守护进程（自有/协助双模式、长期信任存储、IPv6 /direct 直连控路、Apollo 编排）
apps/cli-mcp               本机 CLI (`nexdesk`)、控制网关 (`gateway`) 与标准 MCP Server (`nexdesk-mcp`, 25 工具)
apps/desktop-ui            统一桌面端前端（React + Vite，实时互动桌面、固定设备矩阵、内置游戏联机工作台）
apps/android-companion     Android 伴生端（Kotlin + Jetpack Compose，WOL、Artemis DeepLink 联动与快捷指令）
deploy/                    自有域名信令中心部署套件（Dockerfile、docker-compose、systemd、Windows WMI 常驻脚本）
scripts/                   启动脚本、自包含便携打包脚本与全链路 E2E 烟测
```

---

## 从源码构建与开发

环境要求：Node.js 22+、`pnpm` 11+、`.NET 6 SDK`（Windows）。

```powershell
# 1. 安装依赖并构建全工作区
pnpm install
pnpm build

# 2. 运行全部单元测试（47 项）与全链路 E2E 烟测（6 项）
pnpm test
pnpm test:e2e

# 3. 编译并启动统一桌面客户端（加 -CreateDesktopShortcut 可建桌面图标）
powershell -ExecutionPolicy Bypass -File scripts/start-nexdesk.ps1

# 4. 打出零依赖自包含 Windows x64 便携包（输出至 release/NexDesk-Unified-win-x64.zip）
powershell -ExecutionPolicy Bypass -File scripts/package-nexdesk.ps1 -SelfContained -BundleNode
```

### 自有域名信令中心部署

跨公网异地互控时，可将 `apps/signaling-server` 部署到自有域名或云服务器（支持 Docker、Linux `systemd`、Lucky/Caddy 反代及 Windows WMI 独立常驻），详见 [deploy/DEPLOY.md](deploy/DEPLOY.md)。

---

## 开源协议

本项目基于 [GPL-3.0-or-later](package.json) 开源。底层异地组网与高刷串流生态分别复用或编排 [EasyTier](https://github.com/EasyTier/EasyTier)、[Apollo](https://github.com/ClassicOldSong/Apollo) 与 [Moonlight](https://github.com/moonlight-stream/moonlight-qt) / Artemis。
