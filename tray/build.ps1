# Build the tray into PerformanceMonitorTray.exe next to the service.
#
#   powershell -ExecutionPolicy Bypass -File tray\build.ps1
#
# Targets .NET Framework 4.8, which is inbox on Windows 10 and 11, so the tray
# has no runtime prerequisite and stays a single small exe.

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $PSScriptRoot 'PerformanceMonitorTray.csproj'
$output = Join-Path $PSScriptRoot 'bin\Release\net48\PerformanceMonitorTray.exe'
$target = Join-Path $root 'PerformanceMonitorTray.exe'

if (Get-Process PerformanceMonitorTray -ErrorAction SilentlyContinue) {

    throw 'PerformanceMonitorTray.exe is running. Stop it before rebuilding.'
}

dotnet build $project -c Release

if ($LASTEXITCODE -ne 0) {

    throw "dotnet build failed with exit code $LASTEXITCODE"
}

Copy-Item $output $target -Force

Write-Output "built $target"
