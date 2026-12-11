<div align="center">

# ⚡ OpenPerf

**Open-Source Real-Time Frame Pacing, Hardware Telemetry, In-Game OSD & Energy Consumption Monitor**

[![License: AGPL v3](https://img.shields.io/badge/License-AGPLv3-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Avalonia 12](https://img.shields.io/badge/UI-Avalonia%2012%20%2B%20Semi-8B5CF6.svg)](https://avaloniaui.net/)
[![NativeAOT](https://img.shields.io/badge/Daemon-NativeAOT%20win--x64-10B981.svg)](#architecture)

**English** · [简体中文](README.zh-CN.md)

</div>

---

## Overview

**OpenPerf** is a lightweight desktop performance, thermal, and energy monitoring suite designed for PC gaming and hardware diagnostics.

Unlike heavy monolithic monitoring suites that keep a full browser or GUI framework resident in RAM while you play, OpenPerf separates telemetry collection from the desktop interface:

- **`OpenPerf.Daemon`** runs silently in the Windows system tray as a **.NET 10 NativeAOT** background service—sampling ETW/PresentMon frames, multi-vendor GPU/CPU/motherboard sensors, integrating session power & carbon cost, driving a zero-allocation Direct2D in-game HUD, and auto-recording game sessions.
- **`OpenPerf.UI`** is a sleek **Avalonia 12 + Semi.Avalonia + Ursa + ScottPlot 5** control center that automatically connects to (and if needed launches) the background daemon on startup, and exits cleanly when closed to free **100% of UI memory** while background monitoring continues uninterrupted.

---

## Key Features

### 1. Hardware Overview & Inventory
- **System Configuration Checklist**: Displays processor (physical cores & logical threads), graphics adapters & binary GiB VRAM, physical RAM capacity, motherboard model, storage drives, active displays (resolution & refresh rate), and Windows build—with one-click clipboard copy.
- **4 Live Hardware Cards**:
  - **CPU**: Overall load, package/die temperature, package power (W), and effective clock (MHz).
  - **GPU (Multi-Adapter)**: Utilization, core & hotspot temperatures, VRAM used/total, board power, and fan RPM/% across NVIDIA (`nvml.dll`), AMD (`AdlxShim` / ADLX SDK), and Intel (`ControlLib.dll` / IGCL) alongside Windows DXGI/PDH fallbacks.
  - **Memory**: Physical RAM usage bar and active foreground game working set.
  - **Storage & Cooling**: NVMe temperature, disk read/write throughput, active time %, and motherboard Super I/O fan speeds (`ITE IT86xx/IT87xx` & `Nuvoton NCT67xx`).
- **One-Click PawnIO Integration**: Built-in driver status detection (`NotInstalled` / `InstalledDisabled` / `Active`), official signed installer downloader/launcher, hot-reload via IPC, and an anti-cheat toggle to disable kernel sensor polling anytime.

### 2. Game Monitoring & Zero-Allocation Direct2D OSD
- **Hardware-Accelerated Overlay (`Ctrl+Shift+F9`)**: Native Direct2D + DirectWrite layered window anchored cleanly above the active game window without stealing focus, featuring **0-byte managed heap allocations** on the warm render path.
- **Customizable Layout & Sensors**: Choose corner/top-bar position (`OverlayCorner`), Small/Medium/Large sizing (`OverlayFontSize`), refresh cadence, game-window-only visibility, and exact displayed telemetry items (`OsdSensorMask`).
- **Auto Session Recording & Filtering**: Automatically begins session tracking when a game starts and stops cleanly after exit grace timeout, with Blacklist/Whitelist executable rules and automatic child-process tree exclusion.

### 3. Bounded Sub-1MB Recordings & GamePP-Style Reports
- **Full Accuracy in `< 1 MB` Disk Footprint**: Computes exact full-sample statistics (`Average FPS`, `1% Low`, `0.1% Low`, `P95/P99 Frame Time`, median frame time, stutter frames, FPS distribution buckets) in memory while streaming bounded min-max envelope timelines (`recording.sqlite3` + CSV + `summary.json`).
- **Post-Game Summary Popup**: Automatically surfaces a compact bottom-right summary card after a game exits, with instant access to full session analysis.
- **Interactive 6-Tab Charts (`ScottPlot.Avalonia`)**: Inspect synchronized **FPS**, **Frame Time**, **Utilization (%)**, **Temperature (°C)**, **Clock (MHz)**, and **Power (W)** curves with clamped non-negative axes, hover crosshair readout, smoothness grading (`S`–`D`), diagnostic insights, structured hardware summary cards, and total energy cost ($\text{kWh}$, electricity cost, and $\text{CO}_2$ emissions).

### 4. Multi-Language & Native System Integration
- Real-time UI & system tray translation across **English (`en-US`)**, **Simplified Chinese (`zh-CN`)**, and **Japanese (`ja-JP`)** (`auto` follows OS language).
- Optional Windows startup registration and linked shutdown from the Win32 tray menu.

---

## Architecture

```mermaid
flowchart LR
    UI["OpenPerf.UI<br/>(Avalonia 12 / Semi / ScottPlot 5)"]
    IPC["Named Pipe / Unix Socket IPC<br/>(OpenPerf.Core Protocol)"]
    Daemon["OpenPerf.Daemon<br/>(.NET 10 NativeAOT Service + Tray)"]
    Frames["Frame Timing<br/>(PresentMon / Native ETW)"]
    Sensors["Hardware Sensors<br/>(ADLX / NVML / IGCL / PDH / EMI / PawnIO)"]
    OSD["Direct2D OSD<br/>(0-Alloc Layered Window)"]
    Store["Storage & Reports<br/>(Bounded SQLite / CSV / JSON)"]

    UI <--> IPC
    IPC <--> Daemon
    Daemon --> Frames
    Daemon --> Sensors
    Daemon --> OSD
    Daemon --> Store
    UI -. reads .-> Store
```

### Repository Layout

| Directory | Purpose |
| --- | --- |
| [`src/OpenPerf.Core`](src/OpenPerf.Core) | Cross-platform models, IPC protocol, compact timeline engine, energy integrator, SQLite/CSV writers, report generator, and localization (`en-US`, `zh-CN`, `ja-JP`) |
| [`src/OpenPerf.Daemon`](src/OpenPerf.Daemon) | NativeAOT background service, IPC server, auto-session state machine, tray lifecycle, and CLI client |
| [`src/OpenPerf.Platform.Windows`](src/OpenPerf.Platform.Windows) | Windows telemetry providers (ETW, PresentMon, ADLX, NVML, IGCL, EMI, PDH, Battery, Hardware Inventory, PawnIO CPU/Fan, Direct2D OSD, Win32 Tray) |
| [`src/OpenPerf.Platform.Linux`](src/OpenPerf.Platform.Linux) | Linux HAL stubs and shared `NvmlGpuProvider` (`libnvidia-ml.so.1`) |
| [`src/OpenPerf.Platform.MacOS`](src/OpenPerf.Platform.MacOS) | macOS HAL stubs |
| [`src/OpenPerf.UI`](src/OpenPerf.UI) | Avalonia 12 desktop frontend (`HardwareOverview`, `GameMonitoring`, `Reports`, `Settings` + `PostGamePopupWindow`) |
| [`src/OpenPerf.Installer`](src/OpenPerf.Installer) | Dependency-free `.NET 10 NativeAOT` Windows dark-mode installer & uninstaller subproject (Task Scheduler logon task, Start Menu/Desktop shortcuts, Add/Remove Programs registration) |
| [`scripts/package-windows.ps1`](scripts/package-windows.ps1) | End-to-end Windows x64 release packager (`-setup.exe`, `-portable.zip`, `SHA256SUMS.txt`) |
| [`.github/workflows`](.github/workflows) | GitHub Actions CI build/test workflow and automatic release publishing on `v*` tags |
| [`native/AdlxShim`](native/AdlxShim) | C++ native bridge for AMD ADLX SDK (includes a safe fallback stub when built without ADLX SDK headers) |
| [`tests/OpenPerf.Core.Tests`](tests/OpenPerf.Core.Tests) | xUnit test suite for recording compatibility, compact timelines, auto-session state machine, energy integration, and reporting |
| [`build/verify`](build/verify) | `CoreCheck` for core behavior and OSD allocations, and `UiLifecycleCheck` for desktop view and report lifecycles |

---

## Getting Started

### Prerequisites
- **[.NET 10 SDK](https://dotnet.microsoft.com/)** (or newer)
- **Windows 10 / 11 x64** for full hardware & frame telemetry
- *(Optional for NativeAOT / C++ Shim)* **Visual Studio 2022/2026 C++ Desktop Development** workload + **CMake**
- *(Optional for Intel PresentMon backend)* Intel PresentMon Service / `PresentMonAPI2.dll` (otherwise OpenPerf falls back to native Windows ETW)
- *(Optional for CPU Die Temp & Super I/O Fans)* **[PawnIO](https://github.com/namazso/PawnIO)** — can be installed directly inside the Settings or Hardware Overview page

### Build & Run

```powershell
# Clone repository
git clone https://github.com/xiaojiang233/OpenPerf.git
cd OpenPerf

# Build full solution (Release)
dotnet build OpenPerf.sln -c Release

# Launch the desktop UI (automatically starts & connects to OpenPerf.Daemon)
dotnet run --project src/OpenPerf.UI -c Release
```

### Build Windows Installer & Portable Release (`win-x64`)

```powershell
# Builds NativeAOT Daemon + SingleFile self-contained UI + NativeAOT Setup EXE
./scripts/package-windows.ps1
```

Outputs are written to `artifacts/release/`:
- `OpenPerf-v1.0.0-win-x64-setup.exe` (supports interactive dark-mode GUI, `--silent`, and `--uninstall`)
- `OpenPerf-v1.0.0-win-x64-portable.zip`
- `SHA256SUMS.txt`

Radeon power readings require a shim built with the AMD ADLX SDK. Set `-AdlxSdkRoot` or `ADLX_SDK_ROOT` when packaging. The script can also rebuild the shim using a valid SDK path already configured in the local `build/adlx-sdk` directory.

The installer requires an administrator-controlled folder on a fixed NTFS drive and defaults to `Program Files\OpenPerf`. Updating in place uses the installation manifest to remove obsolete files. Silent uninstall returns the removal status. The separate uninstaller stays under `Program Files` until Windows can delete it, at the next restart if it is still running.

Pushing a Git tag such as `v1.0.0` automatically triggers [`.github/workflows/release.yml`](.github/workflows/release.yml) to build, test, package, and publish a GitHub Release.

### Publish NativeAOT Daemon (`win-x64`)

```powershell
dotnet publish src/OpenPerf.Daemon/OpenPerf.Daemon.csproj -c Release -r win-x64 -o artifacts/win-x64
```

#### Optional: Build AMD ADLX Native Shim
```powershell
# Set ADLX_SDK_ROOT to the official SDK directory containing Include, ADLXHelper, and Platform.
cmake -S native/AdlxShim -B build/adlx-sdk -A x64 "-DADLX_SDK_ROOT=$env:ADLX_SDK_ROOT"
cmake --build build/adlx-sdk --config Release

# Or fallback loadable stub without ADLX SDK
cmake -S native/AdlxShim -B build/adlx-fallback -A x64
cmake --build build/adlx-fallback --config Release

# Publish Daemon bundled with AdlxShim.dll
$shim = (Resolve-Path build/adlx-sdk/Release/AdlxShim.dll).Path
dotnet publish src/OpenPerf.Daemon/OpenPerf.Daemon.csproj -c Release -r win-x64 "-p:AdlxShimPath=$shim" -o artifacts/win-x64
```

### Run Verification & Tests

```powershell
# Core unit tests
dotnet test tests/OpenPerf.Core.Tests/OpenPerf.Core.Tests.csproj -c Release

# Core IPC / locale / Direct2D 0-byte allocation benchmark
dotnet run --project build/verify/CoreCheck/CoreCheck.csproj -c Release
```

---

## Hotkeys, Configuration & CLI

### Default Global Hotkeys
- **`Ctrl + Shift + F9`**: Toggle in-game Direct2D OSD visibility
- **`Ctrl + Shift + F10`**: Start / Stop manual performance recording

### Data & Configuration Paths
- **Windows**: `%LOCALAPPDATA%\OpenPerf\` (`config.json`, `recordings\`, `reports\`)
- **Linux / macOS**: `~/.openperf/`

### CLI Commands (Daemon)
```powershell
dotnet run --project src/OpenPerf.Daemon -- --cli status
dotnet run --project src/OpenPerf.Daemon -- --cli sensors
dotnet run --project src/OpenPerf.Daemon -- --cli setLocale en-US
dotnet run --project src/OpenPerf.Daemon -- --cli start
dotnet run --project src/OpenPerf.Daemon -- --cli stop
dotnet run --project src/OpenPerf.Daemon -- --cli latest_report
```

---

## Platform Support Matrix

| Capability | Windows (x64) | Linux | macOS |
| --- | :---: | :---: | :---: |
| IPC & Recording Engine | ✅ Named Pipes | ✅ Unix Domain Socket | ✅ Unix Domain Socket |
| Frame Pacing (`FPS`, `1% Low`, `P99`) | ✅ PresentMon + Native ETW | 🚧 Stub | 🚧 Stub |
| GPU Telemetry | ✅ NVML + ADLX + IGCL + DXGI/PDH | ✅ NVML (`libnvidia-ml.so.1`) | 🚧 Stub |
| CPU / Motherboard / Power Telemetry | ✅ EMI + PDH + Battery + PawnIO | 🚧 Stub | 🚧 Stub |
| Direct2D In-Game OSD & Win32 Tray | ✅ Zero-Alloc D2D + Native Tray | ❌ — | ❌ — |
| Avalonia 12 Desktop UI | ✅ Full Support | ✅ Compiles (HAL Stubs) | ✅ Compiles (HAL Stubs) |

---

## License & Third-Party Notices

- **License**: OpenPerf is free software licensed under the **GNU Affero General Public License v3.0 (`AGPL-3.0-only`)**. See [LICENSE](LICENSE) for the full text.
- **Third-Party Components**: Full acknowledgments and licenses for Avalonia, Semi.Avalonia, Ursa, ScottPlot, Lucide.Avalonia / Lucide Icons, SQLitePCLRaw, SkiaSharp, Google ANGLE, Inter, PresentMon, PawnIO / PawnIO.Modules, and optional SDK integrations are listed in [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md).
