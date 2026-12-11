using System.Diagnostics;
using System.Globalization;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Localization;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

public sealed class Direct2DOverlayRenderer : IOverlayRenderer
{
    private const int Width = 1480, Height = 46;
    private static readonly long PixelShiftIntervalTicks = 60 * Stopwatch.Frequency;
    private static readonly string[] LabelKeys =
    [
        "osd.fps", "osd.low_1_percent", "osd.battery_short", "osd.simulated", "osd.recording",
        "osd.wall_estimate", "osd.energy_kwh", "osd.co2", "osd.p99", "osd.ram", "osd.net"
    ];

    private readonly LayeredOverlayWindow _window;
    private readonly Direct2DSurface _surface;
    private readonly ReadOnlyMemory<char>[] _labels = new ReadOnlyMemory<char>[LabelKeys.Length];
    private readonly char[] _labelCharacters = new char[LabelKeys.Length * 64];
    private readonly char[] _barChars = new char[1024];
    private readonly BarSegment[] _segments = new BarSegment[48];
    private readonly char[] _presentedChars = new char[1024];
    private readonly BarSegment[] _presentedSegments = new BarSegment[48];
    private readonly float[] _segmentWidths = new float[48];
    private int _presentedSegmentCount = -1;
    private CultureInfo _numberCulture = CultureInfo.InvariantCulture;
    private string _activeLocale;
    private OsdSensorMask _sensorMask = OsdSensorMask.Default;
    private OverlayCorner _corner = OverlayCorner.TopLeft;
    private OverlayFontSize _fontSize = OverlayFontSize.Medium;
    private bool _visible;
    private bool _pixelShiftEnabled;
    private (nint Window, uint ProcessId, MonitorRect Monitor) _pixelShiftTarget;
    private long? _pixelShiftStart;

    public Direct2DOverlayRenderer(LocalizationSnapshot language, bool enableHotkeys)
    {
        _activeLocale = language.Locale;
        _window = new LayeredOverlayWindow(Width, Height, enableHotkeys);
        try
        {
            _surface = new Direct2DSurface(_window.DeviceContext, Width, Height);
            SetLanguage(language);
        }
        catch
        {
            _surface?.Dispose();
            _window.Dispose();
            throw;
        }
    }

    public bool IsAvailable => true;
    public OverlayCommands PumpEvents() => _window.PumpEvents();

    public void SetSensorMask(OsdSensorMask mask) => _sensorMask = mask;

    public void SetPixelShiftEnabled(bool enabled)
    {
        if (_pixelShiftEnabled == enabled)
            return;

        _pixelShiftEnabled = enabled;
        _pixelShiftStart = null;
    }

    public void SetStyle(OverlayCorner corner, OverlayFontSize fontSize)
    {
        if (_corner != corner || _fontSize != fontSize)
            _presentedSegmentCount = -1;
        if (_corner != corner)
            _pixelShiftStart = null;
        _corner = corner;
        if (_fontSize != fontSize)
        {
            _fontSize = fontSize;
            (float labelSize, float valueSize) = GetFontSizes(fontSize);
            _surface.SetLocale(_activeLocale, labelSize, valueSize);
        }
    }

    public void SyncPlacement(in GameWindowTarget target) => SyncPlacement(in target, Stopwatch.GetTimestamp());

    public void SyncPlacement(in GameWindowTarget target, long timestamp)
    {
        (int shiftX, int shiftY) = (0, 0);
        if (_pixelShiftEnabled && _visible)
        {
            var targetIdentity = (target.TopLevelHandle, target.ProcessId, target.Monitor);
            if (_pixelShiftStart is not long started || targetIdentity != _pixelShiftTarget)
            {
                _pixelShiftTarget = targetIdentity;
                _pixelShiftStart = started = timestamp;
            }

            // Move the layered window independently of drawing, including when its text has not changed.
            (shiftX, shiftY) = ((timestamp - started) / PixelShiftIntervalTicks % 8) switch
            {
                1 => (4, 4),
                2 => (-4, 8),
                3 => (8, 12),
                4 => (-8, 4),
                5 => (12, 8),
                6 => (-12, 12),
                7 => (0, 4),
                _ => (0, 0)
            };
        }

        _window.SyncPlacement(target.TopLevelHandle, target.ClientLeft, target.ClientTop, target.ClientWidth,
            target.ClientHeight, target.Monitor, _corner, shiftX, shiftY);
    }

    // Called by the overlay owner between draws when a new locale is published.
    public void SetLanguage(LocalizationSnapshot language)
    {
        _presentedSegmentCount = -1;
        _activeLocale = language.Locale;
        (float labelSize, float valueSize) = GetFontSizes(_fontSize);
        _surface.SetLocale(language.Locale, labelSize, valueSize);
        _numberCulture = CultureInfo.GetCultureInfo(language.Locale);
        for (int i = 0; i < LabelKeys.Length; i++)
        {
            ReadOnlySpan<char> label = language.T(LabelKeys[i]);
            int length = Math.Min(label.Length, 64);
            label[..length].CopyTo(_labelCharacters.AsSpan(i * 64));
            _labels[i] = _labelCharacters.AsMemory(i * 64, length);
        }
    }

    private static (float LabelSize, float ValueSize) GetFontSizes(OverlayFontSize size) => size switch
    {
        OverlayFontSize.Small => (10.5f, 11.0f),
        OverlayFontSize.Large => (14.5f, 15.5f),
        _ => (12.5f, 13.0f)
    };

    public void SetVisible(bool visible)
    {
        _visible = visible;
        if (!visible)
        {
            _presentedSegmentCount = -1;
            _pixelShiftStart = null;
            _window.Hide();
        }
    }

    public void Render(in LiveMetrics metrics, ReadOnlySpan<float> frameTimesMs)
    {
        if (!_visible)
            return;

        int segCount = 0;
        int charCursor = 0;
        OsdSensorMask mask = _sensorMask;
        SystemTelemetrySnapshot tel = metrics.Telemetry;
        OsdHardwareSnapshot ext = metrics.Extended;

        // 1. Frame metrics (FPS, 1% Low, P99)
        if ((mask & OsdSensorMask.Fps) != 0)
        {
            AddSegment(ref segCount, ref charCursor, _labels[0].Span, bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            AddNumericSegment(ref segCount, ref charCursor, metrics.Frames.AverageFps, default, bold: true, OverlayTextTone.Accent, dividerBefore: false, rightGap: 0f);
        }

        if ((mask & OsdSensorMask.OnePercentLow) != 0)
        {
            AddSegment(ref segCount, ref charCursor, _labels[1].Span, bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            AddNumericSegment(ref segCount, ref charCursor, metrics.Frames.OnePercentLowFps, default, bold: true, OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f);
        }

        if ((mask & OsdSensorMask.P99FrameTime) != 0)
        {
            AddSegment(ref segCount, ref charCursor, _labels[8].Span, bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            AddNumericSegment(ref segCount, ref charCursor, metrics.Frames.P99FrameTimeMs, "ms", bold: true, OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f);
        }

        // 2. CPU (Utilization %, Clock MHz, Temp °C, Package Power W)
        bool showCpuUtil = (mask & OsdSensorMask.CpuUtilization) != 0 && float.IsFinite(tel.CpuUtilizationPercent);
        bool showCpuClock = (mask & OsdSensorMask.CpuClock) != 0 && ext.HasData && float.IsFinite(ext.CpuEffectiveMhz);
        bool showCpuTemp = (mask & OsdSensorMask.CpuTemperature) != 0 && ext.HasData && float.IsFinite(ext.CpuTemperatureC);
        bool showCpuWatts = (mask & OsdSensorMask.CpuPower) != 0 && float.IsFinite(tel.CpuPackageWatts);
        if (showCpuUtil || showCpuClock || showCpuTemp || showCpuWatts)
        {
            AddSegment(ref segCount, ref charCursor, "CPU", bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            if (showCpuUtil)
                AddNumericSegment(ref segCount, ref charCursor, tel.CpuUtilizationPercent, "%", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                    rightGap: (showCpuClock || showCpuTemp || showCpuWatts) ? 6f : 0f);
            if (showCpuClock)
                AddNumericSegment(ref segCount, ref charCursor, ext.CpuEffectiveMhz, "MHz", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                    rightGap: (showCpuTemp || showCpuWatts) ? 6f : 0f);
            if (showCpuTemp)
                AddNumericSegment(ref segCount, ref charCursor, ext.CpuTemperatureC, "°C", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                    rightGap: showCpuWatts ? 6f : 0f);
            if (showCpuWatts)
                AddNumericSegment(ref segCount, ref charCursor, tel.CpuPackageWatts, "W", bold: true, OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f);
        }

        // 3. GPU (Load %, Temp °C, Clock MHz, VRAM, Power W)
        bool showGpuUtil = (mask & OsdSensorMask.GpuUtilization) != 0 && ext.HasData && float.IsFinite(ext.GpuLoadPercent);
        bool showGpuTemp = (mask & OsdSensorMask.GpuTemperature) != 0 && float.IsFinite(tel.GpuTemperatureC);
        bool showGpuClock = (mask & OsdSensorMask.GpuClock) != 0 && float.IsFinite(tel.GpuClockMhz);
        bool showGpuVram = (mask & OsdSensorMask.GpuVram) != 0 && ext.HasData && double.IsFinite(ext.GpuVramUsedBytes);
        bool showGpuWatts = (mask & OsdSensorMask.GpuPower) != 0 && float.IsFinite(tel.GpuWatts);
        if (showGpuUtil || showGpuTemp || showGpuClock || showGpuVram || showGpuWatts)
        {
            AddSegment(ref segCount, ref charCursor, "GPU", bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            if (showGpuUtil)
                AddNumericSegment(ref segCount, ref charCursor, ext.GpuLoadPercent, "%", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                    rightGap: (showGpuTemp || showGpuClock || showGpuVram || showGpuWatts) ? 6f : 0f);
            if (showGpuTemp)
                AddNumericSegment(ref segCount, ref charCursor, tel.GpuTemperatureC, "°C", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                    rightGap: (showGpuClock || showGpuVram || showGpuWatts) ? 6f : 0f);
            if (showGpuClock)
                AddNumericSegment(ref segCount, ref charCursor, tel.GpuClockMhz, "MHz", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                    rightGap: (showGpuVram || showGpuWatts) ? 6f : 0f);
            if (showGpuVram)
            {
                double vramGb = ext.GpuVramUsedBytes / 1_073_741_824.0;
                AddNumericSegment(ref segCount, ref charCursor, vramGb, "G", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                    rightGap: showGpuWatts ? 6f : 0f, format: "0.0");
            }
            if (showGpuWatts)
                AddNumericSegment(ref segCount, ref charCursor, tel.GpuWatts, "W", bold: true, OverlayTextTone.Accent, dividerBefore: false, rightGap: 0f);
        }

        // 4. System RAM
        if ((mask & OsdSensorMask.RamUsage) != 0 && ext.HasData && double.IsFinite(ext.RamUsedBytes))
        {
            double ramGb = ext.RamUsedBytes / 1_073_741_824.0;
            bool hasPct = float.IsFinite(ext.RamUsedPercent);
            AddSegment(ref segCount, ref charCursor, _labels[9].Span, bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            AddNumericSegment(ref segCount, ref charCursor, ramGb, "G", bold: true, OverlayTextTone.Primary, dividerBefore: false,
                rightGap: hasPct ? 5f : 0f, format: "0.0");
            if (hasPct)
                AddNumericSegment(ref segCount, ref charCursor, ext.RamUsedPercent, "%", bold: false, OverlayTextTone.Muted, dividerBefore: false, rightGap: 0f);
        }

        // 5. Network RX / TX
        if ((mask & OsdSensorMask.Network) != 0 && ext.HasData &&
            (double.IsFinite(ext.NetworkReceiveBytesPerSecond) || double.IsFinite(ext.NetworkSendBytesPerSecond)))
        {
            bool hasRx = double.IsFinite(ext.NetworkReceiveBytesPerSecond);
            bool hasTx = double.IsFinite(ext.NetworkSendBytesPerSecond);
            AddSegment(ref segCount, ref charCursor, _labels[10].Span, bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            if (hasRx)
                AddRateSegment(ref segCount, ref charCursor, "↓", ext.NetworkReceiveBytesPerSecond, hasTx ? 6f : 0f);
            if (hasTx)
                AddRateSegment(ref segCount, ref charCursor, "↑", ext.NetworkSendBytesPerSecond, 0f);
        }

        // 6. Battery
        bool hasBatPct = (mask & OsdSensorMask.Battery) != 0 && float.IsFinite(tel.BatteryPercent);
        bool hasBatW = (mask & OsdSensorMask.Battery) != 0 && float.IsFinite(tel.BatteryNetWatts);
        if (hasBatPct || hasBatW)
        {
            AddSegment(ref segCount, ref charCursor, _labels[2].Span, bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            if (hasBatPct)
                AddNumericSegment(ref segCount, ref charCursor, tel.BatteryPercent, "%", bold: true, OverlayTextTone.Primary, dividerBefore: false, rightGap: hasBatW ? 6f : 0f);
            if (hasBatW)
                AddNumericSegment(ref segCount, ref charCursor, tel.BatteryNetWatts, "W", bold: true, OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f);
        }

        // 7. Wall Power Estimate
        if ((mask & OsdSensorMask.WallPower) != 0 &&
            metrics.SystemPower is { PowerSourceMode: PowerSourceMode.EstimatedWall } wall &&
            double.IsFinite(wall.EstimatedWallPowerWatts))
        {
            AddSegment(ref segCount, ref charCursor, _labels[5].Span, bold: false, OverlayTextTone.Muted, dividerBefore: segCount > 0, rightGap: 5f);
            AddNumericSegment(ref segCount, ref charCursor, wall.EstimatedWallPowerWatts, "W", bold: true, OverlayTextTone.Accent,
                dividerBefore: false, rightGap: 0f);
        }

        // 8. Recording status and cumulative energy / CO2
        if ((mask & OsdSensorMask.RecordingEnergy) != 0 && metrics.IsRecording)
        {
            AddSegment(ref segCount, ref charCursor, "●", bold: true, OverlayTextTone.Alert, dividerBefore: segCount > 0, rightGap: 4f);
            AddSegment(ref segCount, ref charCursor, _labels[4].Span, bold: true, OverlayTextTone.Alert, dividerBefore: false, rightGap: 0f);
            SessionEnergy energy = metrics.Energy;
            if (metrics.SystemEnergy is { PowerSourceMode: PowerSourceMode.EstimatedWall or PowerSourceMode.MeasuredBattery } total &&
                double.IsFinite(total.ConsumedEnergyKwh))
            {
                AddSegment(ref segCount, ref charCursor, _labels[6].Span, bold: false, OverlayTextTone.Muted,
                    dividerBefore: false, rightGap: 5f, leftGap: 6f);
                AddNumericSegment(ref segCount, ref charCursor, total.ConsumedEnergyKwh, "kWh", bold: true,
                    OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f, format: "0.00000");
                if (double.IsFinite(total.EstimatedCo2Grams))
                {
                    AddSegment(ref segCount, ref charCursor, _labels[7].Span, bold: false, OverlayTextTone.Muted,
                        dividerBefore: false, rightGap: 5f, leftGap: 6f);
                    AddNumericSegment(ref segCount, ref charCursor, total.EstimatedCo2Grams, "g", bold: true,
                        OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f, format: "0.0");
                }
            }
            else if (double.IsFinite(energy.Gpu.MilliWattHours))
                AddNumericSegment(ref segCount, ref charCursor, energy.Gpu.MilliWattHours, "mWh", bold: true, OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f, leftGap: 6f);
            else if (double.IsFinite(energy.CpuPackage.MilliWattHours))
                AddNumericSegment(ref segCount, ref charCursor, energy.CpuPackage.MilliWattHours, "mWh", bold: true, OverlayTextTone.Primary, dividerBefore: false, rightGap: 0f, leftGap: 6f);
        }

        // 9. Simulated frames indicator
        if (metrics.FrameSource == FrameSource.Simulated)
            AddSegment(ref segCount, ref charCursor, _labels[3].Span, bold: false, OverlayTextTone.Accent, dividerBefore: segCount > 0, rightGap: 0f);

        ReadOnlySpan<BarSegment> segments = _segments.AsSpan(0, segCount);
        ReadOnlySpan<char> chars = _barChars.AsSpan(0, charCursor);
        if (segCount == _presentedSegmentCount && segments.SequenceEqual(_presentedSegments.AsSpan(0, segCount)) &&
            chars.SequenceEqual(_presentedChars.AsSpan(0, charCursor)))
            return;

        if (segCount == 0)
        {
            _surface.Begin();
            if (_surface.End())
            {
                _window.Present();
                _presentedSegmentCount = 0;
            }
            return;
        }

        (float paddingX, float dividerHalfGap, float pillHeight) = _fontSize switch
        {
            OverlayFontSize.Small => (10f, 7f, 26f),
            OverlayFontSize.Large => (17f, 11f, 38f),
            _ => (14f, 9f, 32f)
        };

        float contentWidth = 0f;
        for (int i = 0; i < segCount; i++)
        {
            ref readonly BarSegment seg = ref segments[i];
            if (seg.DividerBefore)
                contentWidth += dividerHalfGap * 2f;
            float width = _surface.MeasureWidth(chars.Slice(seg.Offset, seg.Length), seg.Bold);
            _segmentWidths[i] = width;
            contentWidth += seg.LeftGap + width + seg.RightGap;
        }

        float pillWidth = Math.Min(Width - 8f, MathF.Ceiling(contentWidth + paddingX * 2f));
        bool rightAligned = _corner is OverlayCorner.TopRight or OverlayCorner.BottomRight;
        bool centerAligned = _corner == OverlayCorner.TopCenter;
        bool bottomAligned = _corner is OverlayCorner.BottomLeft or OverlayCorner.BottomRight;
        float pillLeft = centerAligned
            ? MathF.Round((Width - pillWidth) * 0.5f)
            : rightAligned
                ? Width - 4f - pillWidth
                : 4f;
        float pillRight = pillLeft + pillWidth;
        float pillTop = bottomAligned ? Height - 3f - pillHeight : 3f;
        float pillBottom = pillTop + pillHeight;

        _surface.Begin();
        _surface.DrawPill(pillLeft, pillTop, pillRight, pillBottom, 8f);

        float x = pillLeft + paddingX;
        float maxRight = pillRight - paddingX;
        for (int i = 0; i < segCount; i++)
        {
            ref readonly BarSegment seg = ref _segments[i];
            if (seg.DividerBefore)
            {
                float divX = MathF.Round(x + dividerHalfGap) + 0.5f;
                if (divX < maxRight)
                    _surface.Divider(divX, pillTop + 7f, pillBottom - 7f);
                x += dividerHalfGap * 2f;
            }

            x += seg.LeftGap;
            if (x >= maxRight)
                break;

            ReadOnlySpan<char> span = _barChars.AsSpan(seg.Offset, seg.Length);
            float width = _segmentWidths[i];
            float right = Math.Min(maxRight, x + width + 2f);
            _surface.Text(span, x, pillTop, right, pillBottom, seg.Bold, seg.Tone);
            x += width + seg.RightGap;
        }

        if (_surface.End())
        {
            _window.Present();
            chars.CopyTo(_presentedChars);
            segments.CopyTo(_presentedSegments);
            _presentedSegmentCount = segCount;
        }
        else
        {
            _presentedSegmentCount = -1;
        }
    }

    private void AddSegment(ref int segCount, ref int charCursor, ReadOnlySpan<char> text,
        bool bold, OverlayTextTone tone, bool dividerBefore, float rightGap, float leftGap = 0f)
    {
        if (segCount >= _segments.Length || text.IsEmpty || charCursor + text.Length > _barChars.Length)
            return;

        text.CopyTo(_barChars.AsSpan(charCursor));
        _segments[segCount++] = new BarSegment(charCursor, text.Length, bold, tone, dividerBefore, leftGap, rightGap);
        charCursor += text.Length;
    }

    private void AddNumericSegment(ref int segCount, ref int charCursor, double value, ReadOnlySpan<char> unit,
        bool bold, OverlayTextTone tone, bool dividerBefore, float rightGap, float leftGap = 0f,
        ReadOnlySpan<char> format = default)
    {
        if (segCount >= _segments.Length)
            return;

        Span<char> dest = _barChars.AsSpan(charCursor);
        if (dest.Length < unit.Length + 8)
            return;

        if (!double.IsFinite(value) ||
            !value.TryFormat(dest[..(dest.Length - unit.Length)], out int written, format.IsEmpty ? "0" : format, _numberCulture))
        {
            AddSegment(ref segCount, ref charCursor, "—", bold, tone, dividerBefore, rightGap, leftGap);
            return;
        }

        unit.CopyTo(dest[written..]);
        int totalLen = written + unit.Length;
        _segments[segCount++] = new BarSegment(charCursor, totalLen, bold, tone, dividerBefore, leftGap, rightGap);
        charCursor += totalLen;
    }

    private void AddRateSegment(ref int segCount, ref int charCursor, ReadOnlySpan<char> arrow, double bytesPerSec, float rightGap)
    {
        if (segCount >= _segments.Length || !double.IsFinite(bytesPerSec))
            return;

        bool useMb = bytesPerSec >= 1_000_000.0;
        double scaled = useMb ? bytesPerSec / 1_000_000.0 : bytesPerSec / 1_000.0;
        ReadOnlySpan<char> unit = useMb ? "M" : "K";
        ReadOnlySpan<char> format = useMb ? "0.0" : "0";

        Span<char> dest = _barChars.AsSpan(charCursor);
        if (dest.Length < arrow.Length + unit.Length + 8)
            return;

        arrow.CopyTo(dest);
        int cursor = arrow.Length;
        if (!scaled.TryFormat(dest[cursor..(dest.Length - unit.Length)], out int written, format, _numberCulture))
            return;

        cursor += written;
        unit.CopyTo(dest[cursor..]);
        cursor += unit.Length;

        _segments[segCount++] = new BarSegment(charCursor, cursor, Bold: true, OverlayTextTone.Primary, DividerBefore: false, LeftGap: 0f, RightGap: rightGap);
        charCursor += cursor;
    }

    public void Dispose()
    {
        _surface.Dispose();
        _window.Dispose();
    }

    private readonly record struct BarSegment(
        int Offset, int Length, bool Bold, OverlayTextTone Tone,
        bool DividerBefore, float LeftGap, float RightGap);
}
