using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

/// <summary>
/// Real-time Windows ETW frame collector listening directly to DXGI, D3D9, and DxgKrnl Present events
/// without requiring an external PresentMon Shared Service installation.
/// </summary>
public sealed unsafe partial class WindowsEtwFrameCollector : IFrameCollector
{
    private const uint ErrorSuccess = 0;
    private const uint ErrorMoreData = 234;
    private const uint ErrorWmiInstanceNotFound = 4201;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelVerbose = 5;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeRawTimestamp = 0x00001000;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const uint EnableTraceParametersVersion2 = 2;
    private const uint EventFilterTypeEventId = 0x80000200;
    private const ulong InvalidTraceHandle = ulong.MaxValue;

    private const ushort DxgiPresentStartId = 42;
    private const ushort DxgiPresentMpoStartId = 55;
    private const ushort D3d9PresentStartId = 1;
    private const ushort DxgKrnlBlitId = 166;
    private const ushort DxgKrnlPresentHistoryStartId = 171;
    private const ushort DxgKrnlPresentId = 184;
    private const ushort DxgKrnlPresentHistoryDetailedStartId = 215;
    private const ushort DxgKrnlPresentMpoId = 251;
    private const uint DxgiPresentTestFlag = 0x1;

    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3d9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DxgKrnlProvider = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    private readonly uint _configuredPid;
    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly RingBuffer<RawPresent> _queue = new(8192);
    private readonly string _sessionName;
    private readonly byte[] _propertiesBuffer;
    private readonly Thread _traceThread;

    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidTraceHandle;
    private nint _loggerNamePtr;
    private GCHandle _selfHandle;
    private bool _disposed;

    // Written by Collect() on the frame thread, read by ProcessTrace() callback.
    private uint _targetPid;
    private uint _preferredPid;
    private long _nextTargetCheck;

    // Frame-thread tracking state for the currently selected swapchain.
    private uint _trackedPid;
    private ulong _selectedSwapChain;
    private PresentTier _selectedTier;
    private long _lastChainEventTicks;
    private long _lastPresentTicks;
    private long _lastUserModeApiTicks;
    private long _lastKernelPresentTicks;
    private long _lastKernelBlitTicks;

    public WindowsEtwFrameCollector(uint targetProcessId)
    {
        _configuredPid = targetProcessId;
        _targetPid = targetProcessId;
        _sessionName = $"OpenPerf.EtwFrames.{Environment.ProcessId}";
        _propertiesBuffer = new byte[sizeof(EventTraceProperties) + 1024];

        try
        {
            StartSession();
            _traceThread = new Thread(RunProcessTrace)
            {
                IsBackground = true,
                Name = "OpenPerf ETW frames",
                Priority = ThreadPriority.AboveNormal
            };
            _traceThread.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public FrameSource Source => FrameSource.PresentMon;

    public void SetPreferredProcessId(uint processId) => Volatile.Write(ref _preferredPid, processId);

    public int Collect(Span<FrameSample> destination)
    {
        long now = Stopwatch.GetTimestamp();
        if (now >= _nextTargetCheck)
        {
            _nextTargetCheck = now + Stopwatch.Frequency / 4;
            UpdateTargetPid();
        }

        uint activePid = Volatile.Read(ref _targetPid);
        if (activePid != _trackedPid)
        {
            _trackedPid = activePid;
            _selectedSwapChain = 0;
            _selectedTier = PresentTier.None;
            _lastChainEventTicks = 0;
            _lastPresentTicks = 0;
            _lastUserModeApiTicks = 0;
            _lastKernelPresentTicks = 0;
            _lastKernelBlitTicks = 0;
        }

        if (_lastChainEventTicks != 0 && now - _lastChainEventTicks > Stopwatch.Frequency * 2)
        {
            _selectedSwapChain = 0;
            _selectedTier = PresentTier.None;
            _lastPresentTicks = 0;
        }

        int written = 0;
        while (_queue.TryRead(out RawPresent ev))
        {
            if (ev.ProcessId != _trackedPid)
                continue;

            // Strict 4-tier deduplication:
            // UserModeApi (DXGI/D3D9) > KernelPresent (DxgKrnl 184/251) > KernelBlit (166) > KernelHistory (215/171).
            if (ev.Tier == PresentTier.UserModeApi)
            {
                _lastUserModeApiTicks = ev.TimestampTicks;
            }
            else if (ev.Tier == PresentTier.KernelPresent)
            {
                if (_lastUserModeApiTicks != 0 && ev.TimestampTicks - _lastUserModeApiTicks < Stopwatch.Frequency * 2)
                    continue;
                _lastKernelPresentTicks = ev.TimestampTicks;
            }
            else if (ev.Tier == PresentTier.KernelBlit)
            {
                if ((_lastUserModeApiTicks != 0 && ev.TimestampTicks - _lastUserModeApiTicks < Stopwatch.Frequency * 2) ||
                    (_lastKernelPresentTicks != 0 && ev.TimestampTicks - _lastKernelPresentTicks < Stopwatch.Frequency * 2))
                {
                    continue;
                }
                _lastKernelBlitTicks = ev.TimestampTicks;
            }
            else if ((_lastUserModeApiTicks != 0 && ev.TimestampTicks - _lastUserModeApiTicks < Stopwatch.Frequency * 2) ||
                     (_lastKernelPresentTicks != 0 && ev.TimestampTicks - _lastKernelPresentTicks < Stopwatch.Frequency * 2) ||
                     (_lastKernelBlitTicks != 0 && ev.TimestampTicks - _lastKernelBlitTicks < Stopwatch.Frequency * 2))
            {
                continue;
            }

            if (_selectedSwapChain == 0 || ev.Tier < _selectedTier)
            {
                _selectedSwapChain = ev.SwapChain;
                _selectedTier = ev.Tier;
                _lastPresentTicks = ev.TimestampTicks;
                _lastChainEventTicks = now;
                continue;
            }

            if (ev.SwapChain != _selectedSwapChain)
                continue;

            _lastChainEventTicks = now;
            if (_lastPresentTicks > 0 && ev.TimestampTicks > _lastPresentTicks)
            {
                float ms = (float)Stopwatch.GetElapsedTime(_lastPresentTicks, ev.TimestampTicks).TotalMilliseconds;
                _lastPresentTicks = ev.TimestampTicks;
                if (float.IsFinite(ms) && ms > 0 && ms <= 2000f && written < destination.Length)
                    destination[written++] = new FrameSample(ev.TimestampTicks, _trackedPid, ms, FrameSource.PresentMon);
            }
            else
            {
                _lastPresentTicks = ev.TimestampTicks;
            }

            if (written == destination.Length)
                break;
        }

        return written;
    }

    private void UpdateTargetPid()
    {
        if (_configuredPid != 0)
        {
            Volatile.Write(ref _targetPid, _configuredPid);
            return;
        }

        uint preferred = Volatile.Read(ref _preferredPid);
        if (preferred != 0)
        {
            Volatile.Write(ref _targetPid, preferred);
            return;
        }

        uint pid = WindowsGameDetector.ResolveForegroundPid(_selfPid);
        if (pid != 0)
            Volatile.Write(ref _targetPid, pid);
    }

    private void StartSession()
    {
        StopOrphanedOpenPerfSessions();

        fixed (byte* buf = _propertiesBuffer)
        {
            EventTraceProperties* props = (EventTraceProperties*)buf;
            InitializeProperties(props, _propertiesBuffer.Length);

            // Stop any orphaned trace session with the same name from a prior crashed instance.
            _ = Native.ControlTraceW(0, _sessionName, props, EventTraceControlStop);

            InitializeProperties(props, _propertiesBuffer.Length);
            uint err = Native.StartTraceW(out ulong session, _sessionName, props);
            if (err != ErrorSuccess)
                throw new InvalidOperationException($"StartTraceW failed with Win32 error {err}.");
            _sessionHandle = session;
        }

        // Enable DXGI (DX10/11/12/D2D/ANGLE), D3D9, and DxgKrnl (OpenGL Blit/Present, Vulkan MPO, PresentHistory) with kernel Event ID filters.
        uint dxgiErr = EnableProviderWithFilter(DxgiProvider, 0x8000000000000002UL, DxgiPresentStartId, DxgiPresentMpoStartId);
        uint d3d9Err = EnableProviderWithFilter(D3d9Provider, 0x8000000000000002UL, D3d9PresentStartId);
        uint dxgErr = EnableProviderWithFilter(
            DxgKrnlProvider,
            0x08000001UL,
            DxgKrnlBlitId,
            DxgKrnlPresentHistoryStartId,
            DxgKrnlPresentId,
            DxgKrnlPresentHistoryDetailedStartId,
            DxgKrnlPresentMpoId);

        if (dxgiErr != ErrorSuccess && d3d9Err != ErrorSuccess && dxgErr != ErrorSuccess)
            throw new InvalidOperationException($"EnableTraceEx2 failed (DXGI={dxgiErr}, D3D9={d3d9Err}, DxgKrnl={dxgErr}).");

        _selfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
        _loggerNamePtr = Marshal.StringToHGlobalUni(_sessionName);

        var logfile = new EventTraceLogfileW
        {
            LoggerName = _loggerNamePtr,
            ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeRawTimestamp | ProcessTraceModeEventRecord,
            EventRecordCallback = (nint)(delegate* unmanaged[Stdcall]<EventRecord*, void>)&OnEventRecord,
            Context = GCHandle.ToIntPtr(_selfHandle)
        };

        _traceHandle = Native.OpenTraceW(ref logfile);
        if (_traceHandle == InvalidTraceHandle)
            throw new InvalidOperationException($"OpenTraceW failed with Win32 error {Marshal.GetLastWin32Error()}.");
    }

    private uint EnableProviderWithFilter(Guid provider, ulong keywords, params ReadOnlySpan<ushort> eventIds)
    {
        int filterBytes = sizeof(EventFilterEventIdHeader) + eventIds.Length * sizeof(ushort);
        byte* filterMem = stackalloc byte[filterBytes];
        EventFilterEventIdHeader* hdr = (EventFilterEventIdHeader*)filterMem;
        hdr->FilterIn = 1;
        hdr->Reserved = 0;
        hdr->Count = (ushort)eventIds.Length;
        ushort* idsPtr = (ushort*)(filterMem + sizeof(EventFilterEventIdHeader));
        for (int i = 0; i < eventIds.Length; i++)
            idsPtr[i] = eventIds[i];

        EventFilterDescriptor desc = new()
        {
            Ptr = (ulong)filterMem,
            Size = (uint)filterBytes,
            Type = EventFilterTypeEventId
        };

        EnableTraceParameters parameters = new()
        {
            Version = EnableTraceParametersVersion2,
            FilterDescCount = 1,
            EnableFilterDesc = &desc
        };

        return Native.EnableTraceEx2(
            _sessionHandle,
            in provider,
            EventControlCodeEnableProvider,
            TraceLevelVerbose,
            keywords,
            0,
            0,
            in parameters);
    }

    private void RunProcessTrace()
    {
        ulong handle = _traceHandle;
        if (handle != InvalidTraceHandle)
            _ = Native.ProcessTrace(&handle, 1, 0, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnEventRecord(EventRecord* rec)
    {
        if (rec is null || rec->UserContext == 0)
            return;

        if (GCHandle.FromIntPtr(rec->UserContext).Target is not WindowsEtwFrameCollector collector)
            return;

        uint pid = rec->EventHeader.ProcessId;
        uint targetPid = Volatile.Read(ref collector._targetPid);
        if (targetPid == 0 || pid != targetPid)
            return;

        ushort id = rec->EventHeader.EventDescriptor.Id;
        Guid provider = rec->EventHeader.ProviderId;
        ulong chain;
        PresentTier tier;

        if (provider == DxgiProvider)
        {
            if (id is not (DxgiPresentStartId or DxgiPresentMpoStartId) || rec->UserDataLength < (ushort)nint.Size)
                return;

            if (id == DxgiPresentStartId && rec->UserDataLength >= (ushort)(nint.Size + sizeof(uint)))
            {
                uint flags = Unsafe.ReadUnaligned<uint>(rec->UserData + nint.Size);
                if ((flags & DxgiPresentTestFlag) != 0)
                    return;
            }

            chain = ReadPointer(rec->UserData);
            tier = PresentTier.UserModeApi;
        }
        else if (provider == D3d9Provider)
        {
            if (id != D3d9PresentStartId || rec->UserDataLength < (ushort)nint.Size)
                return;

            chain = ReadPointer(rec->UserData);
            tier = PresentTier.UserModeApi;
        }
        else if (provider == DxgKrnlProvider)
        {
            if (id == DxgKrnlBlitId)
            {
                if (rec->UserDataLength < (ushort)(4 * nint.Size + 12))
                    return;

                ulong hwnd = ReadPointer(rec->UserData);
                uint bSubmit = Unsafe.ReadUnaligned<uint>(rec->UserData + 4 * nint.Size + 8);
                if (hwnd == 0 || bSubmit == 0)
                    return;

                chain = hwnd;
                tier = PresentTier.KernelBlit;
            }
            else if (id == DxgKrnlPresentId)
            {
                if (rec->UserDataLength < (ushort)(sizeof(uint) + nint.Size))
                    return;

                ulong hwnd = ReadPointer(rec->UserData + sizeof(uint));
                chain = hwnd != 0 ? hwnd : Unsafe.ReadUnaligned<uint>(rec->UserData);
                tier = PresentTier.KernelPresent;
            }
            else if (id == DxgKrnlPresentMpoId)
            {
                if (rec->UserDataLength < (ushort)sizeof(uint))
                    return;

                chain = 0x8000_0000_0000_0000UL | Unsafe.ReadUnaligned<uint>(rec->UserData);
                tier = PresentTier.KernelPresent;
            }
            else if (id is DxgKrnlPresentHistoryDetailedStartId or DxgKrnlPresentHistoryStartId)
            {
                if (rec->UserDataLength < (ushort)nint.Size)
                    return;

                ulong hAdapter = ReadPointer(rec->UserData);
                chain = 0x4000_0000_0000_0000UL | (hAdapter & 0x3FFF_FFFF_FFFF_FFFFUL);
                tier = PresentTier.KernelHistory;
            }
            else
            {
                return;
            }
        }
        else
        {
            return;
        }

        if (chain == 0)
            chain = 1;

        var sample = new RawPresent(pid, chain, rec->EventHeader.TimeStamp, tier);
        collector._queue.TryWrite(in sample);
    }

    private static ulong ReadPointer(byte* ptr) =>
        nint.Size == 8 ? Unsafe.ReadUnaligned<ulong>(ptr) : Unsafe.ReadUnaligned<uint>(ptr);

    private static void InitializeProperties(EventTraceProperties* props, int bufferLength)
    {
        new Span<byte>(props, bufferLength).Clear();
        props->Wnode.BufferSize = (uint)bufferLength;
        props->Wnode.Flags = WnodeFlagTracedGuid;
        props->Wnode.ClientContext = 1; // QueryPerformanceCounter
        props->LogFileMode = EventTraceRealTimeMode;
        props->BufferSize = 64;
        props->MinimumBuffers = 4;
        props->MaximumBuffers = 32;
        props->FlushTimer = 1;
        props->LoggerNameOffset = (uint)sizeof(EventTraceProperties);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_traceHandle != InvalidTraceHandle)
        {
            _ = Native.CloseTrace(_traceHandle);
            _traceHandle = InvalidTraceHandle;
        }

        if (_sessionHandle != 0)
        {
            fixed (byte* buf = _propertiesBuffer)
            {
                EventTraceProperties* props = (EventTraceProperties*)buf;
                InitializeProperties(props, _propertiesBuffer.Length);
                uint status = Native.ControlTraceW(_sessionHandle, null, props, EventTraceControlStop);
                if (status is not (ErrorSuccess or ErrorWmiInstanceNotFound))
                {
                    InitializeProperties(props, _propertiesBuffer.Length);
                    status = Native.ControlTraceW(0, _sessionName, props, EventTraceControlStop);
                    if (status is not (ErrorSuccess or ErrorWmiInstanceNotFound))
                        Console.Error.WriteLine($"Could not stop ETW session {_sessionName}: Win32 error {status}.");
                }
            }
            _sessionHandle = 0;
        }

        // CloseTrace can complete asynchronously while queued callbacks still own the context.
        if (_traceThread is { IsAlive: true })
            _traceThread.Join();

        if (_loggerNamePtr != 0)
        {
            Marshal.FreeHGlobal(_loggerNamePtr);
            _loggerNamePtr = 0;
        }

        if (_selfHandle.IsAllocated)
            _selfHandle.Free();
    }

    private void StopOrphanedOpenPerfSessions()
    {
        uint capacity = 64;
        while (true)
        {
            uint required = StopOrphanedOpenPerfSessions(capacity);
            if (required <= capacity)
                return;
            capacity = required;
        }
    }

    private uint StopOrphanedOpenPerfSessions(uint capacity)
    {
        const string Prefix = "OpenPerf.EtwFrames.";
        int propsSize = sizeof(EventTraceProperties);
        int entryStride = propsSize + 2048;
        int bufferSize = checked((int)capacity * entryStride);
        var pointers = new nint[capacity];
        byte* block = (byte*)NativeMemory.AllocZeroed((nuint)bufferSize);
        try
        {
            for (int i = 0; i < pointers.Length; i++)
            {
                EventTraceProperties* item = (EventTraceProperties*)(block + i * entryStride);
                item->Wnode.BufferSize = (uint)entryStride;
                item->LoggerNameOffset = (uint)propsSize;
                item->LogFileNameOffset = (uint)(propsSize + 1024);
                pointers[i] = (nint)item;
            }

            uint status, count;
            fixed (nint* array = pointers)
                status = Native.QueryAllTracesW((EventTraceProperties**)array, capacity, out count);
            if (status == ErrorMoreData)
                return count;
            if (status != ErrorSuccess)
                return 0;

            uint limit = Math.Min(count, capacity);
            for (uint i = 0; i < limit; i++)
            {
                EventTraceProperties* item = (EventTraceProperties*)pointers[i];
                if (item->LoggerNameOffset == 0 || item->LoggerNameOffset >= (uint)entryStride)
                    continue;

                string? name = Marshal.PtrToStringUni((nint)((byte*)item + item->LoggerNameOffset));
                if (name is null || !name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!uint.TryParse(name.AsSpan(Prefix.Length), out uint ownerPid) || ownerPid == _selfPid)
                    continue;

                if (!IsProcessAlive(ownerPid))
                {
                    InitializeProperties(item, entryStride);
                    _ = Native.ControlTraceW(0, name, item, EventTraceControlStop);
                }
            }
        }
        finally
        {
            NativeMemory.Free(block);
        }
        return 0;
    }

    private static bool IsProcessAlive(uint pid)
    {
        const uint ProcessQueryLimitedInformation = 0x1000;
        const uint StillActive = 259;
        nint process = Native.OpenProcess(ProcessQueryLimitedInformation, 0, pid);
        if (process == 0)
            return Marshal.GetLastWin32Error() == 5; // ERROR_ACCESS_DENIED => process is still alive at higher privilege.

        try
        {
            return Native.GetExitCodeProcess(process, out uint code) == 0 || code == StillActive;
        }
        finally
        {
            _ = Native.CloseHandle(process);
        }
    }

    private enum PresentTier : byte { None = 0, UserModeApi = 1, KernelPresent = 2, KernelBlit = 3, KernelHistory = 4 }

    private readonly record struct RawPresent(uint ProcessId, ulong SwapChain, long TimestampTicks, PresentTier Tier);

    [StructLayout(LayoutKind.Sequential)]
    private struct WnodeHeader
    {
        public uint BufferSize, ProviderId, HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTraceProperties
    {
        public WnodeHeader Wnode;
        public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
        public nint LoggerThreadId;
        public uint LogFileNameOffset, LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventDescriptor
    {
        public ushort Id;
        public byte Version, Channel, Level, Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventHeader
    {
        public ushort Size, HeaderType, Flags, EventProperty;
        public uint ThreadId, ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EventDescriptor EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventRecord
    {
        public EventHeader EventHeader;
        public uint BufferContext;
        public ushort ExtendedDataCount, UserDataLength;
        public nint ExtendedData;
        public byte* UserData;
        public nint UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventFilterDescriptor
    {
        public ulong Ptr;
        public uint Size;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventFilterEventIdHeader
    {
        public byte FilterIn;
        public byte Reserved;
        public ushort Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnableTraceParameters
    {
        public uint Version;
        public uint EnableProperty;
        public uint ControlFlags;
        public Guid SourceId;
        public EventFilterDescriptor* EnableFilterDesc;
        public uint FilterDescCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTraceHeader
    {
        public ushort Size, FieldTypeFlags;
        public uint Version, ThreadId, ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public ulong ProcessorTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTrace
    {
        public EventTraceHeader Header;
        public uint InstanceId, ParentInstanceId;
        public Guid ParentGuid;
        public nint MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceLogfileHeader
    {
        public uint BufferSize, Version, ProviderVersion, NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution, MaximumFileSize, LogFileMode, BuffersWritten;
        public Guid LogInstanceGuid;
        public nint LoggerName, LogFileName;
        public TimeZoneInfoNative TimeZone;
        public long BootTime, PerfFreq, StartTime;
        public uint ReservedFlags, BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, Size = 172)]
    private struct TimeZoneInfoNative;

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTraceLogfileW
    {
        public nint LogFileName;
        public nint LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EventTrace CurrentEvent;
        public TraceLogfileHeader LogfileHeader;
        public nint BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public nint EventRecordCallback;
        public uint IsKernelTrace;
        public nint Context;
    }

    private static partial class Native
    {
        [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint StartTraceW(out ulong sessionHandle, string instanceName, EventTraceProperties* properties);

        [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint ControlTraceW(ulong sessionHandle, string? instanceName, EventTraceProperties* properties, uint controlCode);

        [LibraryImport("advapi32.dll")]
        public static partial uint EnableTraceEx2(
            ulong traceHandle,
            in Guid providerId,
            uint controlCode,
            byte level,
            ulong matchAnyKeyword,
            ulong matchAllKeyword,
            uint timeout,
            in EnableTraceParameters enableParameters);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        public static partial ulong OpenTraceW(ref EventTraceLogfileW logfile);

        [LibraryImport("advapi32.dll")]
        public static partial uint ProcessTrace(ulong* handleArray, uint handleCount, nint startTime, nint endTime);

        [LibraryImport("advapi32.dll")]
        public static partial uint CloseTrace(ulong traceHandle);

        [LibraryImport("advapi32.dll")]
        public static partial uint QueryAllTracesW(EventTraceProperties** propertyArray, uint propertyArrayCount, out uint loggerCount);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial nint OpenProcess(uint desiredAccess, int inheritHandle, uint processId);

        [LibraryImport("kernel32.dll")]
        public static partial int GetExitCodeProcess(nint process, out uint exitCode);

        [LibraryImport("kernel32.dll")]
        public static partial int CloseHandle(nint handle);
    }
}
