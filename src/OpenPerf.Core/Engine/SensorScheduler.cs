using System.Diagnostics;
using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

public sealed class SensorScheduler
{
    public const SensorSubscriptionMask Fast = SensorSubscriptionMask.CpuLoad | SensorSubscriptionMask.GpuLoad |
        SensorSubscriptionMask.Memory | SensorSubscriptionMask.Network | SensorSubscriptionMask.Disk;
    public const SensorSubscriptionMask Normal = SensorSubscriptionMask.CpuPower | SensorSubscriptionMask.GpuThermals |
        SensorSubscriptionMask.Battery | SensorSubscriptionMask.StorageTemperature;
    public const SensorSubscriptionMask Heavy = SensorSubscriptionMask.GpuPower | SensorSubscriptionMask.CpuCores |
        SensorSubscriptionMask.CpuTemperature | SensorSubscriptionMask.MotherboardFans;

    private long _fast, _normal, _heavy;
    private SensorSubscriptionMask _subscribed;

    public SensorSubscriptionMask Select(long now, int configuredIntervalMs, SensorSubscriptionMask subscribed)
    {
        SensorSubscriptionMask added = subscribed & ~_subscribed;
        _subscribed = subscribed;
        return Due(now, Math.Clamp(configuredIntervalMs / 2, 500, 1000), Fast, added, ref _fast) |
            Due(now, Math.Clamp(configuredIntervalMs, 1000, 2000), Normal, added, ref _normal) |
            Due(now, 2000, Heavy, added, ref _heavy);
    }

    private SensorSubscriptionMask Due(long now, int intervalMs, SensorSubscriptionMask groups,
        SensorSubscriptionMask added, ref long next)
    {
        SensorSubscriptionMask interested = groups & _subscribed;
        if (interested == 0 || (now < next && (groups & added) == 0))
            return SensorSubscriptionMask.None;
        next = now + Stopwatch.Frequency * intervalMs / 1000;
        return interested;
    }
}
