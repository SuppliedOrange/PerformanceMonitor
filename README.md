<h1 align="center">⚠️ This project used heavy AI</h1>

<p align="center"><strong>Most of the code, documentation and interface in this repository were produced with heavy AI assistance. It is published as-is, without warranty. Review the source before trusting it or shipping it.</strong></p>

---

# PerformanceMonitor-Go

A from-scratch Go replacement for the Python service by
[sheetau](https://github.com/sheetau/PerformanceMonitor), with an optional
Windows tray. This repository is a fork of that project; its `main` branch now
carries the rewrite instead of the Python app. It serves the same JSON to the
same Wallpaper Engine pages at a fraction of the CPU cost.

The Python service measured on this machine: 26.3 percent of one core, with
`nvidia-smi.exe` spawned once per second at 50 ms per spawn, a 10 MB log that
never rotated, and intermittent HTTP 500s because it served a JSON file that the
sampler was truncating and rewriting at the same time.

This build samples with direct OS calls, no subprocess, and answers requests
from memory. Measured after the swap, 120 s window, service account:

| | Python service | PerformanceMonitor-Go |
| --- | --- | --- |
| CPU, live wallpaper polling | 21.0 percent of one core | 0.94 percent of one core |
| CPU, no client connected | 21.0 percent of one core | below measurement (0 ticks in 60 s) |
| CPU per `/performance` request | file open, parse and close | 0.094 ms |
| Memory | 14.1 MB | 38.7 MB |
| Log | 10.27 MB, unbounded | a few hundred bytes, 2 MB cap |
| Sample cost | not reported | 2.0 ms wall per tick |
| GPU source | `nvidia-smi.exe` process | `nvml.dll` on NVIDIA, WDDM counters on AMD and Intel |

The live figure is dominated by the wallpaper's own polling rate, at 0.094 ms of
server CPU per request, not by sampling. The Python service paid that same
request cost plus a file read and JSON parse on every call, and paid 50 ms for
`nvidia-smi` every second whether anyone was watching or not.

The JSON contract was compared field by field against the live Python service
before the swap (`deploy/compare.ps1`), and network figures were checked against
an independent adapter counter: old 540 kbit/s up and 175 down, new 547 and 163,
ground truth 534 and 151 over the same 15 s window.

## Download

The latest `PerformanceMonitorSetup.exe` is on the releases page:

https://github.com/SuppliedOrange/PerformanceMonitor/releases/latest

Releases are built by GitHub Actions from the tagged commit, not uploaded by
hand. Each release includes a SHA-256 file and a build provenance attestation.
Verify a download with:

```powershell
Get-FileHash .\PerformanceMonitorSetup.exe -Algorithm SHA256
gh attestation verify PerformanceMonitorSetup.exe --repo SuppliedOrange/PerformanceMonitor
```

The workflow is in `.github/workflows/build.yml`.

## Contract

Nothing a wallpaper sees has changed.

| Endpoint | Purpose |
| --- | --- |
| `GET http://127.0.0.1:5000/performance` | Current frame |
| `GET http://127.0.0.1:5000/status` | Liveness, port, GPU, paused, request count |
| `OPTIONS` | CORS preflight, 204 |

`/performance` fields, matching the original names, units and rounding:

- `timestamp`, `psutil.cpu`, `psutil.cpu_percore`, `psutil.memory`, `psutil.memory_gb`
- `psutil.gpu_usage`, `psutil.vram_usage`, `psutil.vram_gb`, `psutil.gpu_temp`
- `psutil.upload_speed`, `psutil.download_speed`
- `psutil.<letter>_disk` for every formatted drive visible to the account
- `hwinfo`: array of `{id, sensor, label, value, valueraw, color}`, or null when disabled

Units are deliberately unchanged, including the original quirk where the
network figures are labelled KB/s but computed as `bytes * 8 / 1000`, which is
kilobits per second. Changing it would change the numbers on the wallpaper.

CORS also matches: a missing `Origin` gets `*`, an opaque `null` origin is
echoed as `null`, `http://127.0.0.1...` and `http://localhost...` are echoed with
`Vary: Origin`, and any other origin gets no allow header.

GPU fields depend on the backend. On NVIDIA they come from NVML and include
temperature. On AMD and Intel the service falls back to the WDDM performance
counters for usage and dedicated VRAM, with DXGI for the total; `gpu_temp` stays
null there unless HWiNFO publishes it in the `hwinfo` array. DXGI totals can be
slightly lower than NVML because reserved memory is excluded, so percentages can
differ by a point or two between vendors.

Config is read from `%ProgramData%\PerformanceMonitor\config.json`, with the same
`port`, `collect.psutil`, `collect.hwinfo` and `user_sid` keys and the same
defaults (5000, both true). A missing file means defaults. The settings dialog
writes it atomically through the service.

Behaviour matches upstream v1.2.1, released 10 Dec 2026: `/performance` is served
from memory, and HWiNFO sensor ids with gaps are returned instead of stopping at
the first missing index.

## Tray

`PerformanceMonitorTray.exe` is a C# WinForms app (0.3.2) targeting .NET
Framework 4.8, which is inbox on Windows 10 and 11, so it has no runtime
prerequisite. It holds no state and does no sampling. It is optional and per
user; closing it leaves the service and the wallpapers untouched.

It uses an `ApplicationContext` instead of a main form, so closing a dialog can
never end the tray process. The UI is drawn by hand: a frameless dark window,
pill toggles, flat buttons and a dark context menu, sharing one palette.

Menu: status line, Pause or Resume, Stop or Start monitoring, Status, Settings,
HWiNFO sensors, Open data folder, Open log, Restart service (admin), Exit tray.

The Status window opens once on first run and from the menu afterwards. It
answers the only question a new user has: is the wallpaper actually reading
values? It shows the service state, the GPU backend, the number of HWiNFO
readings, and the request count or the age of the last `/performance` request.
If no wallpaper has asked for data, it says so instead of showing blanks.

- **Pause** stops sampling and keeps serving the last frame, so the wallpaper
  freezes. Pause resets when the service restarts.
- **Stop monitoring** closes the sampler and the listener, so the wallpaper sees
  the endpoint disappear. Start monitoring brings it back.

Settings: collector toggles, port with a bind test and automatic rollback, and a
login startup switch. Saving goes through the control pipe, so the service
validates the port and writes the config file; a refused bind leaves the previous
settings in place.

The HWiNFO panel reports three separate facts (installed, running, Gadget sensors
visible), offers a guided winget install or the official download page, and never
bundles HWiNFO. It also turns on the global Gadget switch itself by writing
`HKCU\Software\HWiNFO64\Sensors\EnableVSB`, and refuses while HWiNFO is running
because HWiNFO rewrites its settings on exit. The per reading
"Report value in gadget" flags live in HWiNFO's own sensor configuration, and its
process runs elevated, so selecting readings stays a manual step in HWiNFO;
`-settings` and `-hwinfo` open a panel directly and the Start Menu shortcut uses
the former.

The tray registers itself under the current user's `Run` key when installed. Its
log is `%TEMP%\PerformanceMonitorTray.log`, capped at 128 KB.

## Control channel

The service listens on the named pipe `\\.\pipe\PerformanceMonitorControl`. The
ACL allows SYSTEM, Administrators and interactive users only; it is not
reachable over the network. The HTTP listener stays read only, because any
wallpaper page can reach localhost.

Commands: `status`, `pause`, `resume`, `on`, `off`, `reload`. The same commands
are available from the service binary so scripts do not need the tray:

```powershell
PerformanceMonitor-Go.exe status
PerformanceMonitor-Go.exe pause
PerformanceMonitor-Go.exe reload
```

## Build

The service builds on any Linux box with Go:

```bash
ssh buildbox 'rm -rf /tmp/pmgo-src && mkdir -p /tmp/pmgo-src'
scp -r . buildbox:/tmp/pmgo-src/
scp deploy/build.sh buildbox:/tmp/pmgo-build.sh
ssh buildbox 'bash /tmp/pmgo-build.sh'
scp buildbox:/tmp/PerformanceMonitor-Go.exe ./PerformanceMonitor-Go.new.exe
```

The tray and the setup exe build locally. From the project root:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

That builds `tray\build.ps1` (net48), copies the service, tray and icon into
`installer\payload`, builds the setup project, and writes
`PerformanceMonitorSetup.exe`. If a `PerformanceMonitor-Go.new.exe` exists it is
packaged, otherwise the root `PerformanceMonitor-Go.exe` is used, so a new
service build can be staged before the running one is replaced.

`app.ico` must sit next to the tray exe in production; it is embedded in both
executables as the window icon and copied by the installer. It uses classic DIB
entries because Windows icon APIs do not all accept PNG compressed entries.

## Install

Double-click `PerformanceMonitorSetup.exe` and accept the UAC prompt. One page:
install or repair, start the tray at login, and optionally install HWiNFO for
temperatures if it is missing.

The setup exe stops and deletes any existing service named `PerformanceMonitor`
(including the Python build), copies the service, tray and icon to
`C:\Program Files\PerformanceMonitor`, creates an auto start LocalSystem service,
a common Start Menu shortcut, and a per user login entry for the tray, registers
an uninstaller in Apps and Features, starts the tray, and shows the Status window
once so the user can see whether their wallpaper is reading data.

Silent install, used for testing and scripts:

```powershell
PerformanceMonitorSetup.exe /silent
```

Add `/hwinfo` to also install HWiNFO through winget, hidden and unattended:

```powershell
PerformanceMonitorSetup.exe /silent /hwinfo
```

Uninstall from Apps and Features, or run:

```powershell
"C:\Program Files\PerformanceMonitor\Uninstall.exe" /uninstall
```

Add `/silent` to skip the confirmation and progress window. Uninstall stops and
deletes the service, removes both shortcuts, the login entry, the uninstall
entry, `%ProgramData%\PerformanceMonitor`, and the install folder.

The binaries are not code signed. Windows SmartScreen will warn on first run:
choose **More info**, then **Run anyway**. There is no certificate budget for this
project, and buying one would not change anything else.

To go back to Python:

```
sc.exe create PerformanceMonitor binPath= "\"C:\Path\To\PerformanceMonitor\PerformanceMonitor.exe\" --run-service" start= auto DisplayName= "Performance Monitor Service"
sc.exe start PerformanceMonitor
```

## How it stays cheap

- One goroutine samples once per second. Requests never trigger sampling.
- CPU: `GetSystemTimes`, plus `NtQuerySystemInformation` class 8 for per core.
- Memory: `GlobalMemoryStatusEx`.
- Network: one `GetIfTable2` call for every adapter, limited to the adapter list
  psutil used, so filter bindings are not counted multiple times.
- Disk: `GetLogicalDrives`, `GetVolumeInformationW`, `GetDiskFreeSpaceExW`,
  cached for ten seconds so a dead mapped drive cannot stall a tick. Volumes
  under 1 GiB are skipped, so tiny cards and recovery partitions do not appear as
  "0.0 GB" in the wallpaper.
- GPU: `nvml.dll` loaded in process on NVIDIA, for usage, VRAM and temperature.
  On AMD and Intel, two WDDM counters (engine utilization and dedicated memory)
  are read every two seconds, with DXGI for the total VRAM. No vendor process and
  no driver either way.
- HWiNFO: registry read every 5 seconds, cached in between.
- The frame is marshalled once per tick and stored; the handler only writes
  bytes. No disk access on the request path.
- Log: 2 MB cap with one rotation, one summary line a minute.

The first frame after start reports zero CPU and zero network, because it only
primes the counters. The second frame, one second later, is live.

## Limits

- Windows only. The service is a native exe; the tray and setup target .NET
  Framework 4.8, which is inbox on Windows 10 and 11, so there is no runtime to
  install.
- The binaries are unsigned, so SmartScreen warns on first run. Code signing is
  the only fix and is out of scope for this project.
- HWiNFO is installed on this machine but was not publishing Gadget values. The
  global switch is automated (registry `EnableVSB`), but the per reading
  "Report value in gadget" flags stay manual: HWiNFO runs elevated, so its UI
  cannot be driven by the non elevated tray, and its sensor keys are version
  specific. The panel says exactly which of the conditions is missing.
- GPU values on NVIDIA come from NVML. Verified live in session 0 after the swap:
  usage, VRAM and temperature all report real readings. On AMD and Intel the WDDM
  fallback covers usage and VRAM but not temperature; the fallback was validated
  on this machine by forcing it, not on AMD hardware.
- WDDM VRAM totals come from DXGI and can read slightly lower than NVML, because
  reserved memory is excluded.
- Mapped network drives are not reported, because the service account has none.
  This matches the Python service, which also ran as LocalSystem.
- The control pipe admits any interactive user on the machine. On a shared
  desktop, that is every logged in user.
- The listener is loopback only, as before.
