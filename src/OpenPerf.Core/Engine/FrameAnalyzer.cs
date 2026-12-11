using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

public static class FrameAnalyzer
{
    /// <summary>Consumes valid positive durations in milliseconds. Sorts the span in place.</summary>
    public static FrameStatistics Analyze(Span<float> durations)
    {
        if (durations.IsEmpty)
            return FrameStatistics.Empty;

        durations.Sort();
        double sum = 0;
        foreach (float duration in durations)
            sum += duration;

        return new(durations.Length, (float)(1000 * durations.Length / sum),
            SlowTailFps(durations, 100), SlowTailFps(durations, 1000),
            durations[(int)Math.Ceiling(durations.Length * 0.99) - 1]);
    }

    private static float SlowTailFps(ReadOnlySpan<float> sorted, int denominator)
    {
        int count = 1 + (sorted.Length - 1) / denominator;
        double sum = 0;
        foreach (float duration in sorted[^count..])
            sum += duration;
        return (float)(1000 * count / sum);
    }
}
