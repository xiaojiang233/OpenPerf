using System.Diagnostics;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

/// <summary>Deterministic variable frame pacing, using the same clock as real collection.</summary>
public sealed class SimulatedFrameCollector : IFrameCollector
{
    private long _next = Stopwatch.GetTimestamp();
    private uint _frameNumber;

    public FrameSource Source => FrameSource.Simulated;

    public int Collect(Span<FrameSample> destination)
    {
        long now = Stopwatch.GetTimestamp();
        // Do not replay unbounded history after standby.
        if (now - _next > Stopwatch.Frequency)
            _next = now;

        int count = 0;
        while (_next <= now && count < destination.Length)
        {
            uint n = _frameNumber++;
            float milliseconds = n % 127 == 126 ? 35 : 14 + n % 7;
            destination[count++] = new(_next, 0, milliseconds, Source);
            _next += (long)(Stopwatch.Frequency * (milliseconds / 1000d));
        }

        return count;
    }

    public void Dispose() { }
}
