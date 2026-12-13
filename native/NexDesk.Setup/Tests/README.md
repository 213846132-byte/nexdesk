# R4 / R5 / R6 真实包隔离回归

从 NexDesk 仓库根目录运行。需要 Windows x64、.NET 6 SDK 和本地已有的 .NET Framework 4.7.2 引用程序集 NuGet 包。可用 `-OfflineNuGet` 指定其他本地包目录。

```powershell
$testRoot = Join-Path ([IO.Path]::GetTempPath()) 'nexdesk-release-lifecycle'
if (!(Test-Path -LiteralPath $testRoot)) { New-Item -ItemType Directory -Path $testRoot | Out-Null }
& .\native\NexDesk.Setup\Tests\Run-ReleaseLifecycle.ps1 -Sandbox $testRoot -Archive .\release\goal-20261213-r6\NexDesk-Unified-win-x64.zip
```

脚本锁定 R4 / R5 / R6 ZIP 的 SHA-256，从中提取安装器程序集供测试直接引用，并在新的 `run-*` 目录离线编译。每次运行的 `result.log` 记录哈希、各阶段结果和退出码。临时安装及用户数据夹具在测试退出时清理。

回归校验 `0.0.0-local.4、0.0.0-local.5 或 0.0.0-local.6` 的 828 个清单条目、Windows x64 程序、安装器内嵌的登录启动组件和模拟的逐用户启动偏好。安装后删掉 Node 并修复，随后用同一个 R4 / R5 / R6 包分别验证切换确认时取消、切换后注册失败时回滚。测试用文件时间戳区分切换前后的目录，并在回滚后重新校验旧目录、运行其中的 Node。卸载先验证安装树内的额外用户文件会阻止删除，迁出该文件后验证卸载保留两份用户数据。

安装记录和登录启动由内存回调模拟。测试禁用机器级安装分支，登录启动组件只读检验。R4 / R5 / R6 ZIP 没有 `scripts/package-smoke.mjs`，仓库中的同名脚本会启动本地服务和 WebRTC。本回归使用包内 Node 的 `--version` 与 `--check` 检查，语法检查不执行 CLI 模块。
