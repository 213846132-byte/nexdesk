[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Sandbox,
    [Parameter(Mandatory)] [string] $Archive,
    [string] $OfflineNuGet = (Join-Path $env:USERPROFILE '.nuget\packages')
)

$ErrorActionPreference = 'Stop'
function Assert-LocalPath([System.IO.FileSystemInfo] $Item) {
    if ($Item.FullName -notmatch '^[A-Za-z]:\\' -or
        [System.IO.DriveInfo]::new([System.IO.Path]::GetPathRoot($Item.FullName)).DriveType -ne 'Fixed') {
        throw "Expected a fixed local drive for $($Item.FullName)"
    }
    for ($current = $Item; $null -ne $current; $current = Get-Item -LiteralPath $parent) {
        if ($current.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "Refusing linked path $($current.FullName)"
        }
        $parent = [System.IO.Path]::GetDirectoryName($current.FullName)
        if (!$parent) { break }
    }
}

$sandboxDirectory = Get-Item -LiteralPath $Sandbox
$zipFile = Get-Item -LiteralPath $Archive
$localPackages = Get-Item -LiteralPath $OfflineNuGet
if (!$sandboxDirectory.PSIsContainer -or !$localPackages.PSIsContainer -or
    $zipFile.PSIsContainer -or $zipFile.Name -ne 'NexDesk-Unified-win-x64.zip') {
    throw 'Pass an existing sandbox, the Release ZIP and a local NuGet package directory.'
}
Assert-LocalPath $sandboxDirectory
Assert-LocalPath $zipFile
Assert-LocalPath $localPackages
$zipHash = (Get-FileHash -LiteralPath $zipFile.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
if ($zipHash -cnotin @('b0cc9174221f0d89302a31b28d2b299bc97980c92d31f95b0b2e1487edcbc13b', 'e0368b17b29eaff9cd9b42f16be911da2800ec22340b7d80fb035a2ea2cafd26', 'b5e2f5b4f307d47a63a42bed6153547d52d826f8ba7819bdf18eb70e65d42556')) {
    throw "Unexpected Release ZIP SHA-256 $zipHash"
}

$run = (New-Item -ItemType Directory -Path (Join-Path $sandboxDirectory.FullName ('run-' + [guid]::NewGuid().ToString('N')))).FullName
$log = Join-Path $run 'result.log'
$temp = (New-Item -ItemType Directory -Path (Join-Path $run 'temp')).FullName
$project = Join-Path $run 'NexDesk.Setup.Tests.csproj'
$releaseSetup = Join-Path $run 'NexDesk.Setup.exe'
Copy-Item -LiteralPath @(
    (Join-Path $PSScriptRoot 'NexDesk.Setup.Tests.csproj'),
    (Join-Path $PSScriptRoot 'Program.cs'),
    (Join-Path $PSScriptRoot 'ReleaseLifecycle.cs')
) -Destination $run

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($zipFile.FullName)
try {
    $entry = $zip.GetEntry('NexDesk.Setup.exe')
    if ($null -eq $entry) { throw 'Release is missing its setup assembly.' }
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $releaseSetup)
}
finally { $zip.Dispose() }

$environment = @{
    DOTNET_CLI_HOME = $run
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    DOTNET_NOLOGO = '1'
    TEMP = $temp
    TMP = $temp
}
$saved = @{}
Push-Location -LiteralPath $run
try {
    foreach ($name in $environment.Keys) {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $environment[$name])
    }
    "Release ZIP: $($zipFile.FullName)", "Release ZIP SHA-256: $zipHash",
        "Setup assembly SHA-256: $((Get-FileHash -LiteralPath $releaseSetup).Hash.ToLowerInvariant())",
        "Started UTC: $([DateTime]::UtcNow.ToString('o'))" | Tee-Object -FilePath $log
    $buildArgs = @(
        'build', $project, '-c', 'Release', '--source', $localPackages.FullName,
        "-p:ReleaseSetupAssembly=$releaseSetup", "-p:RestorePackagesPath=$(Join-Path $run 'packages')",
        '-p:NuGetAudit=false', '-p:UseSharedCompilation=false', '-nodeReuse:false'
    )
    & dotnet @buildArgs 2>&1 | Tee-Object -FilePath $log -Append
    if ($LASTEXITCODE -ne 0) { throw "Offline test build failed. See $log" }
    & (Join-Path $run 'bin\Release\net472\NexDesk.Setup.Tests.exe') $run $zipFile.FullName --release-lifecycle 2>&1 |
        Tee-Object -FilePath $log -Append
    $exit = $LASTEXITCODE
    "Test exit code: $exit", "Finished UTC: $([DateTime]::UtcNow.ToString('o'))" | Tee-Object -FilePath $log -Append
    if ($exit -ne 0) { throw "Release regression failed. See $log" }
    "Full log: $log"
}
finally {
    Pop-Location
    foreach ($name in $saved.Keys) {
        # PowerShell may coerce a missing string to "", which breaks subsequent NuGet restores.
        if ($null -eq $saved[$name]) {
            [Environment]::SetEnvironmentVariable($name, [System.Management.Automation.Language.NullString]::Value)
        } else {
            [Environment]::SetEnvironmentVariable($name, $saved[$name])
        }
    }
}
