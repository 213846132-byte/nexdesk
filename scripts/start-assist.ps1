param(
  [string]$Server = "ws://127.0.0.1:18790/ws",
  [string]$Name = $env:COMPUTERNAME
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
Set-Location $RepoRoot

Write-Host "[NexDesk] 启动临时协助模式 (对方连接前必须经你屏幕弹窗勾选授权)..." -ForegroundColor Cyan
pnpm --filter @nexdesk/agent start -- --mode assist --server $Server --name $Name
