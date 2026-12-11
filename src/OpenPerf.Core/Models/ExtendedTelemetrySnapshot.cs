using System.Runtime.CompilerServices;

namespace OpenPerf.Core.Models;

[Flags]
public enum SensorSubscriptionMask : uint
{
    None = 0,
    CpuLoad = 1 << 0,
    CpuCores = 1 << 1,
    CpuPower = 1 << 2,
    CpuTemperature = 1 << 3,
    GpuLoad = 1 << 4,
    GpuThermals = 1 << 5,
    GpuPower = 1 << 6,
    Battery = 1 << 7,
    Memory = 1 << 8,
    Disk = 1 << 9,
    Network = 1 << 10,
    StorageTemperature = 1 << 11,
    MotherboardFans = 1 << 12,
    Basic = CpuLoad | CpuPower | GpuLoad | GpuThermals | Battery,
    Default = Basic | CpuTemperature | Memory | Disk | Network | StorageTemperature | MotherboardFans,
    All = Default | CpuCores | GpuPower
}

public enum CpuTemperatureSource { Unavailable, PawnIo, AcpiThermalZone }
public enum BatterySupply { Unknown, Ac, Dc }
public enum FanChannelRole { Unknown, Cpu, System, Pump }

public readonly record struct FanChannelTelemetry(int ChannelId, FanChannelRole Role, float Rpm, float PwmPercent);

[InlineArray(8)]
public struct MotherboardFanReadings { private FanChannelTelemetry _first; }

[InlineArray(64)]
public struct LogicalCoreLoads { private float _first; }

[InlineArray(4)]
public struct AdapterReadings { private GpuTelemetry _first; }

public struct GpuTelemetry
{
    public ulong AdapterLuid;
    public uint PciLocation;
    public GpuVendor Vendor;
    public bool IsIntegrated;
    public float LoadPercent, CoreClockMhz, MemoryClockMhz, CoreTemperatureC, HotspotTemperatureC;
    public double MemoryUsedBytes, MemoryTotalBytes;
    public float FanRpm, FanPercent, PowerWatts, EncodePercent, DecodePercent, Render3DPercent, VideoEnginePercent;
    public GpuPowerKind PowerKind;

    public static GpuTelemetry Unavailable => new()
    {
        LoadPercent = float.NaN, CoreClockMhz = float.NaN, MemoryClockMhz = float.NaN,
        CoreTemperatureC = float.NaN, HotspotTemperatureC = float.NaN,
        MemoryUsedBytes = double.NaN, MemoryTotalBytes = double.NaN,
        FanRpm = float.NaN, FanPercent = float.NaN, PowerWatts = float.NaN,
        EncodePercent = float.NaN, DecodePercent = float.NaN, Render3DPercent = float.NaN, VideoEnginePercent = float.NaN
    };
}

public struct ExtendedTelemetrySnapshot
{
    public long TimestampTicks;
    public long FastTicks, NormalTicks, HeavyTicks, StorageTemperatureTicks;
    public SensorSubscriptionMask FreshGroups;
    public float CpuLoadPercent, CpuMaxCoreLoadPercent, CpuEffectiveMhz, CpuTemperatureC;
    public CpuTemperatureSource CpuTemperatureSource;
    public float CpuPackageWatts, BatteryNetWatts, BatteryPercent;
    public BatterySupply BatterySupply;
    public double CpuPackageHardwareJoules;
    public double RamUsedBytes, RamTotalBytes, CommitUsedBytes, CommitLimitBytes, GameWorkingSetBytes;
    public float RamUsedPercent;
    public double DiskReadBytesPerSecond, DiskWriteBytesPerSecond, NetworkReceiveBytesPerSecond, NetworkSendBytesPerSecond;
    public float DiskActivePercent, NvmeTemperatureC;
    public int GpuCount, LogicalCoreCount, PrimaryGpuIndex;
    public AdapterReadings Gpus;
    public LogicalCoreLoads CpuCoreLoads;
    public int MotherboardFanCount;
    public MotherboardFanReadings MotherboardFans;

    public static ExtendedTelemetrySnapshot CreateUnavailable()
    {
        var value = new ExtendedTelemetrySnapshot
        {
            CpuLoadPercent = float.NaN, CpuMaxCoreLoadPercent = float.NaN, CpuEffectiveMhz = float.NaN,
            CpuTemperatureC = float.NaN, CpuPackageWatts = float.NaN, CpuPackageHardwareJoules = double.NaN,
            BatteryNetWatts = float.NaN, BatteryPercent = float.NaN, PrimaryGpuIndex = -1,
            RamUsedBytes = double.NaN, RamTotalBytes = double.NaN, CommitUsedBytes = double.NaN,
            CommitLimitBytes = double.NaN, GameWorkingSetBytes = double.NaN, RamUsedPercent = float.NaN,
            DiskReadBytesPerSecond = double.NaN, DiskWriteBytesPerSecond = double.NaN, DiskActivePercent = float.NaN,
            NetworkReceiveBytesPerSecond = double.NaN, NetworkSendBytesPerSecond = double.NaN, NvmeTemperatureC = float.NaN
        };
        Span<float> cores = value.CpuCoreLoads;
        cores.Fill(float.NaN);
        Span<GpuTelemetry> gpus = value.Gpus;
        gpus.Fill(GpuTelemetry.Unavailable);
        return value;
    }

    public readonly SystemTelemetrySnapshot ToLegacy()
    {
        GpuTelemetry gpu = (uint)PrimaryGpuIndex < (uint)GpuCount ? Gpus[PrimaryGpuIndex] : GpuTelemetry.Unavailable;
        SensorCapabilities caps = 0;
        if (float.IsFinite(CpuPackageWatts)) caps |= SensorCapabilities.CpuPackagePower;
        if (float.IsFinite(CpuLoadPercent)) caps |= SensorCapabilities.CpuUtilization;
        if (float.IsFinite(BatteryNetWatts)) caps |= SensorCapabilities.BatteryNetPower;
        if (float.IsFinite(BatteryPercent)) caps |= SensorCapabilities.BatteryPercent;
        if (float.IsFinite(gpu.PowerWatts)) caps |= SensorCapabilities.GpuPower;
        if (float.IsFinite(gpu.CoreTemperatureC)) caps |= SensorCapabilities.GpuTemperature;
        if (float.IsFinite(gpu.CoreClockMhz)) caps |= SensorCapabilities.GpuClock;
        return new(TimestampTicks, caps, CpuPackageWatts, gpu.PowerWatts, BatteryNetWatts, BatteryPercent,
            gpu.CoreTemperatureC, gpu.CoreClockMhz, CpuLoadPercent, gpu.PowerKind, gpu.AdapterLuid);
    }
}
