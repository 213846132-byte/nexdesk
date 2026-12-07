[CmdletBinding()]
param(
    [switch]$Rebuild,
    [switch]$CreateDesktopShortcut,
    [switch]$BuildOnly
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$bridgeProject = Join-Path $repoRoot 'native/NexDesk.WinBridge/NexDesk.WinBridge.csproj'
$appProject = Join-Path $repoRoot 'native/NexDesk.App/NexDesk.App.csproj'
$bridgeDir = Join-Path $repoRoot 'native/NexDesk.WinBridge/bin/Release/net6.0-windows'
$appDir = Join-Path $repoRoot 'native/NexDesk.App/bin/Release/net6.0-windows'
$executable = Join-Path $appDir 'NexDesk.exe'

function Test-BuildOutput([string]$Directory, [string[]]$Files) {
    foreach ($file in $Files) {
        if (-not (Test-Path -LiteralPath (Join-Path $Directory $file) -PathType Leaf)) { return $false }
    }
    return $true
}

$workspaceFiles = @(
    'apps/signaling-server/dist/index.js', 'apps/cli-mcp/dist/cli.js', 'apps/cli-mcp/dist/mcp.js',
    'apps/agent/dist/index.js', 'apps/desktop-ui/dist/index.html'
)
$bridgeFiles = @('NexDesk.WinBridge.exe', 'NexDesk.WinBridge.dll', 'NexDesk.WinBridge.runtimeconfig.json')
$appFiles = @('NexDesk.exe', 'NexDesk.dll', 'NexDesk.runtimeconfig.json', 'Microsoft.Web.WebView2.Wpf.dll')

Push-Location -LiteralPath $repoRoot
try {
    if ($Rebuild -or -not (Test-BuildOutput $repoRoot $workspaceFiles)) {
        $pnpm = Get-Command pnpm.cmd,pnpm.exe,pnpm -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $pnpm) { throw 'pnpm is required to build the NexDesk workspace.' }
        & $pnpm.Source build
        if ($LASTEXITCODE -ne 0) { throw 'NexDesk workspace build failed.' }
    }
    if (-not (Test-BuildOutput $repoRoot $workspaceFiles)) { throw 'NexDesk workspace build outputs are incomplete.' }

    if ($Rebuild -or -not (Test-BuildOutput $bridgeDir $bridgeFiles)) {
        & dotnet build $bridgeProject -c Release
        if ($LASTEXITCODE -ne 0) { throw 'NexDesk WinBridge build failed.' }
    }
    if (-not (Test-BuildOutput $bridgeDir $bridgeFiles)) { throw 'NexDesk WinBridge build outputs are incomplete.' }

    if ($Rebuild -or -not (Test-BuildOutput $appDir $appFiles)) {
        & dotnet build $appProject -c Release
        if ($LASTEXITCODE -ne 0) { throw 'NexDesk desktop build failed.' }
    }
    if (-not (Test-BuildOutput $appDir $appFiles)) { throw 'NexDesk desktop build outputs are incomplete.' }
} finally {
    Pop-Location
}

if ($CreateDesktopShortcut) {
    $desktop = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
    if ([string]::IsNullOrWhiteSpace($desktop)) { throw 'The Windows Desktop directory could not be resolved.' }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path $desktop 'NexDesk.lnk'))
    $shortcut.TargetPath = $executable
    $shortcut.WorkingDirectory = $appDir
    $shortcut.IconLocation = "$executable,0"
    $shortcut.Save()
}

if (-not $BuildOnly) {
    Start-Process -FilePath $executable -WorkingDirectory $appDir
}
