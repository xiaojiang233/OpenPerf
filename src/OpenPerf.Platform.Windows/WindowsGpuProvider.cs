using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;
using OpenPerf.Platform.Gpu;

namespace OpenPerf.Platform.Windows;

public sealed class WindowsGpuProvider : IGpuSensorProvider
{
    private readonly WindowsGpuCounters _windows = new();
    private readonly IGpuSensorProvider[] _vendors = [new AmdAdlxGpuProvider(), new NvmlGpuProvider(), new IntelIgclGpuProvider()];
    private GpuVendor _primaryVendor;
    public GpuVendor Vendor => _primaryVendor;

    public GpuReading Read(bool includePower) => GpuReading.Unavailable;

    public int ReadAdapters(Span<GpuTelemetry> destination, SensorSubscriptionMask due, uint gameProcessId, out int primary)
    {
        if ((due & SensorSubscriptionMask.GpuLoad) != 0)
        {
            if (gameProcessId == 0)
                gameProcessId = WindowsGameDetector.ResolveForegroundPid((uint)Environment.ProcessId);
            _windows.Read(gameProcessId);
        }
        int count = Math.Min(_windows.Count, destination.Length);
        _windows.Adapters[..count].CopyTo(destination);
        primary = _windows.Primary;
        AdapterReadings providerBuffer = default;
        foreach (IGpuSensorProvider provider in _vendors)
        {
            int supplied = provider.ReadAdapters(providerBuffer, due, gameProcessId, out _);
            for (int i = 0; i < supplied; i++)
            {
                GpuTelemetry vendor = providerBuffer[i];
                int slot = Match(vendor, destination[..count], supplied);
                if (slot >= 0)
                {
                    GpuTelemetry fallback = destination[slot];
                    vendor.AdapterLuid = fallback.AdapterLuid;
                    vendor.PciLocation = fallback.PciLocation;
                    vendor.IsIntegrated |= fallback.IsIntegrated;
                    TelemetryAggregator.MergeMissing(ref vendor, fallback);
                    destination[slot] = vendor;
                }
                else if (count < destination.Length)
                {
                    destination[count++] = vendor;
                }
            }
        }

        if ((uint)primary >= (uint)count)
        {
            primary = -1;
            for (int i = 0; i < count; i++)
                if (primary == -1 || (destination[primary].IsIntegrated && !destination[i].IsIntegrated))
                    primary = i;
        }
        _primaryVendor = primary >= 0 ? destination[primary].Vendor : GpuVendor.Unknown;
        return count;
    }

    private static int Match(in GpuTelemetry gpu, ReadOnlySpan<GpuTelemetry> devices, int supplied)
    {
        int onlyVendorMatch = -1;
        for (int i = 0; i < devices.Length; i++)
        {
            ref readonly GpuTelemetry other = ref devices[i];
            if (gpu.AdapterLuid != 0 && gpu.AdapterLuid == other.AdapterLuid)
                return i;
            if (gpu.PciLocation != 0 && gpu.PciLocation == other.PciLocation && other.Vendor == gpu.Vendor)
                return i;
            if (other.Vendor == gpu.Vendor)
                onlyVendorMatch = onlyVendorMatch == -1 ? i : -2;
        }
        return supplied == 1 && gpu.AdapterLuid == 0 && gpu.PciLocation == 0 ? onlyVendorMatch : -1;
    }

    public void Dispose()
    {
        foreach (IGpuSensorProvider vendor in _vendors)
            vendor.Dispose();
        _windows.Dispose();
    }
}
