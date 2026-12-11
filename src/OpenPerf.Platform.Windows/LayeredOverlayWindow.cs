using System.ComponentModel;
using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

internal sealed partial class LayeredOverlayWindow : IDisposable
{
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;
    private const uint WsPopup = 0x80000000;
    private const int GwlExStyle = -20;
    private const uint GwHwndPrev = 3;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private static readonly nint HwndTop = 0;
    private static readonly nint HwndTopMost = -1;
    private static readonly nint HwndNoTopMost = -2;
    private const uint WmHotkey = 0x0312;
    private const uint ControlShiftNoRepeat = 0x4006;
    private const int OverlayHotkey = 1, RecordHotkey = 2;

    private nint _window;
    private nint _bitmap;
    private nint _originalBitmap;
    private readonly int _width;
    private readonly int _height;
    private int _x;
    private int _y;
    private bool _overlayRegistered;
    private bool _recordRegistered;
    private bool _shown;

    public LayeredOverlayWindow(int width, int height, bool hotkeys)
    {
        _width = width;
        _height = height;
        MonitorRect primary = WindowsGameDetector.PrimaryMonitorBounds;
        _x = primary.Left + (primary.Width - width) / 2;
        _y = primary.Top + 8;
        try
        {
            _window = Native.CreateWindowExW(
                WsExTransparent | WsExLayered | WsExNoActivate | WsExToolWindow,
                "STATIC", "OpenPerf OSD", WsPopup, _x, _y, width, height, 0, 0, Native.GetModuleHandleW(0), 0);
            if (_window == 0)
                throw new Win32Exception();

            DeviceContext = Native.CreateCompatibleDC(0);
            if (DeviceContext == 0)
                throw new Win32Exception();

            BitmapInfo dib = new() { HeaderSize = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            _bitmap = Native.CreateDIBSection(DeviceContext, in dib, 0, out _, 0, 0);
            if (_bitmap == 0)
                throw new Win32Exception();

            nint original = Native.SelectObject(DeviceContext, _bitmap);
            if (original == 0 || original == -1)
                throw new Win32Exception();
            _originalBitmap = original;

            if (hotkeys)
            {
                _overlayRegistered = Native.RegisterHotKey(_window, OverlayHotkey, ControlShiftNoRepeat, 0x78) != 0; // F9
                _recordRegistered = Native.RegisterHotKey(_window, RecordHotkey, ControlShiftNoRepeat, 0x79) != 0; // F10
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public nint DeviceContext { get; private set; }

    public OverlayCommands PumpEvents()
    {
        OverlayCommands commands = OverlayCommands.None;
        while (Native.PeekMessageW(out Message message, 0, 0, 0, 1) != 0)
        {
            if (message.Id == WmHotkey)
            {
                commands |= message.WParam switch
                {
                    OverlayHotkey => OverlayCommands.ToggleOverlay,
                    RecordHotkey => OverlayCommands.ToggleRecording,
                    _ => OverlayCommands.None
                };
            }
            else
            {
                Native.TranslateMessage(in message);
                Native.DispatchMessageW(in message);
            }
        }

        return commands;
    }

    public void SetMonitorPlacement(MonitorRect monitor)
    {
        _x = monitor.Left + (monitor.Width - _width) / 2;
        _y = monitor.Top + 8;
    }

    public void SyncPlacement(nint targetTopHwnd, int clientLeft, int clientTop, int clientWidth, int clientHeight,
        MonitorRect monitor, OverlayCorner corner, int shiftX, int shiftY)
    {
        bool rightAligned = corner is OverlayCorner.TopRight or OverlayCorner.BottomRight;
        bool centerAligned = corner == OverlayCorner.TopCenter;
        bool bottomAligned = corner is OverlayCorner.BottomLeft or OverlayCorner.BottomRight;

        int x = centerAligned
            ? clientLeft + (clientWidth - _width) / 2
            : rightAligned
                ? clientLeft + clientWidth - _width - 4
                : clientLeft + 4;
        int y = bottomAligned
            ? clientTop + clientHeight - _height - 6
            : clientTop + 6;

        // Corner shifts run toward the game so a fullscreen anchor always has room to move.
        x += centerAligned ? shiftX : rightAligned ? -Math.Abs(shiftX) : Math.Abs(shiftX);
        y += bottomAligned ? -shiftY : shiftY;

        if (centerAligned)
        {
            // Keep top-center anchored to the game window even if _width exceeds narrower windows, clamping only center inside monitor.
            int centerX = x + _width / 2;
            int minCenter = monitor.Left + 80;
            int maxCenter = monitor.Left + Math.Max(80, monitor.Width - 80);
            centerX = Math.Clamp(centerX, minCenter, maxCenter);
            x = centerX - _width / 2;
        }
        else if (rightAligned)
        {
            int maxX = monitor.Left + monitor.Width - _width;
            int minX = monitor.Left + 240 - _width;
            if (minX > maxX) minX = maxX;
            x = Math.Clamp(x, minX, maxX);
        }
        else
        {
            int minX = monitor.Left;
            int maxX = monitor.Left + Math.Max(0, monitor.Width - 240);
            x = Math.Clamp(x, minX, maxX);
        }

        int minY = monitor.Top + 4;
        int maxY = monitor.Top + Math.Max(4, monitor.Height - _height - 4);
        y = Math.Clamp(y, minY, maxY);

        bool moved = x != _x || y != _y;
        _x = x;
        _y = y;

        if (!_shown || _window == 0)
            return;

        if (targetTopHwnd == 0)
        {
            if (moved)
                _ = Native.SetWindowPos(_window, 0, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            return;
        }

        bool selfTopmost = IsTopmost(_window);
        bool targetTopmost = IsTopmost(targetTopHwnd);
        bool targetForeground = targetTopHwnd == Native.GetForegroundWindow();

        // Stay directly one layer above targetTopHwnd without global always-on-top,
        // only matching topmost momentarily when an exclusive topmost game is foreground.
        if (!targetTopmost || !targetForeground)
        {
            if (selfTopmost)
                _ = Native.SetWindowPos(_window, HwndNoTopMost, x, y, 0, 0, SwpNoSize | SwpNoActivate);

            nint prev = Native.GetWindow(targetTopHwnd, GwHwndPrev);
            if (prev == _window)
            {
                if (moved)
                    _ = Native.SetWindowPos(_window, 0, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
            else
            {
                nint insertAfter = (prev == 0 || IsTopmost(prev)) ? HwndTop : prev;
                _ = Native.SetWindowPos(_window, insertAfter, x, y, 0, 0, SwpNoSize | SwpNoActivate);
            }
        }
        else
        {
            if (!selfTopmost)
                _ = Native.SetWindowPos(_window, HwndTopMost, x, y, 0, 0, SwpNoSize | SwpNoActivate);

            nint prev = Native.GetWindow(targetTopHwnd, GwHwndPrev);
            if (prev != _window)
            {
                nint insertAfter = prev == 0 ? HwndTopMost : prev;
                _ = Native.SetWindowPos(_window, insertAfter, x, y, 0, 0, SwpNoSize | SwpNoActivate);
            }
            else if (moved)
            {
                _ = Native.SetWindowPos(_window, 0, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
        }
    }

    private static bool IsTopmost(nint hwnd) =>
        ((uint)Native.GetWindowLongW(hwnd, GwlExStyle) & WsExTopmost) != 0;

    public void Present()
    {
        Point origin = default;
        Point position = new(_x, _y);
        Point size = new(_width, _height);
        BlendFunction blend = new() { SourceConstantAlpha = 255, AlphaFormat = 1 };
        if (Native.UpdateLayeredWindow(_window, 0, in position, in size, DeviceContext, in origin, 0, in blend, 2) == 0)
            throw new Win32Exception();
        if (!_shown)
        {
            Native.ShowWindow(_window, 8); // SW_SHOWNA
            _shown = true;
        }
    }

    public void Hide()
    {
        if (!_shown)
            return;
        Native.ShowWindow(_window, 0);
        _shown = false;
    }

    public void Dispose()
    {
        if (_window != 0)
        {
            if (_overlayRegistered)
                Native.UnregisterHotKey(_window, OverlayHotkey);
            if (_recordRegistered)
                Native.UnregisterHotKey(_window, RecordHotkey);
            Native.DestroyWindow(_window);
            _window = 0;
        }

        if (DeviceContext != 0)
        {
            if (_originalBitmap != 0)
                Native.SelectObject(DeviceContext, _originalBitmap);
            Native.DeleteDC(DeviceContext);
            DeviceContext = 0;
        }

        if (_bitmap != 0)
        {
            Native.DeleteObject(_bitmap);
            _bitmap = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Position;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential, Size = 44)]
    private struct BitmapInfo
    {
        public uint HeaderSize;
        public int Width, Height;
        public ushort Planes, BitCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    // HWND, memory DC, and selected DIB stay on their creating overlay thread. Stack arguments are synchronous.
    private static partial class Native
    {
        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        public static partial nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
        [LibraryImport("user32.dll")]
        public static partial int DestroyWindow(nint window);
        [LibraryImport("kernel32.dll")]
        public static partial nint GetModuleHandleW(nint name);
        [LibraryImport("gdi32.dll", SetLastError = true)]
        public static partial nint CreateCompatibleDC(nint dc);
        [LibraryImport("gdi32.dll")]
        public static partial int DeleteDC(nint dc);
        [LibraryImport("gdi32.dll", SetLastError = true)]
        public static partial nint CreateDIBSection(nint dc, in BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
        [LibraryImport("gdi32.dll", SetLastError = true)]
        public static partial nint SelectObject(nint dc, nint handle);
        [LibraryImport("gdi32.dll")]
        public static partial int DeleteObject(nint handle);
        [LibraryImport("user32.dll", SetLastError = true)]
        public static partial int UpdateLayeredWindow(nint window, nint destination, in Point position, in Point size,
            nint source, in Point origin, uint colorKey, in BlendFunction blend, uint flags);
        [LibraryImport("user32.dll")]
        public static partial int ShowWindow(nint window, int command);
        [LibraryImport("user32.dll")]
        public static partial int SetWindowPos(nint window, nint insertAfter, int x, int y, int cx, int cy, uint flags);
        [LibraryImport("user32.dll")]
        public static partial nint GetWindow(nint window, uint command);
        [LibraryImport("user32.dll")]
        public static partial int GetWindowLongW(nint window, int index);
        [LibraryImport("user32.dll")]
        public static partial nint GetForegroundWindow();
        [LibraryImport("user32.dll")]
        public static partial int RegisterHotKey(nint window, int id, uint modifiers, uint key);
        [LibraryImport("user32.dll")]
        public static partial int UnregisterHotKey(nint window, int id);
        [LibraryImport("user32.dll")]
        public static partial int PeekMessageW(out Message message, nint window, uint min, uint max, uint remove);
        [LibraryImport("user32.dll")]
        public static partial int TranslateMessage(in Message message);
        [LibraryImport("user32.dll")]
        public static partial nint DispatchMessageW(in Message message);
    }
}
