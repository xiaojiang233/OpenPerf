using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

internal enum OverlayTextTone : byte { Primary, Muted, Accent, Alert }

// Direct2D and DirectWrite COM ABI. Every pointer belongs to the overlay thread and is released there.
// Native calls borrow stack values and pinned text only until they return.
internal sealed unsafe partial class Direct2DSurface : IDisposable
{
    private static readonly Guid D2DFactoryId = new("06152247-6f50-465a-9245-118bfd3b6007");
    private static readonly Guid WriteFactoryId = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
    private const int RecreateTarget = unchecked((int)0x8899000C);

    private readonly nint _dc;
    private readonly int _width, _height;
    private nint _factory, _writeFactory, _target, _labelFormat, _valueFormat;
    private nint _text, _mutedText, _background, _border, _accent, _alert, _divider;

    public Direct2DSurface(nint dc, int width, int height)
    {
        _dc = dc;
        _width = width;
        _height = height;
        try
        {
            Marshal.ThrowExceptionForHR(D2D1CreateFactory(0, in D2DFactoryId, 0, out _factory));
            Marshal.ThrowExceptionForHR(DWriteCreateFactory(0, in WriteFactoryId, out _writeFactory));
            CreateTarget();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreateTarget()
    {
        // ID2D1Factory::CreateDCRenderTarget, BGRA8 premultiplied and a fixed 96 DPI coordinate space.
        TargetProperties properties = new() { Format = 87, AlphaMode = 1, DpiX = 96, DpiY = 96 };
        nint target;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, TargetProperties*, nint*, int>)Slot(_factory, 16))(
            _factory, &properties, &target));
        _target = target;

        var bounds = new IntRect(0, 0, _width, _height);
        // ID2D1DCRenderTarget::BindDC; the underlying DC outlives the render target.
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, IntRect*, int>)Slot(_target, 57))(
            _target, _dc, &bounds));
        // ID2D1RenderTarget::SetTextAntialiasMode; grayscale works with per-pixel alpha.
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(_target, 34))(_target, 2);
        _text = CreateBrush(new Color(0.96f, 0.98f, 1.00f, 1f));
        _mutedText = CreateBrush(new Color(0.69f, 0.75f, 0.83f, 1f));
        _background = CreateBrush(new Color(0.06f, 0.08f, 0.12f, 0.84f));
        _border = CreateBrush(new Color(1.00f, 1.00f, 1.00f, 0.16f));
        _accent = CreateBrush(new Color(0.38f, 0.93f, 0.78f, 1f));
        _alert = CreateBrush(new Color(1.00f, 0.44f, 0.44f, 1f));
        _divider = CreateBrush(new Color(1.00f, 1.00f, 1.00f, 0.18f));
    }

    private nint CreateBrush(Color color)
    {
        // ID2D1RenderTarget::CreateSolidColorBrush.
        nint brush;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, Color*, nint, nint*, int>)Slot(_target, 8))(
            _target, &color, 0, &brush));
        return brush;
    }

    public void SetLocale(string locale, float labelSize = 12.5f, float valueSize = 13.0f)
    {
        nint label = CreateTextFormat(locale, 400, labelSize);
        try
        {
            nint value = CreateTextFormat(locale, 600, valueSize);
            Release(ref _labelFormat);
            Release(ref _valueFormat);
            _labelFormat = label;
            _valueFormat = value;
            label = 0;
        }
        finally
        {
            Release(ref label);
        }
    }

    private nint CreateTextFormat(string locale, uint weight, float fontSize)
    {
        // IDWriteFactory::CreateTextFormat (slot 15), SetParagraphAlignment CENTER (slot 4), SetWordWrapping NO_WRAP (slot 5).
        nint format;
        fixed (char* family = "Segoe UI", name = locale)
        {
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, char*, nint, uint, uint, uint, float, char*, nint*, int>)
                Slot(_writeFactory, 15))(_writeFactory, family, 0, weight, 0, 5, fontSize, name, &format));
        }

        _ = ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(format, 4))(format, 2); // DWRITE_PARAGRAPH_ALIGNMENT_CENTER
        _ = ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(format, 5))(format, 1); // DWRITE_WORD_WRAPPING_NO_WRAP
        return format;
    }

    public void Begin()
    {
        // ID2D1RenderTarget::BeginDraw + transparent Clear.
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_target, 48))(_target);
        Color transparent = default;
        ((delegate* unmanaged[Stdcall]<nint, Color*, void>)Slot(_target, 47))(_target, &transparent);
    }

    public void DrawPill(float left, float top, float right, float bottom, float radius)
    {
        RoundedRect pill = new(new(left, top, right, bottom), radius, radius);
        // ID2D1RenderTarget::FillRoundedRectangle (slot 19) & DrawRoundedRectangle (slot 18).
        ((delegate* unmanaged[Stdcall]<nint, RoundedRect*, nint, void>)Slot(_target, 19))(_target, &pill, _background);
        ((delegate* unmanaged[Stdcall]<nint, RoundedRect*, nint, float, nint, void>)Slot(_target, 18))(_target, &pill, _border, 1.0f, 0);
    }

    public bool End()
    {
        // ID2D1RenderTarget::EndDraw. Recreate target-bound resources after a display reset.
        int result = ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)Slot(_target, 49))(_target, 0, 0);
        if (result == RecreateTarget)
        {
            ReleaseTarget();
            CreateTarget();
            return false;
        }

        Marshal.ThrowExceptionForHR(result);
        return true;
    }

    public float MeasureWidth(ReadOnlySpan<char> text, bool bold)
    {
        if (text.IsEmpty)
            return 0f;

        nint format = bold ? _valueFormat : _labelFormat;
        if (format == 0)
            return text.Length * 7.5f;

        nint layout = 0;
        fixed (char* characters = text)
        {
            // IDWriteFactory::CreateTextLayout (slot 18).
            int hr = ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, float, float, nint*, int>)
                Slot(_writeFactory, 18))(_writeFactory, characters, (uint)text.Length, format, 2000f, _height, &layout);
            if (hr < 0 || layout == 0)
                return text.Length * 7.5f;
        }

        try
        {
            TextMetrics metrics = default;
            // IDWriteTextLayout::GetMetrics (slot 60).
            if (((delegate* unmanaged[Stdcall]<nint, TextMetrics*, int>)Slot(layout, 60))(layout, &metrics) >= 0)
                return metrics.WidthIncludingTrailingWhitespace;
            return text.Length * 7.5f;
        }
        finally
        {
            Release(ref layout);
        }
    }

    public void Text(ReadOnlySpan<char> text, float x, float top, float right, float bottom, bool bold, OverlayTextTone tone)
    {
        if (text.IsEmpty)
            return;

        nint format = bold ? _valueFormat : _labelFormat;
        nint brush = tone switch
        {
            OverlayTextTone.Muted => _mutedText,
            OverlayTextTone.Accent => _accent,
            OverlayTextTone.Alert => _alert,
            _ => _text
        };

        FloatRect area = new(x, top, right, bottom);
        fixed (char* characters = text)
        {
            ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, FloatRect*, nint, uint, uint, void>)Slot(_target, 27))(
                _target, characters, (uint)text.Length, format, &area, brush, 2, 0);
        }
    }

    public void Divider(float x, float top, float bottom)
    {
        ((delegate* unmanaged[Stdcall]<nint, Point, Point, nint, float, nint, void>)Slot(_target, 15))(
            _target, new(x, top), new(x, bottom), _divider, 1.0f, 0);
    }

    public void Dispose()
    {
        ReleaseTarget();
        Release(ref _labelFormat);
        Release(ref _valueFormat);
        Release(ref _writeFactory);
        Release(ref _factory);
    }

    private void ReleaseTarget()
    {
        Release(ref _divider);
        Release(ref _alert);
        Release(ref _accent);
        Release(ref _border);
        Release(ref _background);
        Release(ref _mutedText);
        Release(ref _text);
        Release(ref _target);
    }

    private static void Release(ref nint value)
    {
        if (value != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(value, 2))(value); // IUnknown::Release
            value = 0;
        }
    }

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct IntRect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FloatRect(float Left, float Top, float Right, float Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct RoundedRect(FloatRect Rect, float RadiusX, float RadiusY);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Color(float R, float G, float B, float A);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(float X, float Y);
    [StructLayout(LayoutKind.Sequential)]
    private struct TextMetrics
    {
        public float Left, Top, Width, WidthIncludingTrailingWhitespace, Height, LayoutWidth, LayoutHeight;
        public uint MaxBidiReorderingDepth, LineCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TargetProperties
    {
        public uint TargetType, Format, AlphaMode;
        public float DpiX, DpiY;
        public uint Usage, MinimumFeatureLevel;
    }

    // Factories return owned COM references. Initialization and release use the same overlay thread.
    [LibraryImport("d2d1.dll")]
    private static partial int D2D1CreateFactory(uint factoryType, in Guid iid, nint options, out nint factory);
    [LibraryImport("dwrite.dll")]
    private static partial int DWriteCreateFactory(uint factoryType, in Guid iid, out nint factory);
}
