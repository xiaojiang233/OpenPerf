using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;

namespace OpenPerf.Core.Reporting;

public sealed record GameIdentity(ProcessIdentity Process, string DisplayName, string ExecutableName,
    string? ExecutablePath, string? WindowTitle);

public sealed record GameHardware(string CpuModel, int CpuPhysicalCores, int CpuLogicalThreads,
    string? PrimaryGpuModel, double PrimaryGpuMemoryBytes, double TotalRamBytes, string OsVersion)
{
    public static GameHardware Unknown => new("Unknown", 0, Environment.ProcessorCount, null, double.NaN,
        double.NaN, Environment.OSVersion.VersionString);
}

public sealed record RawSessionFiles(string? SqlitePath, string? FramesCsvPath, string? TelemetryCsvPath,
    string? SensorSamplesCsvPath, string SummaryPath);

public readonly record struct MetricStatistics(double Min, double Avg, double Max, int SampleCount)
{
    public static MetricStatistics Unavailable => new(double.NaN, double.NaN, double.NaN, 0);
}

public readonly record struct FpsBand(double? MinInclusive, double? MaxExclusive, double TimePercent);
public sealed record ReportFrameStatistics(long FrameCount, double AverageFps, double MaxFps, double MinFps,
    double OnePercentLowFps, double PointOnePercentLowFps, double P95FrameTimeMs, double P99FrameTimeMs,
    double MedianFrameTimeMs, long StutterFrames, FpsBand[] FpsTimeDistribution, bool IncludesSimulatedFrames);

public sealed record ReportPowerStatistics(double AverageSystemWatts, double PeakSystemWatts, SystemConsumption Consumption);

public sealed record GamePerformanceReport(int SchemaVersion, Guid ReportId, Guid SessionId, string GameDisplayName,
    GameIdentity? Game, DateTimeOffset StartedUtc, DateTimeOffset EndedUtc, double DurationSeconds,
    GameHardware Hardware, ReportFrameStatistics Frames, Dictionary<string, MetricStatistics> Sensors,
    ReportPowerStatistics Energy, RawSessionFiles RawFiles, long DroppedFrames, long DroppedTelemetry, long DroppedSensorSamples);

public sealed record ReportListItem(Guid ReportId, string DisplayName, DateTimeOffset EndedUtc, string ReportPath,
    double DurationSeconds = double.NaN, double AverageFps = double.NaN);
public sealed record ReportNotice(long Sequence, Guid ReportId, string ReportPath);
