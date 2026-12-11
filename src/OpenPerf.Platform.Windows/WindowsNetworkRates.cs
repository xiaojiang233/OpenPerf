using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenPerf.Platform.Windows;

internal sealed unsafe partial class WindowsNetworkRates
{
    private ulong _luid, _received, _sent;
    private long _timestamp;

    public (double Receive, double Send) Read()
    {
        // IP Helper owns the table until FreeMibTable. No native pointer survives this sensor-thread call.
        if (GetIfTable2(out nint table) != 0)
        {
            _timestamp = 0;
            return (double.NaN, double.NaN);
        }

        try
        {
            var rows = (Row*)((byte*)table + 8); // ULONG count followed by an 8-byte aligned row.
            uint count = *(uint*)table;
            Row* selected = null;
            for (uint i = 0; i < count; i++)
            {
                Row* row = rows + i;
                if (row->OperStatus != 1 || row->Type is not (6 or 71) || (row->Flags & 1) == 0)
                    continue;
                if (selected is null || row->Luid == _luid)
                    selected = row;
            }

            if (selected is null)
            {
                _timestamp = 0;
                return (double.NaN, double.NaN);
            }

            long now = Stopwatch.GetTimestamp();
            double rx = double.NaN, tx = double.NaN;
            if (_timestamp != 0 && selected->Luid == _luid && selected->InOctets >= _received && selected->OutOctets >= _sent)
            {
                double seconds = Stopwatch.GetElapsedTime(_timestamp, now).TotalSeconds;
                if (seconds is > 0 and <= 5)
                {
                    rx = (selected->InOctets - _received) / seconds;
                    tx = (selected->OutOctets - _sent) / seconds;
                }
            }
            _luid = selected->Luid;
            _received = selected->InOctets;
            _sent = selected->OutOctets;
            _timestamp = now;
            return (rx, tx);
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Row
    {
        public ulong Luid;
        public uint Index;
        public Guid InterfaceGuid;
        public fixed char Alias[257], Description[257];
        public uint AddressLength;
        public fixed byte Address[32], PermanentAddress[32];
        public uint Mtu, Type, TunnelType, MediaType, PhysicalMedium, AccessType, DirectionType;
        public byte Flags;
        public uint OperStatus, AdminStatus, MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitSpeed, ReceiveSpeed;
        public ulong InOctets, InUcastPkts, InNonUcastPkts, InDiscards, InErrors, InUnknownProtos;
        public ulong InUcastOctets, InMulticastOctets, InBroadcastOctets;
        public ulong OutOctets, OutUcastPkts, OutNonUcastPkts, OutDiscards, OutErrors;
        public ulong OutUcastOctets, OutMulticastOctets, OutBroadcastOctets, OutQueueLength;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetIfTable2(out nint table);
    [LibraryImport("iphlpapi.dll")]
    private static partial void FreeMibTable(nint table);
}
