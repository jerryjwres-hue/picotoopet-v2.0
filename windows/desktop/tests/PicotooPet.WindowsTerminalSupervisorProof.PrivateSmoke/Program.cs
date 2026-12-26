using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PicotooPet.Desktop.Core.OwnerReview;

#if !PROOF_SERVICE_PRESENT
Console.WriteLine("TERMINAL_SUPERVISOR_PROOF_RED: private proof service absent");
return 1;
#else
return Run();

static int Run()
{
    var cases = 0;
    void Deny(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { cases++; return; }
        throw new InvalidOperationException("EXPECTED_DENIAL_MISSING");
    }
    void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("SYNTHETIC_PROOF_ASSERTION");
        cases++;
    }
    var launch = new LocalCoreLaunchPin(100, 123456, 15421, "S-1-5-21-1-2-3-1001",
        H('a'), H('b'), H('c'), H('d'), H('e'), H('f'));
    var client = new TerminalSupervisorClientPin(101, 234567, launch.OwnerSid, H('1'), H('2'));
    var scope = new TerminalSupervisorScope("pet:fixture", "QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY",
        "11111111-2222-3333-4444-555555555555", H('3'), H('4'), H('5'), client.ImageSha256,
        H('6'), H('7'), H('8'), H('9'));
    var principal = new TerminalSupervisorPrincipal("fixture-owner", "fixture-credential", scope.SubjectKey);
    const string instance = "22222222-3333-4444-5555-666666666666";
    var connection=H('a');
    var invocation=H('b');
    var clientSocket = new LocalCoreSocketEvidence(55, client.Pid, client.OwnerSid, true,
        AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp, IPAddress.Loopback, 16001,
        IPAddress.Loopback, launch.Port);
    var server = new LocalCoreHeldProcessEvidence(56,true,true,launch);
    var clientHeld = new TerminalSupervisorHeldClient(57, true, true, client);
    LocalCoreTcpRow[] rows = [
        new(IPAddress.Loopback, launch.Port, IPAddress.Any, 0, 2, launch.ServerPid),
        new(IPAddress.Loopback, clientSocket.LocalPort, IPAddress.Loopback, launch.Port, 5, client.Pid),
        new(IPAddress.Loopback, launch.Port, IPAddress.Loopback, clientSocket.LocalPort, 5, launch.ServerPid)];
    var peer = new LocalCorePeerEvidence(clientSocket,server,true,true,rows,clientSocket,server);
    var plan = new TerminalSupervisorPlan(instance,launch,client,scope,principal);
    TerminalSupervisorObservation Valid(string phase="connecting", TerminalSupervisorForeground? grant=null) =>
        new(peer,clientHeld,clientHeld,scope,principal,phase,grant);
    TerminalSupervisorForeground Grant() =>
        new(instance,connection,invocation,H('c'),launch,client,scope,principal);
    var clock=1000L;
    var calls=0;
    TerminalSupervisorObservation observed=Valid();
    TerminalSupervisorProof New() => new(plan, () => { calls++; return observed; }, () => clock);
    byte[] Request(string kind,int seq,string? inv=null,SortedDictionary<string,object?>? p=null,
                   Dictionary<string,object?>? overrides=null)
    {
        var d = new SortedDictionary<string,object?>(StringComparer.Ordinal) {
            ["version"]="terminal-peer-proof.v1",["kind"]=kind,
            ["stage"]=kind=="require_scope"?"scope":kind,
            ["instance_id"]=instance,["connection_nonce"]=connection,["invocation_nonce"]=inv,
            ["sequence"]=seq,["local_ip"]="127.0.0.1",["local_port"]=launch.Port,
            ["remote_ip"]="127.0.0.1",["remote_port"]=clientSocket.LocalPort,["principal"]=p
        };
        if(overrides is not null)foreach(var pair in overrides)d[pair.Key]=pair.Value;
        return Frame(JsonSerializer.SerializeToUtf8Bytes(d));
    }
    var p = new SortedDictionary<string,object?>(StringComparer.Ordinal){
        ["actor_id"]=principal.ActorId,["credential_id"]=principal.CredentialId,
        ["subject_keys"]=new[]{scope.SubjectKey},["permissions"]=new[]{"diagnostic.terminal_disposition"},
        ["registry_revision"]=1
    };
    JsonElement Read(byte[] frame)
    {
        var count=BinaryPrimitives.ReadUInt32LittleEndian(frame);
        Check(count==frame.Length-4 && count<=4096);
        using var doc=JsonDocument.Parse(frame.AsMemory(4));
        return doc.RootElement.Clone();
    }
    TerminalSupervisorProof Accept()
    {
        observed=Valid(); clock=1000;
        var svc=New();
        var request=Request("accept",1);
        Check(request.Length==352 && Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(request.AsSpan(4)))=="b48c3f9879d0bc298f1e0be778e81ec9a80a1c59563e246bda3b422bb6f9ced5");
        var response=svc.HandleFixtureFrame(request);
        Check(response.Length==2144 && Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(response.AsSpan(4)))=="904f63205922220a387d1ad95d1da65c8a540c589e57534caadbec584b8b1aba");
        var r=Read(response);
        Check(r.GetProperty("kind").GetString()=="accepted" &&
              r.GetProperty("scope").GetProperty("new_build_sha256").GetString()==scope.NewBuildSha256 &&
              r.GetProperty("launch").GetProperty("server_pid").GetInt32()==launch.ServerPid &&
              r.GetProperty("client").GetProperty("pid").GetInt32()==client.Pid &&
              r.GetProperty("principal").ValueKind==JsonValueKind.Null &&
              r.GetProperty("gesture_nonce").ValueKind==JsonValueKind.Null);
        return svc;
    }
    TerminalSupervisorProof InApprove()
    {
        var svc=Accept();
        observed=Valid("auth"); _=svc.HandleFixtureFrame(Request("require_scope",2,invocation));
        observed=Valid("approve"); _=svc.HandleFixtureFrame(Request("require_scope",3,invocation));
        return svc;
    }
    var bindingProbe=Accept();
    Deny(()=>bindingProbe.RequireBoundFixtureContext());
    observed=Valid("auth");
    _=bindingProbe.HandleFixtureFrame(Request("require_scope",2,invocation));
    var writerProbe=Accept();var writes=0;
    writerProbe.BeginFixtureReply(()=>{writes++;return ValueTask.CompletedTask;}).AsTask().GetAwaiter().GetResult();
    Deny(()=>writerProbe.BeginFixtureReply(()=>{writes++;return ValueTask.CompletedTask;}).AsTask().GetAwaiter().GetResult());
    Check(writes==1);
    var bound=bindingProbe.RequireBoundFixtureContext();
    Check(bound.InstanceId==instance && bound.ConnectionNonce==connection && bound.InvocationNonce==invocation);
    bindingProbe.Abort();
    Deny(()=>bindingProbe.RequireBoundFixtureContext());
    Deny(()=>bindingProbe.BeginFixtureReply(()=>ValueTask.CompletedTask).AsTask().GetAwaiter().GetResult());
    var permit=TerminalSupervisorProof.FixturePermit(201,202,(uint)client.Pid,plan,H('8'));
    Check(permit[0]==(byte)'G' && BinaryPrimitives.ReadUInt64LittleEndian(permit.AsSpan(1))==201 &&
          BinaryPrimitives.ReadUInt64LittleEndian(permit.AsSpan(9))==202 &&
          BinaryPrimitives.ReadUInt32LittleEndian(permit.AsSpan(17))==(uint)client.Pid &&
          BinaryPrimitives.ReadUInt32LittleEndian(permit.AsSpan(21))==permit.Length-25);
    using(var permitJson=JsonDocument.Parse(permit.AsMemory(25)))
        Check(permitJson.RootElement.GetProperty("version").GetString()=="terminal-proof-fixture.v1" &&
              permitJson.RootElement.GetProperty("token_sha256").GetString()==H('8') &&
              permitJson.RootElement.GetProperty("launch").GetProperty("server_pid").GetInt32()==launch.ServerPid &&
              permitJson.RootElement.GetProperty("scope").GetProperty("new_build_sha256").GetString()==client.ImageSha256);
    Deny(()=>TerminalSupervisorProof.FixturePermit(201,201,(uint)client.Pid,plan,H('8')));
    Deny(()=>TerminalSupervisorProof.FixturePermit(201,202,(uint)client.Pid+1,plan,H('8')));
    Deny(()=>TerminalSupervisorProof.FixturePermit(201,202,(uint)client.Pid,plan,H('0')));
    var good=InApprove();
    observed=Valid("approve",Grant());
    var fg=Read(good.HandleFixtureFrame(Request("foreground",4,invocation,p)));
    Check(fg.GetProperty("client_phase").GetString()=="approve" &&
          fg.GetProperty("gesture_nonce").GetString()==Grant().GestureNonce &&
          fg.GetProperty("principal").GetProperty("credential_id").GetString()==principal.CredentialId);
    var seq=5;
    foreach(var phase in new[]{"claim","consume","current-preflight","current-before-current-evidence",
                               "current-first-cas","current-final-cas"})
    {
        observed=Valid(phase,Grant());
        var current=Read(good.HandleFixtureFrame(Request("require_scope",seq++,invocation)));
        Check(current.GetProperty("client_phase").GetString()==phase &&
              current.GetProperty("gesture_nonce").GetString()==Grant().GestureNonce &&
              current.GetProperty("scope").GetProperty("settled_baseline_sha256").GetString()==scope.SettledBaselineSha256);
        _=good.HandleFixtureFrame(Request("require_scope",seq++,invocation)); // repeated callback, not repeated gesture
    }
    good.Abort();
    Deny(()=>good.HandleFixtureFrame(Request("require_scope",seq,invocation)));

    // Fresh proof must re-read independently captured actual native evidence, not echo request.
    var badAccepts=new[]{
        new Dictionary<string,object?>{["remote_port"]=16002},
        new Dictionary<string,object?>{["local_port"]=launch.Port+1},
        new Dictionary<string,object?>{["local_ip"]="::1"},
        new Dictionary<string,object?>{["remote_ip"]="127.0.0.2"},
        new Dictionary<string,object?>{["instance_id"]="33333333-4444-5555-6666-777777777777"},
        new Dictionary<string,object?>{["unknown"]=false},
        new Dictionary<string,object?>{["sequence"]=2},
        new Dictionary<string,object?>{["connection_nonce"]=H('0')},
        new Dictionary<string,object?>{["invocation_nonce"]=invocation},
        new Dictionary<string,object?>{["principal"]=p},
        new Dictionary<string,object?>{["stage"]="scope"},
    };
    foreach(var diff in badAccepts)
    {
        observed=Valid();var svc=New();
        Deny(()=>svc.HandleFixtureFrame(Request("accept",1,overrides:diff)));
        Deny(()=>svc.HandleFixtureFrame(Request("accept",1))); // latched denial
    }
    var canonical=Encoding.ASCII.GetString(Request("accept",1).AsSpan(4));
    foreach(var bytes in new[]{
        Frame(Encoding.ASCII.GetBytes(canonical.Insert(1," "))),
        Frame(Encoding.ASCII.GetBytes(canonical.Insert(1,"\"kind\":\"accept\","))),
        Frame(Encoding.ASCII.GetBytes(canonical.Replace("\"sequence\":1","\"sequence\":1.0"))),
        Frame(Encoding.ASCII.GetBytes(canonical.Replace("127.0.0.1","127.0.0.\\u0031"))),
        Frame(Encoding.ASCII.GetBytes(canonical+"\n")),
        Frame(new byte[4097]), new byte[3],Request("accept",1).Concat(new byte[]{0}).ToArray()
    })
    { observed=Valid();var svc=New();Deny(()=>svc.HandleFixtureFrame(bytes)); }
    var oneSocket=Accept();observed=Valid("auth") with {Peer=peer with {Rows=rows.Append(
        new LocalCoreTcpRow(IPAddress.Loopback,launch.Port,IPAddress.Loopback,16009,5,launch.ServerPid)).ToArray()}};
    Deny(()=>oneSocket.HandleFixtureFrame(Request("require_scope",2,invocation)));
    var childExternal=Accept();observed=Valid("auth") with {Peer=peer with {Rows=rows.Append(
        new LocalCoreTcpRow(IPAddress.Loopback,16010,IPAddress.Loopback,443,5,launch.ServerPid)).ToArray()}};
    Deny(()=>childExternal.HandleFixtureFrame(Request("require_scope",2,invocation)));
    var unrelatedAllowed=Accept();observed=Valid("auth") with {Peer=peer with {Rows=rows.Append(
        new LocalCoreTcpRow(IPAddress.Loopback,16010,IPAddress.Loopback,443,5,999)).ToArray()}};
    _=unrelatedAllowed.HandleFixtureFrame(Request("require_scope",2,invocation));Check(true);
    var mutated=new[]{
        Valid() with { Peer=peer with { Ipv6Complete=false } },
        Valid() with { Peer=peer with { Rows=rows[..2] } },
        Valid() with { Peer=peer with { SocketAfter=clientSocket with { SocketHandle=58 } } },
        Valid() with { Peer=peer with { ServerAfter=server with { ObservedLaunch=launch with { ProfileSha256=H('9') } } } },
        Valid() with { ClientAfter=clientHeld with { ImagePinned=false } },
        Valid() with { ClientBefore=clientHeld with { Observed=client with { CreationFileTime=999 } } },
        Valid() with { Scope=scope with { MarkerSha256=H('f') } },
        Valid() with { Principal=principal with { CredentialId="other" } },
        Valid() with { ClientPhase="auth" }
    };
    foreach(var item in mutated)
    { observed=item; var svc=New(); Deny(()=>svc.HandleFixtureFrame(Request("accept",1))); }
    var skipped=Accept(); observed=Valid("claim",Grant());
    Deny(()=>skipped.HandleFixtureFrame(Request("require_scope",2,invocation)));
    var nonce=Accept(); observed=Valid("auth");
    _=nonce.HandleFixtureFrame(Request("require_scope",2,invocation));
    Deny(()=>nonce.HandleFixtureFrame(Request("require_scope",3,H('e'))));
    var repeat=InApprove(); observed=Valid("approve",Grant());
    _=repeat.HandleFixtureFrame(Request("foreground",4,invocation,p));
    Deny(()=>repeat.HandleFixtureFrame(Request("foreground",5,invocation,p)));
    var early=Accept(); observed=Valid("auth",Grant());
    Deny(()=>early.HandleFixtureFrame(Request("foreground",2,invocation,p)));
    foreach(var grant in new TerminalSupervisorForeground?[]{
        null,Grant() with { InvocationNonce=H('d') },Grant() with { ConnectionNonce=H('d') },
        Grant() with { Scope=scope with { PinSha256=H('d') } },Grant() with { Principal=principal with { ActorId="other" } },
        Grant() with { Client=client with { ImageIdentitySha256=H('d') } },Grant() with { GestureNonce=H('0') }
    })
    {
        var svc=InApprove(); observed=Valid("approve",grant);
        Deny(()=>svc.HandleFixtureFrame(Request("foreground",4,invocation,p)));
    }
    var revocation=InApprove(); observed=Valid("approve",Grant());
    _=revocation.HandleFixtureFrame(Request("foreground",4,invocation,p));
    observed=Valid("claim",null);
    Deny(()=>revocation.HandleFixtureFrame(Request("require_scope",5,invocation)));
    var changedGesture=InApprove(); observed=Valid("approve",Grant());
    _=changedGesture.HandleFixtureFrame(Request("foreground",4,invocation,p));
    observed=Valid("claim",Grant() with { GestureNonce=H('d') });
    Deny(()=>changedGesture.HandleFixtureFrame(Request("require_scope",5,invocation)));
    var changedHandle=Accept(); observed=Valid("auth") with { Peer=peer with {
        SocketBefore=clientSocket with { SocketHandle=58 }, SocketAfter=clientSocket with { SocketHandle=58 } }};
    Deny(()=>changedHandle.HandleFixtureFrame(Request("require_scope",2,invocation)));
    var regression=InApprove(); observed=Valid("auth");
    Deny(()=>regression.HandleFixtureFrame(Request("require_scope",4,invocation)));
    var noGesture=InApprove(); observed=Valid("claim");
    Deny(()=>noGesture.HandleFixtureFrame(Request("require_scope",4,invocation)));
    var wrongPrincipal=InApprove(); observed=Valid("approve",Grant());
    var wrong=new SortedDictionary<string,object?>(p,StringComparer.Ordinal){["registry_revision"]=2};
    Deny(()=>wrongPrincipal.HandleFixtureFrame(Request("foreground",4,invocation,wrong)));
    var expired=Accept(); clock+=180000;
    Deny(()=>expired.HandleFixtureFrame(Request("require_scope",2,invocation)));
    var backward=Accept(); clock--;
    Deny(()=>backward.HandleFixtureFrame(Request("require_scope",2,invocation)));
    clock=1000; observed=Valid();
    var slow=new TerminalSupervisorProof(plan,()=>{ clock+=5000; return observed; },()=>clock);
    Deny(()=>slow.HandleFixtureFrame(Request("accept",1)));
    var fault=new TerminalSupervisorProof(plan,()=>throw new IOException("private synthetic path"),()=>clock);
    Deny(()=>fault.HandleFixtureFrame(Request("accept",1)));
    Deny(()=>fault.HandleFixtureFrame(Request("accept",1)));
    var cap=Accept();
    observed=Valid("auth");
    for(var i=2;i<=512;i++)_=cap.HandleFixtureFrame(Request("require_scope",i,invocation));
    Deny(()=>cap.HandleFixtureFrame(Request("require_scope",513,invocation)));
    var close=Accept();
    var count=calls;
    close.Abort();
    Deny(()=>close.HandleFixtureFrame(Request("require_scope",2,invocation)));
    Check(calls==count);
    var reserved=Accept();
    count=calls;
    var closed=Read(reserved.HandleFixtureFrame(Request("close",2)));
    Check(closed.GetProperty("kind").GetString()=="closed" &&
          closed.GetProperty("launch").ValueKind==JsonValueKind.Null &&
          closed.GetProperty("scope").ValueKind==JsonValueKind.Null &&
          closed.GetProperty("client_phase").GetString()=="closing" && calls==count);
    Deny(()=>reserved.HandleFixtureFrame(Request("accept",3)));
    Deny(TerminalSupervisorProof.RequireProductionAdapter);
    // CPU-only sanitized trace: native results injected as numbers, no Win32 or handles.
    var traceType=typeof(TerminalSupervisorProof).Assembly.GetType("PicotooPet.Desktop.Core.OwnerReview.TerminalPrepermitTrace");
    if(traceType is null)throw new InvalidOperationException("TERMINAL_PREPERMIT_TRACE_RED: closed trace absent");
    TerminalPrepermitTraceFixture.Run(traceType);
    var aclType=typeof(TerminalSupervisorProof).Assembly.GetType("PicotooPet.Desktop.Core.OwnerReview.TerminalPipeAclPolicy");
    if(aclType is null)throw new InvalidOperationException("TERMINAL_PIPE_ACL_RED: exact TokenUser ACL verifier absent");
    TerminalPipeAclFixture.Run(aclType);
    var metadataType=typeof(TerminalSupervisorProof).Assembly.GetType("PicotooPet.Desktop.Core.OwnerReview.TerminalPipeMetadataPolicy");
    if(metadataType is null)throw new InvalidOperationException("TERMINAL_PIPE_METADATA_RED: exact reject-remote endpoint contract absent");
    TerminalPipeMetadataFixture.Run(metadataType,traceType);
    var peerTraceType=typeof(TerminalSupervisorProof).Assembly.GetType("PicotooPet.Desktop.Core.OwnerReview.TerminalPeerTrace");
    if(peerTraceType is null)throw new InvalidOperationException("TERMINAL_PEER_TRACE_RED: bounded peer diagnostic absent");
    TerminalPeerTraceFixture.Run(peerTraceType,launch,peer);
    var loopPairType=typeof(TerminalSupervisorProof).Assembly.GetType("PicotooPet.Desktop.Core.OwnerReview.TerminalLoopPairPin");
    if(loopPairType is null)throw new InvalidOperationException("TERMINAL_LOOP_PAIR_RED: exact bootstrap and held loop tuple absent");
    TerminalLoopPairProofFixture.Run(loopPairType,plan,clientHeld,peer,Request("accept",1),Request("require_scope",2,invocation),Request("require_scope",3,invocation));
    Console.WriteLine($"TERMINAL_SUPERVISOR_PROOF=PASS; SYNTHETIC_CASES={cases}; REAL_TRANSPORT=ABSENT; NO_AUTHORITY");
    return 0;
}
static string H(char ch)=>new(ch,64);
static byte[] Frame(byte[] json)
{
    var frame=new byte[json.Length+4];
    BinaryPrimitives.WriteUInt32LittleEndian(frame,(uint)json.Length);
    json.CopyTo(frame.AsSpan(4));return frame;
}
#endif
