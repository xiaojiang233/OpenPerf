
using System.Diagnostics;
using System.Text.Json;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;

namespace OpenPerf.Core.Engine;

/// <summary>The capture thread enqueues records. The writer thread owns all files, SQLite, and exact frame analysis.</summary>
public sealed class RecordingWriter
{
    private readonly RecordingFormats _formats;
    private readonly string _directory;
    private readonly RingBuffer<Record> _queue;
    private readonly RingBuffer<HardwareRecord>? _sensorQueue;
    private readonly SensorSubscriptionMask _sensorGroups;
    private readonly ReportStore? _reportStore;
    private readonly GameIdentity? _game;
    private readonly GameHardware _hardware;
    private bool _suppressReport;
    private GameHardware? _completedHardware;
    private readonly object _completionGate = new();
    private bool _complete;
    private readonly TaskCompletionSource<SessionSummary> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _startTicks;
    private long _endTicks;
    private DateTimeOffset _endUtc;
    private SessionEnergy _energy;
    private SystemConsumption? _systemEnergy;
    private double? _cpuPackageMeasuredJoules;
    private long _droppedFrames;
    private long _droppedTelemetry;
    private long _droppedSensorSamples;

    public RecordingWriter(string outputDirectory, RecordingFormats formats, SensorSubscriptionMask sensors = 0,
        ReportStore? reportStore = null, GameIdentity? game = null, GameHardware? hardware = null)
        : this(outputDirectory, formats, sensors, reportStore, recordQueueCapacity: 16_384,
            sensorQueueCapacity: 512, game: game, hardware: hardware)
    {
    }

    internal RecordingWriter(string outputDirectory, RecordingFormats formats, SensorSubscriptionMask sensors,
        ReportStore? reportStore, int recordQueueCapacity, int sensorQueueCapacity,
        GameIdentity? game = null, GameHardware? hardware = null)
    {
        Id = Guid.NewGuid();
        StartedUtc = DateTimeOffset.UtcNow;
        _startTicks = Stopwatch.GetTimestamp();
        _directory = Path.Combine(outputDirectory, Id.ToString("N"));
        _formats = formats;
        _sensorGroups = sensors;
        _reportStore = reportStore;
        _game = game;
        _hardware = hardware ?? GameHardware.Unknown;
        _queue = new RingBuffer<Record>(recordQueueCapacity);
        if (sensors != 0 || reportStore is not null)
            _sensorQueue = new RingBuffer<HardwareRecord>(sensorQueueCapacity);
        new Thread(WriteRecording) { IsBackground = true, Name = "OpenPerf recording writer", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public Guid Id { get; }
    public DateTimeOffset StartedUtc { get; }
    public long StartTicks => _startTicks;
    public Task Ready => _ready.Task;
    public Task<SessionSummary> Completion => _result.Task;

    public void Append(in FrameSample frame)
    {
        if (!_queue.TryWrite(new Record(frame, default, false)))
            _droppedFrames++;
    }

    public void Append(in SystemTelemetrySnapshot telemetry)
    {
        if (!_queue.TryWrite(new Record(default, telemetry, true)))
            _droppedTelemetry++;
    }

    public void AppendHardware(in ExtendedTelemetrySnapshot sample, in SystemPowerReadingEstimate power)
    {
        if (_sensorQueue is not null && ((sample.FreshGroups & _sensorGroups) != 0 || _reportStore is not null) &&
            !_sensorQueue.TryWrite(new HardwareRecord(sample, power)))
            _droppedSensorSamples++;
    }

    public void Complete(SessionEnergy energy, SystemConsumption? systemEnergy = null, double? cpuPackageMeasuredJoules = null,
        bool suppressReport = false, GameHardware? completedHardware = null)
    {
        lock (_completionGate)
        {
            if (_complete)
                return;
            _endTicks = Stopwatch.GetTimestamp();
            _endUtc = DateTimeOffset.UtcNow;
            _energy = energy;
            _systemEnergy = systemEnergy;
            _cpuPackageMeasuredJoules = cpuPackageMeasuredJoules;
            _suppressReport = suppressReport;
            _completedHardware = completedHardware;
            Volatile.Write(ref _complete, true);
            Monitor.Pulse(_completionGate);
        }
    }

    private void WriteRecording()
    {
        SessionSummary summary;
        try
        {
            Directory.CreateDirectory(_directory);
            string? framesPath = _formats.HasFlag(RecordingFormats.Csv) ? Path.Combine(_directory, "frames.csv") : null;
            string? sensorsPath = framesPath is null ? null : Path.Combine(_directory, "telemetry.csv");
            string? extendedPath = sensorsPath is null || _sensorGroups == 0 ? null : Path.Combine(_directory, "sensor_samples.csv");
            string? databasePath = _formats.HasFlag(RecordingFormats.Sqlite) ? Path.Combine(_directory, "recording.sqlite3") : null;
            string summaryPath = Path.Combine(_directory, "summary.json");
            using var durations = new RecordingFrameAnalysis(_directory);
            var frameTimeline = new CompactFrameTimeline();
            var telemetryTimeline = new CompactTelemetryTimeline();
            var sensorTimeline = new CompactSensorTimeline();
            var report = _reportStore is null ? null : new GameReportEngine();
            bool simulated = false;
            using (var frames = framesPath is null ? null : new StreamWriter(framesPath))
            using (var sensors = sensorsPath is null ? null : new StreamWriter(sensorsPath))
            using (var extended = extendedPath is null ? null : new StreamWriter(extendedPath))
            using (var database = databasePath is null ? null : new RecordingDatabase(databasePath, _sensorGroups != 0))
            {
                frames?.WriteLine("timestamp_us,process_id,frame_time_ms,source");
                sensors?.WriteLine("timestamp_us,capabilities,cpu_package_watts,gpu_watts,battery_net_watts,battery_percent,gpu_temperature_c,gpu_clock_mhz,cpu_utilization_percent,gpu_power_kind");
                extended?.WriteLine("timestamp_ns,sensor_id,value");
                var sampleWriter = new SensorSampleWriter(sensorTimeline, _startTicks, _sensorGroups, report);
                _ready.TrySetResult();
                while (true)
                {
                    bool done = Volatile.Read(ref _complete);
                    while (_queue.TryRead(out Record record))
                    {
                        if (record.IsTelemetry)
                        {
                            SystemTelemetrySnapshot t = record.Telemetry;
                            long us = ElapsedMicroseconds(t.TimestampTicks);
                            telemetryTimeline.Add(us, t);
                        }
                        else
                        {
                            FrameSample f = record.Frame;
                            simulated |= f.Source == FrameSource.Simulated;
                            long us = ElapsedMicroseconds(f.TimestampTicks);
                            durations.Add(f.FrameTimeMs);
                            frameTimeline.Add(us, f);
                        }
                    }
                    if (_sensorQueue is not null)
                    {
                        while (_sensorQueue.TryRead(out HardwareRecord hardware))
                            sampleWriter.Append(hardware.Snapshot, hardware.Power);
                    }

                    if (done)
                        break;
                    lock (_completionGate)
                    {
                        if (!_complete)
                            Monitor.Wait(_completionGate, 25);
                    }
                }

                frameTimeline.Flush(frames, database);
                telemetryTimeline.Flush(sensors, database);
                sensorTimeline.Flush(extended, database);
                database?.Commit();
            }

            var (frameStatistics, reportFrames) = durations.Finish(!_suppressReport && report is not null, simulated);
            summary = new SessionSummary(Id, StartedUtc, _endUtc,
                Stopwatch.GetElapsedTime(_startTicks, _endTicks).TotalSeconds,
                frameStatistics, _energy, _droppedFrames,
                _droppedTelemetry, framesPath, sensorsPath, databasePath, summaryPath, _systemEnergy,
                SensorSamplesCsvPath: extendedPath, DroppedSensorSamples: _droppedSensorSamples,
                CpuPackageMeasuredJoules: _cpuPackageMeasuredJoules);
            if (reportFrames is not null)
            {
                try
                {
                    GameHardware hardware = _hardware.PrimaryGpuModel is not null ? _hardware : _completedHardware ?? _hardware;
                    GamePerformanceReport document = report!.Build(summary, reportFrames, _game, hardware);
                    summary = summary with { ReportPath = _reportStore!.Save(document) };
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    summary = summary with { ReportError = error.Message };
                }
            }
            using (FileStream summaryFile = File.Create(summaryPath + ".tmp"))
                JsonSerializer.Serialize(summaryFile, summary, OpenPerfJsonContext.Default.SessionSummary);
            File.Move(summaryPath + ".tmp", summaryPath);
        }
        catch (Exception error)
        {
            _ready.TrySetException(error);
            _result.TrySetException(error);
            // A failed initialization is also observed via Completion by the owner.
            _ = _ready.Task.Exception;
            return;
        }
        _result.TrySetResult(summary);
    }

    private long ElapsedMicroseconds(long timestamp) => Stopwatch.GetElapsedTime(_startTicks, timestamp).Ticks / 10;

    private readonly record struct Record(FrameSample Frame, SystemTelemetrySnapshot Telemetry, bool IsTelemetry);
    private readonly record struct HardwareRecord(ExtendedTelemetrySnapshot Snapshot, SystemPowerReadingEstimate Power);
}
