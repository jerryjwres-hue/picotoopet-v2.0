using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace PicotooPet.Desktop.Services.ProductionReference;

internal enum PreparedDirectorRuntimePhase { BeforePermit, Startup, Ready }

/// <summary>Read-only, PID-scoped Windows endpoint observations. This is not an OS networking
/// sandbox. A missing or ambiguous table, unexpected owner/port/address, or UDP fails closed.
/// The actual caller must retain and verify its own process handle/image and continuously recheck.</summary>
internal static class PreparedDirectorRuntimeNetworkOwnership
{
    private const int Port=8190,LegacyPort=8188;
    private const int AddressFamilyIpv4=2,AddressFamilyIpv6=23;
    private const int TcpTableOwnerPidAll=5,UdpTableOwnerPid=1;
    private const uint ErrorInsufficientBuffer=122;
    private const int MaximumTableBytes=16<<20,MaximumRows=250000;
    private const uint Listen=2;

    internal static void RequirePortsIdle()
    {
        foreach(var row in TcpRows())
            Require(row.State!=Listen || row.Port is not (Port or LegacyPort));
    }

    internal static void RequireOwned(int pid,PreparedDirectorRuntimePhase phase)
    {
        Require(pid>0 && phase is PreparedDirectorRuntimePhase.BeforePermit or PreparedDirectorRuntimePhase.Startup or PreparedDirectorRuntimePhase.Ready);
        var listenerCount=0;
        foreach(var row in TcpRows())
        {
            // Existing 8188/8190 listeners cannot be adopted or allowed to coexist with
            // this owned fixed renderer, even on another address family/interface.
            if(row.State==Listen && row.Port is Port or LegacyPort)
                Require(row.Owner==(uint)pid && row.Port==Port);
            if(row.Owner!=(uint)pid)continue;
            Require(phase!=PreparedDirectorRuntimePhase.BeforePermit);
            RequireTcpEndpoint(row.Local,row.Port,row.Remote,row.RemotePort,row.State);
            if(row.State==Listen)listenerCount++;
        }
        Require(listenerCount<=1 && (phase!=PreparedDirectorRuntimePhase.Ready || listenerCount==1));
        foreach(var row in UdpRows())Require(row.Owner!=(uint)pid);
    }

    // Candidate readiness only: a connected peer must be the exact retained parent
    // process, not an unrelated local caller. This remains a sampled endpoint observation.
    internal static bool HasOwnedListener(int pid)
    {
        RequireOwned(pid,PreparedDirectorRuntimePhase.Startup);
        return TcpRows().Any(row=>row.Owner==(uint)pid && row.Port==Port && row.State==Listen && row.Local.Equals(IPAddress.Loopback));
    }
    internal static void RequireCandidateParentPeer(int pid,int parentPid)
    {
        Require(pid>0 && parentPid>0 && pid!=parentPid);
        var rows=TcpRows().ToArray();
        foreach(var row in rows)
        {
            if(row.Owner!=(uint)pid || row.State==Listen || row.State is 11 or 12)continue;
            Require(rows.Any(peer=>peer.Owner==(uint)parentPid && peer.Local.Equals(row.Remote)
                && peer.Remote.Equals(row.Local) && peer.Port==row.RemotePort && peer.RemotePort==row.Port
                && peer.State is >=4 and <=10));
        }
    }
    // Direct real row validation is reused by the bounded byte-table parser and the
    // pure isolated address-shape negatives. No external peer is ever dialed for testing.
    internal static void RequireTcpEndpoint(IPAddress local,int localPort,IPAddress remote,int remotePort,uint state)
    {
        Require(local.Equals(IPAddress.Loopback) && localPort==Port);
        if(state==Listen)
            Require(remote.Equals(IPAddress.Any) && remotePort==0);
        else
            Require(state is >=4 and <=12 && remote.Equals(IPAddress.Loopback) && remotePort is >0 and <=65535);
    }

    private static IEnumerable<TcpRow> TcpRows()
    {
        var table=ReadTable(true,false);
        foreach(var index in Rows(table,24))
        {
            var start=4+index*24;
            yield return new(new IPAddress(table.AsSpan(start+4,4)),PortAt(table,start+8),
                new IPAddress(table.AsSpan(start+12,4)),PortAt(table,start+16),
                UIntAt(table,start),UIntAt(table,start+20));
        }
        table=ReadTable(true,true);
        foreach(var index in Rows(table,56))
        {
            var start=4+index*56;
            yield return new(new IPAddress(table.AsSpan(start,16)),PortAt(table,start+20),
                new IPAddress(table.AsSpan(start+24,16)),PortAt(table,start+44),
                UIntAt(table,start+48),UIntAt(table,start+52));
        }
    }

    private static IEnumerable<UdpRow> UdpRows()
    {
        var table=ReadTable(false,false);
        foreach(var index in Rows(table,12))yield return new(UIntAt(table,4+index*12+8));
        table=ReadTable(false,true);
        foreach(var index in Rows(table,28))yield return new(UIntAt(table,4+index*28+24));
    }

    private static IEnumerable<int> Rows(byte[] table,int rowSize)
    {
        Require(table.Length>=4);
        var count=UIntAt(table,0);
        Require(count<=MaximumRows && (long)count*rowSize+4<=table.Length);
        for(var index=0;index<(int)count;index++)yield return index;
    }
    private static uint UIntAt(byte[] table,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(offset,4));
    // Win32 port DWORD stores a 16-bit value in network order; ignore its documented
    // unused upper 16 bits. The actual hosted parent/child accepted row tests this layout.
    private static int PortAt(byte[] table,int offset)=>BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(offset,2));

    private static byte[] ReadTable(bool tcp,bool ipv6)
    {
        if(!OperatingSystem.IsWindows())throw Invalid();
        var family=ipv6?AddressFamilyIpv6:AddressFamilyIpv4;
        uint size=0;
        var status=tcp?GetExtendedTcpTable(IntPtr.Zero,ref size,false,family,TcpTableOwnerPidAll,0)
            :GetExtendedUdpTable(IntPtr.Zero,ref size,false,family,UdpTableOwnerPid,0);
        Require(status==ErrorInsufficientBuffer && size is >=4 and <=MaximumTableBytes);
        // The OS endpoint table may grow between calls. At most one bounded reallocation,
        // never interpret partial/unavailable rows as an empty or permission-granting table.
        for(var attempt=0;attempt<2;attempt++)
        {
            Require(size is >=4 and <=MaximumTableBytes);var capacity=size;
            var pointer=Marshal.AllocHGlobal(checked((int)capacity));
            try
            {
                status=tcp?GetExtendedTcpTable(pointer,ref size,false,family,TcpTableOwnerPidAll,0)
                    :GetExtendedUdpTable(pointer,ref size,false,family,UdpTableOwnerPid,0);
                if(status==ErrorInsufficientBuffer)continue;
                Require(status==0 && size is >=4 && size<=capacity);
                var bytes=new byte[checked((int)size)];Marshal.Copy(pointer,bytes,0,bytes.Length);return bytes;
            }
            finally{Marshal.FreeHGlobal(pointer);}
        }
        throw Invalid();
    }

    private static void Require(bool predicate){if(!predicate)throw Invalid();}
    private static InvalidDataException Invalid()=>new("PREPARED_DIRECTOR_RUNTIME_NETWORK_UNVERIFIED");
    private sealed record TcpRow(IPAddress Local,int Port,IPAddress Remote,int RemotePort,uint State,uint Owner);
    private sealed record UdpRow(uint Owner);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("iphlpapi.dll",ExactSpelling=true)]
    private static extern uint GetExtendedTcpTable(IntPtr table,ref uint size,[MarshalAs(UnmanagedType.Bool)]bool order,
        int family,int tableClass,uint reserved);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("iphlpapi.dll",ExactSpelling=true)]
    private static extern uint GetExtendedUdpTable(IntPtr table,ref uint size,[MarshalAs(UnmanagedType.Bool)]bool order,
        int family,int tableClass,uint reserved);
}

/// <summary>Bounded fixed marker pipe reader. No arbitrary child output is logged or interpreted
/// as authority. EOF/truncation, control text, or overlong lines fail closed.</summary>
internal static class PreparedDirectorRuntimePipe
{
    internal static async Task<string> ReadMarkerAsync(TextReader reader,int maximum,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if(maximum is <1 or >4096)throw Invalid();
        ct.ThrowIfCancellationRequested();
        var value=new StringBuilder(Math.Min(maximum,128));var character=new char[1];var cr=false;
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            if(await reader.ReadAsync(character.AsMemory(),ct).ConfigureAwait(false)!=1)throw Invalid();
            var c=character[0];
            if(c=='\n')return value.ToString();
            if(cr)throw Invalid();
            if(c=='\r'){cr=true;continue;}
            if(c is <' ' or >'~' || value.Length>=maximum)throw Invalid();
            value.Append(c);
        }
    }
    private static InvalidDataException Invalid()=>new("PREPARED_DIRECTOR_RUNTIME_MARKER_INVALID");
}
