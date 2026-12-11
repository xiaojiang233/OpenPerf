using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.MacOS;

public sealed class MacOSPlatformStub : IFrameCollector, IGpuSensorProvider, ISystemPowerProvider, IOverlayRenderer
{
    // Future frame source: exported Metal HUD frame telemetry when available.
    public FrameSource Source => FrameSource.Unavailable;
    public int Collect(Span<FrameSample> destination) => 0;

    // Future sensors: IOKit/SMC temperature and power with per-model capability checks.
    // Mach host_statistics64 and getifaddrs can supply RAM and interface counters.
    // Future battery: IOPowerSources and supported IOKit power properties.
    public GpuVendor Vendor => GpuVendor.Unknown;
    public GpuReading Read(bool includePower) => GpuReading.Unavailable;
    public SystemPowerReading Read() => SystemPowerReading.Unavailable;

    // Future overlay: transparent AppKit window with Metal rendering.
    public bool IsAvailable => false;
    public OverlayCommands PumpEvents() => OverlayCommands.None;
    public void SetVisible(bool visible) { }
    public void Render(in LiveMetrics metrics, ReadOnlySpan<float> frameTimesMs) { }
    public void Dispose() { }
}
