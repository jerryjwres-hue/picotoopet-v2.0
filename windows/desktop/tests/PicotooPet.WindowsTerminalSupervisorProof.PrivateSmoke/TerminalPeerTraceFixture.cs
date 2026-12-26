using System.ComponentModel;
using System.IO;
using System.Net;
using System.Reflection;
using PicotooPet.Desktop.Core.OwnerReview;

internal static class TerminalPeerTraceFixture
{
    internal static void Run(Type type,LocalCoreLaunchPin launch,LocalCorePeerEvidence peer)
    {
        const BindingFlags instance=BindingFlags.Instance|BindingFlags.NonPublic;
        var contextType=type.GetNestedType("Context",BindingFlags.NonPublic)!;
        var stepType=type.GetNestedType("Step",BindingFlags.NonPublic)!;
        object New()=>Activator.CreateInstance(type,nonPublic:true)!;
        object? Call(object item,string name,params object[] args)=>
            type.GetMethod(name,instance)!.Invoke(item,args);
        void Begin(object item,string context,string step)=>Call(item,"Begin",Enum.Parse(contextType,context),Enum.Parse(stepType,step));
        void At(object item,string step)=>Call(item,"At",Enum.Parse(stepType,step));
        string Line(object item,char slot)=>(string)Call(item,"Line",slot)!;
        void Need(bool value)
        { if(!value)throw new InvalidDataException("TERMINAL_PEER_TRACE_ASSERTION"); }
        var main=New();var callback=New();var worker=New();
        Begin(main,"INITIAL","TCP_TABLE");
        Call(main,"ObserveTcp",launch,peer.SocketBefore,peer.Rows);
        Call(main,"BeginUdp");
        Call(main,"ObserveUdp",false,false);
        Call(main,"CompleteUdp");
        Call(main,"ObserveRelations",launch,peer);
        At(main,"STRICT");
        Call(main,"Fail",new InvalidDataException("DO_NOT_RELAY_RAW_SECRET"));
        var first=Line(main,'M');
        Need(first=="WINDOWS_CORE_TERMINAL_PROOF_PEER_DIAG=M,INITIAL,STRICT,INVALID_DATA,80131501,--------,UNSPECIFIED,3,0,0,3,1,1,1,1,0,0,0,0,0,-1,-1,-1,-1,-1,0020,0020,007F,1");
        Begin(main,"AFTER_WS","BIND");
        Call(main,"Fail",new IOException("A_DIFFERENT_RAW_SECRET"));
        Need(Line(main,'M')==first);
        Begin(callback,"CALLBACK","TCP_TABLE");
        var rows=peer.Rows.Concat(new LocalCoreTcpRow[]{
            new(IPAddress.Loopback,launch.Port,IPAddress.Loopback,12345,5,launch.ServerPid),
            new(IPAddress.Loopback,launch.Port,IPAddress.Any,0,2,launch.ServerPid+1),
            new(peer.SocketBefore.LocalAddress.MapToIPv6(),peer.SocketBefore.LocalPort,peer.SocketBefore.RemoteAddress.MapToIPv6(),launch.Port,5,peer.SocketBefore.ClientPid),
            new(IPAddress.Loopback,1,IPAddress.Any,0,99,0)
        }).ToArray();
        Call(callback,"ObserveTcp",launch,peer.SocketBefore,rows);
        Call(callback,"BeginUdp");
        Call(callback,"ObserveUdp",true,true);
        At(callback,"UDP_TABLE");
        Call(callback,"Fail",new Win32Exception(5,"DO_NOT_RELAY_NATIVE_TEXT"));
        var second=Line(callback,'C');
        Need(second.Contains(",CALLBACK,UDP_TABLE,WIN32,80004005,00000005,UNSPECIFIED,",StringComparison.Ordinal));
        Need(second.EndsWith(",7,1,1,6,2,1,1,1,1,1,1,0,0,-1,-1,-1,-1,-1,0020,0020,----,0",StringComparison.Ordinal));
        Begin(worker,"WORKER","PIPE_PEEK");
        Call(worker,"FailNative",109);
        Call(worker,"Fail",new InvalidDataException("NO_RAW_PIPE"));
        var third=Line(worker,'W');
        Need(third.StartsWith("WINDOWS_CORE_TERMINAL_PROOF_PEER_DIAG=W_SECONDARY_MAYBE_DISCONNECT,",StringComparison.Ordinal));
        Need(third.Contains(",WORKER,PIPE_PEEK,NATIVE,--------,0000006D,UNSPECIFIED,",StringComparison.Ordinal));
        Need(!third.Contains("NO_RAW",StringComparison.Ordinal));
        Need(new[]{first,second,third}.All(line=>line.Length<=254&&line.All(c=>c>=' '&&c<='~')&&!line.Contains("SECRET",StringComparison.Ordinal)));
        var fixedDetail=New();
        Begin(fixedDetail,"INITIAL","STRICT");
        Call(fixedDetail,"Fail",new InvalidDataException("OWNER_REVIEW_LOCAL_CORE_PEER_UNVERIFIED"));
        Need(Line(fixedDetail,'M').Contains(",CORE_PEER,",StringComparison.Ordinal));
        var unseen=Line(New(),'W');
        Need(unseen.Contains(",NONE,NONE,UNOBSERVED,--------,--------,UNSPECIFIED,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,----,----,----,-1",StringComparison.Ordinal));
        var child=type.GetMethod("ChildLine",BindingFlags.Static|BindingFlags.NonPublic)!;
        string Relay(string value,bool complete=true)=>(string)child.Invoke(null,[System.Text.Encoding.ASCII.GetBytes(value),complete])!;
        const string prefix="WINDOWS_CORE_TERMINAL_PROOF_CHILD_PEER_FAILURE=";
        const string relay="WINDOWS_CORE_TERMINAL_PROOF_CHILD_PEER_FAILURE_SECONDARY_MAYBE_DISCONNECT=";
        Need(Relay("unrelated raw text\n"+prefix+"NATIVE_SCOPE,DENIED\r\n")==relay+"NATIVE_SCOPE,DENIED");
        Need(Relay(prefix+"NATIVE_SCOPE,DENIED\r\n",false)==relay+"UNVERIFIED");
        Need(Relay("raw private\n",false)==relay+"UNVERIFIED");
        Need(Relay(prefix+"WS_HANDSHAKE,TIMEOUT")==relay+"UNVERIFIED");
        Need(Relay(prefix+"H11_HOST,DENIED\n"+prefix+"H11_PARSE,DENIED\n")==relay+"UNVERIFIED");
        Need(Relay(prefix+"UNKNOWN,DENIED\n")==relay+"UNVERIFIED");
        Need(Relay(prefix+"WS_FRAME,RAW_SECRET\n")==relay+"UNVERIFIED");
        Need(Relay("raw private\n")==relay+"UNOBSERVED");        // Terminal selector top-level managed exception marker, never raw.
        var apphost=type.GetMethod("ApphostFailure",BindingFlags.Static|BindingFlags.NonPublic);
        if(apphost is null)throw new InvalidOperationException("TERMINAL_APPHOST_FAILURE_RED: closed managed marker absent");
        string Apphost(Exception error)=>(string)apphost.Invoke(null,[error])!;
        Need(Apphost(new InvalidDataException("RAW_FIXTURE_SECRET"))==
            "WINDOWS_CORE_TERMINAL_APPHOST_MANAGED_FAILURE=INVALID_DATA,80131501");
        Need(Apphost(new Win32Exception(5,"RAW_NATIVE_TEXT"))==
            "WINDOWS_CORE_TERMINAL_APPHOST_MANAGED_FAILURE=WIN32,80004005");
        var unknown=Apphost(new NotSupportedException("RAW_UNKNOWN_TEXT"));
        Need(unknown.StartsWith("WINDOWS_CORE_TERMINAL_APPHOST_MANAGED_FAILURE=OTHER,",StringComparison.Ordinal)&&
             !unknown.Contains("RAW",StringComparison.Ordinal)&&unknown.Length<=128);
        Console.WriteLine("TERMINAL_APPHOST_FAILURE_POLICY=PASS; CLOSED_CATEGORY_HRESULT; NO_RAW; NO_NATIVE");
        Console.WriteLine("TERMINAL_PEER_TRACE=PASS; FIRST_FAILURE_LATCH; HELD_SNAPSHOT_COUNTS; CLOSED_NATIVE_OR_UNKNOWN; NO_NATIVE");
    }
}
