namespace OpenPerf.Core.Models;

public readonly record struct FrameStatistics(
    long FrameCount, float AverageFps, float OnePercentLowFps, float PointOnePercentLowFps, float P99FrameTimeMs)
{
    public static FrameStatistics Empty => new(0, float.NaN, float.NaN, float.NaN, float.NaN);
}

public readonly record struct PowerStatistics(
    double AverageWatts, double Joules, double MilliWattHours, double KiloWattHours, double CoverageSeconds)
{
    public static PowerStatistics Unavailable => new(double.NaN, double.NaN, double.NaN, double.NaN, 0);
}

public readonly record struct SessionEnergy(
    PowerStatistics CpuPackage, PowerStatistics Gpu, PowerStatistics BatteryNet,
    PowerStatistics BatteryDischarge, float BatteryChangePercent, GpuPowerKind GpuPowerKind)
{
    public static SessionEnergy Empty => new(PowerStatistics.Unavailable, PowerStatistics.Unavailable,
        PowerStatistics.Unavailable, PowerStatistics.Unavailable, float.NaN, GpuPowerKind.Unknown);
}

public sealed record SessionSummary(
    Guid SessionId, DateTimeOffset StartedUtc, DateTimeOffset EndedUtc, double DurationSeconds,
    FrameStatistics Frames, SessionEnergy Energy, long DroppedFrames, long DroppedTelemetry,
    string? FramesCsvPath, string? TelemetryCsvPath, string? SqlitePath, string SummaryPath,
    SystemConsumption? SystemEnergy = null, string? SensorSamplesCsvPath = null, long DroppedSensorSamples = 0,
    double? CpuPackageMeasuredJoules = null, string? ReportPath = null, string? ReportError = null);
