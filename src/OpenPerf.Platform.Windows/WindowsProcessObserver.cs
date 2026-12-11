using System.Runtime.InteropServices;
using Microsoft.Win32;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;

namespace OpenPerf.Platform.Windows;

/// <summary>Process and window metadata collected on the Daemon control thread.</summary>
public sealed unsafe partial class WindowsProcessObserver : IDisposable
{
    private readonly WindowsGameDetector _windows = new();
    private readonly WindowsGpuCounters _inventory = new();
    private readonly Dictionary<ProcessIdentity, string?> _paths = new();
    private readonly GameHardware _machine;

    public WindowsProcessObserver()
    {
        using RegistryKey? cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        string model = (cpu?.GetValue("ProcessorNameString") as string)?.Trim() ?? "Unknown";
        MemoryStatus memory = new() { Size = (uint)sizeof(MemoryStatus) };
        double ram = GlobalMemoryStatusEx(ref memory) != 0 ? memory.TotalPhysical : double.NaN;
        _machine = new GameHardware(model, CountPhysicalCores(), checked((int)GetActiveProcessorCount(0xffff)),
            null, double.NaN, ram, Environment.OSVersion.VersionString);
    }

    public ProcessObservation[] Observe()
    {
        long snapshotStart = DateTime.UtcNow.ToFileTimeUtc();
        nint snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1)
            return [];

        var current = new List<ProcessObservation>();
        var alive = new HashSet<ProcessIdentity>();
        try
        {
            Entry entry = new() { Size = (uint)sizeof(Entry) };
            if (Process32FirstW(snapshot, &entry) != 0)
            {
                do
                {
                    ProcessObservation? observation = ReadEntry(&entry, snapshotStart);
                    if (observation is { } process)
                    {
                        alive.Add(process.Identity);
                        current.Add(process);
                    }
                } while (Process32NextW(snapshot, &entry) != 0);
            }
        }
        finally
        {
            WindowsDeviceIo.CloseHandle(snapshot);
        }

        foreach (ProcessIdentity stale in _paths.Keys.Where(identity => !alive.Contains(identity)).ToArray())
            _paths.Remove(stale);
        return current.ToArray();
    }

    private ProcessObservation? ReadEntry(Entry* entry, long snapshotStart)
    {
        nint process = OpenProcess(0x1000, 0, entry->Pid);
        if (process == 0)
            return null;
        try
        {
            // A PID reused after the Toolhelp table was captured belongs to a later snapshot.
            if (GetProcessTimes(process, out long created, out long ended, out _, out _) == 0 ||
                created <= 0 || created > snapshotStart || ended != 0)
                return null;
            var identity = new ProcessIdentity(entry->Pid, created);
            if (!_paths.TryGetValue(identity, out string? path))
            {
                char* buffer = stackalloc char[1024];
                uint length = 1024;
                path = QueryFullProcessImageNameW(process, 0, buffer, ref length) != 0
                    ? new string(buffer, 0, (int)length) : null;
                _paths[identity] = path;
            }
            ReadOnlySpan<char> name = new(entry->Name, 260);
            int terminator = name.IndexOf('\0');
            if (terminator >= 0) name = name[..terminator];
            return new ProcessObservation(identity, entry->ParentPid, name.ToString(), path);
        }
        finally
        {
            WindowsDeviceIo.CloseHandle(process);
        }
    }

    public bool TryGameWindow(uint configuredPid, out GameWindowTarget target) =>
        _windows.TryResolveTargetWindow(configuredPid, true, out target);

    public static string? WindowTitle(nint handle)
    {
        char* text = stackalloc char[512];
        int count = GetWindowTextW(handle, text, 512);
        return count > 0 ? new string(text, 0, count) : null;
    }

    public GameHardware Hardware(in ExtendedTelemetrySnapshot current)
    {
        if ((uint)current.PrimaryGpuIndex >= (uint)current.GpuCount)
            return _machine;
        ref readonly GpuTelemetry gpu = ref current.Gpus[current.PrimaryGpuIndex];
        return _machine with
        {
            PrimaryGpuModel = _inventory.NameFor(gpu.AdapterLuid) ?? gpu.Vendor.ToString(),
            PrimaryGpuMemoryBytes = gpu.MemoryTotalBytes
        };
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

    public void Dispose() => _inventory.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct Entry
    {
        public uint Size, Use, Pid;
        public nuint HeapId;
        public uint Module, Threads, ParentPid;
        public int Priority;
        public uint Flags;
        public fixed char Name[260];
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }

    // Fixed stack/pinned buffers are borrowed for synchronous calls. The control thread closes each snapshot/process handle.
    [LibraryImport("kernel32.dll")] private static partial nint CreateToolhelp32Snapshot(uint flags, uint process);
    [LibraryImport("kernel32.dll")] private static partial int Process32FirstW(nint snapshot, Entry* entry);
    [LibraryImport("kernel32.dll")] private static partial int Process32NextW(nint snapshot, Entry* entry);
    [LibraryImport("kernel32.dll")] private static partial nint OpenProcess(uint access, int inherit, uint pid);
    [LibraryImport("kernel32.dll")] private static partial int GetProcessTimes(nint process, out long created, out long exit, out long kernel, out long user);
    [LibraryImport("kernel32.dll")] private static partial int QueryFullProcessImageNameW(nint process, uint flags, char* text, ref uint count);
    [LibraryImport("kernel32.dll")] private static partial int GlobalMemoryStatusEx(ref MemoryStatus info);
    [LibraryImport("kernel32.dll")] private static partial uint GetActiveProcessorCount(ushort group);
    [LibraryImport("kernel32.dll")] private static partial int GetLogicalProcessorInformationEx(uint relationship, byte* output, ref uint size);
    [LibraryImport("user32.dll")] private static partial int GetWindowTextW(nint handle, char* name, int length);
}
