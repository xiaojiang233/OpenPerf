using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

/// <summary>Reads CPU package rails exposed through the Windows Energy Metering Interface.</summary>
public sealed class WindowsEmiPowerProvider : IDisposable
{
    private static readonly Guid EnergyMeter = new("45BD8344-7ED6-49CF-A440-C276C933B053");
    private const uint GetVersion = 0x224000, GetMetadataSize = 0x224004;
    private const uint GetMetadata = 0x224008, GetMeasurement = 0x22400C;
    private const double JoulesPerPicowattHour = 3.6e-9;
    private readonly Meter[] _meters;
    private double _joules;

    public WindowsEmiPowerProvider()
    {
        var meters = new List<Meter>();
        var railNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in WindowsDeviceIo.InterfacePaths(EnergyMeter))
        {
            nint handle = WindowsDeviceIo.Open(path, 0x80000000);
            if (handle == -1)
                continue;
            Meter? meter = ReadMetadata(handle, railNames);
            if (meter is null) WindowsDeviceIo.CloseHandle(handle);
            else meters.Add(meter);
        }
        _meters = meters.ToArray();
    }

    public (float Watts, double AccumulatedJoules) Read()
    {
        if (_meters.Length == 0)
            return (float.NaN, double.NaN);

        double watts = 0, energy = 0;
        bool complete = true;
        foreach (Meter meter in _meters)
        {
            if (!WindowsDeviceIo.Query(meter.Handle, GetMeasurement, [], meter.Buffer, out uint read) ||
                read < meter.Buffer.Length)
            {
                meter.Seen = false;
                complete = false;
                continue;
            }

            foreach (Rail rail in meter.Rails)
            {
                Span<byte> sample = meter.Buffer.AsSpan(rail.Index * 16, 16);
                ulong absoluteEnergy = BinaryPrimitives.ReadUInt64LittleEndian(sample);
                ulong absoluteTime = BinaryPrimitives.ReadUInt64LittleEndian(sample[8..]);
                if (!meter.Seen || absoluteTime <= rail.Time || absoluteEnergy < rail.Energy)
                    complete = false;
                else
                {
                    double joules = (absoluteEnergy - rail.Energy) * JoulesPerPicowattHour;
                    watts += joules / ((absoluteTime - rail.Time) * 1e-7);
                    energy += joules;
                }
                rail.Time = absoluteTime;
                rail.Energy = absoluteEnergy;
            }
            meter.Seen = true;
        }

        if (!complete)
            return (float.NaN, double.NaN);
        _joules += energy;
        return ((float)watts, _joules);
    }

    private static Meter? ReadMetadata(nint handle, HashSet<string> railNames)
    {
        Span<byte> version = stackalloc byte[2];
        Span<byte> size = stackalloc byte[4];
        if (!WindowsDeviceIo.Query(handle, GetVersion, [], version, out uint got) || got != 2 ||
            !WindowsDeviceIo.Query(handle, GetMetadataSize, [], size, out got) || got != 4)
            return null;

        int length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length < 68 || length > 65_536)
            return null;
        var metadata = new byte[length];
        if (!WindowsDeviceIo.Query(handle, GetMetadata, [], metadata, out got) || got < 68)
            return null;

        int versionNumber = BinaryPrimitives.ReadUInt16LittleEndian(version);
        if (versionNumber is not (1 or 2))
            return null;
        int count = versionNumber == 1 ? 1 : BinaryPrimitives.ReadUInt16LittleEndian(metadata.AsSpan(66));
        int offset = 68;
        var selected = new List<Rail>();
        for (int i = 0; i < count; i++)
        {
            int unit = versionNumber == 1 ? BinaryPrimitives.ReadInt32LittleEndian(metadata)
                : offset + 6 <= got ? BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(offset)) : -1;
            int sizeOffset = versionNumber == 1 ? 70 : offset + 4;
            if (sizeOffset + 2 > got)
                return null;
            int nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(metadata.AsSpan(sizeOffset));
            offset = sizeOffset + 2;
            if (nameBytes < 2 || (nameBytes & 1) != 0 || nameBytes > got - offset)
                return null;
            ReadOnlySpan<char> name = MemoryMarshal.Cast<byte, char>(metadata.AsSpan(offset, nameBytes)).TrimEnd('\0');
            offset += nameBytes;
            if (unit == 0 && name.StartsWith("RAPL_Package", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase) && railNames.Add(name.ToString()))
                selected.Add(new Rail(i));
        }

        return selected.Count > 0 ? new Meter(handle, count, selected.ToArray()) : null;
    }

    public void Dispose()
    {
        foreach (Meter meter in _meters)
            WindowsDeviceIo.CloseHandle(meter.Handle);
    }

    private sealed class Rail(int index)
    {
        public readonly int Index = index;
        public ulong Energy, Time;
    }

    private sealed class Meter(nint handle, int totalChannels, Rail[] rails)
    {
        public readonly nint Handle = handle;
        public readonly byte[] Buffer = new byte[totalChannels * 16];
        public readonly Rail[] Rails = rails;
        public bool Seen;
    }
}
