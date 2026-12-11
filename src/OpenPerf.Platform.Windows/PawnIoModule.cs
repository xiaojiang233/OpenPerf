using System.Buffers.Binary;
using Microsoft.Win32;

namespace OpenPerf.Platform.Windows;

internal static class PawnIoModule
{
    private const uint LoadBinary = (41394u << 16) | (0x821u << 2);
    private const uint Execute = (41394u << 16) | (0x841u << 2);

    public static bool IsDriverInstalled()
    {
        using RegistryKey? service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        if (service is not null)
            return true;

        string dll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");
        return File.Exists(dll);
    }

    public static bool CanOpenDevice()
    {
        nint driver = WindowsDeviceIo.Open(@"\\.\PawnIO", 0xC0000000);
        if (driver == -1)
            driver = WindowsDeviceIo.Open(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000);
        if (driver == -1)
            return false;
        WindowsDeviceIo.CloseHandle(driver);
        return true;
    }

    public static nint Open(string module)
    {
        string install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO");
        string file = Path.Combine(AppContext.BaseDirectory, "PawnIO", module);
        if (!File.Exists(file)) file = Path.Combine(install, "modules", module);
        if (!File.Exists(file)) file = Path.Combine(install, module);
        if (!File.Exists(file))
            return -1;

        byte[] signedModule = File.ReadAllBytes(file);
        nint driver = WindowsDeviceIo.Open(@"\\.\PawnIO", 0xC0000000);
        if (driver == -1)
            driver = WindowsDeviceIo.Open(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000);
        if (driver == -1)
            return -1;
        if (WindowsDeviceIo.Query(driver, LoadBinary, signedModule, Span<byte>.Empty, out _))
            return driver;

        WindowsDeviceIo.CloseHandle(driver);
        return -1;
    }

    // Borrow the signed module's handle and fixed stack buffers for one synchronous sensor-thread call.
    public static bool Call(nint driver, ReadOnlySpan<byte> operation, int inputs, ulong first, ulong second,
        bool readResult, out ulong result)
    {
        const int NameLength = 32;
        Span<byte> request = stackalloc byte[NameLength + 16];
        Span<byte> reply = stackalloc byte[8];
        request.Clear();
        operation.CopyTo(request);
        BinaryPrimitives.WriteUInt64LittleEndian(request[NameLength..], first);
        BinaryPrimitives.WriteUInt64LittleEndian(request[(NameLength + 8)..], second);
        bool ok = WindowsDeviceIo.Query(driver, Execute, request[..(NameLength + inputs * 8)],
            readResult ? reply : Span<byte>.Empty, out uint bytes) && bytes == (readResult ? 8u : 0u);
        result = ok && readResult ? BinaryPrimitives.ReadUInt64LittleEndian(reply) : 0;
        return ok;
    }
}
