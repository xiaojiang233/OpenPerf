using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

public readonly record struct MonitorRect(int Left, int Top, int Width, int Height);

public readonly record struct GameWindowTarget(
    nint TopLevelHandle,
    uint ProcessId,
    int ClientLeft,
    int ClientTop,
    int ClientWidth,
    int ClientHeight,
    MonitorRect Monitor);

/// <summary>
/// Detects and tracks active game windows (foreground or visible side-by-side) using window classes,
/// fullscreen/D3D presentation state, Windows GameConfigStore metadata, and loaded graphics/game modules.
/// </summary>
public sealed unsafe partial class WindowsGameDetector
{
    private const uint MonitorDefaultToNearest = 2;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint WsCaption = 0x00C00000;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint DwmwaCloaked = 14;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Th32csSnapModule = 0x00000008;
    private const uint Th32csSnapModule32 = 0x00000010;
    private const uint QunsBusy = 2;
    private const uint QunsRunningD3dFullScreen = 3;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const uint KeyRead = 0x20019;
    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);

    private static readonly HashSet<string> DesktopShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    private static readonly HashSet<string> NonGameProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "openperf.ui", "openperf.daemon", "explorer", "searchhost", "startmenuexperiencehost",
        "shellexperiencehost", "lockapp", "dwm", "csrss", "taskmgr", "regedit", "mmc",
        "systemsettings", "control", "textinputhost", "widgets", "phoneexperiencehost",
        "msedge", "chrome", "firefox", "opera", "brave", "vivaldi", "arc", "msedgewebview2",
        "devenv", "code", "antigravity", "cursor", "windsurf", "rider64", "idea64", "clion64",
        "pycharm64", "webstorm64", "goland64", "sublime_text", "notepad++", "notepad",
        "cmd", "powershell", "pwsh", "windowsterminal", "wt", "conhost", "mintty",
        "qq", "qqex", "wechat", "weixin", "tim", "dingtalk", "feishu", "discord", "slack", "teams", "telegram",
        "chatgpt", "claude", "flclash", "clash", "v2rayn", "wetype_update",
        "radeonsoftware", "amdrsserv", "amdadlxserv", "amdrssrcext", "amdinstallmanager",
        "nvcontainer", "nvidia app", "nvidia overlay", "gamebar", "xboxpcapp",
        "gameviewer", "ovrserver_x64", "virtualdesktop", "parsec", "moonlight", "sunloginclient", "todesk",
        "powertoys", "powertoys.colorpickerui", "snipaste", "wallpaper32", "wallpaper64", "ui32",
        "steam", "steamwebhelper", "epicgameslauncher", "epicwebhelper", "wegame", "battle.net",
        "origin", "eadesktop", "ubisoftconnect", "playnite", "minecraftlauncher", "hmcl", "pcl", "pcl2", "bakaxl",
        "everything", "crossdeviceservice", "splayer-next", "potplayermini64", "mpv", "vlc", "spotify", "cloudmusic", "obs64", "obs32"
    };

    private static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow", "TaskListThumbnailWnd", "MultitaskingViewFrame"
    };

    private static readonly HashSet<string> KnownGameWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "GLFW30", "SDL_app", "UnityWndClass", "UnrealWindow", "CryENGINE",
        "RiotWindowClass", "SourceEngineWindow", "Valve001", "Direct3DWindowClass",
        "Godot_Engine", "LaunchUnrealUWindowsClient", "SandboxWindowClass", "GxWindowClass"
    };

    // Strict game-engine / game-SDK modules (exclude generic desktop UI graphics libs like d3d12/opengl32).
    private static readonly HashSet<string> GameRuntimeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "lwjgl.dll", "lwjgl_opengl.dll", "glfw.dll", "glfw3.dll",
        "unityplayer.dll",
        "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll",
        "sdl2.dll", "sdl3.dll", "openal32.dll", "openal.dll",
        "fmod.dll", "fmodstudio.dll", "steam_api64.dll", "steam_api.dll", "EOSSDK-Win64-Shipping.dll"
    };

    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly HashSet<string> _registeredGames = new(StringComparer.OrdinalIgnoreCase);
    private long _nextRegistryRefreshTicks;
    private long _nextVisibleScanTicks;
    private GameClassification _foregroundClassification;
    private GameClassification _backgroundClassification;
    private nint _activeTopHwnd;
    private nint _activeEffectiveHwnd;
    private uint _activePid;

    public static MonitorRect PrimaryMonitorBounds => new(0, 0,
        Math.Max(640, Native.GetSystemMetrics(SmCxScreen)),
        Math.Max(480, Native.GetSystemMetrics(SmCyScreen)));

    internal static uint ResolveForegroundPid(uint selfPid)
    {
        nint fg = Native.GetForegroundWindow();
        if (fg == 0)
            return 0;

        _ = Native.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0 || pid == selfPid)
            return 0;

        if (ReadWindowClass(fg).Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
        {
            nint childHwnd = fg;
            uint childPid = pid;
            TryResolveUwpChild(fg, ref childHwnd, ref childPid);
            if (childPid != 0 && childPid != selfPid)
                return childPid;
        }

        return pid;
    }

    public bool CheckForeground(uint configuredTargetPid, bool gamesOnly, out MonitorRect monitorBounds)
    {
        if (TryResolveTargetWindow(configuredTargetPid, gamesOnly, out GameWindowTarget target))
        {
            monitorBounds = target.Monitor;
            return true;
        }

        monitorBounds = PrimaryMonitorBounds;
        return false;
    }

    public bool TryResolveTargetWindow(uint configuredTargetPid, bool gamesOnly, out GameWindowTarget target) =>
        TryResolveTargetWindow(configuredTargetPid, gamesOnly, out target, processAllowed: null);

    public bool TryResolveTargetWindow(uint configuredTargetPid, bool gamesOnly, out GameWindowTarget target, Func<uint, bool>? processAllowed)
    {
        target = default;
        long now = Stopwatch.GetTimestamp();

        nint fg = Native.GetForegroundWindow();
        if (fg != 0)
        {
            string fgClass = ReadWindowClass(fg);
            if (gamesOnly && configuredTargetPid == 0 && DesktopShellClasses.Contains(fgClass))
            {
                // When user is actively on Desktop or Taskbar, hide OSD rather than hunting occluded background windows.
                ClearActiveWindow();
                return false;
            }

            if (IsTrackableWindow(fg))
            {
                _ = Native.GetWindowThreadProcessId(fg, out uint fgPid);
                if (fgPid != 0 && fgPid != _selfPid && !ShellWindowClasses.Contains(fgClass))
                {
                    nint effHwnd = fg;
                    uint effPid = fgPid;
                    if (fgClass.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                        TryResolveUwpChild(fg, ref effHwnd, ref effPid);

                    bool allowed = processAllowed is null || processAllowed(effPid);
                    if (allowed)
                    {
                        MonitorRect fgMonitor = GetMonitorBounds(fg, PrimaryMonitorBounds);
                        if (configuredTargetPid != 0)
                        {
                            if (effPid == configuredTargetPid)
                            {
                                SetActiveWindow(fg, effHwnd, effPid);
                                return TryBuildTarget(fg, effHwnd, effPid, fgMonitor, out target);
                            }
                        }
                        else if (!gamesOnly)
                        {
                            SetActiveWindow(fg, effHwnd, effPid);
                            return TryBuildTarget(fg, effHwnd, effPid, fgMonitor, out target);
                        }
                        else if (IsWindowGameCached(fg, effHwnd, effPid, fgClass, fgMonitor, now, isForeground: true))
                        {
                            SetActiveWindow(fg, effHwnd, effPid);
                            return TryBuildTarget(fg, effHwnd, effPid, fgMonitor, out target);
                        }
                    }
                }
            }
        }

        if (!gamesOnly && configuredTargetPid == 0)
        {
            ClearActiveWindow();
            return false;
        }

        // Keep following the active game window while user interacts with another side-by-side/dialog window,
        // unless the game itself is covered by a maximized foreground app on the same monitor.
        if (_activeTopHwnd != 0 && IsTrackableWindow(_activeTopHwnd))
        {
            _ = Native.GetWindowThreadProcessId(_activeTopHwnd, out uint ownerPid);
            if (ownerPid != 0 && (configuredTargetPid == 0 || _activePid == configuredTargetPid) &&
                (processAllowed is null || processAllowed(_activePid)))
            {
                nint boundsHwnd = _activeEffectiveHwnd != 0 && Native.IsWindow(_activeEffectiveHwnd) != 0
                    ? _activeEffectiveHwnd
                    : _activeTopHwnd;
                MonitorRect monitor = GetMonitorBounds(_activeTopHwnd, PrimaryMonitorBounds);
                if (!IsCoveredByMaximizedForeground(fg, _activeTopHwnd, monitor) &&
                    TryBuildTarget(_activeTopHwnd, boundsHwnd, _activePid, monitor, out target))
                {
                    return true;
                }
            }
        }

        ClearActiveWindow();

        if (now >= _nextVisibleScanTicks)
        {
            _nextVisibleScanTicks = now + Stopwatch.Frequency / 2;
            if (TryFindVisibleTargetWindow(configuredTargetPid, gamesOnly, now, fg, processAllowed,
                    out nint foundTop, out nint foundEff, out uint foundPid))
            {
                SetActiveWindow(foundTop, foundEff, foundPid);
                MonitorRect monitor = GetMonitorBounds(foundTop, PrimaryMonitorBounds);
                return TryBuildTarget(foundTop, foundEff, foundPid, monitor, out target);
            }
        }

        return false;
    }

    private void SetActiveWindow(nint topHwnd, nint effectiveHwnd, uint pid)
    {
        _activeTopHwnd = topHwnd;
        _activeEffectiveHwnd = effectiveHwnd;
        _activePid = pid;
    }

    private void ClearActiveWindow()
    {
        _activeTopHwnd = 0;
        _activeEffectiveHwnd = 0;
        _activePid = 0;
    }

    private bool IsWindowGameCached(nint topHwnd, nint effectiveHwnd, uint effectivePid, string topClass, MonitorRect monitor, long now, bool isForeground)
    {
        ref GameClassification cached = ref (isForeground ? ref _foregroundClassification : ref _backgroundClassification);
        if (effectivePid == cached.Pid && effectiveHwnd == cached.Window && now < cached.Expires)
            return cached.IsGame;

        string effectiveClass = effectiveHwnd == topHwnd ? topClass : ReadWindowClass(effectiveHwnd);
        bool isGame = EvaluateGameWindow(effectiveHwnd, effectivePid, effectiveClass, monitor, now, isForeground);

        long lifetime = isForeground ? Stopwatch.Frequency / 2 : Stopwatch.Frequency * 2;
        cached = new GameClassification(effectiveHwnd, effectivePid, now + lifetime, isGame);
        return isGame;
    }

    private readonly record struct GameClassification(nint Window, uint Pid, long Expires, bool IsGame);

    private static bool IsTrackableWindow(nint hwnd)
    {
        if (hwnd == 0 || Native.IsWindow(hwnd) == 0 || Native.IsWindowVisible(hwnd) == 0 || Native.IsIconic(hwnd) != 0)
            return false;

        uint exStyle = (uint)Native.GetWindowLongW(hwnd, GwlExStyle);
        if ((exStyle & WsExToolWindow) != 0)
            return false;
        if ((exStyle & (WsExTransparent | WsExLayered)) == (WsExTransparent | WsExLayered))
            return false;

        uint cloaked = 0;
        if (Native.DwmGetWindowAttribute(hwnd, DwmwaCloaked, out cloaked, sizeof(uint)) == 0 && cloaked != 0)
            return false;

        return true;
    }

    private static bool IsCoveredByMaximizedForeground(nint fg, nint targetTopHwnd, MonitorRect targetMonitor)
    {
        if (fg == 0 || fg == targetTopHwnd || Native.IsWindow(fg) == 0)
            return false;

        MonitorRect fgMonitor = GetMonitorBounds(fg, PrimaryMonitorBounds);
        if (fgMonitor != targetMonitor)
            return false;

        return Native.IsZoomed(fg) != 0 || IsBorderlessFullscreen(fg, fgMonitor);
    }

    private static bool TryBuildTarget(nint topHwnd, nint clientHwnd, uint pid, MonitorRect monitor, out GameWindowTarget target)
    {
        if (Native.GetClientRect(clientHwnd, out Rect clientRect) != 0 && clientRect.Right > 120 && clientRect.Bottom > 80)
        {
            Point origin = default;
            if (Native.ClientToScreen(clientHwnd, ref origin) != 0)
            {
                target = new GameWindowTarget(topHwnd, pid, origin.X, origin.Y, clientRect.Right, clientRect.Bottom, monitor);
                return true;
            }
        }

        if (Native.GetWindowRect(topHwnd, out Rect winRect) != 0)
        {
            int w = winRect.Right - winRect.Left;
            int h = winRect.Bottom - winRect.Top;
            if (w > 120 && h > 80)
            {
                target = new GameWindowTarget(topHwnd, pid, winRect.Left, winRect.Top, w, h, monitor);
                return true;
            }
        }

        target = default;
        return false;
    }

    private bool TryFindVisibleTargetWindow(uint configuredTargetPid, bool gamesOnly, long now, nint fg,
        Func<uint, bool>? processAllowed, out nint topHwnd, out nint effectiveHwnd, out uint effectivePid)
    {
        VisibleScanState state = new()
        {
            Detector = this,
            ConfiguredPid = configuredTargetPid,
            GamesOnly = gamesOnly,
            Now = now,
            ForegroundHwnd = fg,
            ProcessAllowed = processAllowed
        };
        GCHandle handle = GCHandle.Alloc(state);
        try
        {
            _ = Native.EnumWindows(&OnTopLevelWindow, GCHandle.ToIntPtr(handle));
            topHwnd = state.FoundTop;
            effectiveHwnd = state.FoundEffective;
            effectivePid = state.FoundPid;
            return topHwnd != 0;
        }
        finally
        {
            handle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnTopLevelWindow(nint hwnd, nint lParam)
    {
        if (GCHandle.FromIntPtr(lParam).Target is not VisibleScanState state)
            return 0;

        if (!IsTrackableWindow(hwnd))
            return 1;

        _ = Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == state.Detector._selfPid)
            return 1;

        string windowClass = ReadWindowClass(hwnd);
        if (ShellWindowClasses.Contains(windowClass))
            return 1;

        if (Native.GetClientRect(hwnd, out Rect cr) == 0 || cr.Right < 200 || cr.Bottom < 150)
            return 1;

        nint effHwnd = hwnd;
        uint effPid = pid;
        if (windowClass.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
            TryResolveUwpChild(hwnd, ref effHwnd, ref effPid);

        if (state.ProcessAllowed is { } filter && !filter(effPid))
            return 1;

        MonitorRect mon = GetMonitorBounds(hwnd, PrimaryMonitorBounds);
        if (IsCoveredByMaximizedForeground(state.ForegroundHwnd, hwnd, mon))
            return 1;

        if (state.ConfiguredPid != 0)
        {
            if (effPid != state.ConfiguredPid)
                return 1;
        }
        else if (state.GamesOnly)
        {
            if (!state.Detector.IsWindowGameCached(hwnd, effHwnd, effPid, windowClass, mon, state.Now, isForeground: false))
                return 1;
        }

        state.FoundTop = hwnd;
        state.FoundEffective = effHwnd;
        state.FoundPid = effPid;
        return 0;
    }

    private bool EvaluateGameWindow(nint hwnd, uint pid, string windowClass, MonitorRect monitor, long now, bool isForeground)
    {
        string? exePath = QueryProcessPath(pid);
        string procName = exePath is { Length: > 0 } ? Path.GetFileNameWithoutExtension(exePath) : string.Empty;
        if (procName.Length > 0 && NonGameProcesses.Contains(procName))
            return false;

        if (KnownGameWindowClasses.Contains(windowClass))
            return true;

        if (exePath is { Length: > 0 } && IsRegisteredGamePath(exePath, now))
            return true;

        if (HasGameRuntimeModules(pid))
            return true;

        if (isForeground)
        {
            _ = Native.SHQueryUserNotificationState(out uint notificationState);
            if (notificationState == QunsRunningD3dFullScreen)
                return true;

            if (IsBorderlessFullscreen(hwnd, monitor) &&
                (notificationState == QunsBusy || ((uint)Native.GetWindowLongW(hwnd, GwlStyle) & WsCaption) != WsCaption))
                return true;
        }

        return false;
    }

    private static bool IsBorderlessFullscreen(nint hwnd, MonitorRect monitor)
    {
        if (Native.GetWindowRect(hwnd, out Rect rect) == 0)
            return false;

        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;
        return w >= monitor.Width * 98 / 100 && h >= monitor.Height * 98 / 100;
    }

    private bool IsRegisteredGamePath(string exePath, long now)
    {
        if (now >= _nextRegistryRefreshTicks)
        {
            _nextRegistryRefreshTicks = now + Stopwatch.Frequency * 30;
            RefreshGameConfigStore();
        }
        return _registeredGames.Contains(exePath);
    }

    private void RefreshGameConfigStore()
    {
        _registeredGames.Clear();
        if (Native.RegOpenKeyExW(HkeyCurrentUser, @"System\GameConfigStore\Children", 0, KeyRead, out nint rootKey) != 0)
            return;

        try
        {
            char* subName = stackalloc char[256];
            byte* valueBuf = stackalloc byte[2048];
            for (uint index = 0; ; index++)
            {
                uint subLen = 256;
                int enumErr = Native.RegEnumKeyExW(rootKey, index, subName, ref subLen, 0, 0, 0, 0);
                if (enumErr != 0)
                    break;

                if (Native.RegOpenKeyExW(rootKey, subName, 0, KeyRead, out nint childKey) == 0)
                {
                    try
                    {
                        uint byteLen = 2048;
                        uint type = 0;
                        if (Native.RegQueryValueExW(childKey, "MatchedExeFullPath", 0, ref type, valueBuf, ref byteLen) == 0 &&
                            type is 1 or 2 && byteLen >= 2)
                        {
                            string path = new string((char*)valueBuf, 0, (int)(byteLen / 2)).TrimEnd('\0');
                            if (path.Length > 0)
                                _registeredGames.Add(path);
                        }
                    }
                    finally
                    {
                        _ = Native.RegCloseKey(childKey);
                    }
                }
            }
        }
        finally
        {
            _ = Native.RegCloseKey(rootKey);
        }
    }

    private static bool HasGameRuntimeModules(uint pid)
    {
        nint snap = Native.CreateToolhelp32Snapshot(Th32csSnapModule | Th32csSnapModule32, pid);
        if (snap == -1 || snap == 0)
            return false;

        try
        {
            ModuleEntry32W entry = default;
            entry.DwSize = (uint)sizeof(ModuleEntry32W);
            if (Native.Module32FirstW(snap, ref entry) == 0)
                return false;

            do
            {
                ReadOnlySpan<char> modSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry.SzModule);
                if (modSpan.Length > 0 && GameRuntimeModules.Contains(new string(modSpan)))
                    return true;
                entry.DwSize = (uint)sizeof(ModuleEntry32W);
            }
            while (Native.Module32NextW(snap, ref entry) != 0);
        }
        finally
        {
            _ = Native.CloseHandle(snap);
        }

        return false;
    }

    private static string ReadWindowClass(nint hwnd)
    {
        char* buf = stackalloc char[128];
        int len = Native.GetClassNameW(hwnd, buf, 128);
        return len > 0 ? new string(buf, 0, len) : string.Empty;
    }

    private static string? QueryProcessPath(uint pid)
    {
        nint process = Native.OpenProcess(ProcessQueryLimitedInformation, 0, pid);
        if (process == 0)
            return null;

        try
        {
            uint len = 1024;
            char* buf = stackalloc char[(int)len];
            return Native.QueryFullProcessImageNameW(process, 0, buf, ref len) != 0 && len > 0
                ? new string(buf, 0, (int)len)
                : null;
        }
        finally
        {
            _ = Native.CloseHandle(process);
        }
    }

    private static MonitorRect GetMonitorBounds(nint hwnd, MonitorRect fallback)
    {
        nint monitor = Native.MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == 0)
            return fallback;

        MonitorInfo mi = new() { Size = (uint)sizeof(MonitorInfo) };
        if (Native.GetMonitorInfoW(monitor, ref mi) == 0)
            return fallback;

        int w = mi.Monitor.Right - mi.Monitor.Left;
        int h = mi.Monitor.Bottom - mi.Monitor.Top;
        return w > 0 && h > 0 ? new(mi.Monitor.Left, mi.Monitor.Top, w, h) : fallback;
    }

    private static void TryResolveUwpChild(nint frameHwnd, ref nint childHwnd, ref uint childPid)
    {
        UwpChildSearch search = new() { ParentPid = childPid };
        GCHandle handle = GCHandle.Alloc(search);
        try
        {
            _ = Native.EnumChildWindows(frameHwnd, &OnChildWindow, GCHandle.ToIntPtr(handle));
            if (search.FoundHwnd != 0 && search.FoundPid != 0)
            {
                childHwnd = search.FoundHwnd;
                childPid = search.FoundPid;
            }
        }
        finally
        {
            handle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnChildWindow(nint hwnd, nint lParam)
    {
        if (GCHandle.FromIntPtr(lParam).Target is not UwpChildSearch search)
            return 0;

        _ = Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid != 0 && pid != search.ParentPid)
        {
            search.FoundHwnd = hwnd;
            search.FoundPid = pid;
            return 0;
        }
        return 1;
    }

    private sealed class VisibleScanState
    {
        public required WindowsGameDetector Detector;
        public uint ConfiguredPid;
        public bool GamesOnly;
        public long Now;
        public nint ForegroundHwnd;
        public Func<uint, bool>? ProcessAllowed;
        public nint FoundTop;
        public nint FoundEffective;
        public uint FoundPid;
    }

    private sealed class UwpChildSearch
    {
        public uint ParentPid;
        public nint FoundHwnd;
        public uint FoundPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public Rect Monitor, Work; public uint Flags; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ModuleEntry32W
    {
        public uint DwSize, Th32ModuleId, Th32ProcessId, GlblcntUsage, ProccntUsage;
        public nint ModBaseAddr;
        public uint ModBaseSize;
        public nint HModule;
        public fixed char SzModule[256];
        public fixed char SzExePath[260];
    }

    private static partial class Native
    {
        [LibraryImport("user32.dll")]
        public static partial nint GetForegroundWindow();
        [LibraryImport("user32.dll")]
        public static partial uint GetWindowThreadProcessId(nint window, out uint processId);
        [LibraryImport("user32.dll")]
        public static partial int IsWindow(nint window);
        [LibraryImport("user32.dll")]
        public static partial int IsIconic(nint window);
        [LibraryImport("user32.dll")]
        public static partial int IsZoomed(nint window);
        [LibraryImport("user32.dll")]
        public static partial int IsWindowVisible(nint window);
        [LibraryImport("user32.dll")]
        public static partial int GetClassNameW(nint window, char* className, int maxCount);
        [LibraryImport("user32.dll")]
        public static partial int GetWindowRect(nint window, out Rect rect);
        [LibraryImport("user32.dll")]
        public static partial int GetClientRect(nint window, out Rect rect);
        [LibraryImport("user32.dll")]
        public static partial int ClientToScreen(nint window, ref Point point);
        [LibraryImport("user32.dll")]
        public static partial int GetWindowLongW(nint window, int index);
        [LibraryImport("user32.dll")]
        public static partial nint MonitorFromWindow(nint window, uint flags);
        [LibraryImport("user32.dll")]
        public static partial int GetMonitorInfoW(nint monitor, ref MonitorInfo info);
        [LibraryImport("user32.dll")]
        public static partial int GetSystemMetrics(int index);
        [LibraryImport("user32.dll")]
        public static partial int EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> enumFunc, nint lParam);
        [LibraryImport("user32.dll")]
        public static partial int EnumChildWindows(nint parent, delegate* unmanaged[Stdcall]<nint, nint, int> enumFunc, nint lParam);
        [LibraryImport("dwmapi.dll")]
        public static partial int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);
        [LibraryImport("shell32.dll")]
        public static partial int SHQueryUserNotificationState(out uint state);
        [LibraryImport("kernel32.dll")]
        public static partial nint OpenProcess(uint desiredAccess, int inheritHandle, uint processId);
        [LibraryImport("kernel32.dll")]
        public static partial int QueryFullProcessImageNameW(nint process, uint flags, char* exeName, ref uint size);
        [LibraryImport("kernel32.dll")]
        public static partial int CloseHandle(nint handle);
        [LibraryImport("kernel32.dll")]
        public static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);
        [LibraryImport("kernel32.dll")]
        public static partial int Module32FirstW(nint snapshot, ref ModuleEntry32W entry);
        [LibraryImport("kernel32.dll")]
        public static partial int Module32NextW(nint snapshot, ref ModuleEntry32W entry);
        [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial int RegOpenKeyExW(nint key, string subKey, uint options, uint samDesired, out nint result);
        [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial int RegOpenKeyExW(nint key, char* subKey, uint options, uint samDesired, out nint result);
        [LibraryImport("advapi32.dll")]
        public static partial int RegEnumKeyExW(nint key, uint index, char* name, ref uint nameLen, nint reserved, nint cls, nint clsLen, nint lastWrite);
        [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial int RegQueryValueExW(nint key, string valueName, nint reserved, ref uint type, byte* data, ref uint dataLen);
        [LibraryImport("advapi32.dll")]
        public static partial int RegCloseKey(nint key);
    }
}
