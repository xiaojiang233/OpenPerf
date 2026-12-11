using OpenPerf.Core.Models;

namespace OpenPerf.Core.Reporting;

/// <summary>Consumes accepted recording samples on the disk worker and builds a standalone report at stop.</summary>
public sealed class GameReportEngine
{
    private readonly Dictionary<string, Accumulator> _sensors = new(StringComparer.Ordinal);
    private double _peakSystemWatts = double.NaN;

    public void Observe(string id, double value)
    {
        if (!double.IsFinite(value))
            return;

        (id, value) = id switch
        {
            "memory.physical_used_bytes" => ("memory.physical_used_gb", value / 1e9),
            "memory.game_working_set_bytes" => ("memory.game_working_set_mb", value / 1e6),
            "disk.read_bytes_per_second" => ("disk.read_mb_per_second", value / 1e6),
            "disk.write_bytes_per_second" => ("disk.write_mb_per_second", value / 1e6),
            "network.receive_bytes_per_second" => ("network.receive_kb_per_second", value / 1e3),
            "network.send_bytes_per_second" => ("network.send_kb_per_second", value / 1e3),
            _ => (id, value)
        };
        if (id.StartsWith("gpu.", StringComparison.Ordinal) && id.EndsWith(".memory_used_bytes", StringComparison.Ordinal))
        {
            id = id[..^"bytes".Length] + "mb";
            value /= 1e6;
        }

        _sensors.TryGetValue(id, out Accumulator entry);
        entry.Add(value);
        _sensors[id] = entry;
    }

    public void ObservePower(in SystemPowerReadingEstimate sample)
    {
        if (sample.PowerSourceMode is PowerSourceMode.MeasuredBattery or PowerSourceMode.EstimatedWall &&
            double.IsFinite(sample.InputWatts))
            _peakSystemWatts = double.IsFinite(_peakSystemWatts) ? Math.Max(_peakSystemWatts, sample.InputWatts) : sample.InputWatts;
    }

    public GamePerformanceReport Build(SessionSummary session, ReadOnlySpan<float> sortedFrameTimes,
        GameIdentity? game, GameHardware hardware, bool simulated) =>
        Build(session, FrameDetails(session.Frames, sortedFrameTimes, simulated), game, hardware);

    internal GamePerformanceReport Build(SessionSummary session, ReportFrameStatistics frames,
        GameIdentity? game, GameHardware hardware)
    {
        var stats = new Dictionary<string, MetricStatistics>(StringComparer.Ordinal);
        foreach ((string key, Accumulator measurement) in _sensors)
            stats.Add(key, measurement.GetStatistics());
        foreach (string key in new[]
        {
            "cpu.load_percent", "cpu.effective_mhz", "cpu.temperature_c", "cpu.package_watts",
            "memory.physical_used_gb", "memory.physical_used_percent", "memory.game_working_set_mb",
            "disk.nvme_temperature_c", "disk.read_mb_per_second", "disk.write_mb_per_second",
            "network.receive_kb_per_second", "network.send_kb_per_second"
        })
            stats.TryAdd(key, MetricStatistics.Unavailable);

        for (int i = 0; i < 4; i++)
        {
            foreach (string name in new[]
            {
                "load_percent", "core_mhz", "temperature_c", "hotspot_c", "memory_used_mb",
                "tbp_watts", "fan_rpm", "fan_percent"
            })
                stats.TryAdd($"gpu.{i}.{name}", MetricStatistics.Unavailable);
        }
        for (int i = 0; i < 8; i++)
            stats.TryAdd($"motherboard.fan.{i}.rpm", MetricStatistics.Unavailable);

        SystemConsumption consumption = session.SystemEnergy ?? SystemConsumption.Unavailable;
        double averageSystem = consumption.PowerSourceMode is PowerSourceMode.MeasuredBattery or PowerSourceMode.EstimatedWall
            ? consumption.ConsumedEnergyJoules / consumption.CoverageSeconds : double.NaN;
        return new(1, session.SessionId, session.SessionId, game?.DisplayName ?? "OpenPerf",
            game, session.StartedUtc, session.EndedUtc, session.DurationSeconds, hardware,
            frames, stats,
            new ReportPowerStatistics(averageSystem, _peakSystemWatts, consumption),
            new RawSessionFiles(session.SqlitePath, session.FramesCsvPath, session.TelemetryCsvPath,
                session.SensorSamplesCsvPath, session.SummaryPath),
            session.DroppedFrames, session.DroppedTelemetry, session.DroppedSensorSamples);
    }

    internal static ReportFrameStatistics FrameDetails(FrameStatistics basic, ReadOnlySpan<float> sorted, bool simulated)
    {
        Span<double> bands = stackalloc double[5];
        bands.Clear();
        double time = 0;
        long stutters = 0;
        double median = sorted.IsEmpty ? double.NaN : (sorted[(sorted.Length - 1) / 2] + (double)sorted[sorted.Length / 2]) / 2;
        foreach (float ms in sorted)
        {
            bands[FpsBandIndex(ms)] += ms;
            time += ms;
            if (IsStutter(ms, median))
                stutters++;
        }
        return CreateFrameDetails(basic, sorted.IsEmpty ? float.NaN : sorted[0], sorted.IsEmpty ? float.NaN : sorted[^1],
            sorted.IsEmpty ? float.NaN : sorted[(int)Math.Ceiling(sorted.Length * .95) - 1], median, stutters, bands, time, simulated);
    }

    internal static int FpsBandIndex(float milliseconds)
    {
        double fps = 1000d / milliseconds;
        return fps < 30 ? 0 : fps < 60 ? 1 : fps < 120 ? 2 : fps < 165 ? 3 : 4;
    }

    internal static bool IsStutter(float milliseconds, double median) => milliseconds > median * 2 || milliseconds > 33.3;

    internal static ReportFrameStatistics CreateFrameDetails(FrameStatistics basic, float fastest, float slowest,
        float p95, double median, long stutters, ReadOnlySpan<double> bands, double time, bool simulated)
    {
        FpsBand[] distribution =
        [
            new(null, 30, bands[0] / time * 100), new(30, 60, bands[1] / time * 100),
            new(60, 120, bands[2] / time * 100), new(120, 165, bands[3] / time * 100),
            new(165, null, bands[4] / time * 100)
        ];
        return new(basic.FrameCount, basic.AverageFps,
            1000d / fastest, 1000d / slowest, basic.OnePercentLowFps, basic.PointOnePercentLowFps,
            p95, basic.P99FrameTimeMs, median, stutters, distribution, simulated);
    }

    private struct Accumulator
    {
        private int _count;
        private double _sum, _min, _max;
        public void Add(double value)
        {
            _min = _count == 0 ? value : Math.Min(_min, value);
            _max = _count == 0 ? value : Math.Max(_max, value);
            _count++;
            _sum += value;
        }
        public readonly MetricStatistics GetStatistics() => new(_min, _sum / _count, _max, _count);
    }
}
