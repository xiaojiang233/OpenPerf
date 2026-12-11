using OpenPerf.Core.Models;

namespace OpenPerf.Core.Ipc;

/// <summary>Wire representation. Array materialization happens only on the IPC worker.</summary>
public sealed record HardwareStatus(
    long TimestampTicks, long FastTicks, long NormalTicks, long HeavyTicks, long StorageTemperatureTicks,
    SensorSubscriptionMask FreshGroups, float CpuLoadPercent, float CpuMaxCoreLoadPercent, float CpuEffectiveMhz,
    float CpuTemperatureC, CpuTemperatureSource CpuTemperatureSource, float CpuPackageWatts,
    double CpuPackageHardwareJoules, BatterySupply BatterySupply, float BatteryNetWatts, float BatteryPercent,
    double RamUsedBytes, double RamTotalBytes, float RamUsedPercent, double CommitUsedBytes, double CommitLimitBytes,
    double GameWorkingSetBytes, double DiskReadBytesPerSecond, double DiskWriteBytesPerSecond, float DiskActivePercent,
    float NvmeTemperatureC, double NetworkReceiveBytesPerSecond, double NetworkSendBytesPerSecond,
    int PrimaryGpuIndex, GpuTelemetry[] Gpus, float[] CpuCoreLoads, FanChannelTelemetry[] MotherboardFans)
{
    public static HardwareStatus From(in ExtendedTelemetrySnapshot snapshot)
    {
        ReadOnlySpan<GpuTelemetry> gpus = snapshot.Gpus;
        ReadOnlySpan<float> cores = snapshot.CpuCoreLoads;
        ReadOnlySpan<FanChannelTelemetry> fans = snapshot.MotherboardFans;
        return new(snapshot.TimestampTicks, snapshot.FastTicks, snapshot.NormalTicks, snapshot.HeavyTicks,
            snapshot.StorageTemperatureTicks, snapshot.FreshGroups, snapshot.CpuLoadPercent, snapshot.CpuMaxCoreLoadPercent,
            snapshot.CpuEffectiveMhz, snapshot.CpuTemperatureC, snapshot.CpuTemperatureSource, snapshot.CpuPackageWatts,
            snapshot.CpuPackageHardwareJoules, snapshot.BatterySupply, snapshot.BatteryNetWatts, snapshot.BatteryPercent,
            snapshot.RamUsedBytes, snapshot.RamTotalBytes, snapshot.RamUsedPercent, snapshot.CommitUsedBytes,
            snapshot.CommitLimitBytes, snapshot.GameWorkingSetBytes, snapshot.DiskReadBytesPerSecond,
            snapshot.DiskWriteBytesPerSecond, snapshot.DiskActivePercent, snapshot.NvmeTemperatureC,
            snapshot.NetworkReceiveBytesPerSecond, snapshot.NetworkSendBytesPerSecond, snapshot.PrimaryGpuIndex,
            gpus[..snapshot.GpuCount].ToArray(), cores[..snapshot.LogicalCoreCount].ToArray(),
            fans[..snapshot.MotherboardFanCount].ToArray());
    }
}
