# NexDesk.WinBridge

NexDesk 的 Windows 原生桌面桥。以命令行子进程方式提供截屏、窗口枚举、UI Automation 控件树、键鼠注入、剪贴板、协助授权弹窗和置顶急停状态条。

- 目标框架：`net6.0-windows`
- UI：WinForms（同时按项目要求启用 WPF 引用）
- 依赖：**零 NuGet 包**，只使用 .NET 6 WindowsDesktop 框架自带程序集
- 启动时通过 P/Invoke 设置 **Per-Monitor V2 DPI Aware**（`SetProcessDpiAwarenessContext(-4)`），并设置线程 DPI 上下文兜底，保证截屏、UIA 矩形和点击坐标都是物理像素

## 构建

```powershell
dotnet build D:\AI-Hub\workspaces\active\nexdesk\native\NexDesk.WinBridge\NexDesk.WinBridge.csproj -c Release
```

产物：

```text
native\NexDesk.WinBridge\bin\Release\net6.0-windows\NexDesk.WinBridge.exe
```

## 进程约定

| 流 | 规则 |
| --- | --- |
| stdout | 每条命令**恰好一行**紧凑 JSON，写完立即 `Flush()`。不会输出日志或多行内容。 |
| stderr | 诊断、异常堆栈、UIA 截断提示、参数错误说明。 |
| 退出码 | `0` 成功；`1` 运行时错误；`2` 参数错误。 |

参数错误时 stdout 仍会输出一行结构化错误（便于调用方统一解析），例如：

```json
{"error":"Unknown command 'bogus'.","code":"invalid_arguments"}
```

运行时错误示例：`{"error":"...","code":"capture_failed"}`。调用方应将非零退出码视为失败，即使 stdout 有内容。

## 命令

### `displays`

```powershell
NexDesk.WinBridge.exe displays
```

```json
{"displays":[{"index":0,"name":"Generic PnP Monitor (\\\\.\\DISPLAY1)","primary":true,"x":0,"y":0,"width":2560,"height":1440,"refreshRate":120,"isVirtual":false}]}
```

- 索引 0 固定为主屏，其余按物理位置从左到右、从上到下排序。
- `refreshRate` 由 `EnumDisplaySettings` 读取；系统报告“硬件默认”(0/1) 时输出 `0`。
- `isVirtual` 检测 `SudoMaker`、`SudoVDA`、`VDD`、`Indirect`、`Virtual`、`Parsec` 等关键词（设备名、显示器名、设备 ID、适配器名）。

### `screenshot`

```powershell
NexDesk.WinBridge.exe screenshot --display 0 --format jpeg --quality 82 --max-width 1920
```

```json
{"displayIndex":0,"width":1920,"height":1080,"mimeType":"image/jpeg","base64":"..."}
```

- `--display` 越界时自动回退主屏；`displayIndex` 返回实际截取的显示器索引。
- `--max-width > 0` 且原图更宽时，使用高质量双三次插值等比缩小。
- `--format`：`png`（默认）或 `jpeg`；`--quality` 1–100，默认 82。
- `base64` 为原始图片字节的 Base64，不含换行。

### `windows`

```powershell
NexDesk.WinBridge.exe windows
```

```json
{"windows":[{"handle":"0x20BCA","title":"...","processName":"...","pid":5016,"x":0,"y":0,"width":800,"height":600,"isActive":true,"isMinimized":false}]}
```

- 仅返回 `IsWindowVisible` 且有标题的顶层窗口；跳过 DWM cloaked 窗口（虚拟桌面/挂起的 UWP）。
- 保持 EnumWindows 的 Z 序（通常前台在上）。

### `uia-tree`

```powershell
NexDesk.WinBridge.exe uia-tree                # 前台窗口
NexDesk.WinBridge.exe uia-tree --handle 0x20BCA --max-depth 3
```

```json
{"root":{"id":"42.134090","name":"...","controlType":"Window","automationId":"","className":"...","x":0,"y":0,"width":800,"height":600,"isEnabled":true,"value":"","children":[]}}
```

- 默认深度 3，单次最多 250 个节点、最长约 12 秒；达到限制会返回部分树并在 stderr 提示。
- 使用 Control View Walker；密码框不读取 Value。
- `--handle` 接受 `0x...` 或十进制。

### 输入注入（SendInput）

```powershell
NexDesk.WinBridge.exe click --x 640 --y 360 --button left --double false
NexDesk.WinBridge.exe move --x 640 --y 360
NexDesk.WinBridge.exe scroll --dy -3 --dx 0 --x 640 --y 360
NexDesk.WinBridge.exe type --text-base64 "<UTF-8 文本的 Base64>" --enter false
NexDesk.WinBridge.exe hotkey --keys ctrl+shift+s
```

成功均返回 `{"ok":true}`。

- 坐标是虚拟桌面物理像素，通过 `MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK` 映射到 `0..65535`。
- `scroll` 的 `dy`/`dx` 单位是**滚轮格数**（正 `dy` 向上），内部乘以 120。
- `type` 用 `KEYEVENTF_UNICODE` 注入，支持中文和符号；`\n`/`\t` 转为真实 Enter/Tab。
- `hotkey` 用 `ctrl+shift+s`、`ctrl, shift, s` 均可；`+` 键请写 `plus`。支持常用键名与 F1–F24。
- 目标窗口以更高完整性级别运行、或处于安全桌面时，`SendInput` 会被系统拦截，返回 `input_failed`。

### 剪贴板

```powershell
NexDesk.WinBridge.exe clipboard-get
NexDesk.WinBridge.exe clipboard-set --text-base64 "<UTF-8 文本的 Base64>"
```

```json
{"text":"..."}
```

```json
{"ok":true}
```

- `[STAThread]` 主线程执行；若未来被调用方放到 MTA，也会回退到专用 STA 线程。
- 剪贴板被其他进程占用时自动重试，最终失败返回 `clipboard_failed`。

### `assist-dialog`

```powershell
NexDesk.WinBridge.exe assist-dialog --controller "Alice-PC" --scopes view_screen,input_control --timeout 60
```

```json
{"approved":true,"grantedScopes":["view_screen","input_control"],"reason":"user_approved"}
```

- 原生深色、置顶、居中的 WinForms 授权窗口。
- 五个权限全部展示；**只有控制端请求过的权限可勾选**，用户可取消，未请求项显示“未请求”且不可勾选，避免越权授予。
- `reason`：`user_approved` / `user_denied` / `timeout` / `window_closed`。
- 倒计时归零自动拒绝；`Escape` 拒绝。
- `--scopes` 为空时窗口正常弹出，但所有权限均未请求。

### `status-bar`

```powershell
NexDesk.WinBridge.exe status-bar --controller "Alice-PC" --scopes view_screen,input_control
```

- 主屏顶部正中、560×36（按 DPI 缩放）的细长置顶胶囊，深炭黑 `#11161F`、青蓝呼吸指示点、细边框。
- 左侧显示 `NexDesk 协助中 · <controller>`，右侧显示活动文案（默认 `等待操作...`），最右侧为红色「立即断开」。
- 不抢焦点（`WS_EX_NOACTIVATE` + `ToolWindow` + `ShowWithoutActivation`），不出现在任务栏。
- 后台线程逐行读取 stdin：

```json
{"activity":"正在查看屏幕..."}
```

```json
{"close":true}
```

- 收到 `{"close":true}` 正常退出，不输出额外内容。
- stdin 关闭（EOF）也会退出，避免控制端崩溃后留下无法关闭的置顶条。
- 用户点击「立即断开」时，立即向 stdout 输出并 Flush，然后以退出码 0 终止：

```json
{"event":"revoke","reason":"user_clicked_disconnect"}
```

## 自测

非交互子命令可这样验证：

```powershell
$exe = "...\bin\Release\net6.0-windows\NexDesk.WinBridge.exe"
& $exe displays | ConvertFrom-Json
& $exe windows | ConvertFrom-Json
& $exe clipboard-get | ConvertFrom-Json
& $exe screenshot --format jpeg --max-width 640 | ConvertFrom-Json
```

`assist-dialog` 和 `status-bar` 会阻塞等待用户或控制端，**不应放入自动化测试**。
