<div align="center">

# ⚡ OpenPerf

**开源实时游戏帧率、硬件遥测、Direct2D 游戏内监控与整机功耗能耗分析工具**

[![License: AGPL v3](https://img.shields.io/badge/License-AGPLv3-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Avalonia 12](https://img.shields.io/badge/UI-Avalonia%2012%20%2B%20Semi-8B5CF6.svg)](https://avaloniaui.net/)
[![NativeAOT](https://img.shields.io/badge/Daemon-NativeAOT%20win--x64-10B981.svg)](#架构设计)

[English](README.md) · **简体中文**

</div>

---

## 项目简介

**OpenPerf** 是一款面向 PC 游戏玩家与硬件爱好者的开源轻量级性能与能耗监控工具。

区别于常驻重型界面框架的同类软件，OpenPerf 采用 **NativeAOT 常驻采集后台 + 按需加载 Avalonia 桌面界面** 的双进程协同架构，同时在使用体验上保持开箱即用的一体化联动：

- **`OpenPerf.Daemon`**：以 **.NET 10 NativeAOT** 编译并在 Windows 系统托盘安静常驻。负责 ETW / PresentMon 帧时间采样、多厂商 GPU / CPU / 主板传感器轮询、会话电能积分与碳排估算、零托管分配 Direct2D 游戏悬浮窗绘制，以及游戏进退自动识别录制。
- **`OpenPerf.UI`**：基于 **Avalonia 12 + Semi.Avalonia + Ursa + ScottPlot 5** 构建的深色桌面端界面。启动时自动检测并静默拉起后台 Daemon；关闭主窗口即彻底退出前端进程释放界面内存，后台托盘与游戏监控录制持续不中断，点击托盘 **「退出 OpenPerf」** 可联动安全退出全部进程。

---

## 核心功能

### 1. 硬件概览（配置清单 + 实时状态卡）
- **电脑配置清单**：清晰展示处理器型号与核心/线程数、显卡型号与显存容量、物理内存容量、主板型号、硬盘列表、显示器分辨率/刷新率及系统版本，支持一键复制配置文本。
- **四张实时状态卡片**：
  - **处理器 (CPU)**：总占用率、核心/封装温度、封装功耗（W）、有效频率（MHz）。
  - **显卡 (GPU)**：完整支持 NVIDIA（`nvml.dll`）、AMD（`AdlxShim` / ADLX SDK）、Intel（`ControlLib.dll` / IGCL）及 Windows DXGI/PDH 多卡采集，显示占用率、核心/热点温度、显存、功耗与风扇转速。
  - **内存**：系统已用/总容量进度条，以及当前前台游戏进程的独立内存占用（Working Set）。
  - **硬盘与风扇**：NVMe 硬盘温度、磁盘读写吞吐与活动时间占比，以及基于 PawnIO 的主板 Super I/O 实时风扇转速（支持主流 `ITE IT86xx/IT87xx` 16 位高精度与 `Nuvoton NCT67xx` 芯片）。
- **PawnIO 驱动检测与一键安装**：内置驱动状态检测、官方签名安装程序自动下载/离线识别与 UAC 提权安装，安装完成后免重启热重载；提供内核传感器总开关与反作弊兼容性提示，随时按需开启或关闭。

### 2. 游戏监控与零分配 Direct2D 悬浮窗 (OSD)
- **原生 Direct2D 悬浮窗（`Ctrl+Shift+F9`）**：跟随游戏窗口层级与位置且绝不抢占游戏焦点，渲染热路径保持 **0 字节托管堆分配**，最大程度避免对游戏帧时间产生干扰。
- **灵活定制显示**：支持悬浮窗位置（顶部居中 / 四角）、字号（小/中/大）、刷新频率与仅对游戏窗口显示策略，并可自由勾选要展示的传感器指标（FPS、1% Low、P99 帧时间、CPU/GPU 温度与功耗、显存、内存、网络、累计耗电等）。
- **游戏黑白名单与自动录制**：支持全局自动检测游戏或仅监控白名单程序、自动递归忽略白/黑名单程序派生子进程，进入/退出游戏按延迟参数自动启停录制。

### 3. `< 1 MB` 轻量化录制与赛后性能报告
- **全量精确统计 + 有界紧凑落盘**：内存实时计算完整会话的精确统计口径（平均 FPS、1% Low、0.1% Low、P95/P99 帧时间、卡顿帧占比、帧率区间分布与整局耗电千瓦时/电费/碳排 $\text{gCO}_2$），同时以极值包络压缩写入磁盘，将常规对局录制目录稳定控制在 **1 MB 以内**（含 `recording.sqlite3`、CSV 与 `summary.json`）。
- **赛后性能总结弹窗**：游戏结束退出后在屏幕右下角弹出精简总结卡片（`PostGamePopupWindow`），一目了然查看帧率分布、流畅度评级与硬件极值，并支持一键打开完整性能报告页面。
- **6 标签交互式复盘图表（ScottPlot 5）**：在同一会话内切换查看 **FPS、帧生成时间、占用率 (%)、温度 (°C)、频率 (MHz)、功耗 (W)** 曲线；坐标系严格防负值越界拖拽，支持滚轮缩放、鼠标悬停十字准星读数、流畅度等级评定（`S`–`D`）、分硬件汇总卡片及性能摘要一键复制。

### 4. 三语实时切换与托盘控制
- 界面与原生 Win32 托盘右键菜单均支持 **跟随系统 (`auto`) / 简体中文 (`zh-CN`) / English (`en-US`) / 日本語 (`ja-JP`)** 实时无刷新切换。
- 支持可选的 Windows 开机自启配置。

---

## 架构设计

```mermaid
flowchart LR
    UI["OpenPerf.UI<br/>(Avalonia 12 / Semi / ScottPlot 5)"]
    IPC["命名管道 / Unix Socket IPC<br/>(OpenPerf.Core 通信协议)"]
    Daemon["OpenPerf.Daemon<br/>(.NET 10 NativeAOT 守护进程 + 托盘)"]
    Frames["帧率与帧时间采集<br/>(PresentMon / 原生 ETW)"]
    Sensors["多平台硬件遥测<br/>(ADLX / NVML / IGCL / PDH / EMI / PawnIO)"]
    OSD["Direct2D 游戏 OSD<br/>(热路径零托管分配)"]
    Store["本地会话与性能报告存储<br/>(紧凑 SQLite / CSV / JSON)"]

    UI <--> IPC
    IPC <--> Daemon
    Daemon --> Frames
    Daemon --> Sensors
    Daemon --> OSD
    Daemon --> Store
    UI -. 读取复盘 .-> Store
```

### 目录结构

| 路径 | 说明 |
| --- | --- |
| [`src/OpenPerf.Core`](src/OpenPerf.Core) | 跨平台数据模型、IPC 协议、紧凑时间线降采样引擎、能耗积分、SQLite/CSV/报告生成与三语本地化资源 |
| [`src/OpenPerf.Daemon`](src/OpenPerf.Daemon) | NativeAOT 后台服务主进程、IPC 服务端、游戏自动会话状态机、托盘联动与 `--cli` 命令行入口 |
| [`src/OpenPerf.Platform.Windows`](src/OpenPerf.Platform.Windows) | Windows 硬件与帧采集成熟实现（ETW、PresentMon、ADLX、NVML、IGCL、EMI、PDH、电池、硬件清单、PawnIO CPU/风扇、Direct2D OSD、Win32 托盘） |
| [`src/OpenPerf.Platform.Linux`](src/OpenPerf.Platform.Linux) | Linux HAL 适配层与共享 `NvmlGpuProvider`（`libnvidia-ml.so.1`） |
| [`src/OpenPerf.Platform.MacOS`](src/OpenPerf.Platform.MacOS) | macOS HAL 适配层 |
| [`src/OpenPerf.UI`](src/OpenPerf.UI) | Avalonia 12 桌面前端（硬件概览、游戏监控、性能报告、设置页及赛后弹窗） |
| [`src/OpenPerf.Installer`](src/OpenPerf.Installer) | 零外部依赖的 `.NET 10 NativeAOT` Windows 深色安装包与卸载器子项目（支持快捷方式、计划任务自启与系统卸载注册表） |
| [`scripts/package-windows.ps1`](scripts/package-windows.ps1) | Windows x64 一键打包脚本，自动生成安装程序（`-setup.exe`）、便携版压缩包与 `SHA256SUMS.txt` |
| [`.github/workflows`](.github/workflows) | GitHub Actions 持续集成与推送 `v*` 标签自动发布 Release 工作流 |
| [`native/AdlxShim`](native/AdlxShim) | AMD ADLX SDK 原生 C++ 桥接库（无外部 SDK 头文件时可构建可加载回退 Stub） |
| [`tests/OpenPerf.Core.Tests`](tests/OpenPerf.Core.Tests) | 核心引擎、自动会话、紧凑录制体积、能耗积分与报告兼容性 xUnit 测试集 |
| [`build/verify`](build/verify) | 核心行为与 OSD 分配检查 `CoreCheck`，以及桌面视图和报表生命周期检查 `UiLifecycleCheck` |

---

## 快速开始

### 环境要求
- **[.NET 10 SDK](https://dotnet.microsoft.com/)** 或更高版本
- **Windows 10 / 11 x64**（以获取完整游戏帧率、功耗与显卡遥测能力）
- *（可选，NativeAOT 发布 / C++ Shim 编译需要）* Visual Studio C++ 桌面开发工作负载与 CMake
- *（可选）* Intel PresentMon 共享服务（未安装时自动使用 Windows 原生 ETW 采集游戏帧时间）
- *（可选）* **[PawnIO](https://github.com/namazso/PawnIO)** 内核驱动（可在软件内「硬件概览」或「设置」页面一键下载并提权安装，用于获取 CPU 核心温度与主板风扇转速）

### 构建与运行

```powershell
# 克隆仓库
git clone https://github.com/xiaojiang233/OpenPerf.git
cd OpenPerf

# 编译整个解决方案
dotnet build OpenPerf.sln -c Release

# 启动桌面前端（会自动检测并在后台拉起 OpenPerf.Daemon）
dotnet run --project src/OpenPerf.UI -c Release
```

### 打包 Windows 安装程序与便携包（`win-x64`）

```powershell
# 自动编译 NativeAOT 守护进程、独立单文件 UI 与深色 NativeAOT 安装程序
./scripts/package-windows.ps1
```

产物输出至 `artifacts/release/`：
- `OpenPerf-v1.0.0-win-x64-setup.exe`（支持深色交互向导、`--silent` 静默安装与 `--uninstall` 卸载）
- `OpenPerf-v1.0.0-win-x64-portable.zip`
- `SHA256SUMS.txt`

Radeon 功耗采集需要用 AMD ADLX SDK 构建桥接库。打包时可通过 `-AdlxSdkRoot` 或 `ADLX_SDK_ROOT` 指定 SDK；脚本也会使用本地 `build/adlx-sdk` 已配置的有效 SDK 路径重新编译桥接库。

安装目录须位于本地固定 NTFS 卷上并由管理员控制，默认路径为 `Program Files\OpenPerf`。覆盖更新会根据安装清单清理旧版文件。静默卸载会返回实际卸载结果。如果独立卸载程序仍在运行，Windows 会在下次重启时删除 `Program Files` 下的卸载程序。

推送形如 `v1.0.0` 的 Git 标签时，[`.github/workflows/release.yml`](.github/workflows/release.yml) 将自动完成测试、打包并发布 GitHub Release。

### 发布 NativeAOT 后台服务（`win-x64`）

```powershell
dotnet publish src/OpenPerf.Daemon/OpenPerf.Daemon.csproj -c Release -r win-x64 -o artifacts/win-x64
```

#### 可选：编译 AMD ADLX 原生桥接 DLL
```powershell
# 将 ADLX_SDK_ROOT 指向含有 Include、ADLXHelper 和 Platform 的官方 AMD SDK 目录。
cmake -S native/AdlxShim -B build/adlx-sdk -A x64 "-DADLX_SDK_ROOT=$env:ADLX_SDK_ROOT"
cmake --build build/adlx-sdk --config Release

# 或构建无 SDK 依赖的回退 DLL
cmake -S native/AdlxShim -B build/adlx-fallback -A x64
cmake --build build/adlx-fallback --config Release

# 发布时自动打包 AdlxShim.dll
$shim = (Resolve-Path build/adlx-sdk/Release/AdlxShim.dll).Path
dotnet publish src/OpenPerf.Daemon/OpenPerf.Daemon.csproj -c Release -r win-x64 "-p:AdlxShimPath=$shim" -o artifacts/win-x64
```

### 运行测试与基准校验

```powershell
# 运行 Core 单元测试
dotnet test tests/OpenPerf.Core.Tests/OpenPerf.Core.Tests.csproj -c Release

# 运行 CoreCheck（含 OSD 预热后 0 字节托管分配校验）
dotnet run --project build/verify/CoreCheck/CoreCheck.csproj -c Release
```

---

## 快捷键、配置与命令行

### 默认全局快捷键
- **`Ctrl + Shift + F9`**：切换游戏内 Direct2D OSD 悬浮窗显示
- **`Ctrl + Shift + F10`**：手动开始 / 停止性能与能耗录制

### 默认配置与录制目录
- **Windows**：`%LOCALAPPDATA%\OpenPerf\`（含 `config.json`、`recordings\`、`reports\`）
- **Linux / macOS**：`~/.openperf/`

### Daemon 命令行工具
```powershell
dotnet run --project src/OpenPerf.Daemon -- --cli status
dotnet run --project src/OpenPerf.Daemon -- --cli sensors
dotnet run --project src/OpenPerf.Daemon -- --cli setLocale zh-CN
dotnet run --project src/OpenPerf.Daemon -- --cli start
dotnet run --project src/OpenPerf.Daemon -- --cli stop
dotnet run --project src/OpenPerf.Daemon -- --cli latest_report
```

---

## 跨平台支持矩阵

| 功能模块 | Windows (x64) | Linux | macOS |
| --- | :---: | :---: | :---: |
| IPC 通信与录制引擎 | ✅ Named Pipes | ✅ Unix Domain Socket | ✅ Unix Domain Socket |
| 帧率与帧生成时间 (`FPS`, `1% Low`, `P99`) | ✅ PresentMon + 原生 ETW | 🚧 Stub | 🚧 Stub |
| 多厂商 GPU 遥测 | ✅ NVML + ADLX + IGCL + DXGI/PDH | ✅ NVML (`libnvidia-ml.so.1`) | 🚧 Stub |
| CPU / 主板风扇 / 电池与整机功耗 | ✅ EMI + PDH + Battery + PawnIO | 🚧 Stub | 🚧 Stub |
| Direct2D 游戏悬浮窗与原生托盘 | ✅ 零分配 D2D + Win32 托盘 | ❌ — | ❌ — |
| Avalonia 12 桌面界面 | ✅ 完整支持 | ✅ 可编译（HAL 占位） | ✅ 可编译（HAL 占位） |

---

## 开源许可与第三方致谢

- **开源协议**：本项目基于 **GNU Affero General Public License v3.0 (`AGPL-3.0-only`)** 开源，完整条款请参阅 [LICENSE](LICENSE)。
- **第三方依赖与硬件集成致谢**：本项目所集成的 Avalonia、Semi.Avalonia、Ursa、ScottPlot、Lucide.Avalonia / Lucide Icons、SQLitePCLRaw、SkiaSharp、Google ANGLE、Inter、PresentMon、PawnIO / PawnIO.Modules 等依赖库与驱动接口的完整许可证清单，请参阅 [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md)。
