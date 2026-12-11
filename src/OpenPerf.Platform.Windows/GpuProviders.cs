using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

public sealed partial class AmdAdlxGpuProvider : IGpuSensorProvider
{
    private nint _context;
    private bool _supportsV2 = true;
    private readonly GpuTelemetry[] _adapters = new GpuTelemetry[4];

    public AmdAdlxGpuProvider()
    {
        try
        {
            _context = Native.Open();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // SDK-free installations expose unavailable sensors.
        }
    }

    public GpuVendor Vendor => _context == 0 ? GpuVendor.Unknown : GpuVendor.Amd;

    public GpuReading Read(bool includePower) =>
        _context != 0 && Native.Sample(_context, includePower ? 1 : 0, out AdlxSample sample) != 0
            ? new(sample.Capabilities, sample.Watts, sample.TemperatureC, sample.ClockMhz, sample.PowerKind)
            : GpuReading.Unavailable;

    public unsafe int ReadAdapters(Span<GpuTelemetry> output, SensorSubscriptionMask due, uint gameProcessId, out int primary)
    {
        primary = -1;
        if (_context == 0 || output.IsEmpty)
            return 0;

        int count = 0;
        AdlxAdapterSample* samples = stackalloc AdlxAdapterSample[4];
        if (_supportsV2)
        {
            try
            {
                // The shim writes synchronously into the caller's stack array on the owning sensor thread.
                count = Native.SampleV2(_context, (uint)due, samples, (uint)sizeof(AdlxAdapterSample),
                    (uint)Math.Min(4, output.Length));
            }
            catch (EntryPointNotFoundException)
            {
                _supportsV2 = false;
            }
        }

        if (!_supportsV2)
        {
            GpuReading legacy = Read((due & SensorSubscriptionMask.GpuPower) != 0);
            samples[0] = new AdlxAdapterSample
            {
                CoreMhz = legacy.ClockMhz, Temperature = legacy.TemperatureC, Watts = legacy.Watts,
                PowerKind = legacy.PowerKind, Usage = float.NaN, MemoryMhz = float.NaN, Hotspot = float.NaN,
                FanRpm = float.NaN, FanPercent = float.NaN, MemoryUsedMb = uint.MaxValue, MemoryTotalMb = uint.MaxValue
            };
            count = 1;
        }

        for (int i = 0; i < count; i++)
        {
            ref GpuTelemetry gpu = ref _adapters[i];
            ref AdlxAdapterSample raw = ref samples[i];
            if (gpu.Vendor == GpuVendor.Unknown || gpu.AdapterLuid != raw.Luid)
                gpu = GpuTelemetry.Unavailable;
            gpu.AdapterLuid = raw.Luid;
            gpu.Vendor = GpuVendor.Amd;
            gpu.IsIntegrated = raw.Integrated != 0;
            if ((due & SensorSubscriptionMask.GpuLoad) != 0)
            {
                gpu.LoadPercent = raw.Usage;
                gpu.CoreClockMhz = raw.CoreMhz;
                gpu.MemoryClockMhz = raw.MemoryMhz;
                gpu.MemoryUsedBytes = raw.MemoryUsedMb == uint.MaxValue ? double.NaN : raw.MemoryUsedMb * 1_048_576d;
                gpu.MemoryTotalBytes = raw.MemoryTotalMb == uint.MaxValue ? double.NaN : raw.MemoryTotalMb * 1_048_576d;
            }
            if ((due & SensorSubscriptionMask.GpuThermals) != 0)
            {
                gpu.CoreTemperatureC = raw.Temperature;
                gpu.HotspotTemperatureC = raw.Hotspot;
                gpu.FanRpm = raw.FanRpm;
                gpu.FanPercent = raw.FanPercent;
            }
            if ((due & SensorSubscriptionMask.GpuPower) != 0)
            {
                gpu.PowerWatts = raw.Watts;
                gpu.PowerKind = raw.PowerKind;
            }
            output[i] = gpu;
            if (primary < 0 || (_adapters[primary].IsIntegrated && !gpu.IsIntegrated))
                primary = i;
        }
        return count;
    }

    public void Dispose()
    {
        if (_context == 0)
            return;

        Native.Close(_context);
        _context = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlxSample
    {
        public SensorCapabilities Capabilities;
        public float Watts;
        public float TemperatureC;
        public float ClockMhz;
        public GpuPowerKind PowerKind;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlxAdapterSample
    {
        public ulong Luid;
        public uint Integrated;
        public GpuPowerKind PowerKind;
        public float Usage, CoreMhz, MemoryMhz, Temperature, Hotspot, FanRpm, FanPercent, Watts;
        public uint MemoryUsedMb, MemoryTotalMb;
    }

    // The sensor thread owns the shim context. Native code copies a blittable sample back before returning.
    private static partial class Native
    {
        private const string Shim = "AdlxShim.dll";
        private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory |
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32;

        [LibraryImport(Shim, EntryPoint = "openperf_adlx_open"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial nint Open();
        [LibraryImport(Shim, EntryPoint = "openperf_adlx_sample"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int Sample(nint context, int includePower, out AdlxSample sample);
        [LibraryImport(Shim, EntryPoint = "openperf_adlx_sample_v2"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static unsafe partial int SampleV2(nint context, uint groups, AdlxAdapterSample* samples, uint size, uint capacity);
        [LibraryImport(Shim, EntryPoint = "openperf_adlx_close"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial void Close(nint context);
    }
}

