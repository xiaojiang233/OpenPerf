using System.Diagnostics;
using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

public static class SystemPowerEstimator
{
    public static SystemPowerReadingEstimate Estimate(in ExtendedTelemetrySnapshot value, MonitorConfig settings)
    {
        if (value.BatterySupply == BatterySupply.Dc)
        {
            if (float.IsFinite(value.BatteryNetWatts) && value.BatteryNetWatts > 0)
                return new(value.BatteryNetWatts, double.NaN, PowerSourceMode.MeasuredBattery);

            // A disconnected supply cannot provide a wall-power estimate.
            return Components(value);
        }

        SystemPowerReadingEstimate components = Components(value);
        if (!double.IsFinite(components.InputWatts))
            return components;

        bool hasCpu = IsPower(value.CpuPackageWatts);
        bool hasBoardPower = false;
        bool incomplete = false;
        for (int i = 0; i < value.GpuCount; i++)
        {
            ref readonly GpuTelemetry gpu = ref value.Gpus[i];
            if (gpu.IsIntegrated)
                continue; // Integrated graphics may share the CPU package power boundary.
            if (IsPower(gpu.PowerWatts) && gpu.PowerKind == GpuPowerKind.TotalBoard)
                hasBoardPower = true;
            else
                incomplete = true;
        }

        if (!hasCpu || incomplete || (value.GpuCount == 0 && !hasBoardPower))
            return components;

        double wall = (components.InputWatts + settings.SystemBaseOverheadWatts) / settings.PsuEfficiency;
        return new(wall, wall, PowerSourceMode.EstimatedWall);
    }

    private static SystemPowerReadingEstimate Components(in ExtendedTelemetrySnapshot value)
    {
        bool found = IsPower(value.CpuPackageWatts);
        double watts = found ? value.CpuPackageWatts : 0;
        for (int i = 0; i < value.GpuCount; i++)
        {
            ref readonly GpuTelemetry gpu = ref value.Gpus[i];
            if (!IsPower(gpu.PowerWatts) || (gpu.IsIntegrated && IsPower(value.CpuPackageWatts)))
                continue;
            found = true;
            watts += gpu.PowerWatts;
        }
        return found ? new(watts, double.NaN, PowerSourceMode.ComponentOnly) : SystemPowerReadingEstimate.Unavailable;
    }

    private static bool IsPower(float value) => float.IsFinite(value) && value >= 0;
}

/// <summary>Integrates adjacent valid samples within the same measurement boundary.</summary>
public sealed class SystemEnergyIntegrator(MonitorConfig settings, TimeSpan maximumGap)
{
    private readonly double _secondsLimit = maximumGap.TotalSeconds;
    private SystemPowerReadingEstimate _last;
    private long _lastTicks;
    private double _batteryJoules, _wallJoules, _componentJoules, _systemSeconds, _componentSeconds;
    private PowerSourceMode _lastSystemMode;

    public void Add(long timestamp, in SystemPowerReadingEstimate sample)
    {
        if (timestamp <= _lastTicks)
            return;

        if (_lastTicks != 0 && sample.PowerSourceMode == _last.PowerSourceMode &&
            double.IsFinite(sample.InputWatts) && double.IsFinite(_last.InputWatts))
        {
            double seconds = Stopwatch.GetElapsedTime(_lastTicks, timestamp).TotalSeconds;
            if (seconds <= _secondsLimit)
            {
                double joules = (_last.InputWatts + sample.InputWatts) * 0.5 * seconds;
                switch (sample.PowerSourceMode)
                {
                    case PowerSourceMode.MeasuredBattery:
                        _batteryJoules += joules;
                        _systemSeconds += seconds;
                        _lastSystemMode = sample.PowerSourceMode;
                        break;
                    case PowerSourceMode.EstimatedWall:
                        _wallJoules += joules;
                        _systemSeconds += seconds;
                        _lastSystemMode = sample.PowerSourceMode;
                        break;
                    case PowerSourceMode.ComponentOnly:
                        _componentJoules += joules;
                        _componentSeconds += seconds;
                        break;
                }
            }
        }
        _lastTicks = timestamp;
        _last = sample;
    }

    public SystemConsumption GetStatistics()
    {
        const double JoulesPerKwh = 3_600_000;
        double component = _componentJoules / JoulesPerKwh;
        bool hasSystem = _systemSeconds > 0;
        if (!hasSystem && _componentSeconds == 0)
            return SystemConsumption.Unavailable;

        double joules = hasSystem ? _batteryJoules + _wallJoules : _componentJoules;
        double kwh = joules / JoulesPerKwh;
        double kg = hasSystem ? kwh * settings.CarbonIntensityKgPerKwh : double.NaN;
        double cost = hasSystem && settings.ElectricityPricePerKwh is { } price ? kwh * price : double.NaN;
        return new(joules, joules / 3.6, kwh, kg * 1000, kg, cost,
            hasSystem ? _systemSeconds : _componentSeconds,
            hasSystem ? _lastSystemMode : PowerSourceMode.ComponentOnly,
            _batteryJoules / JoulesPerKwh, _wallJoules / JoulesPerKwh, component);
    }
}
