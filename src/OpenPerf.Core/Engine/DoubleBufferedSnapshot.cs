namespace OpenPerf.Core.Engine;

/// <summary>One publisher alternates between preallocated values. A short read lease pins the active slot.</summary>
public sealed class DoubleBufferedSnapshot<T>(T initialValue) where T : unmanaged
{
    private T _first = initialValue, _second = initialValue;
    private int _firstReaders, _secondReaders;
    private long _generation;

    public bool Publish(in T value)
    {
        long next = _generation + 1;
        if (Volatile.Read(ref Readers(next)) != 0)
            return false; // A slow reader can drop an update without blocking the producer.
        if ((next & 1) == 0) _first = value;
        else _second = value;
        Interlocked.Exchange(ref _generation, next);
        return true;
    }

    public ReadLease Acquire()
    {
        while (true)
        {
            long before = Volatile.Read(ref _generation);
            Interlocked.Increment(ref Readers(before));
            if (before == Volatile.Read(ref _generation))
                return new ReadLease(this, before);
            Interlocked.Decrement(ref Readers(before));
        }
    }

    public T Read()
    {
        using ReadLease lease = Acquire();
        return lease.Value;
    }

    private ref int Readers(long generation) => ref ((generation & 1) == 0 ? ref _firstReaders : ref _secondReaders);

    public readonly ref struct ReadLease(DoubleBufferedSnapshot<T> owner, long generation)
    {
        public ref readonly T Value => ref ((generation & 1) == 0 ? ref owner._first : ref owner._second);
        public void Dispose() => Interlocked.Decrement(ref owner.Readers(generation));
    }
}
