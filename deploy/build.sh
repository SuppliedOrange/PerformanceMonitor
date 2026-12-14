#!/bin/sh
# Build the Windows service binary.
#
# Run from the repository root:
#   go build -trimpath -ldflags "-s -w" -o PerformanceMonitor-Go.exe .
#
# This is kept for people who prefer a shell script over the one liner. The
# GitHub Actions workflow does the same thing on windows-latest.
set -eu

export CGO_ENABLED=0

go build -trimpath -ldflags "-s -w" -o PerformanceMonitor-Go.exe .

ls -l PerformanceMonitor-Go.exe
