using System.Diagnostics;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;

namespace OpenPerf.Core.Engine;

/// <summary>The disk worker expands each compact sensor snapshot into finite, timestamped rows.</summary>
internal sealed class SensorSampleWriter(CompactSensorTimeline timeline, long started,
    SensorSubscriptionMask subscribed, GameReportEngine? report)
{
    private const long NanosecondsPerSecond = 1_000_000_000;

    public void Append(in ExtendedTelemetrySnapshot sample, in SystemPowerReadingEstimate power)
    {
        SensorSubscriptionMask groups = sample.FreshGroups & subscribed;
        long ns = (long)((Int128)(sample.TimestampTicks - started) * NanosecondsPerSecond / Stopwatch.Frequency);
        const SensorSubscriptionMask powerGroups =
            SensorSubscriptionMask.CpuPower | SensorSubscriptionMask.GpuPower | SensorSubscriptionMask.Battery;
        if ((sample.FreshGroups & powerGroups) != 0)
            report?.ObservePower(power);
        if ((groups & SensorSubscriptionMask.CpuLoad) != 0)
        {
            Write(ns, "cpu.load_percent", sample.CpuLoadPercent);
            Write(ns, "cpu.max_core_load_percent", sample.CpuMaxCoreLoadPercent);
            Write(ns, "cpu.effective_mhz", sample.CpuEffectiveMhz);
        }
        if ((groups & SensorSubscriptionMask.CpuCores) != 0)
        {
            for (int i = 0; i < sample.LogicalCoreCount; i++)
                Write(ns, $"cpu.core.{i}.load_percent", sample.CpuCoreLoads[i]);
        }
        if ((groups & SensorSubscriptionMask.CpuTemperature) != 0 && float.IsFinite(sample.CpuTemperatureC))
        {
            Write(ns, "cpu.temperature_c", sample.CpuTemperatureC);
            Write(ns, "cpu.temperature_source", (int)sample.CpuTemperatureSource);
        }
        if ((groups & SensorSubscriptionMask.CpuPower) != 0)
        {
            Write(ns, "cpu.package_watts", sample.CpuPackageWatts);
            Write(ns, "cpu.package_hardware_joules", sample.CpuPackageHardwareJoules);
        }
        if ((groups & SensorSubscriptionMask.Battery) != 0)
        {
            Write(ns, "battery.net_watts", sample.BatteryNetWatts);
            Write(ns, "battery.percent", sample.BatteryPercent);
        }
        if ((groups & SensorSubscriptionMask.Memory) != 0)
        {
            Write(ns, "memory.physical_used_bytes", sample.RamUsedBytes);
            Write(ns, "memory.physical_total_bytes", sample.RamTotalBytes);
            Write(ns, "memory.physical_used_percent", sample.RamUsedPercent);
            Write(ns, "memory.commit_used_bytes", sample.CommitUsedBytes);
            Write(ns, "memory.commit_limit_bytes", sample.CommitLimitBytes);
            Write(ns, "memory.game_working_set_bytes", sample.GameWorkingSetBytes);
        }
        if ((groups & SensorSubscriptionMask.Disk) != 0)
        {
            Write(ns, "disk.read_bytes_per_second", sample.DiskReadBytesPerSecond);
            Write(ns, "disk.write_bytes_per_second", sample.DiskWriteBytesPerSecond);
            Write(ns, "disk.active_percent", sample.DiskActivePercent);
        }
        if ((groups & SensorSubscriptionMask.StorageTemperature) != 0 && sample.StorageTemperatureTicks == sample.TimestampTicks)
            Write(ns, "disk.nvme_temperature_c", sample.NvmeTemperatureC);
        if ((groups & SensorSubscriptionMask.Network) != 0)
        {
            Write(ns, "network.receive_bytes_per_second", sample.NetworkReceiveBytesPerSecond);
            Write(ns, "network.send_bytes_per_second", sample.NetworkSendBytesPerSecond);
        }
        if ((groups & SensorSubscriptionMask.MotherboardFans) != 0)
        {
            for (int i = 0; i < sample.MotherboardFanCount; i++)
            {
                FanChannelTelemetry fan = sample.MotherboardFans[i];
                Write(ns, $"motherboard.fan.{fan.ChannelId}.rpm", fan.Rpm);
                Write(ns, $"motherboard.fan.{fan.ChannelId}.pwm_percent", fan.PwmPercent);
                if (float.IsFinite(fan.Rpm)) Write(ns, $"motherboard.fan.{fan.ChannelId}.role", (int)fan.Role);
            }
        }

        const SensorSubscriptionMask gpuGroups = SensorSubscriptionMask.GpuLoad | SensorSubscriptionMask.GpuThermals |
            SensorSubscriptionMask.GpuPower;
        if ((groups & gpuGroups) != 0)
        {
            for (int i = 0; i < sample.GpuCount; i++)
                WriteGpu(ns, i, in sample.Gpus[i], groups);
        }
        if ((groups & powerGroups) != 0 &&
            double.IsFinite(power.InputWatts))
        {
            Write(ns, "system.input_watts", power.InputWatts);
            Write(ns, "system.estimated_wall_watts", power.EstimatedWallPowerWatts);
            Write(ns, "system.power_source_mode", (int)power.PowerSourceMode);
        }
    }

    private void WriteGpu(long ns, int index, in GpuTelemetry gpu, SensorSubscriptionMask groups)
    {
        string id = $"gpu.{index}.";
        if ((groups & SensorSubscriptionMask.GpuLoad) != 0)
        {
            if (gpu.AdapterLuid != 0)
            {
                Write(ns, id + "luid_low", (uint)gpu.AdapterLuid);
                Write(ns, id + "luid_high", (uint)(gpu.AdapterLuid >> 32));
            }
            Write(ns, id + "vendor", (int)gpu.Vendor);
            Write(ns, id + "load_percent", gpu.LoadPercent);
            Write(ns, id + "core_mhz", gpu.CoreClockMhz);
            Write(ns, id + "memory_mhz", gpu.MemoryClockMhz);
            Write(ns, id + "memory_used_bytes", gpu.MemoryUsedBytes);
            Write(ns, id + "memory_total_bytes", gpu.MemoryTotalBytes);
            Write(ns, id + "encode_percent", gpu.EncodePercent);
            Write(ns, id + "decode_percent", gpu.DecodePercent);
            Write(ns, id + "render_3d_percent", gpu.Render3DPercent);
            Write(ns, id + "video_engine_percent", gpu.VideoEnginePercent);
        }
        if ((groups & SensorSubscriptionMask.GpuThermals) != 0)
        {
            Write(ns, id + "temperature_c", gpu.CoreTemperatureC);
            Write(ns, id + "hotspot_c", gpu.HotspotTemperatureC);
            Write(ns, id + "fan_rpm", gpu.FanRpm);
            Write(ns, id + "fan_percent", gpu.FanPercent);
        }
        if ((groups & SensorSubscriptionMask.GpuPower) != 0 && float.IsFinite(gpu.PowerWatts))
        {
            Write(ns, id + "watts", gpu.PowerWatts);
            Write(ns, id + "power_kind", (int)gpu.PowerKind);
            if (gpu.PowerKind == GpuPowerKind.TotalBoard)
                Write(ns, id + "tbp_watts", gpu.PowerWatts);
        }
    }

    private void Write(long ns, string sensorId, double value)
    {
        if (!double.IsFinite(value))
            return;
        report?.Observe(sensorId, value);
        timeline.Add(ns, sensorId, value);
    }
}
