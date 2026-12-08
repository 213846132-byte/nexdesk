# NexDesk 技术架构

## 1. 设计目标与边界
- **平台**：Windows 和 Android 均可作为主控端或被控端。Windows 被控端使用 Agent 和原生 WinBridge。Android 被控端使用 MediaProjection 共享画面，通过 AccessibilityService 读取控件树及执行触控、输入和导航操作。
- **网络策略**：IPv6 公网直连优先（配合自有域名信令中心交换地址）→ EasyTier / Tailscale P2P 打洞兜底 → 轻量云控路中继保底。
- **双平面解耦**：
  1. **人控媒体平面 (Media Plane)**：复用 `Apollo`（含 SudoVDA 虚拟屏、4:4:4、4K 144Hz、隐私黑屏、ViGEmBus 手柄）+ `Moonlight-QT` (Win) / `Artemis` (Android)。NexDesk 负责自动检测、无感配对、分辨率/虚拟屏策略下发、防火墙临时放行与一键拉起。
  2. **AI 与办公控制平面 (Control Plane)**：通过 WebSocket/TLS 交换信令，并用会话 ID 和请求 ID 复用 RPC 信道，支持以下功能
     - 本机 CLI (`nexdesk`) 与 MCP Server (`nexdesk-mcp`)
     - 远程命令执行、跨机大文件读写与断点传输、双向剪贴板
     - Windows 原生截屏、UI Automation 控件树与键鼠注入，以及 Android 截屏、Accessibility 控件树与触控
     - 临时协助显式授权弹窗、置顶实时悬浮急停条与高危命令护栏

## 2. 端口与部署规划
- **信令中心 (`apps/signaling-server`)**：默认监听 `::` (双栈 IPv6/IPv4) 端口 `18790`（生产环境挂自有域名反代 `wss://ctrl.<your-domain>`）。
  - `GET /health`：健康检查
  - `WS /ws`：统一信令与加密控路隧道入口
  - `GET /api/stats`：运行态统计（需管理令牌）
- **被控端直连监听 (`apps/agent`)**：可选开启本机 IPv6 直连控路端口（默认 `18791`）+ 自动探测本机 Apollo 端口（默认 `47989`/`47990`）。
- **本机控制面板服务 (`apps/desktop-ui` + 本地网关)**：默认仅绑定 `127.0.0.1:18792`。桌面前端通过 REST 和 SSE 使用 Gateway 持有的信令连接及会话。MCP 也能接入同一个 Gateway。

## 3. 安全授权与审计模型
### 3.1 自有设备、临时协助和长期信任
| 模式 | 凭证类型 | 授权方式 | 断开后行为 |
| :--- | :--- | :--- | :--- |
| `owned`（自有设备） | 预配置 Owner Token | 主控端和被控端均通过信令认证，使用设备 ID 免码连接 | 设备常驻待命，关闭当前会话及其直连票据 |
| `assist`（临时协助） | 9 位数字协助码 + 6 位 PIN（有效期 30 分钟） | 被控端人工选择权限并同意，可同时保存长期信任 | 吊销会话直连票据 |
| `trusted`（长期信任） | 主控端保存的信任凭据，绑定主控 ID 和被控设备身份 | 信令服及被控端验证凭据，免码连接，授予范围受原信任授权限制 | 保留信任凭据供重连，可在被控端撤销 |

信令服和 Host 按会话 ID 管理授权、RPC 与直连票据。同一设备可同时接收多个 `owned` 和 `trusted` 会话，各主控独立关闭自己的会话。临时协助会话保持独占，设备有活动会话时拒绝新的临时协助请求。设备列表的 `activeController` 显示一条代表会话，关闭该会话后会指向剩余会话。

### 3.2 桌面与 MCP 共享 Gateway

MCP 启动时查询 `GET /api/status`，仅在 Gateway 上报的信令地址与 MCP 配置一致时使用共享会话。可通过 `NEXDESK_GATEWAY_URL` 指定地址，或将 `NEXDESK_MCP_NO_GATEWAY` 设为 `1` 使用独立信令客户端。桌面和 MCP 可以复用同一设备已活动且覆盖所需权限的会话，MCP 发出的 RPC 仍按 `ai:mcp` 校验权限并记审计。MCP 退出后 Gateway 保留会话，用户可显式断开指定会话。

协助时取得的长期信任凭据保存在控制端配置中。MCP 可用 `nexdesk_saved_hosts` 查看已保存设备及在线状态，并用 `nexdesk_connect_trusted` 重连。独立客户端同样支持保存、查询和重连，进程退出时清理自己建立的会话。

### 3.3 细粒度权限位 (`PermissionScope`)
- `view_screen`: 允许截屏、查看显示器与窗口信息、发起只读观看串流
- `input_control`: 允许键鼠注入、剪贴板读写与交互式串流控制
- `file_transfer`: 允许列目录、读写及上传/下载文件
- `shell_exec`: 允许通过 PowerShell / CMD 执行命令行
- `ai_automation`: 允许本机 AI (MCP/CLI) 连续执行自动化任务（受高危命令护栏约束）

### 3.4 高危命令护栏 (`SafetyGuard`)
在 Agent 执行 `shell.exec` 前强制经过静态风险评估器：
- **Blocked（默认拦截）**：格式化磁盘 (`format`, `diskpart`)、清空系统盘 (`rm -rf /`, `rd /s /q C:\Windows`)、修改引导/EFI (`bcdedit`)、暴力禁用杀软或清空事件日志、读取凭据转储等。
- **Confirm（需确认）**：`shutdown` / `restart-computer`、修改注册表 HKLM、删除大目录、修改防火墙规则等（`assist` 模式下必须触发被控端确认或拒绝）。
- **Safe（放行并记审计日志）**：查询、编译、安装普通软件、常规脚本操作。

## 4. 分期里程碑
- **Phase 1（当前核心交付）**：
  - `packages/protocol` 强类型协议契约
  - `apps/signaling-server` 信令服 + 临时协助码 + IPv6/候选地址交换 + 控路中继
  - `native/NexDesk.WinBridge` C# 原生桌面桥（截屏/UIA/键鼠/剪贴板/授权弹窗/悬浮急停条）
  - `apps/agent` 被控守护进程 + 安全护栏 + Apollo/网络探针编排
  - `apps/cli-mcp` 本机 CLI + MCP Server（可直接接入 T3 Code / Antigravity / Codex / Claude）
  - `apps/desktop-ui` 一体化控制端与协助端桌面 UI
- **Phase 2（串流深度整合）**：
  - Apollo 虚拟屏驱动自动部署向导、自动证书配对注入、Moonlight-QT / Artemis 一键拉起与码率/4:4:4/144Hz 预设下发
  - EasyTier 二进制自动集成与多路径延迟打分切换
- **Phase 3（移动端与分发）**：
  - Android 主控与被控、Artemis 串流接入和基于已保存信任的重连
  - GitHub Actions 公开透明构建单文件绿色协助包
