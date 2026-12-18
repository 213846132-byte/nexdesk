# NexDesk 路线 B：完全自研原生低延迟串流双端蓝图

> 目标：让 NexDesk 的「电脑控电脑」体验追平 UU 远程 / Parsec——打开连接就像直接坐在另一台电脑前一样，画面丝滑不卡顿、鼠标零延迟贴手、除 `Ctrl+Alt+Del` / `Win+L` 等系统安全指令外所有键鼠与快捷键准确送达，同时保留 NexDesk 独有的 AI/MCP、文件传输、安全护栏与 EasyTier 异地组网优势。

## 1. 架构总原则

1. **双平面彻底解耦**：
   - **控制平面（现有保留）**：信令服 (`apps/signaling-server`)、账号/协助码/长期信任、Gateway (`18792`)、AI/MCP、文件传输、Shell 护栏、EasyTier 异地组网、WebView2 管理界面。
   - **媒体与交互平面（全新原生自研）**：`native/NexDesk.Stream.*`（`.NET 6.0-windows` + `Vortice.Direct3D11/DXGI/MediaFoundation` + 原生 Win32 P/Invoke + 零分配原生 UDP/FEC）。**彻底绕开 WebView2、Canvas 2D、Node.js 媒体转发、JSON-RPC 与 stdin/stdout 单线程管道。**
2. **性能红线（硬指标）**：
   - 局域网端到端玻璃到玻璃延迟目标：**< 15 ms**（理想 6~12 ms）；
   - 输入通道到达注入延迟：局域网 **< 2 ms**，不被视频大帧阻塞；
   - 主控端解码 + 渲染延迟：**< 5 ms**，CPU 占用 **< 5%**；
   - 网络轻度丢包（1%~5%）：靠 FEC 瞬补不卡顿，绝不攒超过 1 帧缓冲队列。
3. **兼容性与回退**：
   - 与现有 `.NET 6.0.428` CI 管线及 `NexDesk.Setup.exe` 100% 兼容；
   - 若遇到极端受限网络（UDP 完全被封），仍允许优雅回退至现有内置流保底。

---

## 2. 工程模块划分（`native/`）

| 模块 | 职责 |
| :--- | :--- |
| `native/NexDesk.Stream.Core` | 二进制帧协议、会话鉴权/加密、4 通道复用（Control/Input/Video/Audio）、MTU 1200 分片 + XOR/RS FEC、输入位图防丢键状态机、零分配 UDP Socket 传输层 |
| `native/NexDesk.Stream.Host` | 被控端原生串流宿主：DXGI 抓屏 + 固定 NV12 显存池复用 + 硬件零延迟 H.264/HEVC 编码 + DXGI 光标形状/位置采集 + 原生直连 `SendInput` 注入 + WASAPI 低延迟音频采集 |
| `native/NexDesk.Stream.Viewer` | 主控端原生独立窗口：Win32 + D3D11 `FLIP_DISCARD` + `ALLOW_TEARING` 零拷贝渲染 + Media Foundation D3D11 硬解 + `WH_KEYBOARD_LL` 全局键盘接管 + `WM_INPUT` 原始鼠标 + 本地硬件光标渲染 + 智能游戏锁鼠 + 顶部悬浮控制条 |
| `native/NexDesk.Stream.Tests` | 全自动单元测试、模拟丢包 FEC 恢复测试、输入防粘键测试、本机环回吞吐与微秒延迟压测 |

---

## 3. 分期里程碑（Milestones & Work Packages）

### M0：协议与原生 UDP/FEC 传输内核
- **WP-01** `NexDesk.Stream.Core` + `NexDesk.Stream.Tests`：
  - 二进制包头与 HMAC-SHA256 截断认证（防伪造/篡改）；
  - 4 条独立逻辑通道（Control / Input / Video / Audio）；
  - Input 通道：紧凑二进制事件 + 键位状态位图冗余 + 序号去重 + 断连超时自动全释放；
  - Video 通道：MTU 1200 分片 + 组内 XOR FEC 纠错 + 仅保留最新帧防积压；
  - 纯原生 `UdpTransport`（`ArrayPool<byte>` 零热路径分配，IPv4/IPv6 双栈）；
  - 环回实测与 5% 丢包 FEC 恢复压测全绿。
- **WP-01-R** 独立 DeepSeek 复核单：审计内存分配、越界防护、密码学认证、并发安全与测试覆盖。

### M1：被控端原生 Host 引擎（`NexDesk.Stream.Host`）
- **WP-02** DXGI 采集 + 固定 NV12 显存池 + 硬件低延迟 H.264/HEVC 编码器：
  - 彻底消除每帧 `CreateTexture2D` 分配；
  - 显存直喂硬件 MFT（`AVLowLatencyMode`、0 B-Frame、实时强制 IDR、动态调码率接口）；
  - 支持多显示器切换与 DXGI `AccessLost` 秒级无感重建。
- **WP-03** 独立光标采集 + 直连原生输入注入：
  - `AcquireNextFrame` 提取 `PointerPosition` 与 `GetFramePointerShape`（CRC32 去重缓存）；
  - UDP Input 通道直达同一进程 `SendInput`（ScanCode + Relative Raw Delta + Absolute + X1/X2 + Wheel），**完全绕过 Node.js 与 WinBridge 管道**；
  - 心跳超时自动安全释放全部按住的键鼠。
- **WP-03-R** 独立 DeepSeek 复核单 + 本机自环采集编码延迟实测。

### M2：主控端原生 Viewer 引擎（`NexDesk.Stream.Viewer`）
- **WP-04** 原生 Win32 窗口 + D3D11 零拷贝硬解渲染：
  - `IDXGISwapChain1`（`FLIP_DISCARD` + `ALLOW_TEARING` + `MaximumFrameLatency = 1`）；
  - Media Foundation D3D11VA 硬解 NV12 显存表面 → Pixel Shader 直接转 RGB 渲染；
  - 顶部轻量悬浮 HUD（显示直连延迟 RTT / 解码延迟 / FPS / 丢包率 / 清晰度 / 退出控制 / 全屏 / 锁鼠）。
- **WP-05** 操作系统级底层键鼠接管 + 硬件光标渲染：
  - 窗口获焦时挂载 `WH_KEYBOARD_LL` 低层键盘钩子：拦截 `Win`、`Alt+Tab`、`Win+D`、`Ctrl+Shift+Esc`、输入法切换键并原样按 ScanCode 发送（保留用户逃生组合键 `Ctrl+Alt+Home` 或顶部悬浮栏退出）；
  - `RegisterRawInputDevices` (`WM_INPUT`) 接收原始高回报率鼠标与键盘输入，不受浏览器 IME 干扰；
  - 根据远端光标形状动态创建原生 `HCURSOR` 实现零延迟贴手指针；检测远端光标隐藏或进入游戏模式时无缝切 `ClipCursor` + Raw Delta 相对移动。
- **WP-05-R** 独立 DeepSeek 复核单 + 本机环回画面/延迟/键鼠接管全套验收。

### M3：低延迟 UDP 音频 + 动态码率拥塞控制（ABR）
- **WP-06** WASAPI Loopback 采集 → 低延迟音频压缩/分帧 → Ch3 UDP 推流 → Viewer WASAPI 极低延迟播放（带防爆音自适应抖动缓冲，端到端 < 25ms）。
- **WP-07** 基于 RTT 梯度与 NACK/丢包率的实时码率自适应（ABR）+ 加密会话通道加固（AES-GCM 或 ChaCha20 负载加密）。
- **WP-07-R** 独立 DeepSeek 复核单 + 弱网模拟（抖动/丢包）回归测试。

### M4：全栈集成进 NexDesk + 双机实测 + 发版
- **WP-08** 控制面联动：
  - 信令/Agent/Gateway 新增 `nativeStream.start` / `nativeStream.stop` 票据协商（下发一次性 `SessionId`、`SessionKey`、Host UDP 端口与多路径候选地址：LAN / IPv6 / EasyTier）；
  - `NexDesk.App` 桌面端点击「连接桌面」默认一键拉起原生 `NexDesk.Viewer` 窗口（保留 WebView2 旧画布作为兼容兜底开关）。
- **WP-09** CI、安装包与双机真机验收：
  - 接入 `scripts/package-nexdesk.ps1` 与 `.github/workflows/ci-release.yml`；
  - 在「狗头人 ↔ 阿瑟瑞克」实机跑全套办公 + 魔兽世界手感压测（统计 RTT、解码耗时、P99 帧时间、快捷键透传率）；
  - 通过后发版 `v0.3.0` 并双机升级。
