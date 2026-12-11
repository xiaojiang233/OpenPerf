namespace OpenPerf.Core.Engine;

/// <summary>Bounded single-producer, single-consumer queue. A full queue rejects the incoming item.</summary>
public sealed class RingBuffer<T> where T : unmanaged
{
    private readonly T[] _items;
    private readonly int _mask;
    private uint _write;
    private uint _read;

    public RingBuffer(int capacity)
    {
        if (capacity < 2 || (capacity & (capacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be a power of two.");

        _items = new T[capacity];
        _mask = capacity - 1;
    }

    public bool TryWrite(in T item)
    {
        uint write = _write;
        if (unchecked(write - Volatile.Read(ref _read)) == (uint)_items.Length)
            return false;

        _items[(int)(write & (uint)_mask)] = item;
        Volatile.Write(ref _write, unchecked(write + 1));
        return true;
    }

    public bool TryRead(out T item)
    {
        uint read = _read;
        if (read == Volatile.Read(ref _write))
        {
            item = default;
            return false;
        }

        item = _items[(int)(read & (uint)_mask)];
        Volatile.Write(ref _read, unchecked(read + 1));
        return true;
    }
}
