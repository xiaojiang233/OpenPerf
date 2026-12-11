namespace OpenPerf.Core.Models;

[Flags]
public enum SensorCapabilities : uint
{
    None = 0,
    CpuPackagePower = 1,
    GpuPower = 2,
    BatteryNetPower = 4,
    BatteryPercent = 8,
    GpuTemperature = 16,
    GpuClock = 32,
    CpuUtilization = 64
}

public enum GpuVendor { Unknown, Amd, Nvidia, Intel }
public enum GpuPowerKind { Unknown, TotalBoard, Device }

public readonly record struct GpuReading(
    SensorCapabilities Capabilities, float Watts, float TemperatureC, float ClockMhz, GpuPowerKind PowerKind)
{
    public static GpuReading Unavailable => new(0, float.NaN, float.NaN, float.NaN, GpuPowerKind.Unknown);
}

public readonly record struct SystemPowerReading(
    SensorCapabilities Capabilities, float CpuPackageWatts, float BatteryNetWatts, float BatteryPercent,
    float CpuUtilizationPercent, BatterySupply BatterySupply = BatterySupply.Unknown)
{
    public static SystemPowerReading Unavailable => new(0, float.NaN, float.NaN, float.NaN, float.NaN);
}

/// <summary>Positive battery watts indicate discharge. Timestamp uses the daemon's Stopwatch clock.</summary>
public readonly record struct SystemTelemetrySnapshot(
    long TimestampTicks, SensorCapabilities Capabilities, float CpuPackageWatts, float GpuWatts,
    float BatteryNetWatts, float BatteryPercent, float GpuTemperatureC, float GpuClockMhz,
    float CpuUtilizationPercent, GpuPowerKind GpuPowerKind, ulong GpuAdapterLuid = 0)
{
    public static SystemTelemetrySnapshot Unavailable => Create(0, SystemPowerReading.Unavailable, GpuReading.Unavailable);

    public static SystemTelemetrySnapshot Create(long ticks, SystemPowerReading system, GpuReading gpu) =>
        new(ticks, system.Capabilities | gpu.Capabilities, system.CpuPackageWatts, gpu.Watts,
            system.BatteryNetWatts, system.BatteryPercent, gpu.TemperatureC, gpu.ClockMhz,
            system.CpuUtilizationPercent, gpu.PowerKind);
}
