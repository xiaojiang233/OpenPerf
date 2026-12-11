using System.Diagnostics;
using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

public sealed class EnergyIntegrator(TimeSpan maximumGap)
{
    private SystemTelemetrySnapshot _previous;
    private bool _hasSample;
    private int _batterySamples;
    private float _firstBatteryPercent;
    private float _lastBatteryPercent;
    private GpuPowerKind _gpuPowerKind;
    private Integral _cpu;
    private Integral _gpu;
    private Integral _battery;
    private Integral _discharge;

    public void Add(in SystemTelemetrySnapshot snapshot)
    {
        if (_hasSample && snapshot.TimestampTicks <= _previous.TimestampTicks)
            return;

        if (float.IsFinite(snapshot.BatteryPercent))
        {
            if (_batterySamples == 0)
                _firstBatteryPercent = snapshot.BatteryPercent;
            _lastBatteryPercent = snapshot.BatteryPercent;
            _batterySamples = Math.Min(2, _batterySamples + 1);
        }

        if (_hasSample)
        {
            double seconds = Stopwatch.GetElapsedTime(_previous.TimestampTicks, snapshot.TimestampTicks).TotalSeconds;
            if (seconds <= maximumGap.TotalSeconds)
            {
                _cpu.Add(_previous.CpuPackageWatts, snapshot.CpuPackageWatts, seconds);
                if (snapshot.GpuAdapterLuid == _previous.GpuAdapterLuid &&
                    snapshot.GpuPowerKind == _previous.GpuPowerKind && float.IsFinite(snapshot.GpuWatts) &&
                    float.IsFinite(_previous.GpuWatts))
                {
                    if (_gpuPowerKind == GpuPowerKind.Unknown)
                        _gpuPowerKind = snapshot.GpuPowerKind;
                    if (snapshot.GpuPowerKind == _gpuPowerKind)
                        _gpu.Add(_previous.GpuWatts, snapshot.GpuWatts, seconds);
                }

                _battery.Add(_previous.BatteryNetWatts, snapshot.BatteryNetWatts, seconds);
                _discharge.Add(_previous.BatteryNetWatts, snapshot.BatteryNetWatts, seconds, positiveOnly: true);
            }
        }

        _previous = snapshot;
        _hasSample = true;
    }

    public SessionEnergy GetStatistics() => new(_cpu.GetStatistics(), _gpu.GetStatistics(),
        _battery.GetStatistics(), _discharge.GetStatistics(),
        _batterySamples >= 2 ? _lastBatteryPercent - _firstBatteryPercent : float.NaN, _gpuPowerKind);

    private struct Integral
    {
        private double _joules;
        private double _seconds;

        public void Add(double a, double b, double seconds, bool positiveOnly = false)
        {
            if (!double.IsFinite(a) || !double.IsFinite(b))
                return;

            double mean = (a + b) * 0.5;
            if (positiveOnly)
            {
                double peak = Math.Max(a, b);
                mean = peak <= 0 ? 0 : Math.Min(a, b) >= 0 ? mean : peak * (peak / Math.Abs(a - b)) * 0.5;
            }

            _joules += mean * seconds;
            _seconds += seconds;
        }

        public readonly PowerStatistics GetStatistics() => _seconds == 0
            ? PowerStatistics.Unavailable
            : new(_joules / _seconds, _joules, _joules / 3.6, _joules / 3_600_000, _seconds);
    }
}
