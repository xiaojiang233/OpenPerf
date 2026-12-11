using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

public readonly record struct TrayMenuStrings(string Tooltip, string ShowUi, string ToggleOsd, string Exit);

/// <summary>NativeAOT-safe Win32 Shell_NotifyIconW tray controller with localized dynamic popup menu.</summary>
public sealed unsafe partial class WindowsTrayIcon : IDisposable
{
    private const uint WmNull = 0x0000;
    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmCancelMode = 0x001F;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint WmApp = 0x8000;
    private const uint WmTrayCallback = WmApp + 1;
    private const uint WmUpdateTip = WmApp + 2;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfChecked = 0x00000008;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmReturnCmd = 0x0100;

    private const int GwlpUserData = -21;

    private const uint CmdShowUi = 1001;
    private const uint CmdToggleOsd = 1002;
    private const uint CmdExit = 1003;

    private readonly Func<(TrayMenuStrings Strings, bool OverlayVisible, bool OverlayAvailable)> _stateProvider;
    private readonly Action _onShowUi;
    private readonly Action _onToggleOsd;
    private readonly Action _onExit;
    private readonly string _className;
    private Thread? _thread;
    private nint _hwnd;
    private nint _icon;
    private uint _taskbarCreatedMsg;
    private GCHandle _selfHandle;
    private int _disposed;

    public WindowsTrayIcon(
        Func<(TrayMenuStrings Strings, bool OverlayVisible, bool OverlayAvailable)> stateProvider,
        Action onShowUi,
        Action onToggleOsd,
        Action onExit)
    {
        _stateProvider = stateProvider;
        _onShowUi = onShowUi;
        _onToggleOsd = onToggleOsd;
        _onExit = onExit;
        _className = $"OpenPerfTray_{Environment.ProcessId}";
    }

    public static void AttachParentConsole() => _ = Native.AttachConsole(-1);

    public void Start()
    {
        if (_thread is not null)
            return;

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() => RunMessageLoop(ready))
        {
            Name = "OpenPerf tray",
            IsBackground = true
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Task.Wait(TimeSpan.FromSeconds(3));
    }

    public void RefreshMetadata()
    {
        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0 && Volatile.Read(ref _disposed) == 0)
            _ = Native.PostMessageW(hwnd, WmUpdateTip, 0, 0);
    }

    private void RunMessageLoop(TaskCompletionSource ready)
    {
        nint hInstance = Native.GetModuleHandleW(0);
        ushort atom = 0;
        _selfHandle = GCHandle.Alloc(this);
        try
        {
            _taskbarCreatedMsg = Native.RegisterWindowMessageW("TaskbarCreated");
            fixed (char* classNamePtr = _className)
            {
                var wc = new WndClassExW
                {
                    CbSize = (uint)sizeof(WndClassExW),
                    LpfnWndProc = &WndProc,
                    HInstance = hInstance,
                    LpszClassName = classNamePtr
                };
                atom = Native.RegisterClassExW(in wc);
            }

            if (atom == 0)
            {
                return;
            }

            nint hwnd = Native.CreateWindowExW(
                0, _className, "OpenPerf Tray", 0,
                0, 0, 0, 0, 0, 0, hInstance, 0);
            if (hwnd == 0)
            {
                return;
            }

            Native.SetWindowLongPtrW(hwnd, GwlpUserData, GCHandle.ToIntPtr(_selfHandle));
            Volatile.Write(ref _hwnd, hwnd);

            _icon = LoadOrCreateIcon();
            AddOrUpdateNotifyIcon(NimAdd);
            ready.TrySetResult();

            while (Volatile.Read(ref _disposed) == 0 && Native.GetMessageW(out Msg msg, 0, 0, 0) > 0)
            {
                Native.TranslateMessage(in msg);
                Native.DispatchMessageW(in msg);
            }
        }
        finally
        {
            nint hwnd = Interlocked.Exchange(ref _hwnd, 0);
            if (hwnd != 0)
            {
                RemoveNotifyIcon(hwnd);
                Native.DestroyWindow(hwnd);
            }
            if (_icon != 0)
            {
                Native.DestroyIcon(_icon);
                _icon = 0;
            }
            if (atom != 0)
                Native.UnregisterClassW(_className, hInstance);
            if (_selfHandle.IsAllocated)
                _selfHandle.Free();
            ready.TrySetResult();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        nint ptr = Native.GetWindowLongPtrW(hwnd, GwlpUserData);
        if (ptr != 0 && GCHandle.FromIntPtr(ptr).Target is WindowsTrayIcon instance)
        {
            if (msg == instance._taskbarCreatedMsg && msg != 0)
            {
                instance.AddOrUpdateNotifyIcon(NimAdd);
                return 0;
            }

            switch (msg)
            {
                case WmTrayCallback:
                    uint eventId = unchecked((uint)lParam.ToInt64()) & 0xFFFF;
                    if (eventId == WmLButtonDblClk)
                        instance._onShowUi();
                    else if (eventId is WmRButtonUp or WmContextMenu)
                        instance.ShowContextMenu(hwnd);
                    return 0;
                case WmUpdateTip:
                    instance.AddOrUpdateNotifyIcon(NimModify);
                    return 0;
                case WmClose:
                    RemoveNotifyIcon(hwnd);
                    Native.DestroyWindow(hwnd);
                    return 0;
                case WmDestroy:
                    Volatile.Write(ref instance._hwnd, 0);
                    Native.PostQuitMessage(0);
                    return 0;
            }
        }

        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(nint hwnd)
    {
        (TrayMenuStrings strings, bool overlayVisible, bool overlayAvailable) = _stateProvider();
        if (Native.GetCursorPos(out Point pt) == 0)
            return;

        nint menu = Native.CreatePopupMenu();
        if (menu == 0)
            return;

        try
        {
            Native.AppendMenuW(menu, MfString, CmdShowUi, strings.ShowUi);
            uint osdFlags = MfString
                | (overlayVisible ? MfChecked : 0u)
                | (overlayAvailable ? 0u : MfGrayed);
            Native.AppendMenuW(menu, osdFlags, CmdToggleOsd, strings.ToggleOsd);
            Native.AppendMenuW(menu, MfSeparator, 0, null);
            Native.AppendMenuW(menu, MfString, CmdExit, strings.Exit);
            Native.SetMenuDefaultItem(menu, CmdShowUi, 0);

            Native.SetForegroundWindow(hwnd);
            uint selected = Native.TrackPopupMenuEx(
                menu,
                TpmReturnCmd | TpmRightButton | TpmBottomAlign,
                pt.X, pt.Y, hwnd, 0);
            _ = Native.PostMessageW(hwnd, WmNull, 0, 0);

            switch (selected)
            {
                case CmdShowUi:
                    _onShowUi();
                    break;
                case CmdToggleOsd:
                    if (overlayAvailable)
                        _onToggleOsd();
                    break;
                case CmdExit:
                    _onExit();
                    break;
            }
        }
        finally
        {
            Native.DestroyMenu(menu);
        }
    }

    private void AddOrUpdateNotifyIcon(uint message)
    {
        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd == 0)
            return;

        (TrayMenuStrings strings, _, _) = _stateProvider();
        NotifyIconDataW data = default;
        data.CbSize = (uint)sizeof(NotifyIconDataW);
        data.HWnd = hwnd;
        data.UId = 1;
        data.UFlags = NifMessage | NifIcon | NifTip;
        data.UCallbackMessage = WmTrayCallback;
        data.HIcon = _icon;
        CopyTruncated(strings.Tooltip, data.SzTip, 128);
        _ = Native.Shell_NotifyIconW(message, in data);
    }

    private static void RemoveNotifyIcon(nint hwnd)
    {
        NotifyIconDataW data = default;
        data.CbSize = (uint)sizeof(NotifyIconDataW);
        data.HWnd = hwnd;
        data.UId = 1;
        _ = Native.Shell_NotifyIconW(NimDelete, in data);
    }

    private static void CopyTruncated(string source, char* dest, int capacity)
    {
        int len = Math.Min(source.Length, capacity - 1);
        source.AsSpan(0, len).CopyTo(new Span<char>(dest, capacity));
        dest[len] = '\0';
    }

    private static nint LoadOrCreateIcon()
    {
        if (Environment.ProcessPath is { Length: > 0 } exePath)
        {
            nint small = 0;
            uint extracted = Native.ExtractIconExW(exePath, 0, null, &small, 1);
            if (extracted > 0 && small != 0)
                return small;
        }

        // Programmatic 16x16 ARGB OpenPerf lightning icon fallback (e.g. under dotnet run / apphost).
        const int Size = 16;
        uint* pixels = stackalloc uint[Size * Size];
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                bool border = x == 0 || y == 0 || x == Size - 1 || y == Size - 1;
                pixels[y * Size + x] = border ? 0xFF3B82F6u : 0xFF181C28u;
            }
        }
        ReadOnlySpan<int> boltRows =
        [
            0b0000_0001_1000_0000,
            0b0000_0011_1000_0000,
            0b0000_0111_0000_0000,
            0b0000_1110_0000_0000,
            0b0001_1111_1110_0000,
            0b0000_0001_1100_0000,
            0b0000_0011_1000_0000,
            0b0000_0111_0000_0000,
            0b0000_1110_0000_0000,
            0b0000_1100_0000_0000
        ];
        for (int r = 0; r < boltRows.Length; r++)
        {
            int mask = boltRows[r];
            int y = r + 3;
            for (int x = 0; x < Size; x++)
            {
                if ((mask & (1 << (15 - x))) != 0)
                    pixels[y * Size + x] = 0xFF22D3EEu;
            }
        }

        nint colorBmp = Native.CreateBitmap(Size, Size, 1, 32, pixels);
        uint* emptyMask = stackalloc uint[Size * Size];
        new Span<uint>(emptyMask, Size * Size).Clear();
        nint maskBmp = Native.CreateBitmap(Size, Size, 1, 1, emptyMask);
        var iconInfo = new IconInfo { FIcon = 1, HbmMask = maskBmp, HbmColor = colorBmp };
        nint hIcon = Native.CreateIconIndirect(in iconInfo);
        if (colorBmp != 0) Native.DeleteObject(colorBmp);
        if (maskBmp != 0) Native.DeleteObject(maskBmp);
        return hIcon;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0)
        {
            _ = Native.PostMessageW(hwnd, WmCancelMode, 0, 0);
            _ = Native.PostMessageW(hwnd, WmClose, 0, 0);
        }

        if (_thread is not null && Environment.CurrentManagedThreadId != _thread.ManagedThreadId)
            _thread.Join();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Pt;
        public uint LPrivate;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint CbSize, Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> LpfnWndProc;
        public int CbClsExtra, CbWndExtra;
        public nint HInstance, HIcon, HCursor, HbrBackground;
        public char* LpszMenuName;
        public char* LpszClassName;
        public nint HIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint CbSize;
        public nint HWnd;
        public uint UId, UFlags, UCallbackMessage;
        public nint HIcon;
        public fixed char SzTip[128];
        public uint DwState, DwStateMask;
        public fixed char SzInfo[256];
        public uint UVersion;
        public fixed char SzInfoTitle[64];
        public uint DwInfoFlags;
        public Guid GuidItem;
        public nint HBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int FIcon;
        public uint XHotspot, YHotspot;
        public nint HbmMask, HbmColor;
    }

    private static partial class Native
    {
        [LibraryImport("kernel32.dll")]
        public static partial int AttachConsole(int processId);
        [LibraryImport("kernel32.dll")]
        public static partial nint GetModuleHandleW(nint name);
        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        public static partial ushort RegisterClassExW(in WndClassExW wcx);
        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial int UnregisterClassW(string className, nint hInstance);
        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        public static partial nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
        [LibraryImport("user32.dll")]
        public static partial int DestroyWindow(nint hwnd);
        [LibraryImport("user32.dll")]
        public static partial nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);
        [LibraryImport("user32.dll")]
        public static partial int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
        [LibraryImport("user32.dll")]
        public static partial int TranslateMessage(in Msg msg);
        [LibraryImport("user32.dll")]
        public static partial nint DispatchMessageW(in Msg msg);
        [LibraryImport("user32.dll")]
        public static partial void PostQuitMessage(int exitCode);
        [LibraryImport("user32.dll")]
        public static partial int PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
        [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static partial nint SetWindowLongPtrW(nint hwnd, int index, nint value);
        [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static partial nint GetWindowLongPtrW(nint hwnd, int index);
        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint RegisterWindowMessageW(string name);
        [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial int Shell_NotifyIconW(uint message, in NotifyIconDataW data);
        [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint ExtractIconExW(string file, int index, nint* phiconLarge, nint* phiconSmall, uint nIcons);
        [LibraryImport("user32.dll")]
        public static partial int DestroyIcon(nint hIcon);
        [LibraryImport("user32.dll")]
        public static partial nint CreateIconIndirect(in IconInfo iconInfo);
        [LibraryImport("gdi32.dll")]
        public static partial nint CreateBitmap(int width, int height, uint planes, uint bpp, void* bits);
        [LibraryImport("gdi32.dll")]
        public static partial int DeleteObject(nint handle);
        [LibraryImport("user32.dll")]
        public static partial int GetCursorPos(out Point pt);
        [LibraryImport("user32.dll")]
        public static partial int SetForegroundWindow(nint hwnd);
        [LibraryImport("user32.dll")]
        public static partial nint CreatePopupMenu();
        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial int AppendMenuW(nint menu, uint flags, nuint id, string? item);
        [LibraryImport("user32.dll")]
        public static partial int SetMenuDefaultItem(nint menu, uint item, uint byPos);
        [LibraryImport("user32.dll")]
        public static partial uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint lptpm);
        [LibraryImport("user32.dll")]
        public static partial int DestroyMenu(nint menu);
    }
}
