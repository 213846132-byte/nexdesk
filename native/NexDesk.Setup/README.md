# NexDesk Windows 安装与更新

从 [NexDesk 官方发行页](https://github.com/213846132-byte/nexdesk/releases) 下载并运行 **NexDesk.Setup.exe**。安装版使用原生 Windows x64、Windows 10 1809 或更新版本，以及 Microsoft Edge WebView2 Evergreen Runtime。首次安装后点「打开 NexDesk」。后续可从 NexDesk 托盘的「安装与更新」进入，也可在 Windows 已安装的应用中卸载。

「修复」重新下载当前版本。更新检查在已安装的 NexDesk 启动后自动进行，连续运行时每天检查一次。安装器会在下载程序包前询问，校验通过后提示从托盘退出客户端，再切换程序文件。切换和注册失败时恢复原版本，断电等中断会在下次维护时恢复。账号、设备身份、WebView2 数据和其他用户配置留在原来的用户目录。

「Windows 登录后启动 NexDesk」默认关闭，开启后对当前登录的 Windows 账号生效。Windows 登录后会按现有 UAC 设置请求管理员权限。可随时取消勾选，卸载会清除安装器创建的登录启动项及偏好。

## 打包

```powershell
dotnet publish native/NexDesk.Setup/NexDesk.Setup.csproj -c Release -o <setup-output>
```

从输出目录取 `NexDesk.Setup.exe`。它以 Windows 内置的 .NET Framework 4.7.2 为目标，登录启动组件已经内嵌。把同一个 EXE 作为 GitHub 的独立附件，并放进 `NexDesk-Unified-win-x64.zip` 根目录后再生成包内清单。

- 稳定发行标签使用 `v<SemVer>`。同一发行版放置 `NexDesk.Setup.exe`、`NexDesk-Unified-win-x64.zip`、`SHA256SUMS.txt` 和 `version.json`。
- ZIP 根目录直接包含 `NexDesk.exe`、`NexDesk.Setup.exe`、`version.json`、`SHA256SUMS.txt` 和自包含桌面运行文件。打包时附带 Node.js x64。
- 包内与发布附件的版本元数据一致。`version` 去掉标签的 `v` 前缀，`platform` 为 `win-x64`，`protocol` 和 `minimumUpdater` 为 `1`。
- 外部清单校验统一 ZIP，内部清单校验除清单自身外的每个文件。每行写 SHA-256、两个空格和相对路径，路径分隔符用 `/`。

## 隔离验收

```powershell
dotnet run --project native/NexDesk.Setup/Tests/NexDesk.Setup.Tests.csproj -c Release -- <已有隔离目录> [统一ZIP路径]
dotnet test native/NexDesk.App/Tests/NexDesk.Windows.Tests.csproj -c Release
```

安装器自测在指定目录新建测试子目录，并使用模拟的 GitHub 响应、Windows 安装记录和登录启动项。提供真实 ZIP 时会验证包体和逐文件校验结果。以管理员运行自测时会额外验证隔离目录中的 ACL、文件锁和启动组件落盘权限。
