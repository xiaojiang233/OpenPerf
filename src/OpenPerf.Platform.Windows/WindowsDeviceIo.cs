using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

// Native handles and all synchronous buffers are owned by the initializing or sensor thread.
internal static unsafe partial class WindowsDeviceIo
{
    public static string[] InterfacePaths(Guid interfaceClass)
    {
        const int BufferSmall = 0x1A;
        while (CM_Get_Device_Interface_List_SizeW(out uint count, in interfaceClass, 0, 0) == 0 && count > 1)
        {
            var buffer = new char[count];
            fixed (char* pointer = buffer)
            {
                int status = CM_Get_Device_Interface_ListW(in interfaceClass, 0, pointer, count, 0);
                if (status == BufferSmall)
                    continue;
                if (status == 0)
                    return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }
            break;
        }
        return [];
    }

    public static nint Open(string path, uint access = 0) => CreateFileW(path, access, 7, 0, 3, 0, 0);

    public static bool Query(nint device, uint ioctl, ReadOnlySpan<byte> input, Span<byte> output, out uint read)
    {
        fixed (byte* source = input, destination = output)
            return DeviceIoControl(device, ioctl, source, (uint)input.Length, destination, (uint)output.Length, out read, 0) != 0;
    }

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Device_Interface_List_SizeW(out uint count, in Guid id, nint deviceId, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Device_Interface_ListW(in Guid id, nint deviceId, char* buffer, uint size, uint flags);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFileW(string path, uint access, uint share, nint security, uint creation,
        uint flags, nint template);
    [LibraryImport("kernel32.dll")]
    private static partial int DeviceIoControl(nint device, uint ioctl, byte* input, uint inputSize,
        byte* output, uint outputSize, out uint read, nint overlapped);
    [LibraryImport("kernel32.dll")]
    public static partial int CloseHandle(nint handle);
}
