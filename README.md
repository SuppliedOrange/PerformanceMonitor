<h1 align="center">⚠️ This project used heavy AI</h1>

<p align="center"><strong>Most of the code, documentation and interface in this repository were produced with heavy AI assistance. It has been vetted by a human & other AI agents to check for bad code & edge-cases.</strong></p>

---

# PerformanceMonitor-Go

A from-scratch Go replacement for the Python PerformanceMonitor by
[sheetau](https://github.com/sheetau/PerformanceMonitor), with a native Windows
tray. This repository is a fork of that project; `main` now carries the rewrite
instead of the Python app. It serves the same JSON to the same Wallpaper Engine
pages at a fraction of the CPU cost.

## Download

The latest `PerformanceMonitorSetup.exe` is on the releases page:

https://github.com/SuppliedOrange/PerformanceMonitor/releases/latest

Releases are built by GitHub Actions from the tagged commit, not uploaded by
hand. Each release includes a SHA-256 file and a build provenance attestation:

```powershell
Get-FileHash .\PerformanceMonitorSetup.exe -Algorithm SHA256
gh attestation verify PerformanceMonitorSetup.exe --repo SuppliedOrange/PerformanceMonitor
```

The workflow is `.github/workflows/build.yml`.

## What it does

- Samples CPU, memory, disk and network from the OS directly, once per second.
- Reads the GPU through NVML on NVIDIA, or the WDDM performance counters on AMD
  and Intel. No vendor process, no driver.
- Reads HWiNFO Gadget sensors when HWiNFO is running, for temperatures, clocks,
  fans and voltages. Optional for everything else.
- Serves `http://127.0.0.1:5000/performance` to wallpapers, compatible with the
  original contract.
- Ships a tray with pause and resume, monitoring on and off, settings, a HWiNFO
  panel, and a first-run status window that shows whether the wallpaper is
  actually reading data.

Measured against the Python service on the same machine, 120 s window:

| | Python service | PerformanceMonitor-Go |
| --- | --- | --- |
| CPU, live wallpaper polling | 21.0 percent of one core | 0.94 percent of one core |
| CPU, no client connected | 21.0 percent of one core | below measurement |
| CPU per `/performance` request | pre-1.2.1: file open, parse and close | 0.094 ms |
| Memory | 14.1 MB | 38.7 MB |
| Log | 10.27 MB, unbounded | 2 MB cap, one rotation |
| GPU source | `nvidia-smi.exe` process every second | `nvml.dll` or WDDM counters |

The live figure is almost entirely the wallpaper's own polling rate, at 0.094 ms
of server CPU per request. Against the Python service measured here (pre-1.2.1
file serving), add a file read and JSON parse per call; 1.2.1 fixed that part
upstream, leaving the per-second `nvidia-smi` spawn and the per-tick
`performance.json` write as the costs this service removes.

## Requirements

- Windows 10 or 11, x64.
- Nothing to install to run the app. The tray targets .NET Framework 4.8, which
  is inbox on both.
- To build: Go 1.24 or newer and the .NET SDK 8 or newer.

## Install

Double-click `PerformanceMonitorSetup.exe` and accept the UAC prompt. One page:
install or repair, start the tray at login, and optionally install HWiNFO for
temperatures if it is missing.

The setup stops and deletes any existing service named `PerformanceMonitor`
(including the Python build), copies the service, tray and icon to
`C:\Program Files\PerformanceMonitor`, creates the auto start LocalSystem
service, a common Start Menu shortcut, and a per user login entry for the tray,
registers an uninstaller in Apps and Features, starts the tray, and shows the
status window once.

Silent install, used by scripts:

```powershell
PerformanceMonitorSetup.exe /silent
PerformanceMonitorSetup.exe /silent /hwinfo   # also install HWiNFO through winget
```

Uninstall from Apps and Features, or:

```powershell
"C:\Program Files\PerformanceMonitor\Uninstall.exe" /uninstall
```

Add `/silent` to skip the confirmation and progress window. Uninstalling
never removes HWiNFO unless you ask for it: the setup window has an optional
"Also uninstall HWiNFO" toggle, the standalone uninstaller asks separately,
and scripts can add `/hwinfo` to a silent uninstall.

The binaries are not code signed, so SmartScreen warns on first run: choose
**More info**, then **Run anyway**.

To go back to Python:

```
sc.exe create PerformanceMonitor binPath= "\"C:\Path\To\PerformanceMonitor\PerformanceMonitor.exe\" --run-service" start= auto DisplayName= "Performance Monitor Service"
sc.exe start PerformanceMonitor
```

## Build on Windows

```powershell
winget install GoLang.Go
winget install Microsoft.DotNet.SDK.8
```

From the repository root:

```powershell
go build -trimpath -ldflags "-s -w -X performancemonitor-go/internal/version.Value=0.3.2" -o PerformanceMonitor-Go.exe .
powershell -ExecutionPolicy Bypass -File build.ps1
```

The first command builds the service. `build.ps1` builds the tray, copies the
service, tray and icon into the installer payload, builds the setup project, and
writes `PerformanceMonitorSetup.exe`. It needs no Visual Studio and no .NET
Framework targeting pack; the reference assemblies come from NuGet.

The same steps run in GitHub Actions on `windows-latest` for every push and pull
request. Pushing a `v*` tag builds the installer, writes its SHA-256, attests its
provenance, and publishes the release.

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
- `psutil.<letter>_disk` for every formatted drive over 1 GiB
- `hwinfo`: array of `{id, sensor, label, value, valueraw, color}`, or null when disabled

Units are deliberately unchanged, including the original quirk where the
network figures are labelled KB/s but computed as `bytes * 8 / 1000`, which is
kilobits per second. Changing it would change the numbers on the wallpaper.

CORS matches: a missing `Origin` gets `*`, an opaque `null` origin is echoed as
`null`, `http://127.0.0.1...` and `http://localhost...` are echoed with
`Vary: Origin`, and any other origin gets no allow header. One deliberate
tightening: the origin host must match exactly, so
`http://127.0.0.1.evil.example` is rejected where the Python prefix match
allowed it. Query strings are ignored (`/performance?x=1` serves the frame
where Python 404ed it), and non-GET methods get a JSON 405 where Python
returned its stdlib 501 page.

For anything that reads a file instead of HTTP, the service also rewrites
`performance.json` beside `config.json` every tick, atomically, as the Python
service did.

GPU fields depend on the backend. On NVIDIA they come from NVML and include
temperature. On AMD and Intel the service uses the WDDM performance counters for
usage and dedicated VRAM, with DXGI for the total; `gpu_temp` stays null there
unless HWiNFO publishes it. DXGI totals can be slightly lower than NVML because
reserved memory is excluded. On NVIDIA the v2 NVML memory call is used so
`vram_gb` matches `nvidia-smi` (reserved memory excluded from used); the v1
call counts reserved as used. Diagnostics: `PERFMON_GPU_BACKEND=wddm` forces
the counter backend, `PERFMON_GPU_ADAPTER=<substring>` selects the adapter by
description, and `PERFMON_GPU_DEBUG=1` logs the counter reads.

Config is read from `%ProgramData%\PerformanceMonitor\config.json`, with the same
`port`, `collect.psutil`, `collect.hwinfo` and `user_sid` keys and the same
defaults (5000, both true). A missing file means defaults. A malformed file
logs a warning and falls back to the defaults instead of failing to start, as
the Python service did. The settings dialog writes it atomically through the
service, preserving any unknown keys already in the file. `user_sid` is only
needed when HWiNFO publishes solely under your user hive: run `whoami /user`,
put the resulting SID in `user_sid`, and restart the service. The service also
searches loaded user hives automatically.

Behaviour matches upstream v1.2.1: `/performance` is served from memory, and
HWiNFO sensor ids with gaps are returned instead of stopping at the first missing
index.

## Tray

`PerformanceMonitorTray.exe` (0.3.2) is a WinForms app that holds no state and
does no sampling. Closing it leaves the service and the wallpapers untouched.

It uses an `ApplicationContext` instead of a main form, so closing a dialog can
never end the tray. The UI is drawn by hand: a frameless dark window, pill
toggles, flat buttons and a dark context menu.

Menu: status line, Pause or Resume, Stop or Start monitoring, Status, Settings,
HWiNFO sensors, Open data folder, Open log, Restart service (admin), Exit tray.

The Status window opens once on first run and from the menu afterwards. It shows
the service state, the GPU backend, the HWiNFO reading count, and whether the
wallpaper has requested data recently.

- **Pause** stops sampling and keeps serving the last frame, so the wallpaper
  freezes. Pause resets when the service restarts.
- **Stop monitoring** closes the sampler and the listener, so the wallpaper loses
  the endpoint. Start monitoring brings it back.

Settings: collector toggles, port with a bind test and automatic rollback, and a
login startup switch. Saving goes through the control pipe, so the service
validates the port and writes the config file; a refused bind leaves the previous
settings in place.

The HWiNFO panel reports installed, running, and Gadget sensors visible, offers a
guided winget install or the official download page, and never bundles HWiNFO. It
can turn on the global Gadget switch by writing
`HKCU\Software\HWiNFO64\Sensors\EnableVSB`, and refuses while HWiNFO is running
because HWiNFO rewrites its
settings on exit. Its **Set up readings** button automates the rest in one
elevated helper pass (one Windows prompt): it prepares HWiNFO's INI settings
(shared memory on, sensors minimized on startup), enumerates readings through
HWiNFO shared memory, writes the per-reading Gadget flags in the registry
while HWiNFO is closed, and relaunches HWiNFO publishing. Existing HWiNFO
users keep their window preferences (shared-memory and summary/minimize
settings are restored after setup) and any readings they already ticked keep
their slots - new flags append above them. Manual ticking in HWiNFO's
Configure Sensors > HWiNFO Gadget tab remains the fallback. The Gadget switch
alone publishes nothing until HWiNFO's Sensors window is running with
readings ticked, so the panel leads with launch/automatic setup steps.

The tray registers under the current user's `Run` key when installed. Its log is
`%TEMP%\PerformanceMonitorTray.log`, capped at 128 KB.

## Control channel

The service listens on `\\.\pipe\PerformanceMonitorControl`, with an ACL for
SYSTEM, Administrators and interactive users. The HTTP listener stays read only,
because any wallpaper page can reach localhost.

Commands: `status`, `pause`, `resume`, `on`, `off`, `reload`. The service binary
exposes them for scripts:

```powershell
PerformanceMonitor-Go.exe status
PerformanceMonitor-Go.exe pause
PerformanceMonitor-Go.exe reload
```

## How it stays cheap

- One goroutine samples once per second. Requests never trigger sampling.
- CPU: `GetSystemTimes`, plus `NtQuerySystemInformation` class 8 for per core.
- Memory: `GlobalMemoryStatusEx`.
- Network: one `GetIfTable2` call, limited to the adapters psutil used, so filter
  bindings are not counted multiple times.
- Disk: `GetLogicalDrives`, `GetVolumeInformationW`, `GetDiskFreeSpaceExW`,
  cached for ten seconds. Volumes under 1 GiB are skipped so tiny cards and
  recovery partitions do not appear as 0 GB.
- GPU: NVML on NVIDIA; two WDDM counters every two seconds plus DXGI on AMD and
  Intel.
- HWiNFO: registry read every five seconds, cached in between.
- The frame is marshalled once per tick and stored; handlers only write bytes.
- Log: 2 MB cap with one rotation, one summary line a minute.

The first frame after start reports zero CPU and network, because it only primes
the counters. The second frame is live.

## Limits

- The binaries are unsigned, so SmartScreen warns. Code signing is out of scope.
- HWiNFO's per reading "Report value in gadget" flags stay manual because HWiNFO
  runs elevated and its UI cannot be driven by the non elevated tray.
- The WDDM GPU path was validated by forcing it on NVIDIA and against the AMD
  Radeon integrated GPU in the development machine (usage and dedicated VRAM
  matched the Windows counters exactly). Discrete AMD cards were not available
  to test; temperature is not covered.
- DXGI VRAM totals can read slightly lower than NVML because reserved memory is
  excluded.
- Mapped network drives are not reported, because the service account has none.
- The control pipe admits any interactive user on the machine. That is a deliberate single-user-desktop tradeoff: restricting mutations to administrators would force the tray to run elevated for basic settings.
- The listener is loopback only.
