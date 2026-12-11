using OpenPerf.Core.Models;

namespace OpenPerf.Core.Abstractions;

// Initialize, poll/render and dispose each instance on its owning thread.
public interface IFrameCollector : IDisposable
{
    FrameSource Source { get; }
    int Collect(Span<FrameSample> destination);
}

public interface IGpuSensorProvider : IDisposable
{
    GpuVendor Vendor { get; }
    GpuReading Read(bool includePower);

    int ReadAdapters(Span<GpuTelemetry> adapters, SensorSubscriptionMask due, uint gameProcessId, out int primary)
    {
        primary = -1;
        if (Vendor == GpuVendor.Unknown || adapters.IsEmpty)
            return 0;
        ref GpuTelemetry adapter = ref adapters[0];
        GpuReading sample = Read((due & SensorSubscriptionMask.GpuPower) != 0);
        adapter.Vendor = Vendor;
        if ((due & SensorSubscriptionMask.GpuLoad) != 0) adapter.CoreClockMhz = sample.ClockMhz;
        if ((due & SensorSubscriptionMask.GpuThermals) != 0) adapter.CoreTemperatureC = sample.TemperatureC;
        if ((due & SensorSubscriptionMask.GpuPower) != 0)
        {
            adapter.PowerWatts = sample.Watts;
            adapter.PowerKind = sample.PowerKind;
        }
        primary = 0;
        return 1;
    }
}

public interface ISystemPowerProvider : IDisposable
{
    SystemPowerReading Read();
    SystemPowerReading Read(SensorSubscriptionMask due) => Read();
}

public interface ISystemHardwareProvider : IDisposable
{
    void Read(ref ExtendedTelemetrySnapshot snapshot, SensorSubscriptionMask due, uint gameProcessId, MonitorConfig config);
    void Configure(MonitorConfig config) { }
    void ReloadPawnIo() { }
    PawnIoStatus GetPawnIoStatus(MonitorConfig config) => PawnIoStatus.UnsupportedPlatform;
    SystemHardwareSpecs? ReadHardwareSpecs(in ExtendedTelemetrySnapshot current) => null;
}

[Flags]
public enum OverlayCommands { None = 0, ToggleOverlay = 1, ToggleRecording = 2 }

public interface IOverlayRenderer : IDisposable
{
    bool IsAvailable { get; }
    OverlayCommands PumpEvents();
    void SetVisible(bool visible);
    void Render(in LiveMetrics metrics, ReadOnlySpan<float> frameTimesMs);
}

public readonly record struct LiveMetrics(
    FrameSource FrameSource, FrameStatistics Frames, SystemTelemetrySnapshot Telemetry, SessionEnergy Energy,
    bool IsRecording, SystemPowerReadingEstimate? SystemPower = null, SystemConsumption? SystemEnergy = null,
    OsdHardwareSnapshot Extended = default)
{
    public static LiveMetrics Empty => new(FrameSource.Unavailable, FrameStatistics.Empty,
        SystemTelemetrySnapshot.Unavailable, SessionEnergy.Empty, false);
}
