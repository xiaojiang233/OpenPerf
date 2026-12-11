namespace OpenPerf.Core.Models;

[Flags]
public enum OsdSensorMask : uint
{
    None = 0,
    Fps = 1 << 0,
    OnePercentLow = 1 << 1,
    P99FrameTime = 1 << 2,
    CpuUtilization = 1 << 3,
    CpuClock = 1 << 4,
    CpuTemperature = 1 << 5,
    CpuPower = 1 << 6,
    GpuUtilization = 1 << 7,
    GpuTemperature = 1 << 8,
    GpuClock = 1 << 9,
    GpuPower = 1 << 10,
    GpuVram = 1 << 11,
    RamUsage = 1 << 12,
    Battery = 1 << 13,
    WallPower = 1 << 14,
    RecordingEnergy = 1 << 15,
    Network = 1 << 16,

    Minimal = Fps | OnePercentLow,
    Default = Fps | OnePercentLow | CpuUtilization | CpuPower | GpuTemperature | GpuClock | GpuPower | Battery | WallPower | RecordingEnergy,
    All = (1 << 17) - 1
}

/// <summary>Compact zero-allocation extended hardware snapshot carried in live metrics for optional OSD display.</summary>
public readonly record struct OsdHardwareSnapshot(
    bool HasData,
    float CpuEffectiveMhz,
    float CpuTemperatureC,
    float GpuLoadPercent,
    double GpuVramUsedBytes,
    double RamUsedBytes,
    double RamTotalBytes,
    float RamUsedPercent,
    double NetworkReceiveBytesPerSecond,
    double NetworkSendBytesPerSecond)
{
    public static OsdHardwareSnapshot From(in ExtendedTelemetrySnapshot snapshot)
    {
        GpuTelemetry gpu = (uint)snapshot.PrimaryGpuIndex < (uint)snapshot.GpuCount
            ? snapshot.Gpus[snapshot.PrimaryGpuIndex]
            : GpuTelemetry.Unavailable;

        return new(
            HasData: true,
            CpuEffectiveMhz: snapshot.CpuEffectiveMhz,
            CpuTemperatureC: snapshot.CpuTemperatureC,
            GpuLoadPercent: gpu.LoadPercent,
            GpuVramUsedBytes: gpu.MemoryUsedBytes,
            RamUsedBytes: snapshot.RamUsedBytes,
            RamTotalBytes: snapshot.RamTotalBytes,
            RamUsedPercent: snapshot.RamUsedPercent,
            NetworkReceiveBytesPerSecond: snapshot.NetworkReceiveBytesPerSecond,
            NetworkSendBytesPerSecond: snapshot.NetworkSendBytesPerSecond);
    }
}
