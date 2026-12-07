[CmdletBinding()]
param([switch]$Rebuild)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repoRoot 'native/NexDesk.Mesh/NexDesk.Mesh.csproj'
$executable = Join-Path $repoRoot 'native/NexDesk.Mesh/bin/Release/net6.0-windows/NexDesk.Mesh.exe'

if ($Rebuild -or -not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    & dotnet build $project -c Release
    if ($LASTEXITCODE -ne 0) { throw 'NexDesk Mesh build failed.' }
}
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "NexDesk.Mesh.exe was not found after build: $executable"
}

Start-Process -FilePath $executable -WorkingDirectory (Split-Path -Parent $executable)
