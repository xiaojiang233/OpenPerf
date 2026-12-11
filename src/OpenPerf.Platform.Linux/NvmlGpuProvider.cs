using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Gpu;

public sealed unsafe partial class NvmlGpuProvider : IGpuSensorProvider
{
#if OPENPERF_NVML_WINDOWS
    private const string Library = "nvml.dll";
#else
    private const string Library = "libnvidia-ml.so.1";
#endif
    private readonly nint[] _devices = new nint[4];
    private readonly GpuTelemetry[] _readings = new GpuTelemetry[4];
    private readonly nint _libraryHandle;
    private readonly bool _encoder, _decoder, _fan, _power, _memory, _clock, _temperature, _utilization;
    private bool _initialized;
    private int _count;

    public NvmlGpuProvider()
    {
        if (!NativeLibrary.TryLoad(Library, typeof(NvmlGpuProvider).Assembly,
#if OPENPERF_NVML_WINDOWS
            DllImportSearchPath.System32,
#else
            null,
#endif
            out _libraryHandle))
            return;

        try
        {
            _initialized = nvmlInit_v2() == 0;
            if (!_initialized || nvmlDeviceGetCount_v2(out uint count) != 0)
                return;

            bool hasPciInfo = Has("nvmlDeviceGetPciInfo_v3");
            for (uint i = 0; i < count && _count < _devices.Length; i++)
            {
                if (nvmlDeviceGetHandleByIndex_v2(i, out nint device) != 0)
                    continue;
                _devices[_count] = device;
                GpuTelemetry data = GpuTelemetry.Unavailable;
                data.Vendor = GpuVendor.Nvidia;
                if (hasPciInfo && nvmlDeviceGetPciInfo_v3(device, out PciInfo pci) == 0)
                    data.PciLocation = 1u + (pci.Bus << 8) + (pci.Device << 3) + PciFunction(&pci);
                _readings[_count++] = data;
            }

            _encoder = Has("nvmlDeviceGetEncoderUtilization");
            _decoder = Has("nvmlDeviceGetDecoderUtilization");
            _fan = Has("nvmlDeviceGetFanSpeed");
            _power = Has("nvmlDeviceGetPowerUsage");
            _memory = Has("nvmlDeviceGetMemoryInfo");
            _clock = Has("nvmlDeviceGetClockInfo");
            _temperature = Has("nvmlDeviceGetTemperature");
            _utilization = Has("nvmlDeviceGetUtilizationRates");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _count = 0;
        }
    }

    public GpuVendor Vendor => _count > 0 ? GpuVendor.Nvidia : GpuVendor.Unknown;

    public GpuReading Read(bool includePower)
    {
        AdapterReadings scratch = default;
        if (ReadAdapters(scratch, SensorSubscriptionMask.GpuLoad | SensorSubscriptionMask.GpuThermals |
            (includePower ? SensorSubscriptionMask.GpuPower : 0), 0, out int index) == 0)
            return GpuReading.Unavailable;
        GpuTelemetry gpu = scratch[index];
        SensorCapabilities caps = 0;
        if (float.IsFinite(gpu.PowerWatts)) caps |= SensorCapabilities.GpuPower;
        if (float.IsFinite(gpu.CoreClockMhz)) caps |= SensorCapabilities.GpuClock;
        if (float.IsFinite(gpu.CoreTemperatureC)) caps |= SensorCapabilities.GpuTemperature;
        return new(caps, gpu.PowerWatts, gpu.CoreTemperatureC, gpu.CoreClockMhz, gpu.PowerKind);
    }

    public int ReadAdapters(Span<GpuTelemetry> output, SensorSubscriptionMask due, uint gameProcessId, out int primary)
    {
        int count = Math.Min(_count, output.Length);
        primary = count == 0 ? -1 : 0;
        for (int i = 0; i < count; i++)
        {
            nint device = _devices[i];
            ref GpuTelemetry value = ref _readings[i];
            if ((due & SensorSubscriptionMask.GpuLoad) != 0)
            {
                value.LoadPercent = _utilization && nvmlDeviceGetUtilizationRates(device, out Utilization use) == 0 ? use.Gpu : float.NaN;
                value.CoreClockMhz = _clock && nvmlDeviceGetClockInfo(device, 0, out uint core) == 0 ? core : float.NaN;
                value.MemoryClockMhz = _clock && nvmlDeviceGetClockInfo(device, 2, out uint mem) == 0 ? mem : float.NaN;
                value.EncodePercent = _encoder && nvmlDeviceGetEncoderUtilization(device, out uint enc, out _) == 0 ? enc : float.NaN;
                value.DecodePercent = _decoder && nvmlDeviceGetDecoderUtilization(device, out uint dec, out _) == 0 ? dec : float.NaN;
                if (_memory && nvmlDeviceGetMemoryInfo(device, out DeviceMemory bytes) == 0)
                {
                    value.MemoryUsedBytes = bytes.Used;
                    value.MemoryTotalBytes = bytes.Total;
                }
                else
                {
                    value.MemoryUsedBytes = value.MemoryTotalBytes = double.NaN;
                }
            }
            if ((due & SensorSubscriptionMask.GpuThermals) != 0)
            {
                value.CoreTemperatureC = _temperature && nvmlDeviceGetTemperature(device, 0, out uint degrees) == 0 ? degrees : float.NaN;
                value.FanPercent = _fan && nvmlDeviceGetFanSpeed(device, out uint speed) == 0 ? speed : float.NaN;
            }
            if ((due & SensorSubscriptionMask.GpuPower) != 0)
            {
                value.PowerWatts = _power && nvmlDeviceGetPowerUsage(device, out uint milliwatts) == 0 ? milliwatts / 1000f : float.NaN;
                value.PowerKind = float.IsFinite(value.PowerWatts) ? GpuPowerKind.TotalBoard : GpuPowerKind.Unknown;
            }
            output[i] = value;
        }
        return count;
    }

    private bool Has(string symbol) => NativeLibrary.TryGetExport(_libraryHandle, symbol, out _);

    private static uint PciFunction(PciInfo* info)
    {
        // NVML PCI ID ends in ".function"; the structure lives on the initializing thread's stack.
        ReadOnlySpan<byte> name = new(info->BusName, 32);
        int dot = name.IndexOf((byte)'.');
        return dot is >= 0 and < 31 && name[dot + 1] is >= (byte)'0' and <= (byte)'7'
            ? (uint)(name[dot + 1] - '0') : 0;
    }

    public void Dispose()
    {
        if (_initialized) nvmlShutdown();
        if (_libraryHandle != 0) NativeLibrary.Free(_libraryHandle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceMemory { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PciInfo
    {
        public fixed byte LegacyBusName[16];
        public uint Domain, Bus, Device, DeviceId, SubsystemId;
        public fixed byte BusName[32];
    }

    // NVML owns device references until shutdown. All calls are synchronous on the sensor thread.
    [LibraryImport(Library)] private static partial int nvmlInit_v2();
    [LibraryImport(Library)] private static partial int nvmlShutdown();
    [LibraryImport(Library)] private static partial int nvmlDeviceGetCount_v2(out uint count);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetPciInfo_v3(nint device, out PciInfo pci);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetMemoryInfo(nint device, out DeviceMemory memory);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetUtilizationRates(nint device, out Utilization use);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetClockInfo(nint device, uint kind, out uint mhz);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetTemperature(nint device, uint sensor, out uint temperature);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetFanSpeed(nint device, out uint percent);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetPowerUsage(nint device, out uint powerMw);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetEncoderUtilization(nint device, out uint use, out uint sampleUs);
    [LibraryImport(Library)] private static partial int nvmlDeviceGetDecoderUtilization(nint device, out uint use, out uint sampleUs);
}
