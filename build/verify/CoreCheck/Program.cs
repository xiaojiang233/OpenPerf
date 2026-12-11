using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Localization;
using OpenPerf.Core.Models;
using OpenPerf.Platform.Windows;

static void Check(bool success, string description)
{
    if (!success)
        throw new Exception(description);
}
static void Equal(double expected, double actual) => Check(Math.Abs(expected - actual) < 1e-8, $"Expected {expected}, got {actual}");
static (int X, int Y) OverlayPosition(nint window)
{
    Check(OverlayProbe.GetWindowRect(window, out OverlayProbe.Rect bounds) != 0, "read OSD window position");
    return (bounds.Left, bounds.Top);
}

var queue = new RingBuffer<int>(2);
Check(queue.TryWrite(1) && queue.TryWrite(2) && !queue.TryWrite(3), "queue capacity");
Check(queue.TryRead(out int item) && item == 1 && queue.TryWrite(3), "queue wrap");
Check(queue.TryRead(out item) && item == 2 && queue.TryRead(out item) && item == 3 && !queue.TryRead(out _), "queue FIFO");

FrameStatistics frames = FrameAnalyzer.Analyze(new float[] { 40, 20, 10, 30 });
Equal(40, frames.AverageFps);
Equal(25, frames.OnePercentLowFps);
Equal(25, frames.PointOnePercentLowFps);
Equal(40, frames.P99FrameTimeMs);
var energy = new EnergyIntegrator(TimeSpan.FromSeconds(3));
SystemTelemetrySnapshot snapshot = new(1, (SensorCapabilities)15, 10, 20, 10, 80, float.NaN,
    float.NaN, float.NaN, GpuPowerKind.TotalBoard);
energy.Add(snapshot);
energy.Add(snapshot with { TimestampTicks = 1 + Stopwatch.Frequency * 2, BatteryNetWatts = -10, BatteryPercent = 78 });
energy.Add(snapshot with { TimestampTicks = 1 + Stopwatch.Frequency * 12, BatteryNetWatts = 20, BatteryPercent = 79 });
SessionEnergy stats = energy.GetStatistics();
Equal(20, stats.CpuPackage.Joules);
Equal(10, stats.CpuPackage.AverageWatts);
Equal(40 / 3.6, stats.Gpu.MilliWattHours);
Equal(40 / 3_600_000d, stats.Gpu.KiloWattHours);
Equal(0, stats.BatteryNet.Joules);
Equal(5, stats.BatteryDischarge.Joules);
Equal(2, stats.BatteryDischarge.CoverageSeconds);
Equal(-1, stats.BatteryChangePercent);
Check(double.IsNaN(new EnergyIntegrator(TimeSpan.FromSeconds(3)).GetStatistics().Gpu.Joules), "missing energy");

var localization = new LocalizationService("auto", CultureInfo.GetCultureInfo("zh-TW"));
Check(localization.Current.Locale == "zh-CN", "locale base-language match");
Check(new LocalizationService("auto", CultureInfo.GetCultureInfo("de-DE")).Current.Locale == "en-US", "fallback locale");
Check(localization.T("new.key") == "new.key", "fallback key");
int changes = 0;
localization.Changed += locale => { if (locale.Locale == "ja-JP") changes++; };
localization.SetLocale("JA-jp");
localization.SetLocale("ja-JP");
Check(changes == 1, "change event canonicalization");
MonitorConfig config = JsonSerializer.Deserialize("""{"locale":"ja-JP"}""", OpenPerfJsonContext.Default.MonitorConfig)!;
Check(config.SensorIntervalMs == 1500 && config.OverlayRefreshHz == 4 && config.EnableOverlay && config.RecordingFormats == RecordingFormats.Both, "partial config defaults");
Check(!config.EnableOsdPixelShift, "old configs default to OLED protection off");
string savedProtection = JsonSerializer.Serialize(config with { EnableOsdPixelShift = true }, OpenPerfJsonContext.Default.MonitorConfig);
Check(JsonSerializer.Deserialize(savedProtection, OpenPerfJsonContext.Default.MonitorConfig) is { EnableOsdPixelShift: true },
    "OLED protection survives a configuration round trip");
config.Validate();

using var renderer = new Direct2DOverlayRenderer(localization.Current, false);
using var power = new WindowsPowerProvider(null);
using var gpu = new AmdAdlxGpuProvider();
using var simulated = new SimulatedFrameCollector();
var publication = new DoubleBufferedSnapshot<LiveMetrics>(LiveMetrics.Empty);
var batch = new FrameSample[256];
renderer.SetVisible(true);
float[] plot = [17, 24, 18, 49, 25, 12, 20];
var live = new LiveMetrics(FrameSource.Simulated, frames, snapshot, stats, true,
    new SystemPowerReadingEstimate(190, 190, PowerSourceMode.EstimatedWall),
    new SystemConsumption(3600, 1000, 0.001, 0.5366, 0.0005366, 0.0006, 19, PowerSourceMode.EstimatedWall, 0, 0.001, 0));

long shiftInterval = 60 * Stopwatch.Frequency;
long tickTimestamp = Stopwatch.Frequency;
MonitorRect monitor = WindowsGameDetector.PrimaryMonitorBounds;
var target = new GameWindowTarget(0, 1, monitor.Left, monitor.Top, monitor.Width, monitor.Height, monitor);
renderer.SetStyle(OverlayCorner.TopCenter, OverlayFontSize.Medium);
renderer.SyncPlacement(in target, tickTimestamp);
renderer.Render(live, plot);
nint overlayWindow = OverlayProbe.FindOnCurrentThread();
var origin = OverlayPosition(overlayWindow);
tickTimestamp += shiftInterval * 2;
renderer.SyncPlacement(in target, tickTimestamp);
Check(OverlayPosition(overlayWindow) == origin, "OSD stays anchored by default");

renderer.SetPixelShiftEnabled(true);
renderer.SyncPlacement(in target, tickTimestamp);
renderer.SyncPlacement(in target, tickTimestamp + shiftInterval - 1);
Check(OverlayPosition(overlayWindow) == origin, "OSD keeps its anchor until a full minute elapses");
renderer.SyncPlacement(in target, tickTimestamp + shiftInterval);
Check(OverlayPosition(overlayWindow) == (origin.X + 4, origin.Y + 4), "OSD shifts without redrawing its content");
renderer.SyncPlacement(in target, tickTimestamp + shiftInterval * 8);
Check(OverlayPosition(overlayWindow) == origin, "OSD shift cycles around the anchor");

var nextProcess = target with { ProcessId = 2 };
renderer.SyncPlacement(in target, tickTimestamp + shiftInterval * 9);
renderer.SetPixelShiftEnabled(false);
renderer.SyncPlacement(in target, tickTimestamp + shiftInterval * 9);
Check(OverlayPosition(overlayWindow) == origin, "disabling OLED protection returns a visible overlay to the anchor");
renderer.SetPixelShiftEnabled(true);
renderer.SyncPlacement(in target, tickTimestamp + shiftInterval * 10);
Check(OverlayPosition(overlayWindow) == origin, "re-enabling OLED protection restarts the shift clock");
renderer.SyncPlacement(in target, tickTimestamp + shiftInterval * 11);
Check(OverlayPosition(overlayWindow) == (origin.X + 4, origin.Y + 4), "OSD shifts again one minute after re-enabling");
renderer.SyncPlacement(in nextProcess, tickTimestamp + shiftInterval * 11);
Check(OverlayPosition(overlayWindow) == origin, "a new target starts at the anchor");
renderer.SyncPlacement(in nextProcess, tickTimestamp + shiftInterval * 12);
renderer.SetVisible(false);
renderer.SetVisible(true);
renderer.SyncPlacement(in nextProcess, tickTimestamp + shiftInterval * 12);
renderer.Render(live, plot);
Check(OverlayPosition(overlayWindow) == origin, "showing a hidden overlay restarts the shift cycle");

var secondaryMonitor = new MonitorRect(-1920, -1080, 1920, 1080);
var secondary = new GameWindowTarget(0, 2, secondaryMonitor.Left, secondaryMonitor.Top,
    secondaryMonitor.Width, secondaryMonitor.Height, secondaryMonitor);
renderer.SetStyle(OverlayCorner.BottomRight, OverlayFontSize.Medium);
renderer.SyncPlacement(in secondary, tickTimestamp + shiftInterval * 12);
var corner = OverlayPosition(overlayWindow);
renderer.SyncPlacement(in secondary, tickTimestamp + shiftInterval * 13);
Check(corner.X < 0 && corner.Y < 0 && OverlayPosition(overlayWindow) == (corner.X - 4, corner.Y - 4),
    "bottom-right shift moves inward on a negative-coordinate monitor");

renderer.SetStyle(OverlayCorner.TopCenter, OverlayFontSize.Medium);
tickTimestamp += shiftInterval * 14;
renderer.SyncPlacement(in target, tickTimestamp);

void Tick()
{
    simulated.Collect(batch);
    _ = power.Read();
    _ = gpu.Read(false);
    // Exercise a real draw on every measured iteration, including with the unchanged-text fast path.
    live = live with { Frames = live.Frames with { AverageFps = live.Frames.AverageFps == 60f ? 61f : 60f } };
    publication.Publish(live);
    using var lease = publication.Acquire();
    tickTimestamp += shiftInterval;
    renderer.SyncPlacement(in target, tickTimestamp);
    renderer.Render(in lease.Value, plot);
}
for (int i = 0; i < 40; i++)
    Tick();
long start = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 100; i++)
    Tick();
long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
Check(allocated == 0, $"sample + render allocated {allocated} bytes");
Console.WriteLine($"Core, locale and OSD shift assertions passed. Warm sample/place/render managed allocations: {allocated} bytes over 100 iterations.");

internal static partial class OverlayProbe
{
    public static nint FindOnCurrentThread()
    {
        uint thread = GetCurrentThreadId();
        nint window = 0;
        while ((window = FindWindowExW(0, window, "STATIC", "OpenPerf OSD")) != 0)
        {
            if (GetWindowThreadProcessId(window, 0) == thread)
                return window;
        }
        throw new InvalidOperationException("Could not find the CoreCheck OSD window.");
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint parent, nint previous, string className, string name);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, nint processId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    public static partial int GetWindowRect(nint window, out Rect bounds);
}
