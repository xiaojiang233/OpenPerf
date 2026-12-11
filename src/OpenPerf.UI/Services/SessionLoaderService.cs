using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;
using OpenPerf.UI.Models;

namespace OpenPerf.UI.Services;

/// <summary>Loads recorded frame and sensor timelines from raw CSV/SQLite session files for Performance Reports.</summary>
public sealed class SessionLoaderService
{
    public const int DefaultMaxChartBuckets = 2000;

    public Task<LoadedSessionData?> TryLoadFromRawFilesAsync(
        RawSessionFiles raw,
        CancellationToken cancellationToken = default,
        int maxChartBuckets = DefaultMaxChartBuckets) =>
        Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return null;

            string? path = raw.SqlitePath is { Length: > 0 } && File.Exists(raw.SqlitePath) ? raw.SqlitePath
                : raw.FramesCsvPath is { Length: > 0 } && File.Exists(raw.FramesCsvPath) ? raw.FramesCsvPath
                : raw.TelemetryCsvPath is { Length: > 0 } && File.Exists(raw.TelemetryCsvPath) ? raw.TelemetryCsvPath
                : raw.SensorSamplesCsvPath is { Length: > 0 } && File.Exists(raw.SensorSamplesCsvPath) ? raw.SensorSamplesCsvPath
                : null;
            return path is null ? null : LoadSessionCore(path, cancellationToken, raw, maxChartBuckets);
        }, cancellationToken);

    private static LoadedSessionData? LoadSessionCore(
        string inputPath,
        CancellationToken cancellationToken,
        RawSessionFiles? rawOverride = null,
        int maxChartBuckets = DefaultMaxChartBuckets)
    {
        maxChartBuckets = Math.Clamp(maxChartBuckets, 64, 4000);
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new FileNotFoundException("Session path is empty.");

        string? directory = Directory.Exists(inputPath) ? inputPath : Path.GetDirectoryName(inputPath);
        string? fileName = Directory.Exists(inputPath) ? null : Path.GetFileName(inputPath);

        string? sqlitePath = rawOverride?.SqlitePath is { Length: > 0 } && File.Exists(rawOverride.SqlitePath) ? rawOverride.SqlitePath : null;
        string? framesCsvPath = rawOverride?.FramesCsvPath is { Length: > 0 } && File.Exists(rawOverride.FramesCsvPath) ? rawOverride.FramesCsvPath : null;
        string? telemetryCsvPath = rawOverride?.TelemetryCsvPath is { Length: > 0 } && File.Exists(rawOverride.TelemetryCsvPath) ? rawOverride.TelemetryCsvPath : null;
        string? sensorSamplesCsvPath = rawOverride?.SensorSamplesCsvPath is { Length: > 0 } && File.Exists(rawOverride.SensorSamplesCsvPath) ? rawOverride.SensorSamplesCsvPath : null;
        string? summaryPath = rawOverride?.SummaryPath is { Length: > 0 } && File.Exists(rawOverride.SummaryPath) ? rawOverride.SummaryPath : null;

        if (rawOverride is null && directory is not null)
        {
            string candidateSummary = Path.Combine(directory, "summary.json");
            if (File.Exists(candidateSummary))
                summaryPath = candidateSummary;

            string candidateSqlite = Path.Combine(directory, "recording.sqlite3");
            string candidateFrames = Path.Combine(directory, "frames.csv");
            string candidateTelemetry = Path.Combine(directory, "telemetry.csv");
            string candidateSensors = Path.Combine(directory, "sensor_samples.csv");

            if (fileName is not null && (fileName.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase)))
            {
                sqlitePath = inputPath;
            }
            else if (fileName is not null && fileName.Equals("frames.csv", StringComparison.OrdinalIgnoreCase))
            {
                framesCsvPath = inputPath;
                if (File.Exists(candidateTelemetry)) telemetryCsvPath = candidateTelemetry;
                if (File.Exists(candidateSensors)) sensorSamplesCsvPath = candidateSensors;
            }
            else if (fileName is not null && fileName.Equals("telemetry.csv", StringComparison.OrdinalIgnoreCase))
            {
                telemetryCsvPath = inputPath;
                if (File.Exists(candidateFrames)) framesCsvPath = candidateFrames;
                if (File.Exists(candidateSensors)) sensorSamplesCsvPath = candidateSensors;
            }
            else if (fileName is not null && fileName.Equals("sensor_samples.csv", StringComparison.OrdinalIgnoreCase))
            {
                sensorSamplesCsvPath = inputPath;
                if (File.Exists(candidateFrames)) framesCsvPath = candidateFrames;
                if (File.Exists(candidateTelemetry)) telemetryCsvPath = candidateTelemetry;
            }
            else if (fileName is not null && fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                // Arbitrary standalone CSV: inspect header to classify frames vs telemetry vs extended sensors.
                string? csvKind = ClassifyCsv(inputPath);
                if (csvKind == "sensor_samples")
                    sensorSamplesCsvPath = inputPath;
                else if (csvKind == "telemetry")
                    telemetryCsvPath = inputPath;
                else
                    framesCsvPath = inputPath;
            }
            else
            {
                if (File.Exists(candidateSqlite)) sqlitePath = candidateSqlite;
                if (File.Exists(candidateFrames)) framesCsvPath = candidateFrames;
                if (File.Exists(candidateTelemetry)) telemetryCsvPath = candidateTelemetry;
                if (File.Exists(candidateSensors)) sensorSamplesCsvPath = candidateSensors;
            }
        }

        SessionSummary? existingSummary = summaryPath is not null ? TryReadSummary(summaryPath) : null;
        bool needComputedSummary = rawOverride is null && existingSummary is null;

        List<(long Us, float FrameTimeMs)> frames;
        List<TelemetryRow> telemetry;
        Dictionary<string, List<(long Ns, double Value)>> rawExtendedSamples;
        string formatKey;
        string sourcePath;

        bool skipSensorDetails = maxChartBuckets <= 300 && rawOverride is not null;

        if (sqlitePath is not null && File.Exists(sqlitePath))
        {
            (frames, telemetry, rawExtendedSamples) = ReadSqlite(
                sqlitePath,
                cancellationToken,
                maxChartBuckets,
                downsampleFrames: !needComputedSummary,
                chartSensorsOnly: rawOverride is not null,
                skipTelemetryAndExtended: skipSensorDetails);
            formatKey = "sqlite";
            sourcePath = sqlitePath;
        }
        else if (framesCsvPath is not null || telemetryCsvPath is not null || sensorSamplesCsvPath is not null)
        {
            frames = framesCsvPath is not null && File.Exists(framesCsvPath)
                ? ReadFramesCsv(framesCsvPath, cancellationToken, needComputedSummary ? null : maxChartBuckets)
                : new List<(long, float)>();
            telemetry = !skipSensorDetails && telemetryCsvPath is not null && File.Exists(telemetryCsvPath)
                ? ReadTelemetryCsv(telemetryCsvPath, cancellationToken)
                : new List<TelemetryRow>();
            rawExtendedSamples = !skipSensorDetails && sensorSamplesCsvPath is not null && File.Exists(sensorSamplesCsvPath)
                ? ReadSensorSamplesCsv(sensorSamplesCsvPath, cancellationToken, chartSensorsOnly: rawOverride is not null)
                : new Dictionary<string, List<(long, double)>>(StringComparer.Ordinal);
            formatKey = "csv";
            sourcePath = framesCsvPath ?? telemetryCsvPath ?? sensorSamplesCsvPath!;
        }
        else
        {
            throw new FileNotFoundException("No readable CSV or SQLite session file found.", inputPath);
        }

        if (cancellationToken.IsCancellationRequested)
            return null;

        // Ensure monotonically non-decreasing timestamps for plotting and integration.
        frames.Sort(static (a, b) => a.Us.CompareTo(b.Us));
        telemetry.Sort(static (a, b) => a.Us.CompareTo(b.Us));

        List<(long Us, float FrameTimeMs)> chartFrames = frames.Count > maxChartBuckets * 2
            ? DownsampleFramesMinMax(frames, maxChartBuckets)
            : frames;

        double[] frameTimesSec = new double[chartFrames.Count];
        double[] frameTimesMs = new double[chartFrames.Count];
        double[] instantFps = new double[chartFrames.Count];

        for (int i = 0; i < chartFrames.Count; i++)
        {
            double tSec = chartFrames[i].Us / 1_000_000.0;
            if (i > 0 && tSec < frameTimesSec[i - 1])
                tSec = frameTimesSec[i - 1];

            float ft = chartFrames[i].FrameTimeMs;
            frameTimesSec[i] = tSec;
            frameTimesMs[i] = ft;
            instantFps[i] = ft > 0 && float.IsFinite(ft) ? 1000.0 / ft : double.NaN;
        }

        List<TelemetryRow> chartTelemetry = telemetry.Count > maxChartBuckets * 2
            ? DownsampleTelemetryUniform(telemetry, maxChartBuckets * 2)
            : telemetry;

        double[] telTimesSec = new double[chartTelemetry.Count];
        double[] cpuWatts = new double[chartTelemetry.Count];
        double[] gpuWatts = new double[chartTelemetry.Count];
        double[] batteryNetWatts = new double[chartTelemetry.Count];
        double[] batteryPercent = new double[chartTelemetry.Count];

        for (int i = 0; i < chartTelemetry.Count; i++)
        {
            double tSec = chartTelemetry[i].Us / 1_000_000.0;
            if (i > 0 && tSec < telTimesSec[i - 1])
                tSec = telTimesSec[i - 1];

            telTimesSec[i] = tSec;
            cpuWatts[i] = Sanitize(chartTelemetry[i].CpuPackageWatts);
            gpuWatts[i] = Sanitize(chartTelemetry[i].GpuWatts);
            batteryNetWatts[i] = Sanitize(chartTelemetry[i].BatteryNetWatts);
            batteryPercent[i] = Sanitize(chartTelemetry[i].BatteryPercent);
        }

        double[] cumulativeEnergyMwh = Array.Empty<double>();
        string primaryEnergyKey = "ui.analysis.series_energy";
        SessionSummary summary;

        if (existingSummary is not null)
        {
            summary = existingSummary;
        }
        else if (rawOverride is not null)
        {
            double maxFrameSec = frameTimesSec.Length > 0 ? frameTimesSec[^1] : 0;
            double maxTelSec = telTimesSec.Length > 0 ? telTimesSec[^1] : 0;
            double durationSec = Math.Max(maxFrameSec, maxTelSec);
            summary = new SessionSummary(
                Guid.Empty,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddSeconds(durationSec),
                durationSec,
                FrameStatistics.Empty,
                SessionEnergy.Empty,
                0,
                0,
                framesCsvPath,
                telemetryCsvPath,
                sqlitePath,
                summaryPath ?? sourcePath);
        }
        else
        {
            var durationsForStats = new List<float>(frames.Count);
            for (int i = 0; i < frames.Count; i++)
            {
                float ft = frames[i].FrameTimeMs;
                if (ft > 0 && float.IsFinite(ft))
                    durationsForStats.Add(ft);
            }

            (cumulativeEnergyMwh, primaryEnergyKey, SessionEnergy computedEnergy) = IntegrateTelemetry(telemetry);
            double maxFrameSec = frameTimesSec.Length > 0 ? frameTimesSec[^1] : 0;
            double maxTelSec = telTimesSec.Length > 0 ? telTimesSec[^1] : 0;
            double durationSec = Math.Max(maxFrameSec, maxTelSec);
            FrameStatistics frameStats = FrameAnalyzer.Analyze(CollectionsMarshal.AsSpan(durationsForStats));
            var created = new DateTimeOffset(File.GetCreationTimeUtc(sourcePath), TimeSpan.Zero);

            summary = new SessionSummary(
                Guid.Empty,
                created,
                created.AddSeconds(durationSec),
                durationSec,
                frameStats,
                computedEnergy,
                0,
                0,
                framesCsvPath,
                telemetryCsvPath,
                sqlitePath,
                summaryPath ?? sourcePath);
        }

        IReadOnlyList<ExtendedSensorSeries> extendedSeries = BuildExtendedSeries(rawExtendedSamples, chartTelemetry, maxChartBuckets);

        return new LoadedSessionData(
            sourcePath,
            formatKey,
            summary,
            frameTimesSec,
            frameTimesMs,
            instantFps,
            telTimesSec,
            cpuWatts,
            gpuWatts,
            batteryNetWatts,
            batteryPercent,
            cumulativeEnergyMwh,
            primaryEnergyKey,
            extendedSeries);
    }

    private static SessionSummary? TryReadSummary(string summaryPath)
    {
        try
        {
            if (!File.Exists(summaryPath))
                return null;

            return JsonSerializer.Deserialize(File.ReadAllBytes(summaryPath), OpenPerfJsonContext.Default.SessionSummary);
        }
        catch
        {
            return null;
        }
    }

    private static (List<(long Us, float FrameTimeMs)> Frames, List<TelemetryRow> Telemetry, Dictionary<string, List<(long Ns, double Value)>> Extended) ReadSqlite(
        string sqlitePath,
        CancellationToken cancellationToken,
        int maxChartBuckets,
        bool downsampleFrames,
        bool chartSensorsOnly,
        bool skipTelemetryAndExtended)
    {
        var frames = new List<(long, float)>();
        var telemetry = new List<TelemetryRow>();
        var extended = new Dictionary<string, List<(long, double)>>(StringComparer.Ordinal);

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = sqlitePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        if (TableExists(conn, "frames"))
        {
            long frameCount = 0;
            long minUs = 0;
            long maxUs = 0;
            if (downsampleFrames)
            {
                using var statCmd = conn.CreateCommand();
                statCmd.CommandText = "SELECT COUNT(*), MIN(timestamp_us), MAX(timestamp_us) FROM frames";
                using var statReader = statCmd.ExecuteReader();
                if (statReader.Read() && !statReader.IsDBNull(0))
                {
                    frameCount = statReader.GetInt64(0);
                    if (!statReader.IsDBNull(1) && !statReader.IsDBNull(2))
                    {
                        minUs = statReader.GetInt64(1);
                        maxUs = statReader.GetInt64(2);
                    }
                }
            }

            if (downsampleFrames && frameCount > maxChartBuckets * 2)
            {
                var buckets = new FrameBucket[maxChartBuckets];
                double span = Math.Max(1.0, (double)(maxUs - minUs));
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT timestamp_us, frame_time_ms FROM frames";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (cancellationToken.IsCancellationRequested)
                        return (frames, telemetry, extended);
                    long us = reader.GetInt64(0);
                    float ft = (float)reader.GetDouble(1);
                    if (!float.IsFinite(ft) || ft <= 0)
                        continue;

                    int b = Math.Clamp((int)(((us - minUs) / span) * maxChartBuckets), 0, maxChartBuckets - 1);
                    buckets[b].Add(us, ft);
                }

                EmitFrameBuckets(buckets, frames);
            }
            else if (!downsampleFrames || frameCount > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT timestamp_us, frame_time_ms FROM frames ORDER BY timestamp_us ASC";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (cancellationToken.IsCancellationRequested)
                        return (frames, telemetry, extended);
                    long us = reader.GetInt64(0);
                    float ft = (float)reader.GetDouble(1);
                    if (float.IsFinite(ft) && ft > 0)
                        frames.Add((us, ft));
                }
            }
        }

        if (!skipTelemetryAndExtended && TableExists(conn, "telemetry"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT timestamp_us, capabilities, cpu_package_watts, gpu_watts, battery_net_watts,
                       battery_percent, gpu_temperature_c, gpu_clock_mhz, cpu_utilization_percent, gpu_power_kind
                FROM telemetry ORDER BY timestamp_us ASC
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (cancellationToken.IsCancellationRequested)
                    return (frames, telemetry, extended);
                telemetry.Add(new TelemetryRow(
                    reader.GetInt64(0),
                    (uint)reader.GetInt64(1),
                    ReadNullableDouble(reader, 2),
                    ReadNullableDouble(reader, 3),
                    ReadNullableDouble(reader, 4),
                    ReadNullableDouble(reader, 5),
                    ReadNullableDouble(reader, 6),
                    ReadNullableDouble(reader, 7),
                    ReadNullableDouble(reader, 8),
                    (GpuPowerKind)reader.GetInt32(9)));
            }
        }

        if (!skipTelemetryAndExtended && TableExists(conn, "sensor_samples"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = chartSensorsOnly
                ? """
                  SELECT timestamp_ns, sensor_id, value FROM sensor_samples
                  WHERE sensor_id IN (
                    'system.estimated_wall_watts', 'system.input_watts',
                    'cpu.package_watts', 'cpu.load_percent', 'cpu.temperature_c', 'cpu.effective_mhz',
                    'gpu.0.load_percent', 'gpu.0.temperature_c', 'gpu.0.hotspot_c', 'gpu.0.core_mhz',
                    'gpu.0.tbp_watts', 'gpu.0.watts', 'gpu.0.memory_used_bytes',
                    'memory.physical_used_percent', 'memory.physical_used_bytes',
                    'disk.nvme_temperature_c'
                  )
                  ORDER BY sensor_id, timestamp_ns ASC
                  """
                : "SELECT timestamp_ns, sensor_id, value FROM sensor_samples ORDER BY timestamp_ns ASC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (cancellationToken.IsCancellationRequested)
                    return (frames, telemetry, extended);
                long ns = reader.GetInt64(0);
                string sensorId = reader.GetString(1);
                double val = reader.GetDouble(2);
                if (double.IsFinite(val) && !SensorMetadataHelper.IsMetadataOnlySeries(sensorId))
                {
                    if (!extended.TryGetValue(sensorId, out var list))
                    {
                        list = new List<(long, double)>();
                        extended[sensorId] = list;
                    }
                    list.Add((ns, val));
                }
            }
        }

        return (frames, telemetry, extended);
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static double ReadNullableDouble(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? double.NaN : reader.GetDouble(ordinal);

    private static string? ClassifyCsv(string path)
    {
        using var reader = new StreamReader(path);
        string? header = reader.ReadLine();
        if (header is null) return null;
        if (header.Contains("sensor_id", StringComparison.OrdinalIgnoreCase)) return "sensor_samples";
        if (header.Contains("capabilities", StringComparison.OrdinalIgnoreCase)) return "telemetry";
        return "frames";
    }

    private static bool IsChartReportSensor(string sensorId) =>
        sensorId is
            "system.estimated_wall_watts" or "system.input_watts" or
            "cpu.package_watts" or "cpu.load_percent" or "cpu.temperature_c" or "cpu.effective_mhz" or
            "gpu.0.load_percent" or "gpu.0.temperature_c" or "gpu.0.hotspot_c" or "gpu.0.core_mhz" or
            "gpu.0.tbp_watts" or "gpu.0.watts" or "gpu.0.memory_used_bytes" or
            "memory.physical_used_percent" or "memory.physical_used_bytes" or
            "disk.nvme_temperature_c";

    private static Dictionary<string, List<(long Ns, double Value)>> ReadSensorSamplesCsv(
        string path, CancellationToken cancellationToken, bool chartSensorsOnly = false)
    {
        var map = new Dictionary<string, List<(long, double)>>(StringComparer.Ordinal);
        using var reader = new StreamReader(path);
        string? header = reader.ReadLine();
        if (header is null)
            return map;

        while (reader.ReadLine() is { } line)
        {
            if (cancellationToken.IsCancellationRequested)
                return map;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            int c1 = line.IndexOf(',');
            int c2 = c1 >= 0 ? line.IndexOf(',', c1 + 1) : -1;
            if (c1 <= 0 || c2 <= c1 + 1 || c2 + 1 >= line.Length)
                continue;

            if (!long.TryParse(line.AsSpan(0, c1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ns))
                continue;
            string sensorId = line.Substring(c1 + 1, c2 - c1 - 1).Trim();
            if (sensorId.Length == 0 || SensorMetadataHelper.IsMetadataOnlySeries(sensorId))
                continue;
            if (chartSensorsOnly && !IsChartReportSensor(sensorId))
                continue;
            if (!double.TryParse(line.AsSpan(c2 + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) ||
                !double.IsFinite(val))
                continue;

            if (!map.TryGetValue(sensorId, out var list))
            {
                list = new List<(long, double)>();
                map[sensorId] = list;
            }
            list.Add((ns, val));
        }
        return map;
    }

    private static IReadOnlyList<ExtendedSensorSeries> BuildExtendedSeries(
        Dictionary<string, List<(long Ns, double Value)>> raw,
        List<TelemetryRow> telemetryFallback,
        int maxChartBuckets)
    {
        // Fill fallback curves from telemetry when sensor_samples was not recorded.
        if (telemetryFallback.Count > 0)
        {
            AddTelemetryFallbackSeries(raw, telemetryFallback, "cpu.load_percent", static r => r.CpuUtilizationPercent);
            AddTelemetryFallbackSeries(raw, telemetryFallback, "gpu.0.temperature_c", static r => r.GpuTemperatureC);
            AddTelemetryFallbackSeries(raw, telemetryFallback, "gpu.0.core_mhz", static r => r.GpuClockMhz);
        }

        if (raw.Count == 0)
            return Array.Empty<ExtendedSensorSeries>();

        var result = new List<ExtendedSensorSeries>(raw.Count);
        foreach ((string rawId, List<(long Ns, double Value)> samples) in raw)
        {
            if (samples.Count == 0)
                continue;

            samples.Sort(static (a, b) => a.Ns.CompareTo(b.Ns));
            List<(long Ns, double Value)> decimated = samples.Count > maxChartBuckets * 2
                ? DownsampleExtendedMinMax(samples, maxChartBuckets)
                : samples;
            (string normalizedId, string unit, double scale) = SensorMetadataHelper.NormalizeRawSeries(rawId);

            var times = new double[decimated.Count];
            var values = new double[decimated.Count];
            for (int i = 0; i < decimated.Count; i++)
            {
                double sec = decimated[i].Ns / 1_000_000_000.0;
                if (i > 0 && sec < times[i - 1])
                    sec = times[i - 1];
                times[i] = sec;
                values[i] = decimated[i].Value * scale;
            }

            result.Add(new ExtendedSensorSeries(
                normalizedId,
                unit,
                SensorMetadataHelper.GetSeriesColorHex(normalizedId),
                times,
                values));
        }

        result.Sort(static (a, b) => string.CompareOrdinal(a.SensorId, b.SensorId));
        return result;
    }

    private static void AddTelemetryFallbackSeries(
        Dictionary<string, List<(long Ns, double Value)>> raw,
        List<TelemetryRow> telemetry,
        string sensorId,
        Func<TelemetryRow, double> selector)
    {
        if (raw.ContainsKey(sensorId))
            return;

        List<(long Ns, double Value)>? list = null;
        for (int i = 0; i < telemetry.Count; i++)
        {
            double val = selector(telemetry[i]);
            if (!double.IsFinite(val))
                continue;
            list ??= new List<(long, double)>(telemetry.Count);
            list.Add((telemetry[i].Us * 1000L, val));
        }

        if (list is { Count: > 0 })
            raw[sensorId] = list;
    }

    private struct FrameBucket
    {
        public bool HasData;
        public long MinUs;
        public float MinFt;
        public long MaxUs;
        public float MaxFt;

        public void Add(long us, float ft)
        {
            if (!HasData)
            {
                HasData = true;
                MinUs = MaxUs = us;
                MinFt = MaxFt = ft;
                return;
            }
            if (ft < MinFt)
            {
                MinFt = ft;
                MinUs = us;
            }
            if (ft > MaxFt)
            {
                MaxFt = ft;
                MaxUs = us;
            }
        }
    }

    private static void EmitFrameBuckets(FrameBucket[] buckets, List<(long Us, float FrameTimeMs)> dest)
    {
        for (int i = 0; i < buckets.Length; i++)
        {
            ref readonly FrameBucket b = ref buckets[i];
            if (!b.HasData)
                continue;

            if (b.MinUs == b.MaxUs)
            {
                dest.Add((b.MinUs, b.MinFt));
            }
            else if (b.MinUs < b.MaxUs)
            {
                dest.Add((b.MinUs, b.MinFt));
                dest.Add((b.MaxUs, b.MaxFt));
            }
            else
            {
                dest.Add((b.MaxUs, b.MaxFt));
                dest.Add((b.MinUs, b.MinFt));
            }
        }
    }

    private static List<(long Us, float FrameTimeMs)> DownsampleFramesMinMax(
        List<(long Us, float FrameTimeMs)> sortedFrames,
        int bucketCount)
    {
        int n = sortedFrames.Count;
        long minUs = sortedFrames[0].Us;
        long maxUs = sortedFrames[n - 1].Us;
        double span = Math.Max(1.0, (double)(maxUs - minUs));
        var buckets = new FrameBucket[bucketCount];
        for (int i = 0; i < n; i++)
        {
            (long us, float ft) = sortedFrames[i];
            int b = Math.Clamp((int)(((us - minUs) / span) * bucketCount), 0, bucketCount - 1);
            buckets[b].Add(us, ft);
        }

        var result = new List<(long Us, float FrameTimeMs)>(bucketCount * 2);
        EmitFrameBuckets(buckets, result);
        result.Sort(static (a, b) => a.Us.CompareTo(b.Us));
        return result;
    }

    private static List<TelemetryRow> DownsampleTelemetryUniform(List<TelemetryRow> rows, int targetCount)
    {
        int n = rows.Count;
        if (n <= targetCount || targetCount <= 2)
            return rows;

        var result = new List<TelemetryRow>(targetCount);
        double step = (double)(n - 1) / (targetCount - 1);
        for (int i = 0; i < targetCount; i++)
            result.Add(rows[(int)Math.Round(i * step)]);
        return result;
    }

    private static List<(long Ns, double Value)> DownsampleExtendedMinMax(
        List<(long Ns, double Value)> sortedSamples,
        int bucketCount)
    {
        int n = sortedSamples.Count;
        long minNs = sortedSamples[0].Ns;
        long maxNs = sortedSamples[n - 1].Ns;
        double span = Math.Max(1.0, (double)(maxNs - minNs));
        var result = new List<(long, double)>(bucketCount * 2);
        int idx = 0;
        for (int b = 0; b < bucketCount && idx < n; b++)
        {
            long bucketEnd = b == bucketCount - 1 ? long.MaxValue : minNs + (long)(span * (b + 1) / bucketCount);
            int minIdx = idx;
            int maxIdx = idx;
            int end = idx;
            while (end < n && sortedSamples[end].Ns <= bucketEnd)
            {
                if (sortedSamples[end].Value < sortedSamples[minIdx].Value) minIdx = end;
                if (sortedSamples[end].Value > sortedSamples[maxIdx].Value) maxIdx = end;
                end++;
            }

            if (end > idx)
            {
                if (minIdx == maxIdx)
                    result.Add(sortedSamples[minIdx]);
                else if (minIdx < maxIdx)
                {
                    result.Add(sortedSamples[minIdx]);
                    result.Add(sortedSamples[maxIdx]);
                }
                else
                {
                    result.Add(sortedSamples[maxIdx]);
                    result.Add(sortedSamples[minIdx]);
                }
            }
            idx = end;
        }
        return result;
    }

    private static List<(long Us, float FrameTimeMs)> ReadFramesCsv(string path, CancellationToken cancellationToken, int? chartBuckets)
    {
        var rows = new List<(long Us, float FrameTimeMs)>();
        int limit = chartBuckets * 2 ?? int.MaxValue;
        long min = long.MaxValue, max = long.MinValue;
        bool needsBuckets = false;
        foreach ((long us, float ft) in ReadFrameRowsCsv(path, cancellationToken))
        {
            min = Math.Min(min, us);
            max = Math.Max(max, us);
            if (rows.Count < limit)
                rows.Add((us, ft));
            else
                needsBuckets = true;
        }
        if (!needsBuckets)
            return rows;

        var buckets = new FrameBucket[chartBuckets!.Value];
        double span = Math.Max(1.0, (double)max - min);
        foreach ((long us, float ft) in ReadFrameRowsCsv(path, cancellationToken))
        {
            int bucket = Math.Clamp((int)(((us - (double)min) / span) * buckets.Length), 0, buckets.Length - 1);
            buckets[bucket].Add(us, ft);
        }
        rows.Clear();
        EmitFrameBuckets(buckets, rows);
        return rows;
    }

    private static IEnumerable<(long Us, float FrameTimeMs)> ReadFrameRowsCsv(string path, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(path);
        _ = reader.ReadLine();

        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryParseFrameRow(line, out long us, out float ft))
                yield return (us, ft);
        }
    }

    private static bool TryParseFrameRow(ReadOnlySpan<char> line, out long us, out float ft)
    {
        us = 0;
        ft = 0;
        int firstComma = line.IndexOf(',');
        if (firstComma < 0)
            return false;
        ReadOnlySpan<char> afterTimestamp = line[(firstComma + 1)..];
        int secondComma = afterTimestamp.IndexOf(',');
        if (secondComma < 0)
            return false;
        ReadOnlySpan<char> duration = afterTimestamp[(secondComma + 1)..];
        int thirdComma = duration.IndexOf(',');
        if (thirdComma >= 0)
            duration = duration[..thirdComma];
        return long.TryParse(line[..firstComma], NumberStyles.Integer, CultureInfo.InvariantCulture, out us) &&
            float.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out ft) && float.IsFinite(ft) && ft > 0;
    }

    private static List<TelemetryRow> ReadTelemetryCsv(string path, CancellationToken cancellationToken)
    {
        var rows = new List<TelemetryRow>();
        using var reader = new StreamReader(path);
        string? header = reader.ReadLine();
        if (header is null)
            return rows;

        while (reader.ReadLine() is { } line)
        {
            if (cancellationToken.IsCancellationRequested)
                return rows;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string[] p = line.Split(',');
            if (p.Length < 10)
                continue;

            if (!long.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long us))
                continue;

            uint.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint caps);
            int.TryParse(p[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out int kind);

            rows.Add(new TelemetryRow(
                us,
                caps,
                ParseDoubleOrNaN(p[2]),
                ParseDoubleOrNaN(p[3]),
                ParseDoubleOrNaN(p[4]),
                ParseDoubleOrNaN(p[5]),
                ParseDoubleOrNaN(p[6]),
                ParseDoubleOrNaN(p[7]),
                ParseDoubleOrNaN(p[8]),
                (GpuPowerKind)kind));
        }

        return rows;
    }

    private static double ParseDoubleOrNaN(string token) =>
        double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
            ? value
            : double.NaN;

    private static double Sanitize(double value) => double.IsFinite(value) ? value : double.NaN;

    private static (double[] CumulativeMwh, string PrimaryLabelKey, SessionEnergy Energy) IntegrateTelemetry(
        List<TelemetryRow> rows)
    {
        int count = rows.Count;
        if (count == 0)
            return (Array.Empty<double>(), "ui.analysis.series_energy", SessionEnergy.Empty);

        // Estimate nominal polling interval to apply the handoff contract's 3x gap guard.
        double maxGapSeconds = 4.5;
        if (count >= 2)
        {
            var gaps = new List<double>(count - 1);
            for (int i = 1; i < count; i++)
            {
                double dt = (rows[i].Us - rows[i - 1].Us) / 1_000_000.0;
                if (dt > 0)
                    gaps.Add(dt);
            }
            if (gaps.Count > 0)
            {
                gaps.Sort();
                double median = gaps[gaps.Count / 2];
                maxGapSeconds = Math.Max(4.5, median * 3.0);
            }
        }

        var cpu = new IntegralAccumulator();
        var gpu = new IntegralAccumulator();
        var battery = new IntegralAccumulator();
        var discharge = new IntegralAccumulator();
        GpuPowerKind gpuKind = GpuPowerKind.Unknown;

        double[] cpuCum = new double[count];
        double[] gpuCum = new double[count];
        double[] batCum = new double[count];
        bool anyCpu = false, anyGpu = false, anyBat = false;

        float firstBatPct = float.NaN, lastBatPct = float.NaN;
        int batPctCount = 0;

        for (int i = 0; i < count; i++)
        {
            if (double.IsFinite(rows[i].BatteryPercent))
            {
                if (batPctCount == 0)
                    firstBatPct = (float)rows[i].BatteryPercent;
                lastBatPct = (float)rows[i].BatteryPercent;
                batPctCount++;
            }

            if (i > 0)
            {
                double dt = (rows[i].Us - rows[i - 1].Us) / 1_000_000.0;
                if (dt > 0 && dt <= maxGapSeconds)
                {
                    if (cpu.Add(rows[i - 1].CpuPackageWatts, rows[i].CpuPackageWatts, dt))
                        anyCpu = true;

                    if (rows[i].GpuPowerKind == rows[i - 1].GpuPowerKind &&
                        double.IsFinite(rows[i].GpuWatts) && double.IsFinite(rows[i - 1].GpuWatts))
                    {
                        if (gpuKind == GpuPowerKind.Unknown)
                            gpuKind = rows[i].GpuPowerKind;
                        if (rows[i].GpuPowerKind == gpuKind && gpu.Add(rows[i - 1].GpuWatts, rows[i].GpuWatts, dt))
                            anyGpu = true;
                    }

                    battery.Add(rows[i - 1].BatteryNetWatts, rows[i].BatteryNetWatts, dt);
                    if (discharge.Add(rows[i - 1].BatteryNetWatts, rows[i].BatteryNetWatts, dt, positiveOnly: true))
                        anyBat = true;
                }
            }

            cpuCum[i] = anyCpu ? cpu.Joules / 3.6 : double.NaN;
            gpuCum[i] = anyGpu ? gpu.Joules / 3.6 : double.NaN;
            batCum[i] = anyBat ? discharge.Joules / 3.6 : double.NaN;
        }

        double[] chosenCurve;
        string labelKey;
        if (anyGpu)
        {
            chosenCurve = gpuCum;
            labelKey = "ui.analysis.gpu_energy";
        }
        else if (anyBat)
        {
            chosenCurve = batCum;
            labelKey = "ui.analysis.battery_discharge";
        }
        else if (anyCpu)
        {
            chosenCurve = cpuCum;
            labelKey = "ui.analysis.cpu_energy";
        }
        else
        {
            chosenCurve = Array.Empty<double>();
            labelKey = "ui.analysis.series_energy";
        }

        float batteryDelta = batPctCount >= 2 ? lastBatPct - firstBatPct : float.NaN;
        var energy = new SessionEnergy(
            cpu.ToStats(),
            gpu.ToStats(),
            battery.ToStats(),
            discharge.ToStats(),
            batteryDelta,
            gpuKind);

        return (chosenCurve, labelKey, energy);
    }

    private struct IntegralAccumulator
    {
        public double Joules;
        public double Seconds;

        public bool Add(double a, double b, double seconds, bool positiveOnly = false)
        {
            if (!double.IsFinite(a) || !double.IsFinite(b))
                return false;

            double mean = (a + b) * 0.5;
            if (positiveOnly)
            {
                double peak = Math.Max(a, b);
                mean = peak <= 0 ? 0 : Math.Min(a, b) >= 0 ? mean : peak * (peak / Math.Abs(a - b)) * 0.5;
            }

            Joules += mean * seconds;
            Seconds += seconds;
            return true;
        }

        public readonly PowerStatistics ToStats() => Seconds == 0
            ? PowerStatistics.Unavailable
            : new PowerStatistics(Joules / Seconds, Joules, Joules / 3.6, Joules / 3_600_000, Seconds);
    }

    private readonly record struct TelemetryRow(
        long Us,
        uint Capabilities,
        double CpuPackageWatts,
        double GpuWatts,
        double BatteryNetWatts,
        double BatteryPercent,
        double GpuTemperatureC,
        double GpuClockMhz,
        double CpuUtilizationPercent,
        GpuPowerKind GpuPowerKind);
}
