using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

/// <summary>NativeAOT-compatible Windows static computer configuration collector (Registry + Win32 + DXGI + Storage IOCTL).</summary>
internal static unsafe partial class WindowsHardwareInventory
{
    private static readonly Guid DiskInterfaceGuid = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
    private static readonly Guid DxgiFactoryGuid = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const uint StorageQueryPropertyIoctl = 0x002D1400;
    private const uint DiskGetLengthInfoIoctl = 0x0007405C;
    private const uint DiskGetDriveGeometryExIoctl = 0x000700A0;
    private const uint DisplayAttachedToDesktop = 0x00000001;
    private const uint DisplayPrimaryDevice = 0x00000004;
    private const uint EddGetDeviceInterfaceName = 0x00000001;
    private const int EnumCurrentSettings = -1;

    public static SystemHardwareSpecs Collect(double fallbackVramBytes = double.NaN)
    {
        (string cpuName, int nominalMhz) = ReadCpuMetadata();
        int physicalCores = CountPhysicalCores();
        int logicalThreads = checked((int)GetActiveProcessorCount(0xffff));
        double totalRam = ReadTotalRamBytes();
        string? motherboard = ReadMotherboardName();
        string osName = ReadOsName();
        GpuSpec[] gpus = EnumerateGpus(fallbackVramBytes);
        StorageDriveSpec[] drives = EnumerateStorageDrives();
        DisplaySpec[] displays = EnumerateDisplays();

        return new SystemHardwareSpecs(
            cpuName, physicalCores, logicalThreads, nominalMhz,
            gpus, totalRam, motherboard, drives, displays, osName);
    }

    private static (string Name, int NominalMhz) ReadCpuMetadata()
    {
        using RegistryKey? cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        string name = (cpu?.GetValue("ProcessorNameString") as string)?.Trim() ?? Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "CPU";
        int mhz = cpu?.GetValue("~MHz") is int v && v > 0 ? v : 0;
        return (NormalizeWhitespace(name), mhz);
    }

    private static string? ReadMotherboardName()
    {
        using RegistryKey? bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        if (bios is null)
            return null;

        string vendor = (bios.GetValue("BaseBoardManufacturer") as string)?.Trim() ?? string.Empty;
        string product = (bios.GetValue("BaseBoardProduct") as string)?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(vendor) && string.IsNullOrWhiteSpace(product))
        {
            vendor = (bios.GetValue("SystemManufacturer") as string)?.Trim() ?? string.Empty;
            product = (bios.GetValue("SystemProductName") as string)?.Trim() ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(product))
            return string.IsNullOrWhiteSpace(vendor) ? null : vendor;
        if (string.IsNullOrWhiteSpace(vendor) || product.Contains(vendor, StringComparison.OrdinalIgnoreCase))
            return product;
        return $"{vendor} {product}";
    }

    private static string ReadOsName()
    {
        using RegistryKey? nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (nt is null)
            return Environment.OSVersion.VersionString;

        string product = (nt.GetValue("ProductName") as string)?.Trim() ?? "Windows";
        string buildStr = (nt.GetValue("CurrentBuild") as string)?.Trim() ?? string.Empty;
        string displayVersion = (nt.GetValue("DisplayVersion") as string)?.Trim() ?? string.Empty;
        int build = int.TryParse(buildStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        int ubr = nt.GetValue("UBR") is int u ? u : 0;

        if (build >= 22000 && product.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
            product = product.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder(product);
        if (!string.IsNullOrWhiteSpace(displayVersion))
            sb.Append(' ').Append(displayVersion);
        if (build > 0)
            sb.Append(ubr > 0 ? $" (Build {build}.{ubr})" : $" (Build {build})");
        return sb.ToString();
    }

    private static double ReadTotalRamBytes()
    {
        if (GetPhysicallyInstalledSystemMemory(out ulong installedKb) != 0 && installedKb > 0)
            return installedKb * 1024.0;

        var memory = new MemoryStatus { Size = (uint)sizeof(MemoryStatus) };
        return GlobalMemoryStatusEx(ref memory) != 0 && memory.TotalPhysical > 0
            ? memory.TotalPhysical
            : double.NaN;
    }

    private static GpuSpec[] EnumerateGpus(double fallbackVramBytes)
    {
        var list = new List<GpuSpec>(2);
        if (CreateDXGIFactory1(in DxgiFactoryGuid, out nint factory) < 0 || factory == 0)
            return [];
        try
        {
            for (uint i = 0; i < 8; i++)
            {
                nint adapter;
                if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, i, &adapter) < 0)
                    break;
                try
                {
                    DxgiDescription info;
                    if (((delegate* unmanaged[Stdcall]<nint, DxgiDescription*, int>)Slot(adapter, 10))(adapter, &info) < 0)
                        continue;
                    if ((info.Flags & 2) != 0 || (info.VendorId == 0x1414 && info.DeviceId == 0x8C))
                        continue;
                    if (!IsRealHardwareAdapter(info.LuidLow, info.LuidHigh, out bool hybridIntegrated))
                        continue;

                    string name = new ReadOnlySpan<char>(info.Name, 128).TrimEnd('\0').ToString().Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    double vram = info.DedicatedVideoMemory > 0 ? (double)info.DedicatedVideoMemory
                        : (i == 0 && double.IsFinite(fallbackVramBytes) ? fallbackVramBytes : double.NaN);
                    bool integrated = hybridIntegrated || info.DedicatedVideoMemory == 0;
                    list.Add(new GpuSpec(name, vram, integrated));
                }
                finally { ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(adapter, 2))(adapter); }
            }
        }
        finally { ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(factory, 2))(factory); }
        return list.ToArray();
    }

    private static StorageDriveSpec[] EnumerateStorageDrives()
    {
        var list = new List<StorageDriveSpec>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Span<byte> request = stackalloc byte[12];
        Span<byte> data = stackalloc byte[1024];
        Span<byte> lenBuf = stackalloc byte[8];
        Span<byte> geomBuf = stackalloc byte[64];
        foreach (string path in WindowsDeviceIo.InterfacePaths(DiskInterfaceGuid))
        {
            nint handle = WindowsDeviceIo.Open(path, 0x80000000);
            if (handle == -1)
                handle = WindowsDeviceIo.Open(path, 0);
            if (handle == -1)
                continue;
            try
            {
                request.Clear();
                if (!WindowsDeviceIo.Query(handle, StorageQueryPropertyIoctl, request, data, out uint read) || read < 36)
                    continue;

                uint vendorOff = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
                uint productOff = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
                int bus = BinaryPrimitives.ReadInt32LittleEndian(data[28..]);
                string vendor = ReadAsciiZ(data, vendorOff, read);
                string product = ReadAsciiZ(data, productOff, read);
                string model = string.IsNullOrWhiteSpace(vendor) || product.Contains(vendor, StringComparison.OrdinalIgnoreCase)
                    ? product
                    : $"{vendor} {product}".Trim();
                if (string.IsNullOrWhiteSpace(model))
                    continue;

                double capacity = double.NaN;
                if (WindowsDeviceIo.Query(handle, DiskGetLengthInfoIoctl, [], lenBuf, out uint lenRead) && lenRead >= 8)
                {
                    long bytes = BinaryPrimitives.ReadInt64LittleEndian(lenBuf);
                    if (bytes > 0) capacity = bytes;
                }
                else if (WindowsDeviceIo.Query(handle, DiskGetDriveGeometryExIoctl, [], geomBuf, out uint geomRead) && geomRead >= 32)
                {
                    long bytes = BinaryPrimitives.ReadInt64LittleEndian(geomBuf[24..]);
                    if (bytes > 0) capacity = bytes;
                }

                string busName = bus switch
                {
                    17 => "NVMe",
                    11 => "SATA",
                    7 => "USB",
                    3 => "ATA",
                    _ => "SSD/HDD"
                };

                string key = $"{model}|{capacity:F0}";
                if (seen.Add(key))
                    list.Add(new StorageDriveSpec(NormalizeWhitespace(model), capacity, busName));
            }
            finally
            {
                WindowsDeviceIo.CloseHandle(handle);
            }
        }
        return list.ToArray();
    }

    private static DisplaySpec[] EnumerateDisplays()
    {
        var list = new List<DisplaySpec>(2);
        var adapter = new DisplayDeviceW { Cb = (uint)sizeof(DisplayDeviceW) };
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref adapter, 0) != 0; i++)
        {
            if ((adapter.StateFlags & DisplayAttachedToDesktop) == 0)
                continue;

            bool isPrimary = (adapter.StateFlags & DisplayPrimaryDevice) != 0;
            string adapterName = ReadFixedString(adapter.DeviceName, 32);

            var mode = new DevModeW { DmSize = (ushort)sizeof(DevModeW) };
            int width = 0, height = 0, hz = 0;
            if (EnumDisplaySettingsW(adapterName, EnumCurrentSettings, ref mode) != 0)
            {
                width = (int)mode.DmPelsWidth;
                height = (int)mode.DmPelsHeight;
                hz = (int)mode.DmDisplayFrequency;
            }

            string monitorName = string.Empty;
            var monitor = new DisplayDeviceW { Cb = (uint)sizeof(DisplayDeviceW) };
            if (EnumDisplayDevicesW(adapterName, 0, ref monitor, EddGetDeviceInterfaceName) != 0)
            {
                string monId = ReadFixedString(monitor.DeviceID, 128);
                monitorName = TryReadMonitorEdidName(monId) ?? ReadFixedString(monitor.DeviceString, 128);
            }
            if (string.IsNullOrWhiteSpace(monitorName) || monitorName.Equals("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase))
            {
                var monPlain = new DisplayDeviceW { Cb = (uint)sizeof(DisplayDeviceW) };
                if (EnumDisplayDevicesW(adapterName, 0, ref monPlain, 0) != 0)
                {
                    string fallback = ReadFixedString(monPlain.DeviceString, 128);
                    if (!string.IsNullOrWhiteSpace(fallback))
                        monitorName = fallback;
                }
            }
            if (string.IsNullOrWhiteSpace(monitorName))
                monitorName = adapterName;

            if (width > 0 && height > 0)
                list.Add(new DisplaySpec(monitorName, width, height, hz, isPrimary));
        }
        return list.ToArray();
    }

    private static string? TryReadMonitorEdidName(string deviceInterfaceId)
    {
        // Format: \\?\DISPLAY#<HardwareId>#<InstanceId>#{guid}
        if (string.IsNullOrWhiteSpace(deviceInterfaceId))
            return null;
        string[] parts = deviceInterfaceId.Split('#', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return null;
        string keyPath = $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters";
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath);
        if (key?.GetValue("EDID") is not byte[] edid || edid.Length < 128)
            return null;

        // Parse 4 18-byte detailed timing/descriptor blocks at offsets 54, 72, 90, 108 for tag 0xFC (Monitor Name)
        for (int off = 54; off <= 108; off += 18)
        {
            if (edid[off] == 0 && edid[off + 1] == 0 && edid[off + 2] == 0 && edid[off + 3] == 0xFC)
            {
                int len = 0;
                for (int k = 5; k < 18; k++)
                {
                    byte b = edid[off + k];
                    if (b == 0x0A || b == 0x00)
                        break;
                    len++;
                }
                if (len > 0)
                {
                    string decoded = Encoding.ASCII.GetString(edid, off + 5, len).Trim();
                    if (!string.IsNullOrWhiteSpace(decoded))
                        return decoded;
                }
            }
        }
        return null;
    }

    private static int CountPhysicalCores()
    {
        uint size = 0;
        GetLogicalProcessorInformationEx(0, null, ref size);
        if (size == 0 || size > 1024 * 1024)
            return 0;

        var bytes = new byte[size];
        fixed (byte* pointer = bytes)
        {
            if (GetLogicalProcessorInformationEx(0, pointer, ref size) == 0)
                return 0;
            int count = 0;
            for (uint offset = 0; offset + 8 <= size;)
            {
                uint recordSize = *(uint*)(pointer + offset + 4);
                if (recordSize < 8 || recordSize > size - offset)
                    break;
                count++;
                offset += recordSize;
            }
            return count;
        }
    }

    private static string ReadAsciiZ(ReadOnlySpan<byte> data, uint offset, uint totalLength)
    {
        if (offset == 0 || offset >= totalLength)
            return string.Empty;
        ReadOnlySpan<byte> slice = data[(int)offset..(int)totalLength];
        int end = slice.IndexOf((byte)0);
        if (end >= 0) slice = slice[..end];
        return Encoding.ASCII.GetString(slice).Trim();
    }

    private static string ReadFixedString(char* buffer, int maxChars)
    {
        ReadOnlySpan<char> span = new(buffer, maxChars);
        int zero = span.IndexOf('\0');
        if (zero >= 0) span = span[..zero];
        return span.ToString().Trim();
    }

    private static string NormalizeWhitespace(string input)
    {
        Span<char> dst = stackalloc char[Math.Min(input.Length, 256)];
        int n = 0;
        bool prevSpace = true;
        foreach (char ch in input)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace && n < dst.Length)
                {
                    dst[n++] = ' ';
                    prevSpace = true;
                }
            }
            else if (n < dst.Length)
            {
                dst[n++] = ch;
                prevSpace = false;
            }
        }
        return new string(dst[..n]).Trim();
    }

    private static nint Slot(nint source, int slot) => (*(nint**)source)[slot];

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDeviceW
    {
        public uint Cb;
        public fixed char DeviceName[32];
        public fixed char DeviceString[128];
        public uint StateFlags;
        public fixed char DeviceID[128];
        public fixed char DeviceKey[128];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevModeW
    {
        public fixed char DmDeviceName[32];
        public ushort DmSpecVersion, DmDriverVersion, DmSize, DmDriverExtra;
        public uint DmFields;
        public int DmPositionX, DmPositionY;
        public uint DmDisplayOrientation, DmDisplayFixedOutput;
        public short DmColor, DmDuplex, DmYResolution, DmTTOption, DmCollate;
        public fixed char DmFormName[32];
        public ushort DmLogPixels;
        public uint DmBitsPerPel, DmPelsWidth, DmPelsHeight, DmDisplayFlags, DmDisplayFrequency;
        public uint DmICMMethod, DmICMIntent, DmMediaType, DmDitherType, DmReserved1, DmReserved2, DmPanningWidth, DmPanningHeight;
    }

    private static bool IsRealHardwareAdapter(uint low, int high, out bool hybridIntegrated)
    {
        hybridIntegrated = false;
        var open = new OpenAdapter { Low = low, High = high };
        if (D3DKMTOpenAdapterFromLuid(ref open) != 0)
            return true;
        try
        {
            uint flags = 0;
            var query = new QueryAdapter { Adapter = open.Handle, Type = 15, Data = &flags, Bytes = sizeof(uint) };
            if (D3DKMTQueryAdapterInfo(in query) == 0)
            {
                if ((flags & 1) == 0 || (flags & (4u | 64u)) != 0)
                    return false;
                if ((flags & 32) != 0)
                    hybridIntegrated = true;
            }
            return true;
        }
        finally
        {
            D3DKMTCloseAdapter(in open.Handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapter { public uint Low; public int High; public uint Handle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapter { public uint Adapter, Type; public void* Data; public uint Bytes; }

    [LibraryImport("dxgi.dll")] private static partial int CreateDXGIFactory1(in Guid id, out nint factory);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTOpenAdapterFromLuid(ref OpenAdapter data);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTQueryAdapterInfo(in QueryAdapter data);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTCloseAdapter(in uint handle);
    [LibraryImport("kernel32.dll")] private static partial int GlobalMemoryStatusEx(ref MemoryStatus info);
    [LibraryImport("kernel32.dll")] private static partial int GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);
    [LibraryImport("kernel32.dll")] private static partial uint GetActiveProcessorCount(ushort group);
    [LibraryImport("kernel32.dll")] private static partial int GetLogicalProcessorInformationEx(uint relationship, byte* output, ref uint size);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DisplayDeviceW lpDisplayDevice, uint dwFlags);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int EnumDisplaySettingsW(string lpszDeviceName, int iModeNum, ref DevModeW lpDevMode);
}
