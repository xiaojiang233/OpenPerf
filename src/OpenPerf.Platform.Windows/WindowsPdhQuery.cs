using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

internal sealed unsafe partial class WindowsPdhQuery : IDisposable
{
    private readonly nint _query;

    public WindowsPdhQuery()
    {
        if (Native.PdhOpenQueryW(0, 0, out _query) != 0)
            _query = 0;
    }

    public nint Add(string counter) =>
        _query != 0 && Native.PdhAddEnglishCounterW(_query, counter, 0, out nint handle) == 0 ? handle : 0;

    public bool Sample() => _query != 0 && Native.PdhCollectQueryData(_query) == 0;

    public static double Value(nint counter, bool noCap = false) =>
        counter != 0 && Native.PdhGetFormattedCounterValue(counter, noCap ? 0x8200u : 0x200u, 0, out PdhValue value) == 0 &&
        value.Status <= 1 && double.IsFinite(value.Number) ? value.Number : double.NaN;

    internal delegate void CounterVisitor(ReadOnlySpan<char> instance, double value);

    public static void Visit(nint counter, Span<byte> buffer, CounterVisitor visitor)
    {
        if (counter == 0)
            return;
        uint size = (uint)buffer.Length;
        // Names are borrowed from the caller's pinned PDH output until the visitor returns.
        fixed (byte* pointer = buffer)
        {
            if (Native.PdhGetFormattedCounterArrayW(counter, 0x8200, ref size, out uint count, pointer) != 0)
                return;
            foreach (ref readonly PdhItem item in new ReadOnlySpan<PdhItem>(pointer, checked((int)count)))
            {
                if (item.Value.Status <= 1 && double.IsFinite(item.Value.Number) && item.Value.Number >= 0)
                    visitor(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(item.Name), item.Value.Number);
            }
        }
    }

    public void Dispose()
    {
        if (_query != 0)
            Native.PdhCloseQuery(_query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhValue { public uint Status; public double Number; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PdhItem { public char* Name; public PdhValue Value; }

    // Counter handles are borrowed from the sensor-thread query and expire with it.
    private static partial class Native
    {
        [LibraryImport("pdh.dll")] public static partial uint PdhOpenQueryW(nint source, nuint tag, out nint query);
        [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint PdhAddEnglishCounterW(nint query, string name, nuint tag, out nint counter);
        [LibraryImport("pdh.dll")] public static partial uint PdhCollectQueryData(nint query);
        [LibraryImport("pdh.dll")]
        public static partial uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out PdhValue value);
        [LibraryImport("pdh.dll")]
        public static partial uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint items, void* output);
        [LibraryImport("pdh.dll")] public static partial uint PdhCloseQuery(nint query);
    }
}
