param(
  [string]$OwnerToken = "nexdesk-dev-token",
  [switch]$AssistMode
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
Set-Location $RepoRoot

Write-Host "=== NexDesk 本地全栈启动指引 ===" -ForegroundColor Cyan
Write-Host "请在独立终端中分别运行（或用计划任务/WMI常驻）："
Write-Host "1) 信令中心 (IPv6+IPv4 双栈 :18790):" -ForegroundColor Green
Write-Host "   `$env:NEXDESK_OWNER_TOKEN='$OwnerToken'; pnpm --filter @nexdesk/signaling-server start"
Write-Host "2) 本机被控 Agent:" -ForegroundColor Green
if ($AssistMode) {
  Write-Host "   pnpm --filter @nexdesk/agent start -- --mode assist --server ws://127.0.0.1:18790/ws"
} else {
  Write-Host "   pnpm --filter @nexdesk/agent start -- --mode owned --server ws://127.0.0.1:18790/ws --owner-token $OwnerToken"
}
Write-Host "3) 本机控制网关 (:18792，供 Desktop UI 使用):" -ForegroundColor Green
Write-Host "   `$env:NEXDESK_OWNER_TOKEN='$OwnerToken'; pnpm --filter @nexdesk/cli-mcp cli -- gateway --port 18792"
Write-Host "4) 前端控制台 UI (http://127.0.0.1:18793):" -ForegroundColor Green
Write-Host "   pnpm --filter @nexdesk/desktop-ui dev"
