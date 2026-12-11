using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

public static class TelemetryAggregator
{
    public static void Clear(ref ExtendedTelemetrySnapshot value, SensorSubscriptionMask groups)
    {
        if ((groups & SensorSubscriptionMask.CpuLoad) != 0)
            value.CpuLoadPercent = value.CpuMaxCoreLoadPercent = value.CpuEffectiveMhz = float.NaN;
        if ((groups & SensorSubscriptionMask.CpuCores) != 0) value.LogicalCoreCount = 0;
        if ((groups & SensorSubscriptionMask.CpuTemperature) != 0)
        {
            value.CpuTemperatureC = float.NaN;
            value.CpuTemperatureSource = CpuTemperatureSource.Unavailable;
        }
        if ((groups & SensorSubscriptionMask.CpuPower) != 0)
        {
            value.CpuPackageWatts = float.NaN;
            value.CpuPackageHardwareJoules = double.NaN;
        }
        if ((groups & SensorSubscriptionMask.Battery) != 0)
        {
            value.BatteryNetWatts = value.BatteryPercent = float.NaN;
            value.BatterySupply = BatterySupply.Unknown;
        }
        if ((groups & SensorSubscriptionMask.Memory) != 0)
        {
            value.RamUsedBytes = value.RamTotalBytes = value.CommitUsedBytes = value.CommitLimitBytes =
                value.GameWorkingSetBytes = double.NaN;
            value.RamUsedPercent = float.NaN;
        }
        if ((groups & SensorSubscriptionMask.Disk) != 0)
        {
            value.DiskReadBytesPerSecond = value.DiskWriteBytesPerSecond = double.NaN;
            value.DiskActivePercent = float.NaN;
        }
        if ((groups & SensorSubscriptionMask.Network) != 0)
            value.NetworkReceiveBytesPerSecond = value.NetworkSendBytesPerSecond = double.NaN;
        if ((groups & SensorSubscriptionMask.StorageTemperature) != 0)
        {
            value.NvmeTemperatureC = float.NaN;
            value.StorageTemperatureTicks = 0;
        }
        if ((groups & SensorSubscriptionMask.MotherboardFans) != 0) value.MotherboardFanCount = 0;
        for (int i = 0; i < value.GpuCount; i++)
        {
            ref GpuTelemetry gpu = ref value.Gpus[i];
            if ((groups & SensorSubscriptionMask.GpuLoad) != 0)
            {
                gpu.LoadPercent = gpu.CoreClockMhz = gpu.MemoryClockMhz = gpu.EncodePercent = gpu.DecodePercent =
                    gpu.Render3DPercent = gpu.VideoEnginePercent = float.NaN;
                gpu.MemoryUsedBytes = gpu.MemoryTotalBytes = double.NaN;
            }
            if ((groups & SensorSubscriptionMask.GpuThermals) != 0)
                gpu.CoreTemperatureC = gpu.HotspotTemperatureC = gpu.FanRpm = gpu.FanPercent = float.NaN;
            if ((groups & SensorSubscriptionMask.GpuPower) != 0)
            {
                gpu.PowerWatts = float.NaN;
                gpu.PowerKind = GpuPowerKind.Unknown;
            }
        }
    }

    public static void MergeMissing(ref GpuTelemetry preferred, in GpuTelemetry fallback)
    {
        Fill(ref preferred.LoadPercent, fallback.LoadPercent);
        Fill(ref preferred.CoreClockMhz, fallback.CoreClockMhz);
        Fill(ref preferred.MemoryClockMhz, fallback.MemoryClockMhz);
        Fill(ref preferred.CoreTemperatureC, fallback.CoreTemperatureC);
        Fill(ref preferred.HotspotTemperatureC, fallback.HotspotTemperatureC);
        if (!double.IsFinite(preferred.MemoryUsedBytes)) preferred.MemoryUsedBytes = fallback.MemoryUsedBytes;
        if (!double.IsFinite(preferred.MemoryTotalBytes)) preferred.MemoryTotalBytes = fallback.MemoryTotalBytes;
        Fill(ref preferred.FanRpm, fallback.FanRpm);
        Fill(ref preferred.FanPercent, fallback.FanPercent);
        Fill(ref preferred.EncodePercent, fallback.EncodePercent);
        Fill(ref preferred.DecodePercent, fallback.DecodePercent);
        Fill(ref preferred.Render3DPercent, fallback.Render3DPercent);
        Fill(ref preferred.VideoEnginePercent, fallback.VideoEnginePercent);
        if (!float.IsFinite(preferred.PowerWatts))
        {
            preferred.PowerWatts = fallback.PowerWatts;
            preferred.PowerKind = fallback.PowerKind;
        }
    }

    private static void Fill(ref float preferred, float fallback)
    {
        if (!float.IsFinite(preferred))
            preferred = fallback;
    }
}
