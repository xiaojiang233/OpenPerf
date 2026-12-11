using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

// The frame worker owns the session, query and reusable buffer until Dispose.
public sealed partial class PresentMonFrameCollector : IFrameCollector
{
    private const int BatchSize = 256;
    private const int Success = 0;
    private const int InvalidPid = 6;
    private const int AlreadyTracking = 7;
    private const uint SwapChainAddress = 1;
    private const uint CpuStartQpc = 7;
    private const uint CpuFrameTime = 8;

    private readonly uint _configuredPid;
    private nint _session;
    private nint _query;
    private nint _serviceDirectory;
    private uint _trackedPid;
    private uint _preferredPid;
    private int _stride;
    private int _timeOffset;
    private int _durationOffset;
    private int _swapChainOffset;
    private byte[]? _buffer;
    private long _nextTargetCheck;
    private ulong _selectedSwapChain;
    private long _lastChainFrame;
    private bool _presentMonActive;
    private IFrameCollector? _fallback;

    public PresentMonFrameCollector(MonitorConfig config)
    {
        _configuredPid = config.TargetProcessId;
        if (config.ForceSimulatedFrames)
        {
            _fallback = new SimulatedFrameCollector();
            return;
        }

        try
        {
            string serviceDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Intel", "PresentMonSharedService");
            if (Directory.Exists(serviceDirectory))
                _serviceDirectory = Native.AddDllDirectory(serviceDirectory);
            if (!Initialize())
                UseNativeEtwFallback();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            UseNativeEtwFallback();
        }
    }

    public FrameSource Source => _fallback?.Source ?? (_presentMonActive ? FrameSource.PresentMon : FrameSource.Unavailable);

    public void SetPreferredProcessId(uint processId)
    {
        _preferredPid = processId;
        if (_fallback is WindowsEtwFrameCollector etw)
            etw.SetPreferredProcessId(processId);
    }

    private unsafe bool Initialize()
    {
        // Stack query elements are populated synchronously. The API owns the returned handles.
        if (Native.GetApiVersion(out ApiVersion version) != Success || version.Major != 3 ||
            Native.OpenSession(out _session) != Success)
            return false;

        QueryElement* elements = stackalloc QueryElement[3]
        {
            new() { Metric = SwapChainAddress },
            new() { Metric = CpuStartQpc },
            new() { Metric = CpuFrameTime }
        };
        if (Native.RegisterFrameQuery(_session, out _query, elements, 3, out uint stride) != Success ||
            stride < 24 || stride > 4096)
            return false;

        for (int i = 0; i < 3; i++)
        {
            if (elements[i].Size != sizeof(ulong) || elements[i].Offset > stride - sizeof(ulong))
                return false;
        }

        _stride = (int)stride;
        _swapChainOffset = (int)elements[0].Offset;
        _timeOffset = (int)elements[1].Offset;
        _durationOffset = (int)elements[2].Offset;
        _buffer = new byte[BatchSize * _stride];
        _presentMonActive = true;
        return true;
    }

    public unsafe int Collect(Span<FrameSample> destination)
    {
        if (_fallback is not null)
            return _fallback.Collect(destination);

        long now = Stopwatch.GetTimestamp();
        if (!_presentMonActive || destination.IsEmpty)
            return 0;

        if (now >= _nextTargetCheck)
        {
            _nextTargetCheck = now + Stopwatch.Frequency / 2;
            UpdateTarget();
        }

        if (_trackedPid == 0)
            return 0;

        uint count = (uint)Math.Min(BatchSize, destination.Length);
        int status;
        // The managed byte array is pinned only during this synchronous call. PresentMon never retains it.
        fixed (byte* blobs = _buffer!)
            status = Native.ConsumeFrames(_query, _trackedPid, blobs, ref count);

        if (status == InvalidPid)
        {
            StopTracking();
            return 0;
        }

        if (status != Success)
        {
            UseNativeEtwFallback();
            return 0;
        }

        if (now - _lastChainFrame > Stopwatch.Frequency * 2)
            _selectedSwapChain = 0;

        int written = 0;
        for (int i = 0; i < (int)count; i++)
        {
            ReadOnlySpan<byte> blob = _buffer.AsSpan(i * _stride, _stride);
            ulong swapChain = MemoryMarshal.Read<ulong>(blob[_swapChainOffset..]);
            long ticks = MemoryMarshal.Read<long>(blob[_timeOffset..]);
            float milliseconds = (float)MemoryMarshal.Read<double>(blob[_durationOffset..]);
            if (ticks <= 0 || !float.IsFinite(milliseconds) || milliseconds <= 0 ||
                (_selectedSwapChain != 0 && swapChain != _selectedSwapChain))
                continue;

            _selectedSwapChain = swapChain;
            _lastChainFrame = now;
            destination[written++] = new(ticks, _trackedPid, milliseconds, FrameSource.PresentMon);
        }

        return written;
    }

    private void UpdateTarget()
    {
        uint pid = _configuredPid != 0 ? _configuredPid : _preferredPid;
        if (pid == 0)
        {
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            if (pid == (uint)Environment.ProcessId)
                return;
        }

        if (pid == _trackedPid)
            return;

        StopTracking();
        if (pid != 0 && Native.StartTracking(_session, pid) is Success or AlreadyTracking)
            _trackedPid = pid;
    }

    private void UseNativeEtwFallback()
    {
        Dispose();
        try
        {
            var etw = new WindowsEtwFrameCollector(_configuredPid);
            etw.SetPreferredProcessId(_preferredPid);
            _fallback = etw;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Native ETW frame collector unavailable: {error.Message}");
            _fallback = null;
        }
    }

    private void StopTracking()
    {
        if (_trackedPid != 0)
        {
            Native.StopTracking(_session, _trackedPid);
            _trackedPid = 0;
        }

        _selectedSwapChain = 0;
    }

    public void Dispose()
    {
        _presentMonActive = false;
        _buffer = null;
        StopTracking();
        if (_query != 0)
        {
            Native.FreeFrameQuery(_query);
            _query = 0;
        }
        if (_session != 0)
        {
            Native.CloseSession(_session);
            _session = 0;
        }
        if (_serviceDirectory != 0)
        {
            Native.RemoveDllDirectory(_serviceDirectory);
            _serviceDirectory = 0;
        }
        if (_fallback is not null)
        {
            _fallback.Dispose();
            _fallback = null;
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct ApiVersion { public ushort Major; }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryElement
    {
        public uint Metric;
        public uint Stat;
        public uint DeviceId;
        public uint ArrayIndex;
        public ulong Offset;
        public ulong Size;
    }

    // Synchronous ABI calls on the owning frame thread. Pointers are borrowed for one call only.
    private static partial class Native
    {
        private const string Api = "PresentMonAPI2.dll";
        private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory |
            DllImportSearchPath.UserDirectories | DllImportSearchPath.System32;

        // The loader copies the directory name and returns a cookie that stays valid until collector disposal.
        [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial nint AddDllDirectory(string directory);
        [LibraryImport("kernel32.dll")]
        public static partial int RemoveDllDirectory(nint cookie);

        [LibraryImport(Api, EntryPoint = "pmGetApiVersion"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int GetApiVersion(out ApiVersion version);
        [LibraryImport(Api, EntryPoint = "pmOpenSession"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int OpenSession(out nint session);
        [LibraryImport(Api, EntryPoint = "pmCloseSession"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int CloseSession(nint session);
        [LibraryImport(Api, EntryPoint = "pmStartTrackingProcess"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int StartTracking(nint session, uint processId);
        [LibraryImport(Api, EntryPoint = "pmStopTrackingProcess"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int StopTracking(nint session, uint processId);
        [LibraryImport(Api, EntryPoint = "pmRegisterFrameQuery"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static unsafe partial int RegisterFrameQuery(nint session, out nint query,
            QueryElement* elements, ulong length, out uint stride);
        [LibraryImport(Api, EntryPoint = "pmConsumeFrames"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static unsafe partial int ConsumeFrames(nint query, uint processId, byte* buffer, ref uint count);
        [LibraryImport(Api, EntryPoint = "pmFreeFrameQuery"), DefaultDllImportSearchPaths(Search)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int FreeFrameQuery(nint query);
        [LibraryImport("user32.dll")]
        public static partial nint GetForegroundWindow();
        [LibraryImport("user32.dll")]
        public static partial uint GetWindowThreadProcessId(nint window, out uint processId);
    }
}
