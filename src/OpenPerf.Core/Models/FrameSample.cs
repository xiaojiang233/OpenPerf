namespace OpenPerf.Core.Models;

public enum FrameSource { Unavailable, PresentMon, Simulated }

public readonly record struct FrameSample(long TimestampTicks, uint ProcessId, float FrameTimeMs, FrameSource Source)
{
    public bool IsValid => float.IsFinite(FrameTimeMs) && FrameTimeMs > 0;
}
