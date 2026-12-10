**This project used heavy AI.** Most of the code, documentation and UI were produced with heavy AI assistance. It is published as-is, without warranty. Review it before use.

One-file setup for the Go service and the native Windows tray.

- Installs to Program Files, creates the auto start service, a Start Menu shortcut and an Apps and Features uninstaller.
- GPU coverage on AMD, Intel and NVIDIA through NVML or WDDM.
- HWiNFO is optional, for temperatures. The installer offers it through winget.

Requires Windows 10 or 11 x64. The .NET Framework 4.8 tray is inbox.

### Verify the download

This release was built by GitHub Actions from the tagged commit. Check the checksum and the provenance attestation:

```powershell
Get-FileHash .\PerformanceMonitorSetup.exe -Algorithm SHA256
gh attestation verify PerformanceMonitorSetup.exe --repo SuppliedOrange/PerformanceMonitor
```

The binaries are unsigned, so Windows SmartScreen warns on first run: choose **More info**, then **Run anyway**.
