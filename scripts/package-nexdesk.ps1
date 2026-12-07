[CmdletBinding()]
param(
    [switch]$SelfContained,
    [switch]$BundleNode,
    [switch]$Rebuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$releaseDir = Join-Path $repoRoot 'release'
$packageName = 'NexDesk-Unified-win-x64'
$appProject = Join-Path $repoRoot 'native/NexDesk.App/NexDesk.App.csproj'
$bridgeProject = Join-Path $repoRoot 'native/NexDesk.WinBridge/NexDesk.WinBridge.csproj'
$bridgeDir = Join-Path $repoRoot 'native/NexDesk.WinBridge/bin/Release/net6.0-windows'
$easyTierDir = Join-Path $repoRoot 'vendor/easytier/easytier-windows-x86_64'
$utf8 = [Text.UTF8Encoding]::new($false)

& (Join-Path $PSScriptRoot 'start-nexdesk.ps1') -BuildOnly -Rebuild:$Rebuild
$nodeCommand = Get-Command node.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $nodeCommand) { throw 'Node.js 22 or later is required to bundle NexDesk.' }
$nodeExe = $nodeCommand.Source
& $nodeExe -e 'if (parseInt(process.versions.node, 10) < 22) process.exit(1)'
if ($LASTEXITCODE -ne 0) { throw 'NexDesk requires Node.js 22 or later.' }
if ($BundleNode -and (& $nodeExe -p 'process.arch') -ne 'x64') {
    throw 'Bundling Node.js for win-x64 requires an x64 node.exe.'
}

foreach ($file in @('easytier-core.exe', 'easytier-cli.exe', 'wintun.dll', 'WinDivert64.sys', 'Packet.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $easyTierDir $file) -PathType Leaf)) {
        throw "Missing EasyTier binary: $file"
    }
}

$pnpmStore = Join-Path $repoRoot 'node_modules/.pnpm'
$esbuild = Get-ChildItem -LiteralPath $pnpmStore -Directory -Filter 'esbuild@*' -ErrorAction SilentlyContinue |
    ForEach-Object { Join-Path $_.FullName 'node_modules/esbuild/bin/esbuild' } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $esbuild) { throw 'Could not find the workspace esbuild. Run pnpm install.' }

New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
$releaseDir = (Resolve-Path -LiteralPath $releaseDir).Path
$stageDir = Join-Path $releaseDir $packageName
$zipPath = Join-Path $releaseDir "$packageName.zip"
$workDir = Join-Path $releaseDir ('.nexdesk-unified-' + [Guid]::NewGuid().ToString('N'))
$packageDir = Join-Path $workDir $packageName
$runtimeDir = Join-Path $packageDir 'runtime'
$workZip = Join-Path $workDir "$packageName.zip"
$previousStage = Join-Path $workDir 'previous-package'
$previousZip = Join-Path $workDir 'previous.zip'
$preserveWorkDir = $false

New-Item -ItemType Directory -Path $runtimeDir -Force | Out-Null
try {
    $contained = if ($SelfContained) { 'true' } else { 'false' }
    & dotnet publish $appProject -c Release -r win-x64 --self-contained $contained -o $packageDir -p:DebugType=None
    if ($LASTEXITCODE -ne 0) { throw 'NexDesk desktop publish failed.' }

    if ($SelfContained) {
        $bridgeObj = Join-Path $workDir 'bridge-build/obj/'
        $bridgeBin = Join-Path $workDir 'bridge-build/bin/'
        & dotnet publish $bridgeProject -c Release -r win-x64 --self-contained true -o $runtimeDir -p:DebugType=None `
            "-p:IntermediateOutputPath=$bridgeObj" "-p:MSBuildProjectExtensionsPath=$bridgeObj" "-p:OutputPath=$bridgeBin"
        if ($LASTEXITCODE -ne 0) { throw 'NexDesk WinBridge publish failed.' }
    } else {
        Get-ChildItem -LiteralPath $bridgeDir -File | Where-Object Extension -NE '.pdb' |
            Copy-Item -Destination $runtimeDir
    }

    $bundles = @('apps/signaling-server/dist/index.js', 'apps/cli-mcp/dist/cli.js',
        'apps/cli-mcp/dist/mcp.js', 'apps/agent/dist/index.js')
    $esmBanner = "import { createRequire as nodeCreateRequire } from 'node:module'; const require = nodeCreateRequire(import.meta.url);"
    Push-Location -LiteralPath $repoRoot
    try {
        foreach ($entry in $bundles) {
            $output = Join-Path $runtimeDir $entry
            & $nodeExe $esbuild $entry --bundle --platform=node --format=esm --target=node22 "--banner:js=$esmBanner" "--outfile=$output"
            if ($LASTEXITCODE -ne 0) { throw "NexDesk bundle failed: $entry" }
        }
    } finally {
        Pop-Location
    }
    [IO.File]::WriteAllText((Join-Path $runtimeDir 'package.json'), '{"private":true,"type":"module"}', $utf8)

    $uiParent = Join-Path $runtimeDir 'apps/desktop-ui'
    New-Item -ItemType Directory -Path $uiParent -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $repoRoot 'apps/desktop-ui/dist') -Destination $uiParent -Recurse
    Copy-Item -LiteralPath $easyTierDir -Destination (Join-Path $packageDir 'easytier') -Recurse
    if ($BundleNode) { Copy-Item -LiteralPath $nodeExe -Destination (Join-Path $runtimeDir 'node.exe') }

    foreach ($file in @('NexDesk.exe', 'runtime/NexDesk.WinBridge.exe', 'runtime/apps/desktop-ui/dist/index.html')) {
        if (-not (Test-Path -LiteralPath (Join-Path $packageDir $file) -PathType Leaf)) { throw "Missing package output: $file" }
    }

    $dotnetRequirement = if ($SelfContained) { '已随包附带 .NET 6 Desktop Runtime。' }
        else { '请安装 .NET 6 Desktop Runtime（x64）。' }
    $nodeRequirement = if ($BundleNode) { '已随包附带 Node.js（x64）。' }
        else { '请安装 Node.js 22 或更高版本，并将 node.exe 加入 PATH。' }
    $readme = @"
NexDesk 统一桌面版（Windows x64）

1. 完整解压后双击 NexDesk.exe。Windows UAC 提示用于启动虚拟网卡和远控输入。
2. 系统需要 Microsoft Edge WebView2 Runtime。$dotnetRequirement $nodeRequirement
3. “本机协助”显示本机协助码和 PIN。“异地联机”可以创建房间或粘贴房间邀请码。
4. 连接同一台信令服务的设备可以互相发起协助。需要自定义地址时，在控制台设置 serverUrl，保存后退出并重新打开 NexDesk。
5. 关闭窗口默认收起到系统托盘。托盘菜单的“退出”会停止本应用启动的远控和虚拟局域网进程。

SHA256SUMS.txt 列出包内各文件的 SHA-256 校验值。
"@
    [IO.File]::WriteAllText((Join-Path $packageDir 'README-使用说明.txt'), $readme, $utf8)

    $checksums = Get-ChildItem -LiteralPath $packageDir -File -Force -Recurse | Sort-Object FullName | ForEach-Object {
        $relative = $_.FullName.Substring($packageDir.Length + 1).Replace('\', '/')
        $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $relative"
    }
    [IO.File]::WriteAllLines((Join-Path $packageDir 'SHA256SUMS.txt'), [string[]]$checksums, $utf8)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($packageDir, $workZip)

    $stageInstalled = $false
    $zipInstalled = $false
    try {
        if (Test-Path -LiteralPath $stageDir) { Move-Item -LiteralPath $stageDir -Destination $previousStage }
        if (Test-Path -LiteralPath $zipPath) { Move-Item -LiteralPath $zipPath -Destination $previousZip }
        Move-Item -LiteralPath $packageDir -Destination $stageDir
        $stageInstalled = $true
        Move-Item -LiteralPath $workZip -Destination $zipPath
        $zipInstalled = $true
    } catch {
        $preserveWorkDir = $true
        if ($zipInstalled) { Move-Item -LiteralPath $zipPath -Destination $workZip }
        if ($stageInstalled) { Move-Item -LiteralPath $stageDir -Destination $packageDir }
        if (Test-Path -LiteralPath $previousStage) { Move-Item -LiteralPath $previousStage -Destination $stageDir }
        if (Test-Path -LiteralPath $previousZip) { Move-Item -LiteralPath $previousZip -Destination $zipPath }
        $preserveWorkDir = $false
        throw
    }

    Write-Host "Portable package: $zipPath"
    Write-Host "Checksums: $(Join-Path $stageDir 'SHA256SUMS.txt')"
} finally {
    $resolvedWork = (Resolve-Path -LiteralPath $workDir).Path
    if (-not $preserveWorkDir -and (Split-Path -Parent $resolvedWork) -eq $releaseDir -and
        (Split-Path -Leaf $resolvedWork) -match '^\.nexdesk-unified-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolvedWork -Recurse -Force
    }
}
