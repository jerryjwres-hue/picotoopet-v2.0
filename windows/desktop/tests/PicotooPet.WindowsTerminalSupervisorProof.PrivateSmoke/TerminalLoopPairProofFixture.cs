using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using PicotooPet.Desktop.Core.OwnerReview;

internal static class TerminalLoopPairProofFixture
{
    internal static void Run(Type type,TerminalSupervisorPlan plan,TerminalSupervisorHeldClient client,
        LocalCorePeerEvidence original,byte[] accept,byte[] authenticate,byte[] nextScope)
    {
        const BindingFlags hidden=BindingFlags.Static|BindingFlags.NonPublic;
        var parse=type.GetMethod("Parse",hidden)!;
        var proof=typeof(TerminalSupervisorProof).GetMethod("RequireTerminalPeer",hidden)!;
        var closed=type.GetMethod("RequireClosed",hidden)!;
        var instance=plan.InstanceId;
        var launch=plan.Launch with{InstanceSha256=Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(instance)))};
        var server=original.ServerBefore with{ObservedLaunch=launch};
        var peer=original with{ServerBefore=server,ServerAfter=server};
        var a=16002;var b=16003;
        byte[] Frame(int local,int remote,string id)
        {
            var bytes=new byte[48];
            "TPLOOP01"u8.CopyTo(bytes);
            Encoding.ASCII.GetBytes(id).CopyTo(bytes,8);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(44),checked((ushort)local));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(46),checked((ushort)remote));
            return bytes;
        }
        object Parse(byte[] bytes)=>
            parse.Invoke(null,[bytes,instance,launch.Port])!;
        void Verify(LocalCorePeerEvidence evidence,object? pin,LocalCoreLaunchPin? expected=null)=>
            proof.Invoke(null,[expected??launch,evidence,pin]);
        void Closed(LocalCoreTcpRow[] rows,object pin)=>closed.Invoke(null,[rows,pin]);
        void Deny(Action action)
        {
            try{action();}
            catch(TargetInvocationException error) when(error.InnerException is InvalidDataException){return;}
            catch(InvalidDataException){return;}
            throw new InvalidDataException("TERMINAL_LOOP_PAIR_EXPECTED_DENIAL");
        }
        var frame=Frame(a,b,instance);
        var pin=Parse(frame);
        if(frame.Length!=48||Convert.ToHexStringLower(SHA256.HashData(frame))!="8733b7ec9b2e82eee3afc077d1cc6f0c720a32dbf3bb8be396e69f9e5a68d583")
            throw new InvalidDataException("TERMINAL_LOOP_PAIR_CANONICAL_SAMPLE");
        var x=new LocalCoreTcpRow(IPAddress.Loopback,a,IPAddress.Loopback,b,5,launch.ServerPid);
        var y=new LocalCoreTcpRow(IPAddress.Loopback,b,IPAddress.Loopback,a,5,launch.ServerPid);
        LocalCorePeerEvidence With(params LocalCoreTcpRow[] extra)=>peer with{Rows=peer.Rows.Concat(extra).ToArray()};
        Verify(peer,null);
        Verify(With(x,y),pin);
        Deny(()=>Verify(peer,pin));
        Deny(()=>Verify(With(x,y),null));
        Deny(()=>Verify(With(x),pin));
        Deny(()=>Verify(With(x,y,x),pin));
        Deny(()=>Verify(With(x,y,y with{State=11}),pin));
        Deny(()=>Verify(With(x,y with{State=6}),pin));
        Deny(()=>Verify(With(x,y with{OwnerPid=peer.SocketBefore.ClientPid}),pin));
        Deny(()=>Verify(With(x,y with{Local=IPAddress.Any}),pin));
        Deny(()=>Verify(With(x,y with{Remote=IPAddress.Parse("127.0.0.2")}),pin));
        Deny(()=>Verify(With(x,y with{RemotePort=a+10}),pin));
        Deny(()=>Verify(With(x,y,new(IPAddress.Loopback,16004,IPAddress.Loopback,16005,5,launch.ServerPid)),pin));
        Deny(()=>Verify(With(x,y,new(IPAddress.Loopback,a,IPAddress.Loopback,16006,5,999)),pin));
        Deny(()=>Verify(With(x,y,x with{Local=IPAddress.Loopback.MapToIPv6(),Remote=IPAddress.Loopback.MapToIPv6()}),pin));
        // Same exact mapped wakeup tuple is ambiguous even after close.
        foreach(var nonactive in new uint[]{1,11,12})
        {
            Deny(()=>Verify(With(x,y,x with{State=nonactive,Local=IPAddress.Loopback.MapToIPv6(),Remote=IPAddress.Loopback.MapToIPv6()}),pin));
            Deny(()=>Verify(With(x,y,y with{State=nonactive,Local=IPAddress.Loopback.MapToIPv6(),Remote=IPAddress.Loopback.MapToIPv6()}),pin));
            Verify(With(x,y,new(IPAddress.Loopback.MapToIPv6(),a,IPAddress.Loopback.MapToIPv6(),16006,nonactive,999)),pin);
        }
        Deny(()=>Verify(With(x,y,new(IPAddress.Loopback,launch.Port,IPAddress.Loopback,16006,5,999)),pin));
        Verify(With(x,y,new(IPAddress.Loopback,16004,IPAddress.Loopback,16005,5,999)),pin);
        Verify(With(x,y,new(IPAddress.Loopback,a,IPAddress.Loopback,16006,11,999)),pin);
        Deny(()=>Verify(With(x,y),pin,launch with{InstanceSha256=new string('f',64)}));
        var overlap=Parse(Frame(peer.SocketBefore.LocalPort,b,instance));
        Deny(()=>Verify(With(x,y),overlap));
        foreach(var bad in new[]{Frame(0,b,instance),Frame(a,a,instance),Frame(launch.Port,b,instance),
            Frame(a,launch.Port,instance),Frame(a,b,"11111111-2222-3333-4444-555555555555"),
            frame[..^1],frame.Concat(new byte[]{0}).ToArray()})
            Deny(()=>Parse(bad));
        var wrongMagic=frame.ToArray();wrongMagic[0]=0;Deny(()=>Parse(wrongMagic));
        var wrongUuid=frame.ToArray();wrongUuid[8]=0xFF;Deny(()=>Parse(wrongUuid));
        Closed([x with{State=11},y with{State=12}],pin);
        Closed([],pin);
        Deny(()=>Closed([x],pin));
        Deny(()=>Closed([y with{OwnerPid=999,State=2}],pin));
        // Real pure supervisor keeps the private pin for all subsequent
        // proof frames: exact accepted pair, then changed tuple fails/latches.
        var boundPlan=plan with{Launch=launch};
        var observed=new TerminalSupervisorObservation(With(x,y),client,client,plan.Scope,plan.Principal,"connecting",null);
        var ctor=typeof(TerminalSupervisorProof).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        var service=(TerminalSupervisorProof)ctor.Invoke([boundPlan,(Func<TerminalSupervisorObservation>)(()=>observed),(Func<long>)(()=>1000L),pin]);
        _=service.HandleFixtureFrame(accept);
        observed=observed with{ClientPhase="auth"};
        _=service.HandleFixtureFrame(authenticate);
        _=service.RequireBoundFixtureContext();
        observed=observed with{ClientPhase="approve",Peer=With(x,y with{RemotePort=a+10})};
        Deny(()=>service.HandleFixtureFrame(nextScope));
        Deny(()=>service.RequireBoundFixtureContext());
        // Diagnostic uses the exact same snapshot: 1/1 exact reciprocal,
        // 2 pair active, 5 relevant active, zero mismatches. No raw ports.
        var traceType=type.Assembly.GetType("PicotooPet.Desktop.Core.OwnerReview.TerminalPeerTrace")!;
        var trace=Activator.CreateInstance(traceType,nonPublic:true)!;
        var observe=traceType.GetMethod("ObserveLoopPair",BindingFlags.Instance|BindingFlags.NonPublic)!;
        observe.Invoke(trace,[launch,pin,With(x,y).Rows]);
        var summary=(string)traceType.GetMethod("Line",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(trace,['M'])!;
        if(!summary.EndsWith(",1,1,2,5,0,----,----,----,-1",StringComparison.Ordinal))
            throw new InvalidDataException("TERMINAL_LOOP_PAIR_DIAGNOSTIC");        Console.WriteLine("TERMINAL_LOOP_PAIR_PROOF=PASS; FIXED_PRIVATE_BOOTSTRAP; EXACT_TWO_RECIPROCAL_ROWS; NO_GENERIC_EXEMPTION; CLOSED_SYNTHETIC; NO_NATIVE");
    }
}
