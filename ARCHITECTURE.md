# NexDesk 技术架构蓝图 (v0.1)

## 1. 设计目标与边界
- **目标平台**：Windows 被控 + Windows / Android 主控。
- **网络策略**：IPv6 公网直连优先（配合自有域名信令中心交换地址）→ EasyTier / Tailscale P2P 打洞兜底 → 轻量云控路中继保底。
- **双平面解耦**：
  1. **人控媒体平面 (Media Plane)**：复用 `Apollo`（含 SudoVDA 虚拟屏、4:4:4、4K 144Hz、隐私黑屏、ViGEmBus 手柄）+ `Moonlight-QT` (Win) / `Artemis` (Android)。NexDesk 负责自动检测、无感配对、分辨率/虚拟屏策略下发、防火墙临时放行与一键拉起。
  2. **AI 与办公控制平面 (Control Plane)**：自研 WebSocket/TLS 加密长连接 + JSON-RPC 2.0 双向多路复用信道，服务于：
     - 本机 CLI (`nexdesk`) 与 MCP Server (`nexdesk-mcp`)
     - 远程命令执行、跨机大文件读写与断点传输、双向剪贴板
     - Windows 原生高清截屏、UI Automation 控件树读取与精准键鼠注入
     - 临时协助显式授权弹窗、置顶实时悬浮急停条与高危命令护栏

## 2. 端口与部署规划
- **信令中心 (`apps/signaling-server`)**：默认监听 `::` (双栈 IPv6/IPv4) 端口 `18790`（生产环境挂自有域名反代 `wss://ctrl.<your-domain>`）。
  - `GET /health`：健康检查
  - `WS /ws`：统一信令与加密控路隧道入口
  - `GET /api/stats`：运行态统计（需管理令牌）
- **被控端直连监听 (`apps/agent`)**：可选开启本机 IPv6 直连控路端口（默认 `18791`）+ 自动探测本机 Apollo 端口（默认 `47989`/`47990`）。
- **本机控制面板服务 (`apps/desktop-ui` + 本地网关)**：默认仅绑定 `127.0.0.1:18792`，供桌面前端与本机 CLI/MCP 共享会话态。

## 3. 安全授权与审计模型
### 3.1 两种接入模式
| 模式 | 凭证类型 | 授权方式 | 断开后行为 |
| :--- | :--- | :--- | :--- |
| `owned`（自有设备） | 预配置共享密钥 / 设备令牌 | 自动信任同命名空间主控 | 常驻待命 |
| `assist`（临时协助） | 9 位数字协助码 + 6 位 PIN（有效期 30 分钟） | 被控端必须人工弹窗勾选权限范围并点「同意」 | 立即吊销会话 Token，关闭悬浮条 |

### 3.2 细粒度权限位 (`PermissionScope`)
- `view_screen`: 允许截屏、查看显示器与窗口信息、发起只读观看串流
- `input_control`: 允许键鼠注入、剪贴板读写与交互式串流控制
- `file_transfer`: 允许列目录、读写及上传/下载文件
- `shell_exec`: 允许通过 PowerShell / CMD 执行命令行
- `ai_automation`: 允许本机 AI (MCP/CLI) 连续执行自动化任务（受高危命令护栏约束）

### 3.3 高危命令护栏 (`SafetyGuard`)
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
  - Android 端 (Artemis 适配 + 信令列表 + 手机快捷发 AI 指令)
  - GitHub Actions 公开透明构建单文件绿色协助包
