using System.Diagnostics;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;
using Xunit;

namespace OpenPerf.Core.Tests;

public sealed class SystemEnergyTests
{
    [Fact]
    public void CompleteComponentReadingsEstimateWallPowerAndExcludeIntegratedGpuOverlap()
    {
        ExtendedTelemetrySnapshot snapshot = ExtendedTelemetrySnapshot.CreateUnavailable();
        snapshot.CpuPackageWatts = 50;
        snapshot.GpuCount = 2;
        snapshot.Gpus[0].PowerWatts = 81;
        snapshot.Gpus[0].PowerKind = GpuPowerKind.TotalBoard;
        snapshot.Gpus[1].PowerWatts = 12;
        snapshot.Gpus[1].IsIntegrated = true;

        SystemPowerReadingEstimate reading = SystemPowerEstimator.Estimate(snapshot, new MonitorConfig());
        Assert.Equal(PowerSourceMode.EstimatedWall, reading.PowerSourceMode);
        Assert.Equal(200, reading.EstimatedWallPowerWatts, 8);

        snapshot.Gpus[0].PowerWatts = float.NaN;
        reading = SystemPowerEstimator.Estimate(snapshot, new MonitorConfig());
        Assert.Equal(PowerSourceMode.ComponentOnly, reading.PowerSourceMode);
        Assert.Equal(50, reading.InputWatts);
        Assert.True(double.IsNaN(reading.EstimatedWallPowerWatts));
    }

    [Fact]
    public void DcBatteryWinsAndUnknownSampleStaysUnavailable()
    {
        ExtendedTelemetrySnapshot snapshot = ExtendedTelemetrySnapshot.CreateUnavailable();
        snapshot.BatterySupply = BatterySupply.Dc;
        snapshot.BatteryNetWatts = 12;
        Assert.Equal(new SystemPowerReadingEstimate(12, double.NaN, PowerSourceMode.MeasuredBattery),
            SystemPowerEstimator.Estimate(snapshot, new MonitorConfig()));

        snapshot.BatteryNetWatts = -12;
        Assert.Equal(SystemPowerReadingEstimate.Unavailable, SystemPowerEstimator.Estimate(snapshot, new MonitorConfig()));
    }

    [Fact]
    public void IntegratesKwhCarbonAndCostWithoutBridgingSourceChangesOrOutages()
    {
        var settings = new MonitorConfig();
        var meter = new SystemEnergyIntegrator(settings, TimeSpan.FromSeconds(5));
        var wall = new SystemPowerReadingEstimate(200, 200, PowerSourceMode.EstimatedWall);
        var battery = new SystemPowerReadingEstimate(50, double.NaN, PowerSourceMode.MeasuredBattery);
        var component = new SystemPowerReadingEstimate(100, double.NaN, PowerSourceMode.ComponentOnly);
        meter.Add(At(1), wall);
        meter.Add(At(3), wall);
        meter.Add(At(4), battery);
        meter.Add(At(7), battery);
        meter.Add(At(8), component);
        meter.Add(At(10), component);
        meter.Add(At(21), component);
        meter.Add(At(22), SystemPowerReadingEstimate.Unavailable);
        meter.Add(At(24), wall);

        SystemConsumption summary = meter.GetStatistics();
        const double kwh = 550d / 3_600_000;
        Assert.Equal(550, summary.ConsumedEnergyJoules, 8);
        Assert.Equal(kwh, summary.ConsumedEnergyKwh, 12);
        Assert.Equal(550d / 3.6, summary.ConsumedEnergyMWh, 8);
        Assert.Equal(kwh * 0.5366 * 1000, summary.EstimatedCo2Grams, 10);
        Assert.Equal(kwh * 0.5366, summary.EstimatedCo2Kg, 12);
        Assert.Equal(kwh * 0.60, summary.EstimatedElectricityCost, 12);
        Assert.Equal(5, summary.CoverageSeconds);
        Assert.Equal(PowerSourceMode.MeasuredBattery, summary.PowerSourceMode);
        Assert.Equal(200d / 3_600_000, summary.ComponentOnlyKwh, 12);
    }

    [Fact]
    public void ComponentOnlyDoesNotClaimWholeMachineCarbonOrCost()
    {
        var meter = new SystemEnergyIntegrator(new MonitorConfig(), TimeSpan.FromSeconds(3));
        var component = new SystemPowerReadingEstimate(20, double.NaN, PowerSourceMode.ComponentOnly);
        meter.Add(At(1), component);
        meter.Add(At(2), component);
        SystemConsumption summary = meter.GetStatistics();
        Assert.Equal(20, summary.ConsumedEnergyJoules);
        Assert.Equal(PowerSourceMode.ComponentOnly, summary.PowerSourceMode);
        Assert.True(double.IsNaN(summary.EstimatedElectricityCost));
        Assert.True(double.IsNaN(summary.EstimatedCo2Grams));
    }

    [Fact]
    public void SchedulerSeparatesSubscribedGroupsAndTheirCadences()
    {
        var scheduler = new SensorScheduler();
        SensorSubscriptionMask requested = SensorSubscriptionMask.Memory | SensorSubscriptionMask.Battery |
            SensorSubscriptionMask.CpuTemperature;
        long start = At(1);
        Assert.Equal(requested, scheduler.Select(start, 1500, requested));
        Assert.Equal(SensorSubscriptionMask.None, scheduler.Select(start + Stopwatch.Frequency / 2, 1500, requested));
        Assert.Equal(SensorSubscriptionMask.Memory, scheduler.Select(At(2), 1500, requested));
        Assert.Equal(SensorSubscriptionMask.Battery, scheduler.Select(start + Stopwatch.Frequency * 3 / 2, 1500, requested));
        Assert.Equal(SensorSubscriptionMask.Memory | SensorSubscriptionMask.CpuTemperature, scheduler.Select(At(3), 1500, requested));
    }

    private static long At(int seconds) => Stopwatch.Frequency * seconds;

    [Fact]
    public void SnapshotLeasePreventsAnOlderSlotFromBeingOverwritten()
    {
        var publication = new DoubleBufferedSnapshot<long>(5);
        using (var older = publication.Acquire())
        {
            Assert.True(publication.Publish(7));
            Assert.False(publication.Publish(9));
            Assert.Equal(5, older.Value);
            Assert.Equal(7, publication.Read());
        }
        Assert.True(publication.Publish(9));
        Assert.Equal(9, publication.Read());
    }
}
