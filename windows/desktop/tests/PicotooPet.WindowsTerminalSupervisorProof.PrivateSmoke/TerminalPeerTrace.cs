using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace PicotooPet.Desktop.Core.OwnerReview;

// Hosted-only evidence: counts from the already captured table, never a second
// network query or a gate. Three independent slots (main, connect callback,
// pipe worker) latch their first unexpected error before transport teardown.
// Unknown native statuses remain unknown; never read stale last-error data.
internal sealed class TerminalPeerTrace
{
    internal enum Context { NONE, BOOTSTRAP, CONNECT, INITIAL, WRONG_PID, WRONG_PORT, WRONG_IMAGE, UPGRADE, CALLBACK, AFTER_WS, WORKER }
    internal enum Step { NONE, TCP_CONNECT, SOCKET_BEFORE, SERVER_BEFORE, TCP_TABLE, UDP_TABLE, SERVER_AFTER, SOCKET_AFTER,
        STRICT, WRONG_DENIAL, PROOF_SETUP, CALLBACK_GATE, WS_CONNECT, SOCKET_USED, BIND, CLIENT_BEFORE, CLIENT_AFTER,
        PIPE_SETUP, PIPE_READ_HEADER, PIPE_EOF, PIPE_READ_BODY, PIPE_PEEK, PIPE_PROOF, PIPE_CURRENT, PIPE_REPLY, PIPE_CHECK,
        PIPE_BOOTSTRAP_RETAINED, PIPE_BOOTSTRAP_READ, PIPE_BOOTSTRAP_PARSE, PIPE_BOOTSTRAP_PEEK }
    private readonly object _gate=new();
    private Context _context;
    private Step _step;
    private int _total=-1,_malformed=-1,_alias=-1,_active=-1,_listener=-1,_forward=-1,_reverse=-1;
    private int _udp=-1,_udpFixed=-1,_udpCore=-1,_listenerBad=-1,_forwardOwnerBad=-1,_reverseOwnerBad=-1,_udpComplete=-1;
    private ushort? _forwardStates,_reverseStates,_relations;
    private TerminalLoopPairPin.Census? _loopCensus;
    private string? _first;
    internal void Begin(Context context,Step step)
    {
        lock(_gate)
        {
            _context=context;_step=step;
            _total=_malformed=_alias=_active=_listener=_forward=_reverse=-1;
            _udp=_udpFixed=_udpCore=_listenerBad=_forwardOwnerBad=_reverseOwnerBad=_udpComplete=-1;
            _forwardStates=_reverseStates=_relations=null;_loopCensus=null;
        }
    }
    internal void At(Step step){lock(_gate)_step=step;}
    private static bool WellFormed(LocalCoreTcpRow row)=>row is not null&&row.State is >=1 and <=12&&row.OwnerPid>=0&&
        row.LocalPort is >=0 and <=65535&&row.RemotePort is >=0 and <=65535&&row.Local is not null&&row.Remote is not null&&
        row.Local.AddressFamily==row.Remote.AddressFamily&&row.Local.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;
    private static bool Tuple(IPAddress local,int localPort,IPAddress remote,int remotePort,LocalCoreSocketEvidence socket,bool reverse)=>
        local.Equals(reverse?socket.RemoteAddress:socket.LocalAddress)&&remote.Equals(reverse?socket.LocalAddress:socket.RemoteAddress)&&
        localPort==(reverse?socket.RemotePort:socket.LocalPort)&&remotePort==(reverse?socket.LocalPort:socket.RemotePort);
    internal void ObserveTcp(LocalCoreLaunchPin launch,LocalCoreSocketEvidence socket,IReadOnlyList<LocalCoreTcpRow> rows)
    {
        // Mirrors relation labels for diagnosis, not validation. Real proof
        // still consumes the original unmodified complete rows.
        lock(_gate)
        {
            _total=rows.Count;
            if(_total>500000||_total<0)return;
            _malformed=_alias=_active=_listener=_forward=_reverse=_listenerBad=_forwardOwnerBad=_reverseOwnerBad=0;
            _forwardStates=_reverseStates=0;
            foreach(var row in rows)
            {
                if(!WellFormed(row)){_malformed++;continue;}
                if(row.Local.IsIPv4MappedToIPv6&&row.Remote.IsIPv4MappedToIPv6&&
                    (Tuple(row.Local.MapToIPv4(),row.LocalPort,row.Remote.MapToIPv4(),row.RemotePort,socket,false)||
                     Tuple(row.Local.MapToIPv4(),row.LocalPort,row.Remote.MapToIPv4(),row.RemotePort,socket,true)))_alias++;
                if(row.State is not (1 or 11 or 12)&&
                    (row.LocalPort==launch.Port||row.RemotePort==launch.Port||row.OwnerPid==launch.ServerPid))_active++;
                if(row.State==2&&row.LocalPort==launch.Port)
                {
                    _listener++;
                    if(row.OwnerPid!=launch.ServerPid)_listenerBad|=1;
                    if(!IPAddress.Loopback.Equals(row.Local))_listenerBad|=2;
                    if(!IPAddress.Any.Equals(row.Remote))_listenerBad|=4;
                    if(row.RemotePort!=0)_listenerBad|=8;
                }
                if(Tuple(row.Local,row.LocalPort,row.Remote,row.RemotePort,socket,false))
                {
                    _forward++;
                    _forwardStates=(ushort)(_forwardStates!.Value|(1u<<(int)row.State));
                    if(row.OwnerPid!=socket.ClientPid)_forwardOwnerBad++;
                }
                if(Tuple(row.Local,row.LocalPort,row.Remote,row.RemotePort,socket,true))
                {
                    _reverse++;
                    _reverseStates=(ushort)(_reverseStates!.Value|(1u<<(int)row.State));
                    if(row.OwnerPid!=launch.ServerPid)_reverseOwnerBad++;
                }
            }
        }
    }
    internal void ObserveLoopPair(LocalCoreLaunchPin launch,TerminalLoopPairPin pin,IReadOnlyList<LocalCoreTcpRow> rows)
    { lock(_gate)_loopCensus=pin.Inspect(launch,rows); }
    internal void BeginUdp(){lock(_gate){_udp=_udpFixed=_udpCore=_udpComplete=0;}}
    internal void ObserveUdp(bool fixedPort,bool coreOwner)
    {
        lock(_gate)
        {
            // Complete table is already bounded by the incumbent native reader.
            if(_udp>=0&&_udp<1000000)_udp++;
            if(fixedPort&&_udpFixed>=0&&_udpFixed<1000000)_udpFixed++;
            if(coreOwner&&_udpCore>=0&&_udpCore<1000000)_udpCore++;
        }
    }
    internal void CompleteUdp(){lock(_gate)_udpComplete=1;}
    internal void ObserveRelations(LocalCoreLaunchPin launch,LocalCorePeerEvidence e)
    {
        static bool Held(LocalCoreHeldProcessEvidence seen,LocalCoreLaunchPin pin)=>
            seen.ProcessHandle>0&&seen.ProcessHandle<ulong.MaxValue&&seen.HandleLive&&seen.OrdinaryImagePinned&&seen.ObservedLaunch==pin;
        static bool Socket(LocalCoreSocketEvidence s,LocalCoreLaunchPin pin)=>
            s.SocketHandle>0&&s.SocketHandle<ulong.MaxValue&&s.Connected&&s.ClientPid>0&&s.ClientPid!=pin.ServerPid&&s.OwnerSid==pin.OwnerSid&&
            s.AddressFamily==AddressFamily.InterNetwork&&s.SocketType==SocketType.Stream&&s.ProtocolType==ProtocolType.Tcp&&
            IPAddress.Loopback.Equals(s.LocalAddress)&&IPAddress.Loopback.Equals(s.RemoteAddress)&&
            s.LocalPort is >0 and <=65535&&s.LocalPort!=pin.Port&&s.RemotePort==pin.Port;
        lock(_gate)_relations=(ushort)((Socket(e.SocketBefore,launch)?1:0)|(Socket(e.SocketAfter,launch)?2:0)|
            (e.SocketBefore==e.SocketAfter?4:0)|(Held(e.ServerBefore,launch)?8:0)|(Held(e.ServerAfter,launch)?16:0)|
            (e.ServerBefore==e.ServerAfter?32:0)|(e.Ipv4Complete&&e.Ipv6Complete?64:0));
    }
    // Only the exact hosted terminal selector uses this top-level managed
    // failure marker. Do not render exception messages/stacks/native paths.
    internal static string ApphostFailure(Exception error)
    {
        var category=error switch
        {
            SocketException=>"SOCKET",WebSocketException=>"WEBSOCKET",Win32Exception=>"WIN32",
            InvalidDataException=>"INVALID_DATA",UnauthorizedAccessException=>"UNAUTHORIZED",
            OperationCanceledException=>"CANCELLED",TimeoutException=>"TIMEOUT",IOException=>"IO",
            ObjectDisposedException=>"DISPOSED",ArgumentException=>"ARGUMENT",InvalidOperationException=>"INVALID_STATE",_=>"OTHER"
        };
        return FormattableString.Invariant($"WINDOWS_CORE_TERMINAL_APPHOST_MANAGED_FAILURE={category},{unchecked((uint)error.HResult):X8}");
    }
    private static string Dword(uint? n)=>n.HasValue?n.Value.ToString("X8",CultureInfo.InvariantCulture):"--------";
    private static string Word(ushort? n)=>n.HasValue?n.Value.ToString("X4",CultureInfo.InvariantCulture):"----";
    // Only exact fixed source error codes map to a diagnostic tag; no message
    // text (including from OS exceptions) becomes output.
    private static string Detail(Exception exception)=>exception is InvalidDataException?exception.Message switch
    {
        "TERMINAL_PROOF_RETAINED_CHILD"=>"RETAINED_CHILD",
        "TERMINAL_PROOF_RETAINED_PARENT"=>"RETAINED_PARENT",
        "TERMINAL_PROOF_MAIN_IMAGE"=>"MAIN_IMAGE",
        "TERMINAL_PROOF_MAIN_IMAGE_PATH"=>"IMAGE_PATH",
        "TERMINAL_PROOF_MAIN_IMAGE_MAPPING"=>"IMAGE_MAPPING",
        "TERMINAL_PROOF_STRICT_JOB"=>"STRICT_JOB",
        "DIRECT_GUI_PROCESS_TOKEN_UNVERIFIED"=>"PROCESS_TOKEN",
        "DIRECT_GUI_PROCESS_SID_UNVERIFIED"=>"PROCESS_SID",
        "DIRECT_GUI_TABLE_READER_ABSENT"=>"TABLE_READER",
        "DIRECT_GUI_TABLE_READER_INVALID"=>"TABLE_READER",
        "DIRECT_GUI_TABLE_ROW_INVALID"=>"TABLE_ROW",
        "DIRECT_GUI_TABLE_ROW_FIELD"=>"TABLE_FIELD",
        "PREPARED_DIRECTOR_RUNTIME_NETWORK_UNVERIFIED"=>"TABLE_NATIVE_UNKNOWN",
        "OWNER_REVIEW_LOCAL_CORE_PEER_UNVERIFIED"=>"CORE_PEER",
        "TERMINAL_SUPERVISOR_PROOF_UNVERIFIED"=>"TERMINAL_PEER",
        "TERMINAL_LOOP_PAIR_UNVERIFIED"=>"LOOP_PAIR",
        "TERMINAL_PROOF_UNEXPECTED_UDP"=>"UNEXPECTED_UDP",
        "TERMINAL_PROOF_WRONG_PEER_ACCEPTED"=>"WRONG_PEER_ACCEPTED",
        "TERMINAL_PROOF_NO_ALTERNATE_PEER"=>"NO_ALTERNATE_PEER",
        "TERMINAL_PROOF_OWN_SOCKET_UNUSED"=>"OWN_SOCKET_UNUSED",
        _=>"UNSPECIFIED"
    }:"UNSPECIFIED";
    private string Body(string category,uint? hresult,uint? native,string detail="UNSPECIFIED")=>
        FormattableString.Invariant($"{_context},{_step},{category},{Dword(hresult)},{Dword(native)},{detail},{_total},{_malformed},{_alias},{_active},{_listener},{_forward},{_reverse},{_udp},{_udpFixed},{_udpCore},{_listenerBad},{_forwardOwnerBad},{_reverseOwnerBad},{_loopCensus?.Forward??-1},{_loopCensus?.Reverse??-1},{_loopCensus?.PairActive??-1},{_loopCensus?.RelevantActive??-1},{_loopCensus?.Bad??-1},{Word(_forwardStates)},{Word(_reverseStates)},{Word(_relations)},{_udpComplete}");
    internal void FailNative(int code){lock(_gate)_first??=Body("NATIVE",null,unchecked((uint)code));}
    internal void Fail(Exception error)
    {
        lock(_gate)
        {
            if(_first is not null)return;
            // Capture an actual native exception code only when available.
            // Bounded unwrap (e.g. reflected table collector / HTTP wrapper).
            var detail=error;
            for(var i=0;i<4&&detail.InnerException is Exception inner;i++)
            {
                if(detail is SocketException or Win32Exception and not WebSocketException)break;
                detail=inner;
            }
            var category=detail switch
            {
                SocketException=>"SOCKET",WebSocketException=>"WEBSOCKET",Win32Exception=>"WIN32",
                InvalidDataException=>"INVALID_DATA",UnauthorizedAccessException=>"UNAUTHORIZED",
                OperationCanceledException=>"CANCELLED",TimeoutException=>"TIMEOUT",IOException=>"IO",
                ObjectDisposedException=>"DISPOSED",ArgumentException=>"ARGUMENT",InvalidOperationException=>"INVALID_STATE",_=>"OTHER"
            };
            uint? native=detail is Win32Exception w&&detail is not WebSocketException?unchecked((uint)w.NativeErrorCode):null;
            _first=Body(category,unchecked((uint)detail.HResult),native,Detail(detail));
        }
    }
    // Child and worker failures may reflect implicit socket/WS disposal
    // during unwinding, not the initial parent failure. Never relay a marker
    // from an incomplete or suppressed stderr capture.
    internal static string ChildLine(byte[] bytes,bool captureComplete)
    {
        const string prefix="WINDOWS_CORE_TERMINAL_PROOF_CHILD_PEER_FAILURE=";
        const string relay="WINDOWS_CORE_TERMINAL_PROOF_CHILD_PEER_FAILURE_SECONDARY_MAYBE_DISCONNECT=";
        if(!captureComplete)return relay+"UNVERIFIED";
        var lines=System.Text.Encoding.ASCII.GetString(bytes).Split('\n');
        var matches=lines[..^1].Select(line=>line.TrimEnd('\r')).Where(line=>line.StartsWith(prefix,StringComparison.Ordinal)).ToArray();
        if(lines[^1].StartsWith(prefix,StringComparison.Ordinal)||matches.Length>1)return relay+"UNVERIFIED";
        if(matches.Length==0)return relay+"UNOBSERVED";
        var fields=matches[0][prefix.Length..].Split(',');
        if(fields.Length!=2)return relay+"UNVERIFIED";
        var stage=fields[0] is "H11_READ_LIMIT" or "H11_PARSE" or "H11_REQUEST_SHAPE" or "H11_TRANSPORT" or
            "H11_HEADERS" or "H11_HOST" or "H11_UPGRADE" or "H11_KEY" or "H11_HANDOFF" or "H11_TIMEOUT" or
            "WS_TRANSPORT" or "WS_PARSE" or "WS_HANDSHAKE" or "WS_FRAME" or "WS_DISCONNECT" or
            "NATIVE_ACCEPT" or "NATIVE_SCOPE" or "NATIVE_FOREGROUND" or "ASGI_ACCEPT" or "ASGI_DENIAL" or "ASGI_RUN" or "ASGI_SEND";
        var category=fields[1] is "DENIED" or "TIMEOUT" or "OS_ERROR" or "INVALID_WIRE" or "INTERRUPTED" or "INTERNAL";
        return stage&&category?relay+fields[0]+","+fields[1]:relay+"UNVERIFIED";
    }
    // Snapshot before explicit abort/cleanup. Implicit socket disposal may
    // already have occurred; the worker status is secondary, not causal.
    // At most one <=254-char ASCII row/slot.
    internal string Line(char slot)
    {
        lock(_gate)
        {
            var label=slot=='W'?"W_SECONDARY_MAYBE_DISCONNECT":slot.ToString();
            var line="WINDOWS_CORE_TERMINAL_PROOF_PEER_DIAG="+label+","+(_first??Body("UNOBSERVED",null,null));
            return line.Length<=254&&slot is 'M' or 'C' or 'W'?line:"WINDOWS_CORE_TERMINAL_PROOF_PEER_DIAG_UNVERIFIED";
        }
    }
}
