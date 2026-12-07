param(
    [string]$NodePath = (Get-Command node.exe -ErrorAction Stop).Source,
    [string]$OwnerToken = $env:NEXDESK_OWNER_TOKEN,
    [int]$Port = 18790,
    [switch]$Worker
)

$ErrorActionPreference = 'Stop'
$deployDir = $PSScriptRoot
$repoRoot = Split-Path -Parent $deployDir
$entryPoint = Join-Path $repoRoot 'apps\signaling-server\dist\index.js'
$dataDir = Join-Path $deployDir 'data'
$logDir = Join-Path $deployDir 'logs'
$logPath = Join-Path $logDir 'signaling.log'
$configPath = Join-Path $dataDir 'detached-config.json'

if ($Worker) {
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    $env:NEXDESK_OWNER_TOKEN = [string]$config.OwnerToken
    $env:NEXDESK_HOST = '::'
    $env:NEXDESK_PORT = [string]$config.Port
    $env:NEXDESK_DATA_DIR = $dataDir
    Set-Location -LiteralPath $repoRoot
    & ([string]$config.NodePath) $entryPoint *>> $logPath
    exit $LASTEXITCODE
}

if (-not (Test-Path -LiteralPath $entryPoint -PathType Leaf)) {
    throw "Signaling build not found: $entryPoint. Build @nexdesk/signaling-server first."
}
if ([string]::IsNullOrWhiteSpace($OwnerToken) -or $OwnerToken -eq 'nexdesk-dev-token') {
    throw 'Set NEXDESK_OWNER_TOKEN to a strong random value before starting the production server.'
}
if (-not (Test-Path -LiteralPath $NodePath -PathType Leaf)) {
    throw "node.exe not found: $NodePath"
}

New-Item -ItemType Directory -Force -Path $dataDir, $logDir | Out-Null
$config = @{ NodePath = $NodePath; OwnerToken = $OwnerToken; Port = $Port } | ConvertTo-Json -Compress
[System.IO.File]::WriteAllText($configPath, $config, [System.Text.UTF8Encoding]::new($false))
$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$acl = Get-Acl -LiteralPath $configPath
$acl.SetAccessRuleProtection($true, $false)
$acl.Access | ForEach-Object { [void]$acl.RemoveAccessRule($_) }
foreach ($principal in @($identity, 'SYSTEM')) {
    $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
        $principal, 'FullControl', 'Allow'
    )
    [void]$acl.AddAccessRule($rule)
}
Set-Acl -LiteralPath $configPath -AclObject $acl

$powerShell = (Get-Command powershell.exe -ErrorAction Stop).Source
$quotedScript = '"' + $PSCommandPath.Replace('"', '\"') + '"'
$commandLine = '"' + $powerShell + '" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File ' + $quotedScript + ' -Worker'
$result = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
    CommandLine = $commandLine
    CurrentDirectory = $repoRoot
}
if ($result.ReturnValue -ne 0) {
    throw "WMI process creation failed with return code $($result.ReturnValue)."
}
Write-Output "NexDesk signaling server started detached (PID $($result.ProcessId)); log: $logPath"
