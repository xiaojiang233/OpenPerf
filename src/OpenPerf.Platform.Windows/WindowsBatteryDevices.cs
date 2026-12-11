using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

internal sealed partial class WindowsBatteryDevices : IDisposable
{
    private static readonly Guid BatteryInterface = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");
    private static readonly nint InvalidHandle = -1;
    private const uint QueryTag = 0x294040;
    private const uint QueryInformation = 0x294044;
    private const uint QueryStatus = 0x29404C;
    private const uint SystemBattery = 0x80000000;
    private const uint CapacityRelative = 0x40000000;
    private readonly nint[] _devices = Discover();

    private static nint[] Discover()
    {
        var devices = new List<nint>();
        nint set = Native.SetupDiGetClassDevsW(in BatteryInterface, 0, 0, 0x12); // PRESENT | DEVICEINTERFACE
        if (set == InvalidHandle)
            return [];

        try
        {
            for (uint i = 0; ; i++)
            {
                InterfaceData data = new() { Size = (uint)Marshal.SizeOf<InterfaceData>() };
                if (Native.SetupDiEnumDeviceInterfaces(set, 0, in BatteryInterface, i, ref data) == 0)
                    break;

                nint device = OpenDevice(set, ref data);
                if (device != InvalidHandle)
                    devices.Add(device);
            }

            return devices.ToArray();
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static unsafe nint OpenDevice(nint set, ref InterfaceData data)
    {
        // SetupAPI writes a variable-length UTF-16 path. The buffer lives only for these synchronous calls.
        Native.SetupDiGetDeviceInterfaceDetailW(set, ref data, null, 0, out uint required, 0);
        if (required < 8 || required > 64 * 1024)
            return InvalidHandle;

        var buffer = new byte[required];
        fixed (byte* detail = buffer)
        {
            *(uint*)detail = Environment.Is64BitProcess ? 8u : 6u;
            if (Native.SetupDiGetDeviceInterfaceDetailW(set, ref data, detail, required, out _, 0) == 0)
                return InvalidHandle;

            return Native.CreateFileW((char*)(detail + sizeof(uint)), 0x80000000, 3, 0, 3, 0, 0);
        }
    }

    public unsafe float ReadNetWatts()
    {
        // Each DeviceIoControl is synchronous with stack input/output. Only the sensor thread uses these handles.
        long milliwatts = 0;
        bool found = false;
        foreach (nint device in _devices)
        {
            uint timeout = 0;
            uint tag = 0;
            if (Native.DeviceIoControl(device, QueryTag, &timeout, sizeof(uint), &tag, sizeof(uint), out _, 0) == 0 || tag == 0)
                continue;

            BatteryQueryInformation query = new() { Tag = tag };
            BatteryInformation information = default;
            if (Native.DeviceIoControl(device, QueryInformation, &query, (uint)sizeof(BatteryQueryInformation),
                &information, (uint)sizeof(BatteryInformation), out _, 0) == 0)
                return float.NaN;
            if ((information.Capabilities & SystemBattery) == 0)
                continue;

            // Relative capacity devices have no guaranteed mW unit.
            if ((information.Capabilities & CapacityRelative) != 0)
                return float.NaN;

            BatteryWaitStatus request = new() { Tag = tag };
            BatteryStatus status = default;
            if (Native.DeviceIoControl(device, QueryStatus, &request, (uint)sizeof(BatteryWaitStatus),
                &status, (uint)sizeof(BatteryStatus), out _, 0) == 0 || status.Rate == int.MinValue)
                return float.NaN;

            milliwatts -= status.Rate; // Windows is positive for charging. OpenPerf is positive for discharge.
            found = true;
        }

        return found ? milliwatts / 1000f : float.NaN;
    }

    public void Dispose()
    {
        foreach (nint device in _devices)
            Native.CloseHandle(device);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData
    {
        public uint Size;
        public Guid InterfaceClass;
        public uint Flags;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryQueryInformation { public uint Tag, InformationLevel; public int AtRate; }
    [StructLayout(LayoutKind.Sequential, Size = 36)]
    private struct BatteryInformation { public uint Capabilities; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryWaitStatus { public uint Tag, Timeout, PowerState, LowCapacity, HighCapacity; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryStatus { public uint PowerState, Capacity, Voltage; public int Rate; }

    // Sensor-thread-only calls. Device sets and opened handles are released by their creator.
    private static partial class Native
    {
        [LibraryImport("setupapi.dll")]
        public static partial nint SetupDiGetClassDevsW(in Guid guid, nint enumerator, nint window, uint flags);
        [LibraryImport("setupapi.dll")]
        public static partial int SetupDiEnumDeviceInterfaces(nint set, nint device, in Guid guid, uint index, ref InterfaceData data);
        [LibraryImport("setupapi.dll")]
        public static unsafe partial int SetupDiGetDeviceInterfaceDetailW(nint set, ref InterfaceData data,
            byte* detail, uint size, out uint required, nint device);
        [LibraryImport("setupapi.dll")]
        public static partial int SetupDiDestroyDeviceInfoList(nint set);
        [LibraryImport("kernel32.dll")]
        public static unsafe partial nint CreateFileW(char* path, uint access, uint sharing, nint security,
            uint disposition, uint flags, nint template);
        [LibraryImport("kernel32.dll")]
        public static unsafe partial int DeviceIoControl(nint file, uint code, void* input, uint inputSize,
            void* output, uint outputSize, out uint returned, nint overlapped);
        [LibraryImport("kernel32.dll")]
        public static partial int CloseHandle(nint handle);
    }
}
