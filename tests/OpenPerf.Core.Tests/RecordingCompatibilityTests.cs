using System.Diagnostics;
using Microsoft.Data.Sqlite;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;
using Xunit;

namespace OpenPerf.Core.Tests;

public sealed class RecordingCompatibilityTests
{
    [Fact]
    public async Task ExtendedRowsAndReportPreserveLegacyRecordingSchema()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("openperf-contract-");
        var reports = new ReportStore(temp.FullName);
        var writer = new RecordingWriter(temp.FullName, RecordingFormats.Both, SensorSubscriptionMask.Memory, reports);
        await writer.Ready.WaitAsync(TimeSpan.FromSeconds(10));
        var sample = ExtendedTelemetrySnapshot.CreateUnavailable();
        sample.TimestampTicks = writer.StartTicks + Stopwatch.Frequency;
        sample.FreshGroups = SensorSubscriptionMask.Memory | SensorSubscriptionMask.Disk;
        sample.RamUsedBytes = 20e9;
        sample.RamUsedPercent = 0; // Zero is a valid finite sample.
        sample.DiskReadBytesPerSecond = 123;
        writer.Append(new FrameSample(sample.TimestampTicks, 0, 16, FrameSource.Simulated));
        writer.Append(sample.ToLegacy());
        writer.AppendHardware(sample, SystemPowerReadingEstimate.Unavailable);
        writer.Complete(SessionEnergy.Empty, SystemConsumption.Unavailable);
        SessionSummary summary = await writer.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(summary.ReportPath);
        GamePerformanceReport report = Assert.IsType<GamePerformanceReport>(reports.Get(summary.SessionId));
        Assert.Equal(20, report.Sensors["memory.physical_used_gb"].Avg);
        Assert.Equal(0, report.Sensors["memory.physical_used_percent"].Avg);
        Assert.Equal(MetricStatistics.Unavailable, report.Sensors["disk.read_mb_per_second"]);
        Assert.Equal(1, report.Frames.FrameCount);
        string[] rows = File.ReadAllLines(summary.SensorSamplesCsvPath!);
        Assert.Equal("timestamp_ns,sensor_id,value", rows[0]);
        Assert.Contains("1000000000,memory.physical_used_bytes,20000000000", rows);
        Assert.DoesNotContain(rows, row => row.Contains("disk.", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, row => row.Contains("NaN", StringComparison.Ordinal));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = summary.SqlitePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sensor_samples";
        Assert.Equal(2L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM frames WHERE source=2";
        Assert.Equal(1L, command.ExecuteScalar());
        Assert.True(reports.Delete(summary.SessionId));
        Assert.True(File.Exists(summary.SqlitePath));
    }

    [Fact]
    public async Task LargeLongSessionCompactsAllFilesUnderOneMegabyteWhileKeepingExactSummary()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("openperf-compact-");
        try
        {
            var reports = new ReportStore(temp.FullName);
            // Fit the burst in both queues so this compaction test is independent of writer scheduling.
            var writer = new RecordingWriter(temp.FullName, RecordingFormats.Both, SensorSubscriptionMask.Default, reports,
                recordQueueCapacity: 65_536, sensorQueueCapacity: 4_096);
            await writer.Ready.WaitAsync(TimeSpan.FromSeconds(10));

            long start = writer.StartTicks;
            long stepFrame = Stopwatch.Frequency / 500;
            const int totalFrames = 60_000;
            const int totalTelemetrySamples = 2_500;
            var durations = new float[totalFrames];
            for (int i = 0; i < totalFrames; i++)
            {
                float ft = i == 12_345 ? 120.0f : 8.0f + (i % 5);
                durations[i] = ft;
                writer.Append(new FrameSample(start + i * stepFrame, 100, ft, FrameSource.PresentMon));
            }

            long stepTel = Stopwatch.Frequency / 2;
            for (int t = 0; t < totalTelemetrySamples; t++)
            {
                var snap = ExtendedTelemetrySnapshot.CreateUnavailable();
                snap.TimestampTicks = start + t * stepTel;
                snap.FreshGroups = SensorSubscriptionMask.CpuLoad | SensorSubscriptionMask.CpuPower |
                    SensorSubscriptionMask.GpuLoad | SensorSubscriptionMask.GpuThermals |
                    SensorSubscriptionMask.Memory | SensorSubscriptionMask.Disk | SensorSubscriptionMask.Network;
                snap.CpuLoadPercent = 30 + (t % 40);
                snap.CpuEffectiveMhz = 4400;
                snap.CpuPackageWatts = 65 + (t % 20);
                snap.RamUsedBytes = 20e9;
                snap.RamTotalBytes = 32e9;
                snap.RamUsedPercent = 62.5f;
                snap.GpuCount = 1;
                snap.Gpus[0] = GpuTelemetry.Unavailable with
                {
                    Vendor = GpuVendor.Amd,
                    AdapterLuid = 81346,
                    LoadPercent = 45 + (t % 30),
                    CoreClockMhz = 2200,
                    MemoryClockMhz = 2500,
                    MemoryUsedBytes = 5e9,
                    MemoryTotalBytes = 16e9,
                    CoreTemperatureC = 50 + (t % 15),
                    HotspotTemperatureC = 55 + (t % 15),
                    FanRpm = 800,
                    FanPercent = 25,
                    PowerWatts = 110,
                    PowerKind = GpuPowerKind.TotalBoard
                };

                var power = new SystemPowerReadingEstimate(220 + (t % 40), 250 + (t % 40), PowerSourceMode.EstimatedWall);
                writer.Append(snap.ToLegacy());
                writer.AppendHardware(snap, power);
            }

            writer.Complete(SessionEnergy.Empty, SystemConsumption.Unavailable);
            SessionSummary summary = await writer.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.NotNull(summary.SqlitePath);
            string sessionDir = Path.GetDirectoryName(summary.SqlitePath!)!;
            long totalSessionBytes = Directory.EnumerateFiles(sessionDir).Sum(f => new FileInfo(f).Length);
            long sqliteBytes = new FileInfo(summary.SqlitePath!).Length;
            Assert.False(File.Exists(Path.Combine(sessionDir, "frame-durations.tmp")));
            Assert.True(sqliteBytes < 600_000, $"Expected SQLite < 600 KB, got {sqliteBytes} bytes.");
            Assert.True(totalSessionBytes < 1_048_576, $"Expected entire session folder < 1 MB, got {totalSessionBytes} bytes.");

            GamePerformanceReport report = Assert.IsType<GamePerformanceReport>(reports.Get(summary.SessionId));
            FrameStatistics expected = FrameAnalyzer.Analyze(durations);
            Assert.Equal(expected, summary.Frames);
            ReportFrameStatistics expectedReport = new GameReportEngine().Build(summary, durations, null, GameHardware.Unknown, false).Frames;
            Assert.Equal(expectedReport with { FpsTimeDistribution = report.Frames.FpsTimeDistribution }, report.Frames);
            Assert.Equal(expectedReport.FpsTimeDistribution, report.Frames.FpsTimeDistribution);
            Assert.Equal(totalTelemetrySamples, report.Sensors["cpu.load_percent"].SampleCount);

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = summary.SqlitePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT MAX(frame_time_ms) FROM frames";
            Assert.True(Convert.ToDouble(cmd.ExecuteScalar()) >= 120.0);
            cmd.CommandText = "SELECT COUNT(*) FROM frames";
            Assert.True(Convert.ToInt64(cmd.ExecuteScalar()) <= 4000);
            cmd.CommandText = "SELECT COUNT(*) FROM sensor_samples";
            Assert.True(Convert.ToInt64(cmd.ExecuteScalar()) <= 3500);
        }
        finally
        {
            try { temp.Delete(recursive: true); }
            catch { }
        }
    }
}
