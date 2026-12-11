# Third-Party Notices and Dependency Licenses

OpenPerf is licensed under the **GNU Affero General Public License v3.0 (AGPL-3.0-only)**. See [LICENSE](LICENSE).

This document lists the third-party libraries, fonts, icons, and optional/native hardware interfaces used by OpenPerf.

---

## 1. .NET & Avalonia NuGet Dependencies

| Package / Component | Version | License | Upstream / Notes |
| --- | --- | --- | --- |
| **Avalonia** (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Skia`, `Avalonia.Win32`, `Avalonia.X11`, `Avalonia.Native`, `Avalonia.FreeDesktop`, `Avalonia.HarfBuzz`) | 12.1.3 | MIT | https://avaloniaui.net/ |
| **Avalonia.Fonts.Inter** (`Inter` typeface) | 12.1.3 | SIL OFL 1.1 (wrapper MIT) | https://rsms.me/inter/ |
| **Avalonia.Angle.Windows.Natives** (Google ANGLE) | 2.1.27548 | BSD-3-Clause | https://chromium.googlesource.com/angle/angle |
| **Semi.Avalonia** | 12.1.0.2 | MIT | https://github.com/irihitech/Semi.Avalonia |
| **Irihi.Ursa** & **Irihi.Ursa.Themes.Semi** | 2.3.2 | MIT | https://github.com/irihitech/Ursa.Avalonia |
| **ScottPlot** & **ScottPlot.Avalonia** | 5.1.59 | MIT | https://scottplot.net/ |
| **Lucide.Avalonia** | 0.2.34 | MIT | https://github.com/dme-compunet/Lucide.Avalonia |
| **Lucide Icons** (bundled vector icon set) | Upstream Lucide | ISC | https://lucide.dev/ |
| **CommunityToolkit.Mvvm** | 8.4.2 | MIT | https://github.com/CommunityToolkit/dotnet |
| **Microsoft.Data.Sqlite** | 10.0.15 | MIT | https://github.com/dotnet/efcore |
| **SQLitePCLRaw** (`bundle_e_sqlite3`, `core`, `lib.e_sqlite3`, `provider.e_sqlite3`) | 2.1.13 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| **SQLite** (embedded native database engine) | Bundled via SQLitePCLRaw | Public Domain | https://www.sqlite.org/copyright.html |
| **SkiaSharp** & **HarfBuzzSharp** | 3.119.4 / 8.3.1.3 | MIT | https://github.com/mono/SkiaSharp |
| **MicroCom.Runtime** | 0.11.6 | MIT | https://github.com/kekekeks/MicroCom |
| **Tmds.DBus.Protocol** | 0.94.1 | MIT | https://github.com/tmds/Tmds.DBus |

---

## 2. Hardware Telemetry, Drivers & System Interfaces

| Component / Integration | License | Upstream / Notes |
| --- | --- | --- |
| **PawnIO** (`namazso/PawnIO` kernel driver, optional user-installed) | GNU GPL-2.0-or-later (with special IOCTL/LGPL exception) | https://github.com/namazso/PawnIO — Communicated with out-of-process over Windows IOCTL (`DeviceIoControl`) only when explicitly installed/enabled by the user. |
| **PawnIO Modules** (`AMDFamily17.bin`, `IntelMSR.bin`, `LpcIO.bin`) | GNU LGPL-2.1-or-later | https://github.com/namazso/PawnIO.Modules — Pre-signed read-only hardware register modules loaded into PawnIO when enabled. |
| **Intel PresentMon** (`PresentMonAPI2.dll` / Shared Service) | MIT | https://github.com/GameTechDev/PresentMon — Loaded dynamically at runtime when installed or placed alongside `OpenPerf.Daemon`. |
| **Intel IGCL (`ControlLib.dll`)** | MIT | https://github.com/intel/drivers.gpu.control-library — Dynamically loaded Intel GPU driver telemetry library on Windows. |
| **AMD ADLX** (`native/AdlxShim`) | AGPL-3.0 (shim) / MIT (pinned SDK used by GitHub Actions) | https://github.com/GPUOpen-LibrariesAndSDKs/ADLX — Packages built with the pinned SDK include its notice in `LICENSE.ADLX.txt`. |
| **NVIDIA NVML** (`nvml.dll` / `libnvidia-ml.so.1`) | Proprietary / System Driver ABI | Loaded dynamically from installed NVIDIA display drivers (`System32` / system path); not redistributed. |

---

## 3. Test & Tooling Dependencies (Not Redistributed)

| Package | Version | License | Notes |
| --- | --- | --- | --- |
| **xUnit** | 2.9.2 | Apache-2.0 | Unit testing framework (`tests/OpenPerf.Core.Tests`) |
| **xunit.runner.visualstudio** | 2.8.2 | Apache-2.0 | Test adapter (`PrivateAssets="all"`) |
| **Microsoft.NET.Test.Sdk** | 17.11.1 | MIT | .NET test host SDK |
