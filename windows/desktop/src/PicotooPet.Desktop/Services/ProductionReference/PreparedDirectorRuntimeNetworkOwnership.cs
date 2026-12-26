using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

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

    internal static void RequireOwned(int pid,PreparedDirectorRuntimePhase phase)=>RequireOwnedObserved(pid,phase,null);
    internal static void RequireOwnedObserved(int pid,PreparedDirectorRuntimePhase phase,Action<string,JsonObject>? rejected)
    {
        Require(pid>0 && phase is PreparedDirectorRuntimePhase.BeforePermit or PreparedDirectorRuntimePhase.Startup or PreparedDirectorRuntimePhase.Ready);
        var listenerCount=0;
        foreach(var row in TcpRows())
        {
            // Same strict fixed listener and owned endpoint checks; record actual rejected
            // row shape privately, never an arbitrary IP address or a permission.
            if(row.State==Listen && row.Port is Port or LegacyPort)
                Check(row.Owner==(uint)pid && row.Port==Port,"endpoint_listener",row,rejected);
            if(row.Owner!=(uint)pid)continue;
            Check(phase!=PreparedDirectorRuntimePhase.BeforePermit,"endpoint_tcp",row,rejected);
            Check(ValidTcpEndpoint(row.Local,row.Port,row.Remote,row.RemotePort,row.State),"endpoint_tcp",row,rejected);
            if(row.State==Listen)listenerCount++;
        }
        if(listenerCount>1 || phase==PreparedDirectorRuntimePhase.Ready && listenerCount!=1)
        {
            rejected?.Invoke("endpoint_listener",new JsonObject{["listener_count"]=listenerCount});throw Invalid();
        }
        foreach(var row in UdpRows())
            if(row.Owner==(uint)pid)
            {
                rejected?.Invoke("endpoint_udp",new JsonObject{["endpoint_owner"]=row.Owner,["endpoint_local_port"]=row.Port});
                throw Invalid();
            }
    }

    // Candidate readiness only: a connected peer must be the exact retained parent.
    internal static bool HasOwnedListener(int pid)=>HasOwnedListenerObserved(pid,null);
    internal static bool HasOwnedListenerObserved(int pid,Action<string,JsonObject>? rejected)
    {
        RequireOwnedObserved(pid,PreparedDirectorRuntimePhase.Startup,rejected);
        return TcpRows().Any(row=>row.Owner==(uint)pid && row.Port==Port && row.State==Listen && row.Local.Equals(IPAddress.Loopback));
    }
    internal static void RequireCandidateParentPeer(int pid,int parentPid)=>RequireCandidateParentPeerObserved(pid,parentPid,null);
    internal static void RequireCandidateParentPeerObserved(int pid,int parentPid,Action<string,JsonObject>? rejected)
    {
        Require(pid>0 && parentPid>0 && pid!=parentPid);
        var rows=TcpRows().ToArray();
        foreach(var row in rows)
        {
            if(row.Owner!=(uint)pid || row.State==Listen || row.State is 11 or 12)continue;
            if(!rows.Any(peer=>peer.Owner==(uint)parentPid && peer.Local.Equals(row.Remote)
                && peer.Remote.Equals(row.Local) && peer.Port==row.RemotePort && peer.RemotePort==row.Port
                && peer.State is >=4 and <=10))
            {
                var facts=Facts(row);facts["expected_parent_pid"]=parentPid;rejected?.Invoke("endpoint_peer",facts);throw Invalid();
            }
        }
    }
    private static JsonObject Facts(TcpRow row)=>new(){["endpoint_owner"]=row.Owner,["endpoint_local_port"]=row.Port,
        ["endpoint_remote_port"]=row.RemotePort,["endpoint_state"]=row.State,
        ["endpoint_local_loopback"]=row.Local.Equals(IPAddress.Loopback),["endpoint_remote_loopback"]=row.Remote.Equals(IPAddress.Loopback)};
    private static void Check(bool valid,string stage,TcpRow row,Action<string,JsonObject>? rejected)
    {
        if(valid)return;rejected?.Invoke(stage,Facts(row));throw Invalid();
    }
    internal static void RequireTcpEndpoint(IPAddress local,int localPort,IPAddress remote,int remotePort,uint state)
        =>Require(ValidTcpEndpoint(local,localPort,remote,remotePort,state));
    private static bool ValidTcpEndpoint(IPAddress local,int localPort,IPAddress remote,int remotePort,uint state)
        =>local.Equals(IPAddress.Loopback) && localPort==Port
            && (state==Listen?remote.Equals(IPAddress.Any)&&remotePort==0:state is >=4 and <=12 && remote.Equals(IPAddress.Loopback)
                && remotePort is >0 and <=65535);

    // Historical candidate recovery requires observed fixed endpoints idle, no active
    // rows owned by either retained old PID, and no UDP on those owners or fixed ports.
    internal static void RequireCandidateRecoveryPortsIdle(int parentPid,int childPid)
    {
        Require(parentPid>0&&childPid>0&&parentPid!=childPid);
        foreach(var row in TcpRows())
            if(row.Owner==(uint)parentPid || row.Owner==(uint)childPid || row.Port is Port or LegacyPort
                || (row.Remote.Equals(IPAddress.Loopback) && row.RemotePort is (Port or LegacyPort)))
                Require(row.State is 1 or 11 or 12);
        foreach(var row in UdpRows())
            Require(row.Owner!=(uint)parentPid && row.Owner!=(uint)childPid && row.Port is not (Port or LegacyPort));
    }
    // Abort continuation only: retain the legacy owner rules, and require either
    // fixed port idle at BOTH ends irrespective of IPv4/IPv6 address. No PID
    // reuse exception applies to an observed active historical endpoint.
    internal static bool IsAbortContinuationTcpIdle(int parentPid,int childPid,uint owner,int localPort,int remotePort,uint state)
        =>owner!=(uint)parentPid&&owner!=(uint)childPid&&localPort is not (Port or LegacyPort)&&remotePort is not (Port or LegacyPort)
            ||state is 1 or 11 or 12;
    internal static bool IsAbortContinuationUdpIdle(int parentPid,int childPid,uint owner,int localPort)
        =>owner!=(uint)parentPid&&owner!=(uint)childPid&&localPort is not (Port or LegacyPort);
    internal static void RequireAbortContinuationPortsIdle(int parentPid,int childPid)
    {
        Require(parentPid>0&&childPid>0&&parentPid!=childPid);
        foreach(var row in TcpRows())Require(IsAbortContinuationTcpIdle(parentPid,childPid,row.Owner,row.Port,row.RemotePort,row.State));
        foreach(var row in UdpRows())Require(IsAbortContinuationUdpIdle(parentPid,childPid,row.Owner,row.Port));
    }
    // Terminal disposition: one combined existing IPv4/v6 TCP/UDP table
    // census per sample; all historical numeric owners and own disposer are
    // excluded from activity. No later-incarnation or remote-IP exception.
    internal static bool IsTerminalTcpIdle(int[] historical,int ownPid,uint owner,int localPort,int remotePort,uint state)
        =>owner<=int.MaxValue&&localPort is >=0 and <=65535&&remotePort is >=0 and <=65535&&state is >=1 and <=12
            &&(state is 1 or 11 or 12 || owner!=(uint)ownPid&&!historical.Contains((int)owner)
                &&localPort is not (Port or LegacyPort)&&remotePort is not (Port or LegacyPort));
    internal static bool IsTerminalUdpIdle(int[] historical,int ownPid,uint owner,int localPort)
        =>owner<=int.MaxValue&&localPort is >=0 and <=65535&&owner!=(uint)ownPid&&!historical.Contains((int)owner)
            &&localPort is not (Port or LegacyPort);
    internal static void RequireTerminalEndpointsIdle(int[] historical,int ownPid)
    {
        Require(ownPid>0&&historical.Length is >0 and <=32&&historical.All(static id=>id>0)
            &&historical.Distinct().Count()==historical.Length&&!historical.Contains(ownPid));
        foreach(var row in TcpRows())Require(IsTerminalTcpIdle(historical,ownPid,row.Owner,row.Port,row.RemotePort,row.State));
        foreach(var row in UdpRows())Require(IsTerminalUdpIdle(historical,ownPid,row.Owner,row.Port));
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
        foreach(var index in Rows(table,12))yield return new(UIntAt(table,4+index*12+8),PortAt(table,4+index*12+4));
        table=ReadTable(false,true);
        foreach(var index in Rows(table,28))yield return new(UIntAt(table,4+index*28+24),PortAt(table,4+index*28+20));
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
    private sealed record UdpRow(uint Owner,int Port);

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
