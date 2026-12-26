using System.Buffers.Binary;
using System.Text.Json;

namespace PicotooPet.Desktop.Core.OwnerReview;

// INACTIVE protocol evaluation only. These records are not credentials, grant
// receipts, native captures, or public inputs. A real parent must establish the
// exact plan from protected independently reviewed state and retain its actual
// socket/process handles. Only a generic synthetic fixture calls this service.
internal sealed record TerminalSupervisorClientPin(int Pid, long CreationFileTime,
    string OwnerSid, string ImageSha256, string ImageIdentitySha256);
internal sealed record TerminalSupervisorHeldClient(ulong ProcessHandle, bool HandleLive,
    bool ImagePinned, TerminalSupervisorClientPin Observed);
internal sealed record TerminalSupervisorScope(string SubjectKey, string Action,
    string TerminalRunId, string ScopeSha256, string OwnerDecisionSha256, string PinSha256,
    string NewBuildSha256, string MarkerSha256, string OriginalConsumedUseSha256,
    string ContinuationUseSha256, string SettledBaselineSha256);
// This restricted type represents exactly one subject and one terminal-only
// permission, registry revision 1. Never accept a general OwnerPrincipal grant.
internal sealed record TerminalSupervisorPrincipal(string ActorId, string CredentialId, string SubjectKey);
internal sealed record TerminalSupervisorPlan(string InstanceId, LocalCoreLaunchPin Launch,
    TerminalSupervisorClientPin Client, TerminalSupervisorScope Scope, TerminalSupervisorPrincipal Principal);
// This typed record must be supplied by an independent retained actual owner
// gesture in the future parent, never constructed by decoding the child's frame.
internal sealed record TerminalSupervisorForeground(string InstanceId, string ConnectionNonce,
    string InvocationNonce, string GestureNonce, LocalCoreLaunchPin Launch,
    TerminalSupervisorClientPin Client, TerminalSupervisorScope Scope, TerminalSupervisorPrincipal Principal);
internal sealed record TerminalSupervisorBoundContext(string InstanceId,string ConnectionNonce,string InvocationNonce);
internal sealed record TerminalSupervisorObservation(LocalCorePeerEvidence Peer,
    TerminalSupervisorHeldClient ClientBefore, TerminalSupervisorHeldClient ClientAfter,
    TerminalSupervisorScope Scope, TerminalSupervisorPrincipal Principal,
    string ClientPhase, TerminalSupervisorForeground? Foreground);

/// <summary>
/// Pure one-pair framing/state/evidence contract. No socket/pipe/credential/
/// DB/foreground acquisition. Future dedicated inherited pair must have a
/// serial independently cancellable bounded reader/writer, not GUI dispatcher
/// work or shared output/token pipes. Capture must be trusted, retained, and
/// itself bounded; elapsed checks here do not interrupt a stalled capture.
/// Every rejection/EOF irreversibly closes the session; there is no retry.
/// </summary>
internal sealed class TerminalSupervisorProof
{
    private const string Version="terminal-peer-proof.v1";
    private const string Permission="diagnostic.terminal_disposition";
    private const int MaxBytes=4096, MaxSequence=512;
    private const long TotalMilliseconds=180_000, RequestMilliseconds=5_000;
    private static readonly string[] Phases=["connecting","auth","approve","claim","consume",
        "current-preflight","current-before-current-evidence","current-first-cas","current-final-cas"];
    private static readonly string[] RequestKeys=["version","kind","stage","instance_id","connection_nonce",
        "invocation_nonce","sequence","local_ip","local_port","remote_ip","remote_port","principal"];
    private readonly object _stateGate=new();
    private readonly TerminalSupervisorPlan _plan;
    private readonly TerminalLoopPairPin? _loopPair;
    private readonly Func<TerminalSupervisorObservation> _capture;
    private readonly Func<long> _clock;
    private readonly long _start;
    private long _lastClock;
    private int _closed, _busy, _sequence, _phase=-1, _remotePort, _lastReplyStarted;
    private string? _connection, _invocation;
    private ulong _socketHandle, _serverHandle, _clientHandle;
    private TerminalSupervisorForeground? _foreground;

    internal static void RequireProductionAdapter() =>
        throw new InvalidDataException("TERMINAL_SUPERVISOR_PRODUCTION_ADAPTER_UNAVAILABLE");

    internal TerminalSupervisorProof(TerminalSupervisorPlan plan, Func<TerminalSupervisorObservation> capture,
        Func<long> monotonicMilliseconds,TerminalLoopPairPin? loopPair=null)
    {
        if (!ValidPlan(plan) || capture is null || monotonicMilliseconds is null||
            (loopPair is not null&&(loopPair.InstanceId!=plan.InstanceId||!loopPair.ValidFor(plan.Launch))))
            throw Invalid();
        _plan=plan;
        _loopPair=loopPair;
        _capture=capture;
        _clock=monotonicMilliseconds;
        try { _start=_lastClock=_clock(); if (_start<0) throw Invalid(); }
        catch (Exception) { throw Invalid(); }
    }

    // EOF, invalid frame, expiry and any denied native fact are final closures.

    internal void Abort()
    {
        lock(_stateGate)Volatile.Write(ref _closed,1);
    }

    // Not a grant: only return the correlation values after accepted scope commit.
    internal TerminalSupervisorBoundContext RequireBoundFixtureContext()
    {
        lock(_stateGate)
        {
            if(_closed!=0 || _connection is null || _invocation is null || _sequence<2)
                throw Invalid();
            return new(_plan.InstanceId,_connection,_invocation);
        }
    }

    internal bool FinalFixtureProofObserved()
    {
        lock(_stateGate)return _closed==0 && _phase==Phases.Length-1 && _foreground is not null && _lastReplyStarted==_sequence;
    }

    // Serialize abort against initiation; a real channel must cancel/close
    // in-flight async I/O. Already transmitted bytes cannot be recalled.
    internal ValueTask BeginFixtureReply(Func<ValueTask> start)
    {
        lock(_stateGate)
        {
            if(_closed!=0 || _sequence<1 || _lastReplyStarted!=_sequence-1)
            {Volatile.Write(ref _closed,1);throw Invalid();}
            _lastReplyStarted=_sequence;
            try{return start();}
            catch(Exception){Volatile.Write(ref _closed,1);throw Invalid();}
        }
    }

    // Private pre-permit control, nonsecret fixture plan and two target
    // handles only. No named endpoint, raw credential, or authority.
    internal static byte[] FixturePermit(ulong childRead,ulong childWrite,uint parentPid,
        TerminalSupervisorPlan plan,string fingerprint)
    {
        if(!ValidPlan(plan)||childRead==0||childWrite==0||childRead>long.MaxValue||
            childWrite>long.MaxValue||childRead==childWrite||parentPid!=(uint)plan.Client.Pid||
            !Hash(fingerprint)||fingerprint==new string('d',64)||fingerprint==new string('e',64))
            throw Invalid();
        var values=Dict();values["version"]="terminal-proof-fixture.v1";
        values["instance_id"]=plan.InstanceId;values["launch"]=LaunchObject(plan.Launch);
        values["client"]=ClientObject(plan.Client);values["scope"]=ScopeObject(plan.Scope);
        values["principal"]=PrincipalObject(plan.Principal);values["token_sha256"]=fingerprint;
        var body=JsonSerializer.SerializeToUtf8Bytes(values);
        if(body.Length is <1 or >MaxBytes)throw Invalid();
        var bytes=new byte[25+body.Length];bytes[0]=(byte)'G';
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(1),childRead);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(9),childWrite);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(17),parentPid);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(21),(uint)body.Length);
        body.CopyTo(bytes.AsSpan(25));return bytes;
    }

    internal byte[] HandleFixtureFrame(ReadOnlySpan<byte> frame)
    {
        if (Volatile.Read(ref _closed)!=0 || Interlocked.Exchange(ref _busy,1)!=0)
        {
            Abort();
            throw Invalid();
        }
        try
        {
            var now=Now();
            var req=DecodeRequest(frame);
            if (req.Sequence!=_sequence+1 || req.InstanceId!=_plan.InstanceId ||
                req.LocalPort!=_plan.Launch.Port || req.RemotePort==req.LocalPort)
                throw Invalid();
            if (_sequence==0)
            {
                if (req.Kind!="accept" || req.InvocationNonce is not null || req.Principal is not null)
                    throw Invalid();
            }
            else
            {
                if (req.Kind=="accept" || req.ConnectionNonce!=_connection ||
                    req.RemotePort!=_remotePort || (_invocation is not null && req.InvocationNonce!=_invocation))
                    throw Invalid();
                if (req.Kind=="close")
                {
                    if (req.InvocationNonce!=_invocation || req.Principal is not null)
                        throw Invalid();
                    // Explicit reserved close never supplies proof and does not
                    // require a new socket observation after disconnect.
                    var result=Reply(req,"closed", "closing",null,null,null,null,null);
                    Abort();
                    return result;
                }
                if (req.InvocationNonce is null || (req.Kind=="foreground"
                    ? req.Principal!=_plan.Principal || _foreground is not null || _phase!=2 || _invocation is null
                    : req.Principal is not null))
                    throw Invalid();
            }

            // The capture is intentionally parameterless: neither the child's
            // requested PID/tuple/phase nor its principal can supply evidence.
            var seen=_capture();
            if (seen is null) throw Invalid();
            RequireCurrent(req,seen);
            var phase=Array.IndexOf(Phases,seen.ClientPhase);
            if (phase<0 || (_sequence==0 ? phase!=0 : phase<_phase || phase>_phase+1) ||
                (_foreground is null && phase>2))
                throw Invalid();
            var current=_foreground;
            if (req.Kind=="foreground")
            {
                if (phase!=2 || !BoundGrant(seen.Foreground,req))
                    throw Invalid();
                current=seen.Foreground;
            }
            else if (current is not null)
            {
                if (seen.Foreground!=current || !BoundGrant(seen.Foreground,req))
                    throw Invalid();
            }
            else if (phase<2 && seen.Foreground is not null)
                throw Invalid();

            // No state/proof committed if parent capture stalled or the pair
            // was asynchronously closed while observing. Future native loop
            // must actively enforce the deadline around the capture and I/O.
            if (Now()-now>=RequestMilliseconds || Volatile.Read(ref _closed)!=0)
                throw Invalid();
            var resultKind=req.Kind switch {
                "accept"=>"accepted","require_scope"=>"scope_proof","foreground"=>"foreground_proof",
                _=>throw Invalid()
            };
            var response=Reply(req,resultKind,seen.ClientPhase,seen.Peer.ServerAfter.ObservedLaunch,
                seen.ClientAfter.Observed,seen.Scope,current is null?null:seen.Principal,current?.GestureNonce);
            if (Now()-now>=RequestMilliseconds || Volatile.Read(ref _closed)!=0)
                throw Invalid();
            lock(_stateGate)
            {
                if(_closed!=0)throw Invalid();
                if (_sequence==0)
                {
                    _connection=req.ConnectionNonce;
                    _remotePort=req.RemotePort;
                    _socketHandle=seen.Peer.SocketAfter.SocketHandle;
                    _serverHandle=seen.Peer.ServerAfter.ProcessHandle;
                    _clientHandle=seen.ClientAfter.ProcessHandle;
                }
                else if (_invocation is null)
                    _invocation=req.InvocationNonce;
                _foreground=current;
                _phase=phase;
                _sequence=req.Sequence;
                return response;
            }
        }
        catch (Exception)
        {
            Abort();
            // Fixed private category only; never native exceptions, raw JSON or
            // ambient paths/credentials.
            throw Invalid();
        }
        finally { Volatile.Write(ref _busy,0); }
    }

    // Terminal-only stronger policy: the old #787 evaluator remains intact.
    // Reuse its complete row validation/three exact tuples, then deny any
    // additional active fixed-port or Core-owned TCP row. Closed/TIME_WAIT/
    // DELETE_TCB rows do not constitute another live session.
    internal static void RequireTerminalPeer(LocalCoreLaunchPin launch,LocalCorePeerEvidence evidence,TerminalLoopPairPin? loopPair=null)
    {
        WindowsLocalCorePeerProof.RequireEvidence(launch,evidence);
        if(loopPair is not null)
        {
            loopPair.RequireRows(launch,evidence);
            return;
        }
        // Existing synthetic exact-three policy remains the no-pin case.
        // The real hosted fixture must always supply its private bootstrap.
        if(evidence.Rows.Count(row=>row.State is not (1 or 11 or 12)&&
            (row.LocalPort==launch.Port||row.RemotePort==launch.Port||row.OwnerPid==launch.ServerPid))!=3)
            throw Invalid();
    }
    private void RequireCurrent(Request req,TerminalSupervisorObservation seen)
    {
        RequireTerminalPeer(_plan.Launch,seen.Peer,_loopPair);
        if (!ValidHeldClient(seen.ClientBefore) || !ValidHeldClient(seen.ClientAfter) ||
            seen.ClientBefore!=seen.ClientAfter || seen.Scope!=_plan.Scope ||
            seen.Principal!=_plan.Principal ||
            seen.Peer.SocketBefore.ClientPid!=_plan.Client.Pid ||
            seen.Peer.SocketBefore.LocalPort!=req.RemotePort ||
            seen.Peer.SocketBefore.RemotePort!=req.LocalPort ||
            (_sequence>0 && (seen.Peer.SocketBefore.SocketHandle!=_socketHandle ||
                seen.Peer.ServerBefore.ProcessHandle!=_serverHandle ||
                seen.ClientBefore.ProcessHandle!=_clientHandle)))
            throw Invalid();
    }

    private bool ValidHeldClient(TerminalSupervisorHeldClient? client)=>
        client is not null && client.ProcessHandle>0 && client.ProcessHandle<ulong.MaxValue &&
        client.HandleLive && client.ImagePinned && client.Observed==_plan.Client;
    private bool BoundGrant(TerminalSupervisorForeground? grant,Request req)=>
        grant is not null && Hash(grant.GestureNonce) && grant.InstanceId==_plan.InstanceId &&
        grant.ConnectionNonce==req.ConnectionNonce && grant.InvocationNonce==req.InvocationNonce &&
        grant.Launch==_plan.Launch && grant.Client==_plan.Client && grant.Scope==_plan.Scope &&
        grant.Principal==_plan.Principal;
    private long Now()
    {
        var next=_clock();
        if (next<_lastClock || next-_start>=TotalMilliseconds || Volatile.Read(ref _closed)!=0)
            throw Invalid();
        return _lastClock=next;
    }

    private sealed record Request(string Kind,string Stage,string InstanceId,string ConnectionNonce,
        string? InvocationNonce,int Sequence,int LocalPort,int RemotePort,TerminalSupervisorPrincipal? Principal);

    private static Request DecodeRequest(ReadOnlySpan<byte> frame)
    {
        if (frame.Length<5 || frame.Length>MaxBytes+4 ||
            BinaryPrimitives.ReadUInt32LittleEndian(frame)!=(uint)(frame.Length-4))
            throw Invalid();
        var payload=frame[4..];
        foreach(var b in payload)if(b>127)throw Invalid();
        using var doc=JsonDocument.Parse(payload.ToArray(),new JsonDocumentOptions{MaxDepth=8});
        var e=doc.RootElement;
        Exact(e,RequestKeys);
        if (Text(e,"version")!=Version || Text(e,"local_ip")!="127.0.0.1" ||
            Text(e,"remote_ip")!="127.0.0.1")
            throw Invalid();
        var kind=Text(e,"kind");var stage=Text(e,"stage");
        if (kind is not ("accept" or "require_scope" or "foreground" or "close") ||
            stage!=(kind=="require_scope"?"scope":kind))
            throw Invalid();
        var instance=Text(e,"instance_id");var connection=Text(e,"connection_nonce");
        var invocation=NullableText(e,"invocation_nonce");
        var sequence=Number(e,"sequence",MaxSequence);
        var local=Number(e,"local_port",65535);var remote=Number(e,"remote_port",65535);
        if (!Id(instance) || !Hash(connection) || (invocation is not null && !Hash(invocation)))
            throw Invalid();
        var principalValue=e.GetProperty("principal");
        TerminalSupervisorPrincipal? principal=null;
        if (principalValue.ValueKind!=JsonValueKind.Null)
        {
            Exact(principalValue,["actor_id","credential_id","subject_keys","permissions","registry_revision"]);
            var subjects=principalValue.GetProperty("subject_keys");var permissions=principalValue.GetProperty("permissions");
            if(subjects.ValueKind!=JsonValueKind.Array || subjects.GetArrayLength()!=1 ||
                permissions.ValueKind!=JsonValueKind.Array || permissions.GetArrayLength()!=1 ||
                permissions[0].GetString()!=Permission || Number(principalValue,"registry_revision",1)!=1)
                throw Invalid();
            principal=new(Text(principalValue,"actor_id"),Text(principalValue,"credential_id"),
                subjects[0].GetString()??throw Invalid());
            if (!ValidPrincipal(principal,principal.SubjectKey))throw Invalid();
        }
        var req=new Request(kind,stage,instance,connection,invocation,sequence,local,remote,principal);
        // Rebuild only the closed schema with canonical primitive types. This
        // rejects any alternate whitespace, ordering, escape, exponent or
        // numeric representation, and duplicates were already rejected.
        if(!payload.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(Correlation(req,req.Kind,PrincipalObject(principal)))))
            throw Invalid();
        return req;
    }

    private static void Exact(JsonElement e,string[] names)
    {
        if (e.ValueKind!=JsonValueKind.Object)throw Invalid();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in e.EnumerateObject())
            if(!names.Contains(p.Name,StringComparer.Ordinal) || !seen.Add(p.Name))throw Invalid();
        if(seen.Count!=names.Length)throw Invalid();
    }
    private static string Text(JsonElement e,string key)=>e.GetProperty(key).GetString()??throw Invalid();
    private static string? NullableText(JsonElement e,string key)=>e.GetProperty(key).ValueKind==JsonValueKind.Null
        ?null:Text(e,key);
    private static int Number(JsonElement e,string key,int maximum)
    {
        var value=e.GetProperty(key);
        if(!value.TryGetInt32(out var n)||n<1||n>maximum)throw Invalid();
        return n;
    }
    private static bool Id(string? s)=>s is not null && Guid.TryParseExact(s,"D",out var guid) &&
        guid!=Guid.Empty && s==guid.ToString("D");
    private static bool Hash(string? s)=>s is {Length:64} && s.Any(c=>c!='0') &&
        s.All(c=>char.IsAsciiDigit(c)||c is >= 'a' and <= 'f');
    private static bool Label(string? s)=>s is {Length:>=1 and <=80} && char.IsAsciiLetterOrDigit(s[0]) &&
        s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '.' or '-');
    private static bool Subject(string? s)=>s is {Length:>=6 and <=68} &&
        s.StartsWith("pet:",StringComparison.Ordinal) &&
        (char.IsAsciiDigit(s[4]) || s[4] is >= 'a' and <= 'z') &&
        s.AsSpan(4).ToArray().All(c=>char.IsAsciiDigit(c)||c is >= 'a' and <= 'z' or '-');
    private static bool ValidPrincipal(TerminalSupervisorPrincipal? p,string subject)=>p is not null &&
        Label(p.ActorId)&&Label(p.CredentialId)&&Subject(p.SubjectKey)&&p.SubjectKey==subject;
    private static bool ValidClient(TerminalSupervisorClientPin? c)=>c is not null&&c.Pid>0&&c.CreationFileTime>0&&
        c.OwnerSid is {Length:>0 and <=184}&&Hash(c.ImageSha256)&&Hash(c.ImageIdentitySha256);
    private static bool ValidPlan(TerminalSupervisorPlan? p)=>p is not null&&Id(p.InstanceId)&&
        ValidClient(p.Client)&&p.Launch is not null&&p.Client.Pid!=p.Launch.ServerPid&&
        p.Client.OwnerSid==p.Launch.OwnerSid&&ValidScope(p.Scope)&&p.Scope.NewBuildSha256==p.Client.ImageSha256&&
        ValidPrincipal(p.Principal,p.Scope.SubjectKey);
    private static bool ValidScope(TerminalSupervisorScope? s)=>s is not null&&Subject(s.SubjectKey)&&
        s.Action=="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY"&&Id(s.TerminalRunId)&&
        Hash(s.ScopeSha256)&&Hash(s.OwnerDecisionSha256)&&Hash(s.PinSha256)&&Hash(s.NewBuildSha256)&&
        Hash(s.MarkerSha256)&&Hash(s.OriginalConsumedUseSha256)&&Hash(s.ContinuationUseSha256)&&
        Hash(s.SettledBaselineSha256)&&s.OriginalConsumedUseSha256!=s.ContinuationUseSha256;

    private static SortedDictionary<string,object?> Dict()=>new(StringComparer.Ordinal);
    private static SortedDictionary<string,object?> Correlation(Request r,string kind,object? principal)
    {
        var d=Dict();
        d["version"]=Version;d["kind"]=kind;d["stage"]=r.Stage;d["instance_id"]=r.InstanceId;
        d["connection_nonce"]=r.ConnectionNonce;d["invocation_nonce"]=r.InvocationNonce;d["sequence"]=r.Sequence;
        d["local_ip"]="127.0.0.1";d["local_port"]=r.LocalPort;d["remote_ip"]="127.0.0.1";d["remote_port"]=r.RemotePort;
        d["principal"]=principal;
        return d;
    }
    private static SortedDictionary<string,object?>? PrincipalObject(TerminalSupervisorPrincipal? p)=>p is null?null:
        new SortedDictionary<string,object?>(StringComparer.Ordinal){
            ["actor_id"]=p.ActorId,["credential_id"]=p.CredentialId,["subject_keys"]=new[]{p.SubjectKey},
            ["permissions"]=new[]{Permission},["registry_revision"]=1};
    private static SortedDictionary<string,object?>? LaunchObject(LocalCoreLaunchPin? p)=>p is null?null:
        new SortedDictionary<string,object?>(StringComparer.Ordinal){
            ["server_pid"]=p.ServerPid,["creation_filetime"]=p.CreationFileTime,["port"]=p.Port,["owner_sid"]=p.OwnerSid,
            ["instance_sha256"]=p.InstanceSha256,["profile_sha256"]=p.ProfileSha256,["core_package_sha256"]=p.CorePackageSha256,
            ["executable_sha256"]=p.ExecutableSha256,["launch_command_sha256"]=p.LaunchCommandSha256,
            ["executable_identity_sha256"]=p.ExecutableIdentitySha256};
    private static SortedDictionary<string,object?>? ClientObject(TerminalSupervisorClientPin? p)=>p is null?null:
        new SortedDictionary<string,object?>(StringComparer.Ordinal){
            ["pid"]=p.Pid,["creation_filetime"]=p.CreationFileTime,["owner_sid"]=p.OwnerSid,
            ["image_sha256"]=p.ImageSha256,["image_identity_sha256"]=p.ImageIdentitySha256};
    private static SortedDictionary<string,object?>? ScopeObject(TerminalSupervisorScope? s)=>s is null?null:
        new SortedDictionary<string,object?>(StringComparer.Ordinal){
            ["subject_key"]=s.SubjectKey,["action"]=s.Action,["terminal_run_id"]=s.TerminalRunId,
            ["scope_sha256"]=s.ScopeSha256,["owner_decision_sha256"]=s.OwnerDecisionSha256,["pin_sha256"]=s.PinSha256,
            ["new_build_sha256"]=s.NewBuildSha256,["marker_sha256"]=s.MarkerSha256,
            ["original_consumed_use_sha256"]=s.OriginalConsumedUseSha256,["continuation_use_sha256"]=s.ContinuationUseSha256,
            ["settled_baseline_sha256"]=s.SettledBaselineSha256};
    private static byte[] Reply(Request req,string kind,string phase,LocalCoreLaunchPin? launch,
        TerminalSupervisorClientPin? client,TerminalSupervisorScope? scope,TerminalSupervisorPrincipal? principal,
        string? gesture)
    {
        var d=Correlation(req,kind,PrincipalObject(principal));
        d["launch"]=LaunchObject(launch);d["client"]=ClientObject(client);d["scope"]=ScopeObject(scope);
        d["client_phase"]=phase;d["gesture_nonce"]=gesture;
        var bytes=JsonSerializer.SerializeToUtf8Bytes(d);
        if(bytes.Length is <1 or >MaxBytes)throw Invalid();
        var frame=new byte[bytes.Length+4];
        BinaryPrimitives.WriteUInt32LittleEndian(frame,(uint)bytes.Length);
        bytes.CopyTo(frame.AsSpan(4));
        return frame;
    }
    private static InvalidDataException Invalid()=>new("TERMINAL_SUPERVISOR_PROOF_UNVERIFIED");
}
