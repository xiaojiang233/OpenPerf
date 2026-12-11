using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

public sealed partial class WindowsPowerProvider : ISystemPowerProvider
{
    private readonly WindowsBatteryDevices _batteries = new();
    private readonly nint _query;
    private readonly nint _utilization;
    private readonly nint _packagePower;

    public WindowsPowerProvider(string? packagePowerCounterPath)
    {
        if (Native.PdhOpenQueryW(null, 0, out _query) != 0)
        {
            _query = 0;
            return;
        }

        _utilization = AddCounter(@"\Processor Information(_Total)\% Processor Time");
        if (!string.IsNullOrWhiteSpace(packagePowerCounterPath))
            _packagePower = AddCounter(packagePowerCounterPath);
        Native.PdhCollectQueryData(_query);
    }

    public SystemPowerReading Read() => Read(SensorSubscriptionMask.Basic);

    public SystemPowerReading Read(SensorSubscriptionMask due)
    {
        float cpuPower = float.NaN, utilization = float.NaN;
        float batteryPercent = float.NaN, batteryWatts = float.NaN;
        SensorCapabilities capabilities = 0;
        if ((due & SensorSubscriptionMask.CpuPower) != 0 && _query != 0 && Native.PdhCollectQueryData(_query) == 0)
        {
            cpuPower = ReadCounter(_packagePower);
            utilization = ReadCounter(_utilization);
            if (float.IsFinite(cpuPower))
                capabilities |= SensorCapabilities.CpuPackagePower;
            if (float.IsFinite(utilization))
                capabilities |= SensorCapabilities.CpuUtilization;
        }

        BatterySupply supply = BatterySupply.Unknown;
        if ((due & SensorSubscriptionMask.Battery) != 0 && Native.GetSystemPowerStatus(out PowerStatus status) != 0)
        {
            const int NoSystemBattery = 128;
            supply = status.AcLineStatus switch
            {
                1 => BatterySupply.Ac,
                0 when status.BatteryFlag != NoSystemBattery => BatterySupply.Dc,
                _ => BatterySupply.Unknown
            };
            if (status.BatteryFlag != NoSystemBattery)
            {
                if (status.BatteryLifePercent <= 100)
                {
                    batteryPercent = status.BatteryLifePercent;
                    capabilities |= SensorCapabilities.BatteryPercent;
                }

                batteryWatts = _batteries.ReadNetWatts();
                if (float.IsFinite(batteryWatts))
                    capabilities |= SensorCapabilities.BatteryNetPower;
            }
        }

        return new(capabilities, cpuPower, batteryWatts, batteryPercent, utilization, supply);
    }

    private nint AddCounter(string path) => Native.PdhAddEnglishCounterW(_query, path, 0, out nint counter) == 0
        ? counter : 0;

    private static float ReadCounter(nint counter)
    {
        const uint FormatDouble = 0x200;
        if (counter == 0 || Native.PdhGetFormattedCounterValue(counter, FormatDouble, 0, out PdhValue value) != 0 ||
            value.Status > 1 || !double.IsFinite(value.Value) || value.Value < 0 || value.Value > float.MaxValue)
            return float.NaN;

        return (float)value.Value;
    }

    public void Dispose()
    {
        _batteries.Dispose();
        if (_query != 0)
            Native.PdhCloseQuery(_query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhValue
    {
        public uint Status;
        public double Value;
    }

    // PDH owns counter handles until query close. Calls and returned stack values are sensor-thread local.
    private static partial class Native
    {
        [LibraryImport("kernel32.dll")]
        public static partial int GetSystemPowerStatus(out PowerStatus status);
        [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint PdhOpenQueryW(string? source, nuint userData, out nint query);
        [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint PdhAddEnglishCounterW(nint query, string path, nuint userData, out nint counter);
        [LibraryImport("pdh.dll")]
        public static partial uint PdhCollectQueryData(nint query);
        [LibraryImport("pdh.dll")]
        public static partial uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out PdhValue value);
        [LibraryImport("pdh.dll")]
        public static partial uint PdhCloseQuery(nint query);
    }
}
