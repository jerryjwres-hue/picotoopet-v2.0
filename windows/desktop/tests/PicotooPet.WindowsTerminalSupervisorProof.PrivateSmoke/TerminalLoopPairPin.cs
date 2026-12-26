using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PicotooPet.Desktop.Core.OwnerReview;

// Exact hosted child loop bootstrap, not caller authority. The measured
// child supplies its retained Proactor wakeup endpoints on the private,
// already duplicated request pipe. The parent independently proves every
// matching Windows TCP row from its existing complete native census.
internal sealed record TerminalLoopPairPin(string InstanceId,int LocalPort,int RemotePort)
{
    internal const int BootstrapBytes=48;
    private static InvalidDataException Invalid()=>new("TERMINAL_LOOP_PAIR_UNVERIFIED");
    private static bool CanonicalInstance(string value)=>Guid.TryParseExact(value,"D",out var id)&&id.ToString("D")==value;
    private bool Distinct(int fixedPort)=>LocalPort is >0 and <=65535&&RemotePort is >0 and <=65535&&
        LocalPort!=RemotePort&&LocalPort!=fixedPort&&RemotePort!=fixedPort;
    internal bool ValidFor(LocalCoreLaunchPin launch)=>CanonicalInstance(InstanceId)&&Distinct(launch.Port)&&
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(InstanceId)))==launch.InstanceSha256;
    internal static TerminalLoopPairPin Parse(byte[] bytes,string instance,int fixedPort)
    {
        if(bytes.Length!=BootstrapBytes||!CanonicalInstance(instance)||!bytes.AsSpan(0,8).SequenceEqual("TPLOOP01"u8)||
            !bytes.AsSpan(8,36).SequenceEqual(Encoding.ASCII.GetBytes(instance))||fixedPort is <=0 or >65535)
            throw Invalid();
        var pin=new TerminalLoopPairPin(instance,BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(44,2)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(46,2)));
        if(!pin.Distinct(fixedPort))throw Invalid();
        return pin;
    }
    internal bool InvolvesPort(LocalCoreTcpRow row)=>row.LocalPort==LocalPort||row.LocalPort==RemotePort||
        row.RemotePort==LocalPort||row.RemotePort==RemotePort;
    internal readonly record struct Census(int Forward,int Reverse,int PairActive,int RelevantActive,int Bad);
    // No general same-owner/loopback exception: classify only exact two
    // observed endpoints. Invalid, mapped, duplicate, non-state5 or alien
    // rows involving either private port are never alternate admissions.
    internal Census Inspect(LocalCoreLaunchPin launch,IReadOnlyList<LocalCoreTcpRow> rows)
    {
        if(rows.Count>500000)return new(-1,-1,-1,-1,-1);
        var forward=0;var reverse=0;var activePair=0;var activeRelevant=0;var bad=0;
        foreach(var row in rows)
        {
            if(row is null){bad++;continue;}
            var loopback=row.Local?.AddressFamily==AddressFamily.InterNetwork&&row.Remote?.AddressFamily==AddressFamily.InterNetwork&&
                IPAddress.Loopback.Equals(row.Local)&&IPAddress.Loopback.Equals(row.Remote);
            var f=loopback&&row.LocalPort==LocalPort&&row.RemotePort==RemotePort;
            var r=loopback&&row.LocalPort==RemotePort&&row.RemotePort==LocalPort;
            if(f)forward++;
            if(r)reverse++;
            if((f||r)&&(row.State!=5||row.OwnerPid!=launch.ServerPid))bad++;
            // Like the shared exact peer rule, deny a mapped spelling of
            // either measured reciprocal tuple even if nonactive. Unrelated
            // nonactive rows are not a second exact tuple.
            if(row.Local?.IsIPv4MappedToIPv6==true&&row.Remote?.IsIPv4MappedToIPv6==true&&
                IPAddress.Loopback.Equals(row.Local.MapToIPv4())&&IPAddress.Loopback.Equals(row.Remote.MapToIPv4())&&
                ((row.LocalPort==LocalPort&&row.RemotePort==RemotePort)||
                 (row.LocalPort==RemotePort&&row.RemotePort==LocalPort)))bad++;
            var pairPort=InvolvesPort(row);
            if(row.State is not (1 or 11 or 12))
            {
                if(pairPort)
                {
                    activePair++;
                    if(!f&&!r)bad++;
                }
                if(pairPort||row.LocalPort==launch.Port||row.RemotePort==launch.Port||row.OwnerPid==launch.ServerPid)
                    activeRelevant++;
            }
        }
        return new(forward,reverse,activePair,activeRelevant,bad);
    }
    internal void RequireRows(LocalCoreLaunchPin launch,LocalCorePeerEvidence evidence)
    {
        if(!ValidFor(launch)||evidence.SocketBefore.LocalPort==LocalPort||evidence.SocketBefore.LocalPort==RemotePort||
            Inspect(launch,evidence.Rows)!=new Census(1,1,2,5,0))throw Invalid();
    }
    internal static void RequireClosed(IReadOnlyList<LocalCoreTcpRow> rows,TerminalLoopPairPin pin)
    {
        if(rows.Count>500000||rows.Any(row=>row is null||pin.InvolvesPort(row)&&row.State is not (1 or 11 or 12)))
            throw Invalid();
    }
}
