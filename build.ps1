# Build the tray and the setup exe.
#
#   powershell -ExecutionPolicy Bypass -File build.ps1
#
# The service binary must already exist at the project root. Build it with
# `go build` (see README) or let the GitHub Actions workflow do both steps.

param(
    [string]$ServiceExe = ""
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$payload = Join-Path $root 'installer\payload'

Get-Process PerformanceMonitorTray -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

& (Join-Path $root 'tray\build.ps1')

if (-not $ServiceExe) {

    $candidate = Join-Path $root 'PerformanceMonitor-Go.new.exe'
    $ServiceExe = if (Test-Path $candidate) { $candidate } else { Join-Path $root 'PerformanceMonitor-Go.exe' }
}

if (-not (Test-Path $ServiceExe)) {

    throw "Service binary not found: $ServiceExe"
}

New-Item -ItemType Directory -Force -Path $payload | Out-Null

Copy-Item $ServiceExe (Join-Path $payload 'PerformanceMonitor-Go.exe') -Force
Copy-Item (Join-Path $root 'PerformanceMonitorTray.exe') (Join-Path $payload 'PerformanceMonitorTray.exe') -Force
Copy-Item (Join-Path $root 'app.ico') (Join-Path $payload 'app.ico') -Force

dotnet build (Join-Path $root 'installer\PerformanceMonitorSetup.csproj') -c Release

if ($LASTEXITCODE -ne 0) {

    throw "installer build failed with exit code $LASTEXITCODE"
}

Copy-Item (Join-Path $root 'installer\bin\Release\net48\PerformanceMonitorSetup.exe') (Join-Path $root 'PerformanceMonitorSetup.exe') -Force

Write-Output "built $root\PerformanceMonitorSetup.exe"
