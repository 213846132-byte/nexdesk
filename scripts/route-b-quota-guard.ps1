[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Status', 'RecordPause', 'ClearPause', 'ComputeResumeAt')]
    [string]$Action,

    [string]$WorkPackage = '',
    [string]$Reason = '',
    [string]$ResumeAt = '',
    [string]$ScheduledTaskId = '',
    [int]$DefaultCooldownMinutes = 305,
    [string]$StatePath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($StatePath)) {
    $StatePath = Join-Path $PSScriptRoot '..\docs\route-b\STATE.json'
}

function Resolve-ResumeTimestamp {
    param([string]$ExplicitResumeAt, [string]$ErrorText, [int]$FallbackMinutes)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitResumeAt)) {
        return ([DateTimeOffset]::Parse($ExplicitResumeAt)).ToString('o')
    }

    # Try parsing explicit wait duration like "4h 32m", "295m", "18000s" from error text
    if ($ErrorText -match '(?i)(\d+)\s*h(?:ours?)?\s*(?:(\d+)\s*m)?') {
        $h = [int]$Matches[1]
        $m = if ($Matches[2]) { [int]$Matches[2] } else { 0 }
        return ([DateTimeOffset]::Now.AddHours($h).AddMinutes($m + 5)).ToString('o')
    }
    if ($ErrorText -match '(?i)retry[- ]?after[:\s]+(\d+)') {
        $sec = [int]$Matches[1]
        if ($sec -gt 60) {
            return ([DateTimeOffset]::Now.AddSeconds($sec + 180)).ToString('o')
        }
    }

    return ([DateTimeOffset]::Now.AddMinutes($FallbackMinutes)).ToString('o')
}

$resolvedState = [System.IO.Path]::GetFullPath($StatePath)
if (-not (Test-Path -LiteralPath $resolvedState)) {
    throw "State file not found: $resolvedState"
}

$state = Get-Content -LiteralPath $resolvedState -Raw -Encoding UTF8 | ConvertFrom-Json

switch ($Action) {
    'Status' {
        [PSCustomObject]@{
            currentMilestone   = $state.currentMilestone
            currentWorkPackage = $state.currentWorkPackage
            quotaPauseActive   = $state.quotaPause.active
            resumeAt           = $state.quotaPause.resumeAt
            scheduledTaskId    = $state.quotaPause.scheduledTaskId
            pauseCount         = $state.quotaPause.pauseCount
            updatedAt          = $state.updatedAt
        } | ConvertTo-Json -Depth 4
    }
    'ComputeResumeAt' {
        $target = Resolve-ResumeTimestamp -ExplicitResumeAt $ResumeAt -ErrorText $Reason -FallbackMinutes $DefaultCooldownMinutes
        [PSCustomObject]@{
            now      = [DateTimeOffset]::Now.ToString('o')
            resumeAt = $target
            resumeAtUtc = ([DateTimeOffset]::Parse($target)).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        } | ConvertTo-Json -Depth 3
    }
    'RecordPause' {
        $target = Resolve-ResumeTimestamp -ExplicitResumeAt $ResumeAt -ErrorText $Reason -FallbackMinutes $DefaultCooldownMinutes
        $now = [DateTimeOffset]::Now.ToString('o')
        $state.quotaPause.active = $true
        $state.quotaPause.pausedAt = $now
        $state.quotaPause.resumeAt = $target
        $state.quotaPause.scheduledTaskId = if ($ScheduledTaskId) { $ScheduledTaskId } else { $state.quotaPause.scheduledTaskId }
        $state.quotaPause.workPackage = if ($WorkPackage) { $WorkPackage } else { $state.currentWorkPackage }
        $state.quotaPause.reason = $Reason
        $state.quotaPause.pauseCount = [int]$state.quotaPause.pauseCount + 1
        $state.updatedAt = $now

        $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $resolvedState -Encoding UTF8
        $logDir = Join-Path (Split-Path $resolvedState -Parent) 'logs'
        if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
        $logLine = "[$now] PAUSE wp=$($state.quotaPause.workPackage) resumeAt=$target scheduledTaskId=$($state.quotaPause.scheduledTaskId) reason=$Reason"
        Add-Content -LiteralPath (Join-Path $logDir 'quota-guard.log') -Value $logLine -Encoding UTF8

        [PSCustomObject]@{
            ok = $true
            pausedAt = $now
            resumeAt = $target
            resumeAtUtc = ([DateTimeOffset]::Parse($target)).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
            workPackage = $state.quotaPause.workPackage
            scheduledTaskId = $state.quotaPause.scheduledTaskId
        } | ConvertTo-Json -Depth 4
    }
    'ClearPause' {
        $now = [DateTimeOffset]::Now.ToString('o')
        $state.quotaPause.active = $false
        $state.quotaPause.scheduledTaskId = $null
        $state.quotaPause.reason = $null
        $state.updatedAt = $now
        $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $resolvedState -Encoding UTF8

        $logDir = Join-Path (Split-Path $resolvedState -Parent) 'logs'
        if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
        Add-Content -LiteralPath (Join-Path $logDir 'quota-guard.log') -Value "[$now] RESUME cleared" -Encoding UTF8

        [PSCustomObject]@{ ok = $true; resumedAt = $now } | ConvertTo-Json -Depth 3
    }
}
