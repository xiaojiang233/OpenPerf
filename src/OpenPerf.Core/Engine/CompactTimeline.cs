using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

/// <summary>
/// Bounded streaming Min-Max envelope buffer for frame timelines.
/// Keeps exact raw frames up to <see cref="MaxPoints"/>, then folds older/incoming windows so persisted SQLite/CSV size stays tiny while preserving stutter spikes and FPS peaks.
/// </summary>
internal sealed class CompactFrameTimeline
{
    public const int MaxPoints = 4000;

    private readonly List<Entry> _points = new(512);
    private int _blockSize = 1;
    private int _pendingCount;
    private Entry _pendingMin;
    private Entry _pendingMax;

    public void Add(long us, in FrameSample frame)
    {
        var entry = new Entry(us, frame.ProcessId, frame.FrameTimeMs, frame.Source);
        if (_blockSize == 1)
        {
            _points.Add(entry);
            if (_points.Count >= MaxPoints)
                Fold();
            return;
        }

        if (_pendingCount == 0)
        {
            _pendingMin = entry;
            _pendingMax = entry;
            _pendingCount = 1;
        }
        else
        {
            if (entry.FrameTimeMs < _pendingMin.FrameTimeMs)
                _pendingMin = entry;
            if (entry.FrameTimeMs > _pendingMax.FrameTimeMs)
                _pendingMax = entry;
            _pendingCount++;
        }

        if (_pendingCount >= _blockSize)
        {
            EmitPendingPair();
            _pendingCount = 0;
            if (_points.Count >= MaxPoints)
                Fold();
        }
    }

    public void Flush(StreamWriter? csv, RecordingDatabase? database)
    {
        if (_pendingCount > 0)
        {
            EmitPendingPair();
            _pendingCount = 0;
        }

        _points.Sort(static (a, b) => a.Us.CompareTo(b.Us));
        for (int i = 0; i < _points.Count; i++)
        {
            Entry item = _points[i];
            csv?.WriteLine(FormattableString.Invariant($"{item.Us},{item.ProcessId},{item.FrameTimeMs:R},{(int)item.Source}"));
            database?.Append(item.Us, new FrameSample(0, item.ProcessId, item.FrameTimeMs, item.Source));
        }
    }

    private void EmitPendingPair()
    {
        if (_pendingMin.Us == _pendingMax.Us && _pendingMin.FrameTimeMs == _pendingMax.FrameTimeMs)
        {
            _points.Add(_pendingMin);
        }
        else if (_pendingMin.Us <= _pendingMax.Us)
        {
            _points.Add(_pendingMin);
            _points.Add(_pendingMax);
        }
        else
        {
            _points.Add(_pendingMax);
            _points.Add(_pendingMin);
        }
    }

    private void Fold()
    {
        int write = 0;
        int count = _points.Count;
        for (int i = 0; i < count; i += 4)
        {
            int end = Math.Min(i + 4, count);
            Entry min = _points[i];
            Entry max = _points[i];
            for (int j = i + 1; j < end; j++)
            {
                Entry cur = _points[j];
                if (cur.FrameTimeMs < min.FrameTimeMs)
                    min = cur;
                if (cur.FrameTimeMs > max.FrameTimeMs)
                    max = cur;
            }

            if (min.Us == max.Us && min.FrameTimeMs == max.FrameTimeMs)
            {
                _points[write++] = min;
            }
            else if (min.Us <= max.Us)
            {
                _points[write++] = min;
                _points[write++] = max;
            }
            else
            {
                _points[write++] = max;
                _points[write++] = min;
            }
        }

        _points.RemoveRange(write, count - write);
        _blockSize = _blockSize == 1 ? 4 : _blockSize * 2;
    }

    private readonly record struct Entry(long Us, uint ProcessId, float FrameTimeMs, FrameSource Source);
}

/// <summary>Bounded streaming timeline buffer for periodic system telemetry rows.</summary>
internal sealed class CompactTelemetryTimeline
{
    public const int MaxPoints = 1500;

    private readonly List<Entry> _points = new(256);
    private int _stride = 1;
    private int _skipCounter;

    public void Add(long us, in SystemTelemetrySnapshot telemetry)
    {
        if (_stride > 1)
        {
            _skipCounter++;
            if (_skipCounter < _stride)
                return;
            _skipCounter = 0;
        }

        _points.Add(new Entry(us, telemetry));
        if (_points.Count >= MaxPoints)
        {
            int write = 0;
            for (int i = 0; i < _points.Count; i += 2)
                _points[write++] = _points[i];
            _points.RemoveRange(write, _points.Count - write);
            _stride *= 2;
        }
    }

    public void Flush(StreamWriter? csv, RecordingDatabase? database)
    {
        for (int i = 0; i < _points.Count; i++)
        {
            long us = _points[i].Us;
            SystemTelemetrySnapshot t = _points[i].Telemetry;
            csv?.WriteLine(FormattableString.Invariant(
                $"{us},{(uint)t.Capabilities},{t.CpuPackageWatts:R},{t.GpuWatts:R},{t.BatteryNetWatts:R},{t.BatteryPercent:R},{t.GpuTemperatureC:R},{t.GpuClockMhz:R},{t.CpuUtilizationPercent:R},{(int)t.GpuPowerKind}"));
            database?.Append(us, t);
        }
    }

    private readonly record struct Entry(long Us, SystemTelemetrySnapshot Telemetry);
}

/// <summary>Bounded multi-series sensor buffer keeping exact small sessions and sub-1MB long sessions.</summary>
internal sealed class CompactSensorTimeline
{
    public const int MaxTotalRows = 3500;
    private const int MinPriorityPoints = 350;

    private readonly Dictionary<string, SeriesBuffer> _series = new(StringComparer.Ordinal);
    private int _totalRows;

    public void Add(long ns, string sensorId, double value)
    {
        if (!_series.TryGetValue(sensorId, out SeriesBuffer? buffer))
        {
            buffer = new SeriesBuffer(IsStaticMetadataSensor(sensorId), IsPriorityPowerSensor(sensorId));
            _series[sensorId] = buffer;
        }

        if (buffer.IsStatic && buffer.Count > 0 && buffer.LastValue.Equals(value))
            return;

        if (buffer.AddSample(ns, value))
            _totalRows++;

        if (_totalRows > MaxTotalRows)
            CompactLargestSeries();
    }

    public void Flush(StreamWriter? csv, RecordingDatabase? database)
    {
        var all = new List<(long Ns, string SensorId, double Value)>(_totalRows);
        foreach ((string sensorId, SeriesBuffer buffer) in _series)
            buffer.CopyTo(sensorId, all);

        all.Sort(static (a, b) =>
        {
            int cmp = a.Ns.CompareTo(b.Ns);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.SensorId, b.SensorId);
        });

        for (int i = 0; i < all.Count; i++)
        {
            (long ns, string sensorId, double value) = all[i];
            csv?.WriteLine(FormattableString.Invariant($"{ns},{sensorId},{value:R}"));
            database?.AppendSensor(ns, sensorId, value);
        }
    }

    private void CompactLargestSeries()
    {
        SeriesBuffer? candidate = null;
        int bestScore = 0;
        foreach (SeriesBuffer buffer in _series.Values)
        {
            int count = buffer.Count;
            if (count < 4)
                continue;

            int score = buffer.IsPriority && count <= MinPriorityPoints ? count / 4 : count;
            if (score > bestScore)
            {
                bestScore = score;
                candidate = buffer;
            }
        }

        if (candidate is not null)
            _totalRows -= candidate.FoldHalf();
    }

    private static bool IsPriorityPowerSensor(string sensorId) =>
        sensorId is "system.estimated_wall_watts" or "system.input_watts" or "cpu.package_watts" or "gpu.0.tbp_watts" or "gpu.0.watts";

    private static bool IsStaticMetadataSensor(string sensorId) =>
        sensorId.EndsWith(".vendor", StringComparison.Ordinal) ||
        sensorId.EndsWith(".power_kind", StringComparison.Ordinal) ||
        sensorId.EndsWith(".luid_low", StringComparison.Ordinal) ||
        sensorId.EndsWith(".luid_high", StringComparison.Ordinal) ||
        sensorId.EndsWith(".temperature_source", StringComparison.Ordinal) ||
        sensorId.EndsWith(".role", StringComparison.Ordinal) ||
        sensorId.EndsWith(".power_source_mode", StringComparison.Ordinal) ||
        sensorId.EndsWith(".memory_total_bytes", StringComparison.Ordinal) ||
        sensorId.EndsWith(".physical_total_bytes", StringComparison.Ordinal) ||
        sensorId.EndsWith(".commit_limit_bytes", StringComparison.Ordinal);

    private sealed class SeriesBuffer(bool isStatic, bool isPriority)
    {
        private readonly List<(long Ns, double Value)> _points = new(32);
        private int _stride = 1;
        private int _skipCounter;

        public bool IsStatic { get; } = isStatic;
        public bool IsPriority { get; } = isPriority;
        public int Count => _points.Count;
        public double LastValue => _points[^1].Value;

        public bool AddSample(long ns, double value)
        {
            if (_stride > 1)
            {
                _skipCounter++;
                if (_skipCounter < _stride)
                    return false;
                _skipCounter = 0;
            }

            _points.Add((ns, value));
            return true;
        }

        public int FoldHalf()
        {
            int before = _points.Count;
            if (before < 4)
                return 0;

            int write = 0;
            for (int i = 0; i < before; i += 2)
                _points[write++] = _points[i];
            _points.RemoveRange(write, before - write);
            _stride *= 2;
            return before - write;
        }

        public void CopyTo(string sensorId, List<(long Ns, string SensorId, double Value)> dest)
        {
            for (int i = 0; i < _points.Count; i++)
                dest.Add((_points[i].Ns, sensorId, _points[i].Value));
        }
    }
}
