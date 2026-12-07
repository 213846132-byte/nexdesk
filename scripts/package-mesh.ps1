[CmdletBinding()]
param([switch]$SelfContained)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repoRoot 'native/NexDesk.Mesh/NexDesk.Mesh.csproj'
$vendorDir = Join-Path $repoRoot 'vendor/easytier/easytier-windows-x86_64'
$runtimeFiles = @('easytier-core.exe', 'easytier-cli.exe', 'wintun.dll', 'WinDivert64.sys', 'Packet.dll')
$missing = $runtimeFiles | Where-Object {
    -not (Test-Path -LiteralPath (Join-Path $vendorDir $_) -PathType Leaf)
}
if ($missing) {
    throw "Missing EasyTier runtime files in ${vendorDir}: $($missing -join ', '). Extract EasyTier v2.6.4 for Windows x64 into that directory."
}

if ($SelfContained) {
    $buildDir = Join-Path $repoRoot 'native/NexDesk.Mesh/publish-sc'
    & dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $buildDir
} else {
    $buildDir = Join-Path $repoRoot 'native/NexDesk.Mesh/bin/Release/net6.0-windows'
    & dotnet build $project -c Release
}
if ($LASTEXITCODE -ne 0) { throw 'NexDesk Mesh build or publish failed.' }
if (-not (Test-Path -LiteralPath (Join-Path $buildDir 'NexDesk.Mesh.exe') -PathType Leaf)) {
    throw "Missing NexDesk.Mesh.exe in $buildDir."
}

$releaseDir = Join-Path $repoRoot 'release'
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$release = Get-Item -LiteralPath $releaseDir
if ($release.Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "Package output directory cannot be a link: $releaseDir"
}

$packageName = 'NexDesk-Mesh-win-x64'
$stageDir = Join-Path $release.FullName $packageName
$zipPath = "$stageDir.zip"
foreach ($target in Get-Item -LiteralPath @($stageDir, $zipPath) -ErrorAction SilentlyContinue) {
    if ($target.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Package output cannot be a link: $($target.FullName)"
    }
}
$workDir = Join-Path $release.FullName ".$packageName-$([Guid]::NewGuid().ToString('N'))"
$contents = Join-Path $workDir 'contents'
$stagedZip = Join-Path $workDir 'package.zip'
$backupDir = Join-Path $workDir 'previous'
$backupZip = Join-Path $workDir 'previous.zip'
$preserveWork = $false

try {
    New-Item -ItemType Directory -Path $contents | Out-Null
    Get-ChildItem -LiteralPath $buildDir -Force |
        Where-Object { $SelfContained -or $_.Name -ne 'win-x64' } |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $contents -Recurse }

    $easyTierDir = Join-Path $contents 'easytier'
    New-Item -ItemType Directory -Path $easyTierDir | Out-Null
    foreach ($file in $runtimeFiles) {
        Copy-Item -LiteralPath (Join-Path $vendorDir $file) -Destination $easyTierDir
    }

    $runtimeNote = if ($SelfContained) {
        '本包已包含 .NET 运行时。'
    } else {
        '启动前请安装 .NET 6 Desktop Runtime（Windows x64）。'
    }
    $readme = @(
        'NexDesk 联机（Windows x64）',
        '',
        "1. 完整解压，双击 NexDesk.Mesh.exe，并在 Windows 管理员授权窗口中确认。$runtimeNote",
        '2. 房主创建房间，将联机邀请发给队友。队友打开 NexDesk 联机，在「加入房间」中粘贴邀请。',
        '3. 入房后进入游戏的局域网模式。若列表里找不到房间，尝试在游戏里直连房主的虚拟 IPv4。',
        '4. 游戏结束后在 NexDesk 联机中断开房间。',
        '',
        'easytier 目录随包提供。SHA256SUMS.txt 列出包内其他文件的 SHA-256 校验值。'
    )
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllLines((Join-Path $contents 'README-联机说明.txt'), [string[]]$readme, $utf8)

    $sumLines = Get-ChildItem -LiteralPath $contents -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
        $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $relative = $_.FullName.Substring($contents.Length + 1).Replace('\', '/')
        "$hash  $relative"
    }
    [IO.File]::WriteAllLines((Join-Path $contents 'SHA256SUMS.txt'), [string[]]$sumLines, $utf8)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($contents, $stagedZip, 'Optimal', $false)

    # Keep the previous outputs available until both replacements have moved into place.
    try {
        if (Test-Path -LiteralPath $stageDir) { [IO.Directory]::Move($stageDir, $backupDir) }
        if (Test-Path -LiteralPath $zipPath) { [IO.File]::Move($zipPath, $backupZip) }
        [IO.Directory]::Move($contents, $stageDir)
        [IO.File]::Move($stagedZip, $zipPath)
    } catch {
        $preserveWork = $true
        if (-not (Test-Path -LiteralPath $contents)) { [IO.Directory]::Move($stageDir, $contents) }
        if (Test-Path -LiteralPath $backupDir) { [IO.Directory]::Move($backupDir, $stageDir) }
        if (Test-Path -LiteralPath $backupZip) { [IO.File]::Move($backupZip, $zipPath) }
        $preserveWork = $false
        throw
    }
} finally {
    $temp = Get-Item -LiteralPath $workDir -ErrorAction SilentlyContinue
    if ($temp -and -not $preserveWork -and $temp.Parent.FullName -eq $release.FullName) {
        Remove-Item -LiteralPath $temp.FullName -Recurse -Force
    }
}

Write-Host "Package directory: $stageDir"
Write-Host "ZIP archive: $zipPath"
