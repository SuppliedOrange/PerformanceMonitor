#!/bin/bash
# Build the Windows service binary from the source tree in /tmp/pmgo-src.
# Run on a Linux box with Go; the Windows desktop does not build Go.
#
# The tray is C#. Build it separately with tray/build.ps1 on Windows.
set -eu

cd /tmp/pmgo-src

export GOOS=windows
export GOARCH=amd64
export CGO_ENABLED=0

go build -trimpath -ldflags "-s -w" -o /tmp/PerformanceMonitor-Go.exe .

ls -l /tmp/PerformanceMonitor-Go.exe
