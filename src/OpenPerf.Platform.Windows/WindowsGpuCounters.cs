using System.Globalization;
using System.Runtime.InteropServices;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

// Direct DXGI/D3DKMT inventory and PDH telemetry. All native handles and reusable buffers have one sensor-thread owner.
internal sealed unsafe partial class WindowsGpuCounters : IDisposable
{
    private static readonly Guid FactoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private readonly WindowsPdhQuery _query = new();
    private readonly byte[] _buffer = new byte[256 * 1024];
    private readonly GpuTelemetry[] _inventory = new GpuTelemetry[4];
    private readonly string?[] _names = new string?[4];
    private readonly float[] _render = new float[4 * 64];
    private readonly float[] _encode = new float[4 * 64];
    private readonly float[] _decode = new float[4 * 64];
    private readonly float[] _video = new float[4 * 64];
    private readonly float[] _processScores = new float[4];
    private readonly WindowsPdhQuery.CounterVisitor _engineVisitor, _memoryVisitor;
    private readonly nint _engine, _memory;
    private uint _pid;

    public WindowsGpuCounters()
    {
        Count = Discover();
        _engine = _query.Add(@"\GPU Engine(*)\Utilization Percentage");
        _memory = _query.Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        _engineVisitor = OnEngine;
        _memoryVisitor = OnMemory;
    }

    public int Count { get; }
    public int Primary { get; private set; } = -1;
    public ReadOnlySpan<GpuTelemetry> Adapters => _inventory.AsSpan(0, Count);
    public string? NameFor(ulong luid)
    {
        for (int i = 0; i < Count; i++)
            if (_inventory[i].AdapterLuid == luid) return _names[i];
        return null;
    }

    public void Read(uint gamePid)
    {
        Array.Fill(_render, float.NaN);
        Array.Fill(_encode, float.NaN);
        Array.Fill(_decode, float.NaN);
        Array.Fill(_video, float.NaN);
        Array.Clear(_processScores);
        for (int i = 0; i < Count; i++)
            _inventory[i].MemoryUsedBytes = double.NaN;

        _pid = gamePid;
        if (_query.Sample())
        {
            WindowsPdhQuery.Visit(_engine, _buffer, _engineVisitor);
            WindowsPdhQuery.Visit(_memory, _buffer, _memoryVisitor);
        }

        Primary = -1;
        float best = 0;
        for (int i = 0; i < Count; i++)
        {
            ref GpuTelemetry gpu = ref _inventory[i];
            gpu.Render3DPercent = gpu.LoadPercent = Peak(_render.AsSpan(i * 64, 64));
            gpu.EncodePercent = Peak(_encode.AsSpan(i * 64, 64));
            gpu.DecodePercent = Peak(_decode.AsSpan(i * 64, 64));
            gpu.VideoEnginePercent = Max(gpu.EncodePercent, Max(gpu.DecodePercent, Peak(_video.AsSpan(i * 64, 64))));
            if (_processScores[i] > best)
            {
                best = _processScores[i];
                Primary = i;
            }
        }
    }

    private void OnEngine(ReadOnlySpan<char> instance, double value)
    {
        int slot = FindAdapter(instance);
        int type = instance.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
        int engine = instance.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
        if (slot < 0 || type < 0 || engine < 0 || type <= engine + 5 ||
            !uint.TryParse(instance[(engine + 5)..type], NumberStyles.None, CultureInfo.InvariantCulture, out uint node) || node >= 64)
            return;

        ReadOnlySpan<char> name = instance[(type + 9)..];
        float[]? bucket = name.Equals("3D", StringComparison.OrdinalIgnoreCase) ? _render
            : name.Equals("VideoEncode", StringComparison.OrdinalIgnoreCase) ? _encode
            : name.Equals("VideoDecode", StringComparison.OrdinalIgnoreCase) ? _decode
            : name.Equals("VideoProcessing", StringComparison.OrdinalIgnoreCase) ? _video : null;
        if (bucket is not null)
        {
            ref float accumulated = ref bucket[slot * 64 + (int)node];
            accumulated = (float.IsFinite(accumulated) ? accumulated : 0) + (float)value;
        }

        int pidEnd = instance[4..].IndexOf('_') + 4;
        if (_pid != 0 && pidEnd > 4 && instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(instance[4..pidEnd], NumberStyles.None, CultureInfo.InvariantCulture, out uint pid) && pid == _pid)
            _processScores[slot] += (float)value;
    }

    private void OnMemory(ReadOnlySpan<char> instance, double value)
    {
        int i = FindAdapter(instance);
        if (i >= 0)
        {
            ref double total = ref _inventory[i].MemoryUsedBytes;
            total = double.IsFinite(total) ? total + value : value;
        }
    }

    private int FindAdapter(ReadOnlySpan<char> name)
    {
        const string Prefix = "luid_0x";
        int start = name.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return -1;
        name = name[(start + Prefix.Length)..];
        int sep = name.IndexOf("_0x", StringComparison.OrdinalIgnoreCase);
        if (sep < 0 || !uint.TryParse(name[..sep], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint high))
            return -1;
        name = name[(sep + 3)..];
        int end = name.IndexOf('_');
        if (!uint.TryParse(end < 0 ? name : name[..end], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint low))
            return -1;
        ulong luid = ((ulong)high << 32) | low;
        for (int i = 0; i < Count; i++)
            if (_inventory[i].AdapterLuid == luid) return i;
        return -1;
    }

    private static float Peak(ReadOnlySpan<float> values)
    {
        float result = float.NaN;
        foreach (float value in values)
            result = Max(result, value);
        return Math.Min(100, result);
    }
    private static float Max(float a, float b) => float.IsNaN(a) ? b : float.IsNaN(b) ? a : Math.Max(a, b);

    private int Discover()
    {
        if (CreateDXGIFactory1(in FactoryId, out nint factory) < 0 || factory == 0)
            return 0;
        int found = 0;
        try
        {
            for (uint i = 0; found < _inventory.Length; i++)
            {
                nint adapter;
                if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, i, &adapter) < 0)
                    break;
                try
                {
                    DxgiDescription info;
                    if (((delegate* unmanaged[Stdcall]<nint, DxgiDescription*, int>)Slot(adapter, 10))(adapter, &info) < 0 ||
                        (info.Flags & 2) != 0)
                        continue;
                    ulong luid = ((ulong)(uint)info.LuidHigh << 32) | info.LuidLow;
                    GpuTelemetry data = GpuTelemetry.Unavailable;
                    data.AdapterLuid = luid;
                    data.MemoryTotalBytes = info.DedicatedVideoMemory;
                    data.Vendor = info.VendorId switch
                    {
                        0x1002 => GpuVendor.Amd, 0x10DE => GpuVendor.Nvidia, 0x8086 => GpuVendor.Intel, _ => GpuVendor.Unknown
                    };
                    data.IsIntegrated = info.DedicatedVideoMemory == 0;
                    if (ReadKmtIdentity(ref data, info.LuidLow, info.LuidHigh))
                    {
                        _names[found] = new ReadOnlySpan<char>(info.Name, 128).TrimEnd('\0').ToString();
                        _inventory[found++] = data;
                    }
                }
                finally { Release(adapter); }
            }
        }
        finally { Release(factory); }
        return found;
    }

    private static bool ReadKmtIdentity(ref GpuTelemetry value, uint low, int high)
    {
        OpenAdapter adapter = new() { Low = low, High = high };
        if (D3DKMTOpenAdapterFromLuid(ref adapter) != 0)
            return true;

        try
        {
            uint flags = 0;
            QueryAdapter query = new() { Adapter = adapter.Handle, Type = 15, Data = &flags, Bytes = sizeof(uint) };
            if (D3DKMTQueryAdapterInfo(in query) == 0)
            {
                if ((flags & 1) == 0 || (flags & (4u | 64u)) != 0)
                    return false;
                if ((flags & 32) != 0) value.IsIntegrated = true;
            }

            PciAddress pci = default;
            query.Type = 6;
            query.Data = &pci;
            query.Bytes = (uint)sizeof(PciAddress);
            if (D3DKMTQueryAdapterInfo(in query) == 0)
                value.PciLocation = 1u + (pci.Bus << 8) + (pci.Device << 3) + pci.Function;
            return true;
        }
        finally { D3DKMTCloseAdapter(in adapter.Handle); }
    }

    public void Dispose() => _query.Dispose();

    // These DXGI calls borrow only stack pointers; factory/adapter COM references release during discovery.
    private static nint Slot(nint source, int slot) => (*(nint**)source)[slot];
    private static void Release(nint source) => ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(source, 2))(source);

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiDescription
    {
        public fixed char Name[128];
        public uint VendorId, DeviceId, Subsystem, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapter { public uint Low; public int High; public uint Handle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapter { public uint Adapter, Type; public void* Data; public uint Bytes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PciAddress { public uint Bus, Device, Function; }

    [LibraryImport("dxgi.dll")] private static partial int CreateDXGIFactory1(in Guid id, out nint factory);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTOpenAdapterFromLuid(ref OpenAdapter data);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTQueryAdapterInfo(in QueryAdapter data);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTCloseAdapter(in uint handle);
}
