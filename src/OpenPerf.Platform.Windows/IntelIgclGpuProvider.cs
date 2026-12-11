using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

internal sealed unsafe partial class IntelIgclGpuProvider : IGpuSensorProvider
{
    private const string Library = "ControlLib.dll";
    private nint _api;
    private readonly Adapter[] _adapters = new Adapter[4];
    private int _count;

    public IntelIgclGpuProvider()
    {
        if (!Environment.Is64BitProcess)
            return;
        try
        {
            InitArgs args = new() { Size = (uint)sizeof(InitArgs), AppVersion = 1u << 16, Flags = 1 };
            if (ctlInit(&args, out _api) != 0)
                return;

            Span<nint> devices = stackalloc nint[32];
            int count = Enumerate(_api, ctlEnumerateDevices, devices);
            for (int i = 0; i < count && _count < _adapters.Length; i++)
            {
                ulong luid = 0;
                DeviceProperties props = new() { Size = (uint)sizeof(DeviceProperties), DeviceId = &luid, IdSize = 8 };
                if (ctlGetDeviceProperties(devices[i], &props) != 0 || props.Type != 1)
                    continue;
                _adapters[_count++] = Discover(devices[i], luid, (props.Properties & 1) != 0);
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _count = 0;
        }
    }

    private static Adapter Discover(nint device, ulong luid, bool integrated)
    {
        var adapter = new Adapter { Data = GpuTelemetry.Unavailable };
        adapter.Data.Vendor = GpuVendor.Intel;
        adapter.Data.AdapterLuid = luid;
        adapter.Data.IsIntegrated = integrated;
        Span<nint> handles = stackalloc nint[64];

        int count = Enumerate(device, ctlEnumFrequencyDomains, handles);
        for (int i = 0; i < count; i++)
        {
            FrequencyProperties properties = new() { Size = (uint)sizeof(FrequencyProperties) };
            if (ctlFrequencyGetProperties(handles[i], &properties) != 0) continue;
            if (properties.Type == 0) adapter.CoreClock = handles[i];
            if (properties.Type == 1) adapter.MemoryClock = handles[i];
        }

        count = Enumerate(device, ctlEnumTemperatureSensors, handles);
        for (int i = 0; i < count; i++)
        {
            TemperatureProperties properties = new() { Size = (uint)sizeof(TemperatureProperties) };
            if (ctlTemperatureGetProperties(handles[i], &properties) == 0)
            {
                if (properties.Type == 1) adapter.Temperature = handles[i];
                if (properties.Type == 0) adapter.Hotspot = handles[i];
            }
        }

        count = Enumerate(device, ctlEnumMemoryModules, handles);
        if (count > 0) adapter.Memory = handles[..count].ToArray();
        count = Enumerate(device, ctlEnumFans, handles);
        if (count > 0) adapter.Fan = handles[0];
        count = Enumerate(device, ctlEnumPowerDomains, handles);
        if (count > 0) adapter.Power = handles[0];
        count = Enumerate(device, ctlEnumEngineGroups, handles);
        for (int i = 0; i < count; i++)
        {
            MetricProperties properties = new() { Size = (uint)sizeof(MetricProperties) };
            if (ctlEngineGetProperties(handles[i], &properties) == 0 && properties.Type == 1)
                adapter.Render = handles[i];
        }
        return adapter;
    }

    private delegate int EnumHandles(nint owner, uint* count, nint* handles);

    private static int Enumerate(nint owner, EnumHandles enumerate, Span<nint> handles)
    {
        uint count = 0;
        if (enumerate(owner, &count, null) != 0 || count == 0 || count > handles.Length)
            return 0;
        fixed (nint* pointer = handles)
            return enumerate(owner, &count, pointer) == 0 ? (int)count : 0;
    }

    public GpuVendor Vendor => _count != 0 ? GpuVendor.Intel : GpuVendor.Unknown;
    public GpuReading Read(bool includePower) => GpuReading.Unavailable;

    public int ReadAdapters(Span<GpuTelemetry> destination, SensorSubscriptionMask due, uint gameProcessId, out int primary)
    {
        int count = Math.Min(_count, destination.Length);
        primary = count > 0 ? 0 : -1;
        for (int i = 0; i < count; i++)
        {
            ref Adapter adapter = ref _adapters[i];
            ref GpuTelemetry gpu = ref adapter.Data;
            if ((due & SensorSubscriptionMask.GpuLoad) != 0)
            {
                gpu.CoreClockMhz = Frequency(adapter.CoreClock);
                gpu.MemoryClockMhz = Frequency(adapter.MemoryClock);
                gpu.LoadPercent = (float)ReadRate(adapter.Render, ref adapter.RenderBaseline, power: false) * 100;
                gpu.MemoryUsedBytes = gpu.MemoryTotalBytes = double.NaN;
                if (adapter.Memory is { } memory)
                {
                    ulong used = 0, total = 0;
                    bool valid = true;
                    foreach (nint module in memory)
                    {
                        MemoryState state = new() { Size = (uint)sizeof(MemoryState) };
                        if (ctlMemoryGetState(module, &state) != 0 || state.Total < state.Free)
                        {
                            valid = false;
                            break;
                        }
                        used += state.Total - state.Free;
                        total += state.Total;
                    }
                    if (valid)
                    {
                        gpu.MemoryUsedBytes = used;
                        gpu.MemoryTotalBytes = total;
                    }
                }
            }
            if ((due & SensorSubscriptionMask.GpuThermals) != 0)
            {
                gpu.CoreTemperatureC = Temperature(adapter.Temperature);
                gpu.HotspotTemperatureC = Temperature(adapter.Hotspot);
                gpu.FanRpm = Fan(adapter.Fan, 0);
                gpu.FanPercent = Fan(adapter.Fan, 1);
            }
            if ((due & SensorSubscriptionMask.GpuPower) != 0)
            {
                gpu.PowerWatts = (float)ReadRate(adapter.Power, ref adapter.PowerBaseline, power: true);
                gpu.PowerKind = float.IsFinite(gpu.PowerWatts) ? GpuPowerKind.Device : GpuPowerKind.Unknown;
            }
            destination[i] = gpu;
        }
        return count;
    }

    private static float Frequency(nint handle)
    {
        FrequencyState value = new() { Size = (uint)sizeof(FrequencyState) };
        return handle != 0 && ctlFrequencyGetState(handle, &value) == 0 && value.Actual >= 0
            ? (float)value.Actual : float.NaN;
    }

    private static float Temperature(nint handle)
    {
        double value = 0;
        return handle != 0 && ctlTemperatureGetState(handle, &value) == 0 && double.IsFinite(value) ? (float)value : float.NaN;
    }

    private static float Fan(nint handle, uint units)
    {
        int value = 0;
        return handle != 0 && ctlFanGetState(handle, units, &value) == 0 && value >= 0 ? value : float.NaN;
    }

    private static double ReadRate(nint handle, ref Counter baseline, bool power)
    {
        Counter current = new() { Size = (uint)sizeof(Counter) };
        if (handle == 0 || (power ? ctlPowerGetEnergyCounter(handle, &current) : ctlEngineGetActivity(handle, &current)) != 0)
        {
            baseline = default;
            return double.NaN;
        }

        double rate = baseline.Time != 0 && current.Time > baseline.Time && current.Time - baseline.Time <= 6_000_000 &&
            current.Value >= baseline.Value ? (double)(current.Value - baseline.Value) / (current.Time - baseline.Time) : double.NaN;
        baseline = current;
        return rate;
    }

    public void Dispose()
    {
        if (_api != 0)
            ctlClose(_api);
    }

    private struct Adapter
    {
        public GpuTelemetry Data;
        public nint CoreClock, MemoryClock, Temperature, Hotspot, Fan, Power, Render;
        public nint[]? Memory;
        public Counter PowerBaseline, RenderBaseline;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct InitArgs { public uint Size; public byte Version; public uint AppVersion, Flags, Supported; public Guid AppId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceProperties
    {
        public uint Size;
        public byte Version;
        public void* DeviceId;
        public uint IdSize, Type, SupportedFunctions;
        public ulong DriverVersion, FirmwareMajor, FirmwareMinor, FirmwareBuild;
        public uint VendorId, PciDeviceId, Revision, Eus, SubSlices, Slices;
        public fixed byte Name[100];
        public uint Properties, Frequency;
        public ushort SubsystemId, SubsystemVendor;
        public byte Bus, Device, Function;
        public uint XeCores;
        public fixed byte Reserved[108];
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FrequencyProperties { public uint Size; public byte Version; public uint Type; public byte CanControl; public double Min, Max; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FrequencyState { public uint Size; public byte Version; public double Voltage, Request, Tdp, Efficient, Actual; public uint Throttle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TemperatureProperties { public uint Size; public byte Version; public uint Type; public double MaxTemperature; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryState { public uint Size; public byte Version; public ulong Free, Total; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MetricProperties { public uint Size; public byte Version; public uint Type; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Counter { public uint Size; public byte Version; public ulong Value, Time; }

    // IGCL handles belong to the sensor-thread API instance. Pointers borrow stack or pinned outputs for one call.
    [LibraryImport(Library)] private static partial int ctlInit(InitArgs* args, out nint api);
    [LibraryImport(Library)] private static partial int ctlClose(nint api);
    [LibraryImport(Library)] private static partial int ctlEnumerateDevices(nint api, uint* count, nint* devices);
    [LibraryImport(Library)] private static partial int ctlGetDeviceProperties(nint device, DeviceProperties* properties);
    [LibraryImport(Library)] private static partial int ctlEnumFrequencyDomains(nint device, uint* count, nint* handles);
    [LibraryImport(Library)] private static partial int ctlFrequencyGetProperties(nint handle, FrequencyProperties* properties);
    [LibraryImport(Library)] private static partial int ctlFrequencyGetState(nint handle, FrequencyState* state);
    [LibraryImport(Library)] private static partial int ctlEnumTemperatureSensors(nint device, uint* count, nint* handles);
    [LibraryImport(Library)] private static partial int ctlTemperatureGetProperties(nint handle, TemperatureProperties* properties);
    [LibraryImport(Library)] private static partial int ctlTemperatureGetState(nint handle, double* value);
    [LibraryImport(Library)] private static partial int ctlEnumMemoryModules(nint device, uint* count, nint* handles);
    [LibraryImport(Library)] private static partial int ctlMemoryGetState(nint handle, MemoryState* state);
    [LibraryImport(Library)] private static partial int ctlEnumFans(nint device, uint* count, nint* handles);
    [LibraryImport(Library)] private static partial int ctlFanGetState(nint handle, uint units, int* speed);
    [LibraryImport(Library)] private static partial int ctlEnumPowerDomains(nint device, uint* count, nint* handles);
    [LibraryImport(Library)] private static partial int ctlPowerGetEnergyCounter(nint handle, Counter* state);
    [LibraryImport(Library)] private static partial int ctlEnumEngineGroups(nint device, uint* count, nint* handles);
    [LibraryImport(Library)] private static partial int ctlEngineGetProperties(nint handle, MetricProperties* properties);
    [LibraryImport(Library)] private static partial int ctlEngineGetActivity(nint handle, Counter* state);
}
