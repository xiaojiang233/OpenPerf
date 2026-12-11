using System.Runtime.InteropServices;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;

namespace OpenPerf.Core.Engine;

// Short recordings sort in memory. Long recordings spool positive float durations and select
// exact ranks by their ordered IEEE 754 bits, using four sequential passes over the spool.
internal sealed class RecordingFrameAnalysis(string directory) : IDisposable
{
    private readonly float[] _buffer = new float[16_384];
    private FileStream? _scratch;
    private int _buffered;
    private long _count;

    public void Add(float milliseconds)
    {
        if (_buffered == _buffer.Length)
        {
            _scratch ??= new FileStream(Path.Combine(directory, "frame-durations.tmp"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            Flush(_scratch);
        }
        _buffer[_buffered++] = milliseconds;
        _count++;
    }

    public (FrameStatistics Basic, ReportFrameStatistics? Report) Finish(bool includeReport, bool simulated)
    {
        if (_scratch is not { } scratch)
        {
            Span<float> durations = _buffer.AsSpan(0, _buffered);
            FrameStatistics basic = FrameAnalyzer.Analyze(durations);
            return (basic, includeReport ? GameReportEngine.FrameDetails(basic, durations, simulated) : null);
        }

        Flush(scratch);
        long onePercent = 1 + (_count - 1) / 100;
        long pointOnePercent = 1 + (_count - 1) / 1000;
        Span<long> ranks = [_count - onePercent, _count - pointOnePercent, (long)Math.Ceiling(_count * .99) - 1,
            (long)Math.Ceiling(_count * .95) - 1, (_count - 1) / 2, _count / 2];
        if (!includeReport)
            ranks = ranks[..3];
        Span<uint> cutoffs = stackalloc uint[ranks.Length];
        SelectRanks(scratch, ranks, cutoffs);

        float onePercentCutoff = BitConverter.UInt32BitsToSingle(cutoffs[0]);
        float pointOnePercentCutoff = BitConverter.UInt32BitsToSingle(cutoffs[1]);
        long onePercentTies = onePercent, pointOnePercentTies = pointOnePercent, stutters = 0;
        double sum = 0, onePercentSum = 0, pointOnePercentSum = 0;
        Span<double> bands = stackalloc double[5];
        bands.Clear();
        double median = includeReport ? (BitConverter.UInt32BitsToSingle(cutoffs[4]) +
            (double)BitConverter.UInt32BitsToSingle(cutoffs[5])) / 2 : double.NaN;
        float fastest = float.PositiveInfinity, slowest = 0;

        scratch.Position = 0;
        int read;
        while ((read = Read(scratch)) != 0)
        {
            foreach (float milliseconds in _buffer.AsSpan(0, read))
            {
                sum += milliseconds;
                if (milliseconds > onePercentCutoff)
                {
                    onePercentSum += milliseconds;
                    onePercentTies--;
                }
                if (milliseconds > pointOnePercentCutoff)
                {
                    pointOnePercentSum += milliseconds;
                    pointOnePercentTies--;
                }
                if (includeReport)
                {
                    fastest = Math.Min(fastest, milliseconds);
                    slowest = Math.Max(slowest, milliseconds);
                    bands[GameReportEngine.FpsBandIndex(milliseconds)] += milliseconds;
                    if (GameReportEngine.IsStutter(milliseconds, median)) stutters++;
                }
            }
        }

        onePercentSum += onePercentTies * (double)onePercentCutoff;
        pointOnePercentSum += pointOnePercentTies * (double)pointOnePercentCutoff;
        FrameStatistics statistics = new(_count, (float)(1000d * _count / sum), (float)(1000d * onePercent / onePercentSum),
            (float)(1000d * pointOnePercent / pointOnePercentSum), BitConverter.UInt32BitsToSingle(cutoffs[2]));
        return (statistics, includeReport ? GameReportEngine.CreateFrameDetails(statistics, fastest, slowest,
            BitConverter.UInt32BitsToSingle(cutoffs[3]), median, stutters, bands, sum, simulated) : null);
    }

    private void SelectRanks(FileStream scratch, Span<long> ranks, Span<uint> prefixes)
    {
        const int Buckets = 256;
        Span<long> counts = stackalloc long[ranks.Length * Buckets];
        prefixes.Clear();
        uint mask = 0;
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            counts.Clear();
            scratch.Position = 0;
            int read;
            while ((read = Read(scratch)) != 0)
            {
                foreach (uint bits in MemoryMarshal.Cast<float, uint>(_buffer.AsSpan(0, read)))
                {
                    int digit = (byte)(bits >> shift);
                    for (int rank = 0; rank < ranks.Length; rank++)
                    {
                        if ((bits & mask) == prefixes[rank])
                            counts[rank * Buckets + digit]++;
                    }
                }
            }

            // Keep each rank relative to the selected prefix for the next pass.
            for (int rank = 0; rank < ranks.Length; rank++)
            {
                ReadOnlySpan<long> histogram = counts.Slice(rank * Buckets, Buckets);
                int digit = 0;
                while (ranks[rank] >= histogram[digit])
                    ranks[rank] -= histogram[digit++];
                prefixes[rank] |= (uint)digit << shift;
            }
            mask |= 0xFFu << shift;
        }
    }

    private void Flush(FileStream scratch)
    {
        scratch.Write(MemoryMarshal.AsBytes(_buffer.AsSpan(0, _buffered)));
        _buffered = 0;
    }

    private int Read(FileStream scratch)
    {
        Span<byte> bytes = MemoryMarshal.AsBytes(_buffer.AsSpan());
        return scratch.ReadAtLeast(bytes, bytes.Length, false) / sizeof(float);
    }

    public void Dispose() => _scratch?.Dispose();
}
