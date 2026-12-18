# NexDesk

开源 Windows 统一远程控制、AI 原生操控与异地游戏联机（虚拟局域网）平台。

- **统一桌面客户端（`NexDesk.exe`）**：远程控制、长期信任免码直连、异地游戏联机与 AI/MCP 接管合为一体，托盘常驻、跨权限单实例唤醒。
- **开箱即用远程控制**：首页直接展示 9 位设备识别码与 6 位验证码，支持单框粘贴整段文字自动识别连接；连上即开连续实时互动桌面（左/右/双击、滚轮、键盘、快捷键、中文输入、双向剪贴板、多屏切换、全屏），支持 H.264 和截图回退。高刷档根据所选显示器请求最高 144 FPS。熄屏仅请求显示器待机，键鼠可能重新点亮屏幕。
- **长期信任免发码连接**：被控端可在授权弹窗勾选「记住此设备」或在会话中一键固定长期信任，重启后主控端可免发码直连；被控端随时可一键撤销并立即断联。
- **内置异地游戏联机（EasyTier）**：面向异地局域网游戏（Minecraft、泰拉瑞亚、星露谷、饥荒、魔兽争霸 3、帝国时代、英灵神殿、幻兽帕鲁等），内置一键开房、`NXM1-` 邀请码、WinDivert 局域网广播转发、KCP 抗丢包、延迟优先路由、网卡跃点调优、联机实测与游戏端口管理，以及冲突检测与一键修复（失效中继清理、Clash Verge 直连规则写入、虚拟网卡管理）。
- **AI 原生控制面（CLI + MCP 工具）**：标准 `nexdesk-mcp` 服务与 `nexdesk` CLI，支持远程 Shell、文件分片传输、截屏、UIA 控件树、键鼠、WOL 远程开机、串流编排与本地联机状态查询，内置高危命令护栏与完整审计流。

---

## 快速使用（Windows x64）

以下说明对应当前源码，已发布版本可能有所不同。安装版见[安装、修复和回滚](native/NexDesk.Setup/README.md)。便携使用请前往 [Releases](https://github.com/sldgtr/nexdesk/releases) 下载 `NexDesk-Unified-win-x64.zip`（内置 .NET 6 Desktop Runtime、Node.js、EasyTier 与 WinBridge）：

1. 完整解压后双击 **`NexDesk.exe`**（创建虚拟网卡与局域网广播转发需要管理员权限）。
2. **远程控制**：左侧查看本机识别码与验证码，右侧直接粘贴对方识别码与验证码即可连接。
3. **异地游戏联机**：切到「异地游戏联机」创建房间，复制 `NXM1-` 邀请码发给好友粘贴入房。

---

## 远控和恢复

- 桌面端默认使用本机信令 `ws://127.0.0.1:18790/ws`。可在专业模式下填写自建地址，或通过 `NEXDESK_SERVER` 显式指定。服务运营者可用 `NEXDESK_HOSTED_SERVER` 为新桌面端、Agent 和 CLI 配置默认远程信令。已有保存地址继续使用。Android 首次使用时在设置里填写信令地址。
- 已选的自有或长期信任设备遇到连接中断，桌面端最多尝试恢复三分钟。请在设备列表核对主机名和设备 ID，临时协助需要重新授权。会话关闭后不会自动切换到另一台电脑。
- 在 Windows 远控画面点「游戏模式」或聚焦画面后按 Ctrl+Alt+G，按 Esc 解锁鼠标，再点画面继续。直连时自动或高清档优先请求最高 120 fps，实际帧率取决于显示器、编码器和链路。
- Windows 自有会话可一键开启游戏声音，断开后停止。临时协助和受信任的非自有会话仍须被控端本机批准，每次最多五分钟。文本剪贴板同步默认关闭，窗口失焦或切换设备后停止。文件单次上限 256 MiB，上传采用同目录临时文件并校验 SHA-256，目标文件系统需支持硬链接，遇到同名文件会停止。
- 在账号面板提前生成单次恢复码并离线保管。重置密码会让所有设备退出。未提前生成恢复码的旧账号需要先用原密码登录。登录设备列表和异常提醒也在这个面板。
- 远程桌面失联时，请从系统托盘打开「本机远控诊断」。这里可以单独检查本机服务、复检修复结果和导出脱敏报告。
- [登录前在线服务](native/NexDesk.BootPresence/README.md)需要管理员单独配置。它只报告开机状态。目标已启用系统远程桌面且可达时，可在设备卡中输入自己核对过的地址，通过 [Windows 远程桌面](https://learn.microsoft.com/windows-server/administration/windows-commands/mstsc) 登录。该连接不经过 NexDesk 中继，不会自动开启系统远程桌面。

### 查看连接延迟

在桌面版打开「诊断 → 测量延迟」。未选择设备时仅向当前连接服务发送 WebSocket 回显，选中已授权设备后会同时测设备往返，并列出被控端报告的处理时间。每组最多七次，单次等待 2.5 秒。切换会话、换路或中断后请重新测量。新版优先使用轻量回显，旧版使用网络状态查询，面板会标注兼容模式。

Windows 桌面与新版网关可以通过有序通道连续发送中继键鼠输入，减少等待回执时被合并的鼠标移动。需要支持按下和抬起事件的被控端。旧网关、旧版输入桥、TCP 直连与 WebRTC 仍使用串行输入。断开后不会重放结果不明的输入。

「远端往返」已包含被控端处理时间。中继路径包括两端到中继的传输，不能用它减去本机到信令服务的中位数来估算另一端的网络延迟。点击「导出脱敏报告」可保存统计值和路径类型，不包含设备名称、服务器地址或探测返回的网卡信息。

### 网络选路

新版在同一授权会话内测量候选地址的回显、响应缺失和短时吞吐量。控制通道断开后会退回信令中继并重新尝试直连。对写文件、键鼠输入、命令执行等未收到回执的操作，请先核对远端结果。

双方和信令服务都升级后，Windows 可以协商二进制视频中继和 WebRTC 数据通道。普通直连不通时才尝试 ICE。配置的默认远程信令会使用 Google STUN 做地址发现，并向 STUN 服务暴露公网地址。其他地址默认不使用公共 STUN。可用 `NEXDESK_STUN=stun:主机名:端口` 自定义，或用 `NEXDESK_RTC=0` 禁用 ICE。中继和 ICE 均有网络开销，短时探测值不能代表持续可用带宽。Android 硬解的中继路径仍使用兼容格式。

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

环境要求为 Node.js 24、pnpm 11、.NET 6 SDK 和 Windows x64。构建安装器另需 .NET Framework 4.7.2 引用程序集。

```powershell
# 1. 安装依赖并构建全工作区
pnpm install
pnpm build

# 2. 测试工作区、ICE 与桌面组件
pnpm test
pnpm test:rtc
pnpm test:liveness
pnpm --filter @nexdesk/desktop-ui exec playwright install chromium
pnpm test:desktop
pnpm build:winbridge
pnpm test:e2e
dotnet test native/NexDesk.App/Tests
dotnet test native/NexDesk.Mesh.Tests

# 3. 编译并启动统一桌面客户端（加 -CreateDesktopShortcut 可建桌面图标）
powershell -ExecutionPolicy Bypass -File scripts/start-nexdesk.ps1

# 4. 打出零依赖自包含 Windows x64 便携包（输出至 release/NexDesk-Unified-win-x64.zip）
powershell -ExecutionPolicy Bypass -File scripts/package-nexdesk.ps1 -SelfContained -BundleNode
```

### 连接与高刷复测

从仓库根目录运行。下列脚本使用本机隔离身份，视频源为离屏动态图案，测试不会共享真实桌面。

- `node scripts/input-latency-smoke.mjs release/input-latency.json` 在同一段 32 点拖拽上对比串行输入与有序中继。输入接收替身在确认前延迟 600 ms。它记录事件的顺序和数量，不操作本地或远端的真实键鼠。请先创建输出目录。
- `node scripts/network-soak.mjs` 使用 FFmpeg 的 libx264 生成测试载荷，依次注入抖动、带宽上限、连接断开、写回执丢失和静默丢包。正式测试约 8 分 25 秒，`--quick` 仅用于短测。不要在测试期间替换工作区构建。
- `node scripts/video-bench.mjs native/NexDesk.WinBridge/bin/Release/net6.0-windows/NexDesk.WinBridge.exe 30 release/video-bench.json` 依次请求 60、120、144 FPS。需要 Windows 本机 Chrome 和可用的硬件编码器。报告包含每秒绘制数、编码输出、解码器类型与估算的源帧到画布延迟，不含物理屏幕出光。
- `node scripts/multiview-smoke.mjs release/multiview.json` 同时启动两套本机观看端，验证两路 H.264 和任一端退出后的持续绘制。需先构建桌面 UI、Agent、信令和 WinBridge。
- `node scripts/package-smoke.mjs release/NexDesk-Unified-win-x64` 用实际打包的 Node.js 和应用服务进行隔离验证。请先按上面步骤生成包含 Node.js 的 Windows 自包含包。

识别码在连接服务确认后才可复制。过期时自动请求新码，锁定后请先核实请求人，再手动刷新。接入中的会话会保留独立的断开按钮。安全提醒会出现在桌面账号入口附近，可在账号面板查看记录并撤销登录。

### 自有域名信令中心部署

跨公网异地互控时，可将 `apps/signaling-server` 部署到自有域名或云服务器（支持 Docker、Linux `systemd`、Lucky/Caddy 反代及 Windows WMI 独立常驻），详见 [deploy/DEPLOY.md](deploy/DEPLOY.md)。

---

## 开源协议

本项目基于 [GPL-3.0-or-later](package.json) 开源。底层异地组网与高刷串流生态分别复用或编排 [EasyTier](https://github.com/EasyTier/EasyTier)、[Apollo](https://github.com/ClassicOldSong/Apollo) 与 [Moonlight](https://github.com/moonlight-stream/moonlight-qt) / Artemis。
