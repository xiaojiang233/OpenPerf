namespace OpenPerf.Core.Engine;

/// <summary>Single-writer sequence lock. Readers retry copies that overlap publication.</summary>
public sealed class AtomicSnapshot<T>(T initialValue) where T : unmanaged
{
    private long _sequence;
    private T _value = initialValue;

    public void Publish(in T value)
    {
        Interlocked.Increment(ref _sequence);
        _value = value;
        Interlocked.Increment(ref _sequence);
    }

    public T Read()
    {
        while (true)
        {
            long before = Volatile.Read(ref _sequence);
            if ((before & 1) == 0)
            {
                T value = _value;
                Thread.MemoryBarrier();
                if (before == Volatile.Read(ref _sequence))
                    return value;
            }

            Thread.SpinWait(4);
        }
    }
}
