using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

public sealed unsafe partial class WindowsSystemHardwareProvider : ISystemHardwareProvider
{
    private const uint StorageQuery = 0x2D1400;
    private readonly WindowsPdhQuery _cpu = new();
    private readonly WindowsPdhQuery _disk = new();
    private readonly WindowsNetworkRates _network = new();
    private readonly WindowsEmiPowerProvider _emi = new();
    private readonly PawnIoCpuTempProvider _temperature = new();
    private readonly PawnIoMotherboardFans _fans = new();
    private WindowsGameDetector? _games;
    private readonly nint _cpuLoad, _cpuPerformance, _diskRead, _diskWrite, _diskIdle;
    private readonly ProcessorTimes[] _previous, _current;
    private readonly int _nominalMhz;
    private SystemHardwareSpecs? _cachedSpecs;
    private nint _nvme = -1;
    private nint _game;
    private uint _processId;
    private bool _processorTimesReady, _nvmeProbed;
    private volatile bool _pawnIoReloadPending;
    private long _nextNvmeRead;

    public WindowsSystemHardwareProvider()
    {
        _cpuLoad = _cpu.Add(@"\Processor Information(_Total)\% Processor Time");
        _cpuPerformance = _cpu.Add(@"\Processor Information(_Total)\% Processor Performance");
        _diskRead = _disk.Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
        _diskWrite = _disk.Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
        _diskIdle = _disk.Add(@"\PhysicalDisk(_Total)\% Idle Time");

        int count = checked((int)Native.GetActiveProcessorCount(0xffff));
        _current = new ProcessorTimes[count];
        _previous = new ProcessorTimes[count];
        _nominalMhz = ReadCommonNominalFrequency(count);
    }

    public void Read(ref ExtendedTelemetrySnapshot value, SensorSubscriptionMask due, uint gameProcessId, MonitorConfig config)
    {
        if ((due & (SensorSubscriptionMask.CpuLoad | SensorSubscriptionMask.CpuCores)) != 0)
            ReadCpu(ref value, (due & SensorSubscriptionMask.CpuCores) != 0);
        if ((due & SensorSubscriptionMask.Memory) != 0)
        {
            if (gameProcessId == 0)
            {
                _games ??= new WindowsGameDetector();
                if (_games.TryResolveTargetWindow(0, true, out GameWindowTarget game))
                    gameProcessId = game.ProcessId;
            }
            ReadMemory(ref value, gameProcessId);
        }
        if ((due & SensorSubscriptionMask.Disk) != 0)
        {
            bool sampled = _disk.Sample();
            value.DiskReadBytesPerSecond = sampled ? WindowsPdhQuery.Value(_diskRead) : double.NaN;
            value.DiskWriteBytesPerSecond = sampled ? WindowsPdhQuery.Value(_diskWrite) : double.NaN;
            value.DiskActivePercent = sampled ? (float)Math.Clamp(100 - WindowsPdhQuery.Value(_diskIdle), 0, 100) : float.NaN;
        }
        if ((due & SensorSubscriptionMask.Network) != 0)
            (value.NetworkReceiveBytesPerSecond, value.NetworkSendBytesPerSecond) = _network.Read();
        if ((due & SensorSubscriptionMask.StorageTemperature) != 0 && value.TimestampTicks >= _nextNvmeRead)
        {
            if (!_nvmeProbed)
            {
                _nvme = OpenSystemNvme();
                _nvmeProbed = true;
            }
            value.NvmeTemperatureC = ReadNvmeTemperature();
            value.StorageTemperatureTicks = value.TimestampTicks;
            _nextNvmeRead = value.TimestampTicks + System.Diagnostics.Stopwatch.Frequency * 15;
        }
        if ((due & SensorSubscriptionMask.CpuPower) != 0)
        {
            (float watts, double joules) = _emi.Read();
            if (float.IsFinite(watts))
                value.CpuPackageWatts = watts;
            value.CpuPackageHardwareJoules = joules;
        }
        if ((due & SensorSubscriptionMask.CpuTemperature) != 0)
            (value.CpuTemperatureC, value.CpuTemperatureSource) = _temperature.Read();
        if ((due & SensorSubscriptionMask.MotherboardFans) != 0)
            value.MotherboardFanCount = _fans.Read(value.MotherboardFans, config.MotherboardPumpChannel);
    }

    public void Configure(MonitorConfig config)
    {
        if (_pawnIoReloadPending)
        {
            _pawnIoReloadPending = false;
            _temperature.Reload();
            _fans.Reload();
        }
        _temperature.Configure(config.EnablePawnIoHardwareSensors || config.EnablePawnIoCpuTemp);
        _fans.Configure(config.EnablePawnIoHardwareSensors);
    }

    public void ReloadPawnIo() => _pawnIoReloadPending = true;

    public PawnIoStatus GetPawnIoStatus(MonitorConfig config) =>
        ProbePawnIoStatus(config, _temperature.IsDriverActive || _fans.IsDriverActive);

    public static PawnIoStatus ProbePawnIoStatus(MonitorConfig config, bool isDriverActive = false)
    {
        if (!System.Runtime.Intrinsics.X86.X86Base.IsSupported)
            return PawnIoStatus.UnsupportedPlatform;
        if (!PawnIoModule.IsDriverInstalled())
            return PawnIoStatus.NotInstalled;
        if (!config.EnablePawnIoHardwareSensors && !config.EnablePawnIoCpuTemp)
            return PawnIoStatus.InstalledDisabled;
        return (isDriverActive || PawnIoModule.CanOpenDevice())
            ? PawnIoStatus.Active
            : PawnIoStatus.InstalledDisabled;
    }

    public SystemHardwareSpecs? ReadHardwareSpecs(in ExtendedTelemetrySnapshot current)
    {
        double vram = (uint)current.PrimaryGpuIndex < (uint)current.GpuCount
            ? current.Gpus[current.PrimaryGpuIndex].MemoryTotalBytes
            : double.NaN;
        return _cachedSpecs ??= WindowsHardwareInventory.Collect(vram);
    }

    public static SystemHardwareSpecs CollectHardwareSpecsStatic() => WindowsHardwareInventory.Collect();

    private void ReadCpu(ref ExtendedTelemetrySnapshot value, bool includeCores)
    {
        bool sampled = _cpu.Sample();
        value.CpuLoadPercent = sampled ? (float)WindowsPdhQuery.Value(_cpuLoad) : float.NaN;
        double performance = sampled && _nominalMhz > 0 ? WindowsPdhQuery.Value(_cpuPerformance, noCap: true) : double.NaN;
        value.CpuEffectiveMhz = (float)(_nominalMhz * performance / 100);
        value.CpuMaxCoreLoadPercent = float.NaN;
        int count;
        // NtQuerySystemInformation writes only into this pinned preallocated sensor-thread buffer.
        fixed (ProcessorTimes* processors = _current)
        {
            if (Native.NtQuerySystemInformation(8, processors, (uint)(_current.Length * sizeof(ProcessorTimes)), out uint bytes) != 0)
            {
                _processorTimesReady = false;
                if (includeCores) value.LogicalCoreCount = 0;
                return;
            }
            count = Math.Min(_current.Length, (int)(bytes / (uint)sizeof(ProcessorTimes)));
        }

        if (includeCores)
            value.LogicalCoreCount = Math.Min(count, 64);

        float peak = float.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            ProcessorTimes delta = _current[i];
            float load = float.NaN;
            if (_processorTimesReady)
            {
                long elapsed = (delta.Kernel - _previous[i].Kernel) + (delta.User - _previous[i].User);
                long idle = delta.Idle - _previous[i].Idle; // Kernel time includes idle time.
                if (elapsed > 0 && idle >= 0 && idle <= elapsed)
                {
                    load = 100f * (elapsed - idle) / elapsed;
                    peak = Math.Max(peak, load);
                }
            }
            if (includeCores && i < 64)
                value.CpuCoreLoads[i] = load;
            _previous[i] = delta;
        }
        value.CpuMaxCoreLoadPercent = float.IsFinite(peak) ? peak : float.NaN;
        _processorTimesReady = true;
    }

    private static int ReadCommonNominalFrequency(int logicalCount)
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor");
        int nominal = 0;
        for (int i = 0; i < logicalCount; i++)
        {
            using RegistryKey? processor = key?.OpenSubKey(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            int mhz = processor?.GetValue("~MHz") is int value && value > 0 ? value : 0;
            if (mhz == 0 || (i != 0 && mhz != nominal))
                return 0;
            nominal = mhz;
        }
        return nominal;
    }

    private void ReadMemory(ref ExtendedTelemetrySnapshot value, uint gameProcessId)
    {
        var memory = new MemoryStatus { Size = (uint)sizeof(MemoryStatus) };
        bool hasRam = Native.GlobalMemoryStatusEx(ref memory) != 0 && memory.TotalPhysical != 0;
        value.RamUsedBytes = hasRam ? memory.TotalPhysical - memory.AvailablePhysical : double.NaN;
        value.RamTotalBytes = hasRam ? memory.TotalPhysical : double.NaN;
        value.RamUsedPercent = hasRam ? (float)(100 * value.RamUsedBytes / value.RamTotalBytes) : float.NaN;

        bool commit = Native.K32GetPerformanceInfo(out PerformanceInfo details, (uint)sizeof(PerformanceInfo)) != 0;
        value.CommitUsedBytes = commit ? (double)details.CommitTotal * details.PageSize : double.NaN;
        value.CommitLimitBytes = commit ? (double)details.CommitLimit * details.PageSize : double.NaN;
        if (_processId != gameProcessId)
        {
            if (_game != 0) WindowsDeviceIo.CloseHandle(_game);
            _game = gameProcessId == 0 ? 0 : Native.OpenProcess(0x1000, 0, gameProcessId);
            _processId = gameProcessId;
        }
        value.GameWorkingSetBytes = _game != 0 &&
            Native.K32GetProcessMemoryInfo(_game, out ProcessMemory info, (uint)sizeof(ProcessMemory)) != 0
            ? info.WorkingSet : double.NaN;
        if (_game != 0 && !double.IsFinite(value.GameWorkingSetBytes))
        {
            WindowsDeviceIo.CloseHandle(_game);
            _game = 0;
            _processId = 0;
        }
    }

    private static nint OpenSystemNvme()
    {
        string? root = Path.GetPathRoot(Environment.SystemDirectory);
        if (root is null || root.Length < 2)
            return -1;

        nint volume = WindowsDeviceIo.Open(@"\\.\" + root[..2]);
        if (volume == -1)
            return -1;
        try
        {
            Span<byte> data = stackalloc byte[256];
            if (!WindowsDeviceIo.Query(volume, 0x560000, [], data, out uint read) || read < 32 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data) != 1)
                return -1;
            uint diskIndex = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
            nint disk = WindowsDeviceIo.Open($@"\\.\PhysicalDrive{diskIndex}");
            if (disk == -1)
                return -1;
            Span<byte> request = stackalloc byte[12];
            request.Clear(); // StorageDeviceProperty, PropertyStandardQuery.
            if (WindowsDeviceIo.Query(disk, StorageQuery, request, data, out read) && read >= 32 &&
                BinaryPrimitives.ReadInt32LittleEndian(data[28..]) == 17)
                return disk;
            WindowsDeviceIo.CloseHandle(disk);
            return -1;
        }
        finally
        {
            WindowsDeviceIo.CloseHandle(volume);
        }
    }

    private float ReadNvmeTemperature()
    {
        if (_nvme == -1)
            return float.NaN;
        Span<byte> request = stackalloc byte[12];
        Span<byte> data = stackalloc byte[1024];
        request.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(request, 52); // StorageDeviceTemperatureProperty.
        if (!WindowsDeviceIo.Query(_nvme, StorageQuery, request, data, out uint read) || read < 40 ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[12..]) == 0)
            return float.NaN;
        short temperature = BinaryPrimitives.ReadInt16LittleEndian(data[26..]);
        return temperature is > -100 and < 200 ? temperature : float.NaN;
    }

    public void Dispose()
    {
        _emi.Dispose();
        _temperature.Dispose();
        _fans.Dispose();
        _cpu.Dispose();
        _disk.Dispose();
        if (_nvme != -1) WindowsDeviceIo.CloseHandle(_nvme);
        if (_game != 0) WindowsDeviceIo.CloseHandle(_game);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorTimes { public long Idle, Kernel, User, Dpc, Interrupt; public uint InterruptCount; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInfo
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemory
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSet, WorkingSet, QuotaPeakPagedPool, QuotaPagedPool, QuotaPeakNonPagedPool, QuotaNonPagedPool, Pagefile, PeakPagefile;
    }

    // Sensor-thread-owned handles. Native functions borrow stack outputs or pinned managed buffers synchronously.
    private static partial class Native
    {
        [LibraryImport("ntdll.dll")]
        public static partial int NtQuerySystemInformation(int type, ProcessorTimes* output, uint size, out uint written);
        [LibraryImport("kernel32.dll")] public static partial uint GetActiveProcessorCount(ushort group);
        [LibraryImport("kernel32.dll")] public static partial int GlobalMemoryStatusEx(ref MemoryStatus info);
        [LibraryImport("kernel32.dll")] public static partial int K32GetPerformanceInfo(out PerformanceInfo info, uint size);
        [LibraryImport("kernel32.dll")] public static partial nint OpenProcess(uint access, int inherit, uint processId);
        [LibraryImport("kernel32.dll")] public static partial int K32GetProcessMemoryInfo(nint handle, out ProcessMemory info, uint size);
    }
}
