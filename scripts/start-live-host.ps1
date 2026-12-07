[CmdletBinding()]
param(
    [int]$SignalingPort = 18790,
    [int]$GatewayPort = 18792,
    [string]$OwnerToken = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stateDir = Join-Path $repoRoot '.nexdesk'
$dataDir = Join-Path $stateDir 'data'
New-Item -ItemType Directory -Force -Path $stateDir, $dataDir | Out-Null

$tokenFile = Join-Path $stateDir 'owner-token.txt'
if (-not $OwnerToken) {
    if (Test-Path -LiteralPath $tokenFile -PathType Leaf) {
        $OwnerToken = (Get-Content -Raw -LiteralPath $tokenFile).Trim()
    } else {
        $bytes = New-Object byte[] 24
        [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        $OwnerToken = 'nx_' + ([BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant())
        [IO.File]::WriteAllText($tokenFile, $OwnerToken, [Text.UTF8Encoding]::new($false))
    }
}

$nodeExe = (Get-Command node.exe).Source
$cfExe = 'C:\Program Files (x86)\cloudflared\cloudflared.exe'
if (-not (Test-Path -LiteralPath $cfExe)) {
    $cfCmd = Get-Command cloudflared -ErrorAction SilentlyContinue
    if ($cfCmd) { $cfExe = $cfCmd.Source } else { throw 'cloudflared.exe not found' }
}

function Start-DetachedCmd([string]$cmdLine, [string]$workDir) {
    $res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine = $cmdLine
        CurrentDirectory = $workDir
    }
    if ($res.ReturnValue -ne 0) {
        throw "WMI Win32_Process.Create failed (code=$($res.ReturnValue)) for: $cmdLine"
    }
    return [int]$res.ProcessId
}

# 1. Start Signaling Server if port not listening
$sigListening = Get-NetTCPConnection -LocalPort $SignalingPort -State Listen -ErrorAction SilentlyContinue
if (-not $sigListening) {
    $sigEntry = Join-Path $repoRoot 'apps\signaling-server\dist\index.js'
    $sigLog = Join-Path $stateDir 'signaling.log'
    $sigCmd = "cmd.exe /c `"set NEXDESK_HOST=::&& set NEXDESK_PORT=$SignalingPort&& set NEXDESK_OWNER_TOKEN=$OwnerToken&& set NEXDESK_DATA_DIR=$dataDir&& `"$nodeExe`" `"$sigEntry`" >> `"$sigLog`" 2>&1`""
    $sigPid = Start-DetachedCmd $sigCmd $repoRoot
    Write-Output "STARTED_SIGNALING_PID=$sigPid"
} else {
    Write-Output "SIGNALING_ALREADY_RUNNING=1"
}

# Wait for signaling /health
$sigOk = $false
for ($i = 0; $i -lt 20; $i++) {
    try {
        $h = Invoke-RestMethod -Uri "http://127.0.0.1:$SignalingPort/health" -TimeoutSec 2
        if ($h.ok) { $sigOk = $true; break }
    } catch {}
    Start-Sleep -Milliseconds 300
}
if (-not $sigOk) { throw "Signaling server failed to respond on http://127.0.0.1:$SignalingPort/health" }

# 2. Configure local CLI / MCP config (~/.nexdesk/config.json)
$cliEntry = Join-Path $repoRoot 'apps\cli-mcp\dist\cli.js'
& $nodeExe $cliEntry config set --server "ws://127.0.0.1:$SignalingPort/ws" --token $OwnerToken | Out-Null

# 3. Start Local Gateway if port not listening
$gwListening = Get-NetTCPConnection -LocalPort $GatewayPort -State Listen -ErrorAction SilentlyContinue
if (-not $gwListening) {
    $gwLog = Join-Path $stateDir 'gateway.log'
    $gwCmd = "cmd.exe /c `"set NEXDESK_SERVER=ws://127.0.0.1:$SignalingPort/ws&& set NEXDESK_OWNER_TOKEN=$OwnerToken&& `"$nodeExe`" `"$cliEntry`" gateway --port $GatewayPort >> `"$gwLog`" 2>&1`""
    $gwPid = Start-DetachedCmd $gwCmd $repoRoot
    Write-Output "STARTED_GATEWAY_PID=$gwPid"
} else {
    Write-Output "GATEWAY_ALREADY_RUNNING=1"
}

# 4. Start detached quick Cloudflare Tunnel (separate from any existing FVTT tunnel)
$tunnelUrlFile = Join-Path $stateDir 'public-tunnel-url.txt'
$tunnelUrl = ''
if (Test-Path -LiteralPath $tunnelUrlFile -PathType Leaf) {
    $existingUrl = (Get-Content -Raw -LiteralPath $tunnelUrlFile).Trim()
    if ($existingUrl) {
        try {
            $rh = Invoke-RestMethod -Uri "$existingUrl/health" -TimeoutSec 4
            if ($rh.ok) { $tunnelUrl = $existingUrl }
        } catch {}
    }
}

if (-not $tunnelUrl) {
    $cfLog = Join-Path $stateDir 'tunnel.log'
    if (Test-Path -LiteralPath $cfLog) { Remove-Item -LiteralPath $cfLog -Force }
    $cfCmd = "cmd.exe /c `"`"$cfExe`" tunnel --no-autoupdate --protocol http2 --url http://127.0.0.1:$SignalingPort >> `"$cfLog`" 2>&1`""
    $cfPid = Start-DetachedCmd $cfCmd $stateDir
    Write-Output "STARTED_TUNNEL_PID=$cfPid"

    for ($i = 0; $i -lt 45; $i++) {
        if (Test-Path -LiteralPath $cfLog) {
            $txt = Get-Content -Raw -LiteralPath $cfLog -ErrorAction SilentlyContinue
            if ($txt -match 'https://[a-z0-9-]+\.trycloudflare\.com') {
                $tunnelUrl = $Matches[0]
                break
            }
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $tunnelUrl) { throw "Failed to acquire trycloudflare.com URL; check $cfLog" }
    [IO.File]::WriteAllText($tunnelUrlFile, $tunnelUrl, [Text.UTF8Encoding]::new($false))
}

# Wait until public URL DNS propagates and responds /health
$pubOk = $false
for ($i = 0; $i -lt 25; $i++) {
    try {
        $ph = Invoke-RestMethod -Uri "$tunnelUrl/health" -TimeoutSec 4
        if ($ph.ok) { $pubOk = $true; break }
    } catch {}
    Start-Sleep -Seconds 1
}

$wssUrl = ($tunnelUrl -replace '^https://', 'wss://') + '/ws'
Write-Output "PUBLIC_HTTP=$tunnelUrl"
Write-Output "PUBLIC_WSS=$wssUrl"
Write-Output "PUBLIC_HEALTH_OK=$pubOk"
Write-Output "GATEWAY_URL=http://127.0.0.1:$GatewayPort"
