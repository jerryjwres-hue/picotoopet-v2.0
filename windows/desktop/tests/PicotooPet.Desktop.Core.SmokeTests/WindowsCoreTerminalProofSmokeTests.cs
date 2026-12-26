using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static PicotooPet.Desktop.Core.OwnerReview.TerminalPrepermitTrace;
using PeerContext=PicotooPet.Desktop.Core.OwnerReview.TerminalPeerTrace.Context;
using PeerStep=PicotooPet.Desktop.Core.OwnerReview.TerminalPeerTrace.Step;
using PicotooPet.Desktop.Core.OwnerReview;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Separate hosted terminal-only mode. Reuses #787 held-slot and actual
// strict GUI Job/identity/network collectors, not the full create_app path.
// All marker/archive and owner facts in this mode are generic TEMP fixtures.
internal static partial class WindowsCoreDirectGuiSmokeTests
{
    private const string TerminalRef="refs/heads/validation/windows-core-terminal-proof-eval-20261226-r9";
    private const string TerminalChildRelative="tests/integration/windows_core_terminal_proof_child.py";
    private static void TerminalHosted()
    {
        Require(PreparedDirectorOwnedRuntimeSmokeTests.IsHostedGuiFixture()&&
            Environment.GetEnvironmentVariable("GITHUB_REF")==TerminalRef,
            "TERMINAL_PROOF_HOSTED_ONLY");
    }

    internal static async Task RunTerminalProofAsync(string profilePath,string profileSha)
    {
        TerminalHosted();
        var runner=Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")??throw new InvalidDataException("TERMINAL_PROOF_TEMP"));
        Require(Environment.ProcessPath is not null&&Under(Environment.ProcessPath,runner),"TERMINAL_PROOF_GUI_PARENT");
        using var held=new RuntimeFileScope();
        var image=held.Pin(Environment.ProcessPath!,null,1,64L*1024*1024);
        image.RequireGuiExecutable();
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(240));
        var bytes=await image.ReadBytesAsync(64*1024*1024,budget.Token).ConfigureAwait(false);
        var sha=Hash(bytes);
        await image.RequireHashAsync(sha,budget.Token).ConfigureAwait(false);
        // Only the actual runner-owned apphost bytes, copied as inert synthetic
        // package data by the TEMP binder fixture; never execute the copy.
        // Its build pin thus equals the independently held real client image.
        try
        {
            await PreparedDirectorTerminalDispositionBinderSmokeTests.RunHostedAsync(bytes,
                async (terminalScope,invokeBinder) =>
                {
                    Require(terminalScope.NewBuildSha256==sha,"TERMINAL_PROOF_SYNTHETIC_BUILD_BINDING");
                    await RunTerminalCoreAsync(profilePath,profileSha,terminalScope,invokeBinder,budget.Token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            await image.RequireHashAsync(sha,budget.Token).ConfigureAwait(false);
        }
        finally{CryptographicOperations.ZeroMemory(bytes);}
        Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF=PASS; ACTUAL_PYTHONW; STRICT_JOB; SAME_SOCKET; FOUR_BINDER_CHECKS; SYNTHETIC_ONLY; NO_PRODUCTION_AUTHORITY");
    }

    // Bounded fixed hosted milestones, flushed while still in the exact
    // proof path. These are observation only, not a substitute for a gate.
    private static void EmitTerminalProgress(string marker)
    {
        Console.WriteLine(marker);
        Console.Out.Flush();
    }

    private static string TerminalChildErrorStage(byte[] bytes)
    {
        const string prefix="WINDOWS_CORE_TERMINAL_PROOF_CHILD_ERROR=";
        var lines=Encoding.ASCII.GetString(bytes).Split('\n');
        var matches=lines[..^1].Select(line=>line.TrimEnd('\r')).Where(line=>line.StartsWith(prefix,StringComparison.Ordinal)).ToArray();
        if(lines[^1].StartsWith(prefix,StringComparison.Ordinal))return "UNVERIFIED";
        if(matches.Length==0)return "UNOBSERVED";
        var value=matches[0][prefix.Length..];
        return matches.Length==1&&value is "PREPERMIT" or "POST_G_PLAN" or "PATH_BOOTSTRAP" or "CORE_IMPORTS" or
            "TRANSFERRED_PAIR" or "TEMP_LEDGER" or "LISTENER" or "STOP" or "FINAL_SYNTHETIC_LEDGER"?value:"UNVERIFIED";
    }
    private static async Task RunTerminalCoreAsync(string profilePath,string profileSha,TerminalSupervisorScope terminalScope,
        Func<Action<string,string,string,string>,Task> invokeBinder,CancellationToken outerToken)
    {
        TerminalHosted();
        var stage="PROFILE";
        var runner=Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")!);
        var repo=Path.GetFullPath(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")??throw new InvalidDataException("TERMINAL_PROOF_REPO"));
        Require(Under(profilePath,runner),"TERMINAL_PROOF_PROFILE_ROOT");
        using var scope=new RuntimeFileScope();
        var profileFile=scope.Pin(profilePath,null,1,20L*1024*1024);
        await profileFile.RequireHashAsync(profileSha,outerToken).ConfigureAwait(false);
        using var doc=JsonDocument.Parse(await profileFile.ReadBytesAsync(20*1024*1024,outerToken).ConfigureAwait(false));
        var p=doc.RootElement;
        var coreSha=Text(p,"core_wheel_sha256");
        Require(Text(p,"schema")=="windows_core_terminal_proof_fixture.v1"&&
            Text(p,"source_ref")==TerminalRef&&Text(p,"source_head")==Environment.GetEnvironmentVariable("GITHUB_SHA")&&
            Text(p,"artifact_sha256")==ArtifactSha&&Text(p,"artifact_run")=="51998149480"&&
            coreSha.Length==64&&coreSha!=CoreSha&&coreSha.Any(c=>c!='0')&&coreSha.All(c=>char.IsAsciiDigit(c)||c is >= 'a' and <= 'f')&&
            p.GetProperty("port").GetInt32()==Port&&Text(p,"github_run_id")==Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            "TERMINAL_PROOF_PROFILE_BINDING");
        var slot=Text(p,"slot");var root=Text(p,"runtime_root");var script=Text(p,"child");
        Require(Under(slot,runner)&&Under(root,runner)&&script==Path.Combine(repo,TerminalChildRelative.Replace('/',Path.DirectorySeparatorChar))&&
            !Under(root,slot)&&!Under(slot,root)&&!string.Equals(root,slot,StringComparison.OrdinalIgnoreCase)&&
            !Directory.Exists(root)&&!File.Exists(root)&&Text(p,"site_target")==Path.Combine(slot,"core-site")&&
            p.GetProperty("runtime_versions").EnumerateObject().Count()==62,"TERMINAL_PROOF_LAYOUT");
        using var packageBudget=CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        packageBudget.CancelAfter(TimeSpan.FromSeconds(120));
        using var package=await HeldSlot.OpenAsync(p,slot,packageBudget.Token).ConfigureAwait(false);
        stage="PIN";
        var executable=Path.Combine(slot,"pythonw.exe");var image=package.File("pythonw.exe");
        image.RequireGuiExecutable();
        await image.RequireHashAsync(Text(p,"pythonw_sha256"),outerToken).ConfigureAwait(false);
        var childSha=Text(p,"child_sha256");
        // Audited exact Git LF blob, or the sole deterministic Windows CRLF
        // checkout representation of those same reviewed source bytes.
        Require(childSha is "11315e37b45667df5aaab929f67fcac582e0da5ef6ba4a51021cc9913e83b80c" or
            "011884b0d960aa66c9186135534dd8413720469bcc61e44bb3af2d71c8323cff","TERMINAL_PROOF_EXACT_CHILD_SOURCE");
        var childScript=scope.Pin(script,null,1,65536);
        await childScript.RequireHashAsync(childSha,outerToken).ConfigureAwait(false);
        using var parent=Process.GetCurrentProcess();
        Require(Under(Environment.ProcessPath!,runner),"TERMINAL_PROOF_PARENT_ROOT");
        var parentImage=scope.Pin(Environment.ProcessPath!,null,1,64L*1024*1024);
        parentImage.RequireGuiExecutable();
        await parentImage.RequireHashAsync(terminalScope.NewBuildSha256,outerToken).ConfigureAwait(false);
        var owner=Sid(parent);var parentCreation=parent.StartTime.ToUniversalTime().ToFileTimeUtc();
        var parentMappedNt=PreparedDirectorReviewedHostSecurityLease.ReadHeldNtName(parentImage.Handle);
        var clientPin=new TerminalSupervisorClientPin(parent.Id,parentCreation,owner,terminalScope.NewBuildSha256,
            Hash(JsonSerializer.SerializeToUtf8Bytes(parentImage.Identity)));
        var instanceId=Guid.NewGuid().ToString("D");
        var instanceSha=Hash(Encoding.ASCII.GetBytes(instanceId));
        byte[] token=[];
        var principal=new TerminalSupervisorPrincipal("fixture-owner","fixture-terminal-only",terminalScope.SubjectKey);
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            WorkingDirectory=Path.GetDirectoryName(root)!};
        start.Environment.Clear();
        var system=Environment.GetEnvironmentVariable("SystemRoot")??throw new InvalidDataException("TERMINAL_PROOF_SYSTEMROOT");
        start.Environment["SystemRoot"]=system;start.Environment["WINDIR"]=system;
        start.Environment["PATH"]=Path.Combine(system,"System32");
        foreach(var name in new[]{"GITHUB_ACTIONS","RUNNER_ENVIRONMENT","RUNNER_OS","GITHUB_EVENT_NAME","GITHUB_REF","RUNNER_TEMP"})
            start.Environment[name]=Environment.GetEnvironmentVariable(name)??throw new InvalidDataException("TERMINAL_PROOF_HOSTED_ENV");
        foreach(var name in new[]{"USERPROFILE","APPDATA","LOCALAPPDATA","TEMP","TMP"})
            start.Environment[name]=start.WorkingDirectory;
        foreach(var arg in new[]{"-I","-S","-B",script,slot,root})start.ArgumentList.Add(arg);
        var commandSha=Hash(JsonSerializer.SerializeToUtf8Bytes(new{start.FileName,start.WorkingDirectory,
            Arguments=start.ArgumentList.ToArray(),Environment=start.Environment.OrderBy(x=>x.Key).ToArray()}));
        using var job=WindowsProcessJob.TryCreateSingleProcess()??throw new InvalidDataException("TERMINAL_PROOF_JOB_ABSENT");
        stage="START";
        var prepermitTrace=new TerminalPrepermitTrace();
        var mainPeer=new TerminalPeerTrace();var callbackPeer=new TerminalPeerTrace();var workerPeer=new TerminalPeerTrace();
        string[] peerFailure=[];
        RequireIdle();scope.Recheck(outerToken);
        using var child=Process.Start(start)??throw new InvalidDataException("TERMINAL_PROOF_START");
        var capture=new StderrCapture();
        var stderr=Task.Run(()=>capture.DrainAsync(child.StandardError.BaseStream),CancellationToken.None);
        using var runBudget=CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        runBudget.CancelAfter(TimeSpan.FromSeconds(120));var ct=runBudget.Token;
        TerminalSupervisorNativePair? pair=null;
        TerminalSupervisorProof? proof=null;
        Task<int>? loop=null;
        var captureComplete=false;var teardownComplete=true;var ownJobClosed=false;
        try
        {
            stage="ADOPT";
            _=child.SafeHandle;_=parent.SafeHandle;
            var creation=child.StartTime.ToUniversalTime().ToFileTimeUtc();
            Require(job.Adopt(child),"TERMINAL_PROOF_STRICT_ADOPT");
            var mappedNt=PreparedDirectorReviewedHostSecurityLease.ReadHeldNtName(image.Handle);
            void RequireMapped(Process process,RuntimeFilePin pin,string exactNt)
            {
                var main=process.MainModule??throw new InvalidDataException("TERMINAL_PROOF_MAIN_IMAGE");
                Require(string.Equals(main.FileName,pin.Identity.FinalPath,StringComparison.OrdinalIgnoreCase),
                    "TERMINAL_PROOF_MAIN_IMAGE_PATH");
                var address=(ulong)(nuint)main.BaseAddress;
                var mapped=PreparedDirectorReviewedHostSecurityLease.MeasureMappedImage(process,address);
                Require(address>0&&mapped["query_complete"]!.GetValue<bool>()&&mapped["mapped_name_complete"]!.GetValue<bool>()&&
                    mapped["allocation_base"]!.GetValue<ulong>()==address&&mapped["memory_type"]!.GetValue<uint>()==0x1000000u&&
                    mapped["mapped_nt_path"]!.GetValue<string>()==exactNt,"TERMINAL_PROOF_MAIN_IMAGE_MAPPING");
            }
            LocalCoreLaunchPin Observe()
            {
                scope.Recheck(ct);image.Recheck();
                Require(!child.HasExited&&child.StartTime.ToUniversalTime().ToFileTimeUtc()==creation&&Sid(child)==owner,
                    "TERMINAL_PROOF_RETAINED_CHILD");
                RequireMapped(child,image,mappedNt);
                WindowsProcessJob.RequireNoObservedChild(child.Id);
                Require(job.RequireSingleProcessAccounting()==(1u,1u,0u)&&job.RequireSingleProcessLimits()==(0x2008u,1u),
                    "TERMINAL_PROOF_STRICT_JOB");
                return new(child.Id,creation,Port,owner,instanceSha,profileSha,coreSha,Text(p,"pythonw_sha256"),
                    commandSha,Hash(JsonSerializer.SerializeToUtf8Bytes(image.Identity)));
            }
            TerminalSupervisorHeldClient HeldClient()
            {
                scope.Recheck(ct);parentImage.Recheck();
                Require(!parent.HasExited&&parent.Id==clientPin.Pid&&parent.StartTime.ToUniversalTime().ToFileTimeUtc()==parentCreation&&
                    Sid(parent)==owner&&Hash(JsonSerializer.SerializeToUtf8Bytes(parentImage.Identity))==clientPin.ImageIdentitySha256,
                    "TERMINAL_PROOF_RETAINED_PARENT");
                RequireMapped(parent,parentImage,parentMappedNt);
                return new((ulong)(nuint)parent.SafeHandle.DangerousGetHandle(),true,true,clientPin);
            }
            var expected=Observe();_=HeldClient();
            stage="WAIT";
            Require(await PreparedDirectorRuntimePipe.ReadMarkerAsync(child.StandardOutput,96,ct).ConfigureAwait(false)
                =="WINDOWS_CORE_TERMINAL_PROOF_WAIT","TERMINAL_PROOF_WAIT");
            stage="PRE_G";
            prepermitTrace.Begin(Direction.PARENT,Operation.TOKEN);
            var seed=RandomNumberGenerator.GetBytes(32);
            try{token=Encoding.ASCII.GetBytes(Convert.ToBase64String(seed).TrimEnd('=').Replace('+','-').Replace('/','_'));}
            finally{CryptographicOperations.ZeroMemory(seed);}
            Require(prepermitTrace.Logical(token.Length==43),"TERMINAL_PROOF_SYNTHETIC_TOKEN");
            prepermitTrace.Begin(Direction.PARENT,Operation.IDLE);RequireIdle(child.Id);prepermitTrace.Passed();
            prepermitTrace.Begin(Direction.PARENT,Operation.ROOT_ABSENT);
            Require(prepermitTrace.Logical(!Directory.Exists(root)),"TERMINAL_PROOF_PREPERMIT_ROOT");
            void RequireRetained(){ct.ThrowIfCancellationRequested();Require(Observe()==expected,"TERMINAL_PROOF_CHILD_DRIFT");_=HeldClient();}
            void RequireWaiting(){RequireRetained();RequireIdle(child.Id);}
            pair=await TerminalSupervisorNativePair.DuplicateBeforePermitAsync(child.SafeHandle,child.Id,owner,RequireWaiting,prepermitTrace,ct).ConfigureAwait(false);
            prepermitTrace.Begin(Direction.PARENT,Operation.PACKAGE_RECHECK);
            await package.RequireCurrentAsync(ct).ConfigureAwait(false);prepermitTrace.Passed();
            prepermitTrace.Begin(Direction.PARENT,Operation.FINAL_WAIT);
            RequireWaiting();prepermitTrace.Passed();
            pair.RequireHeldServerAcl(owner,prepermitTrace,ct);
            EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_PREPERMIT=PASS; ACTUAL_GUI_JOB; EXACT_DUPLICATED_PAIR; NO_LISTENER");
            prepermitTrace.Begin(Direction.PARENT,Operation.BUILD_PERMIT);
            var plan=new TerminalSupervisorPlan(instanceId,expected,clientPin,terminalScope,principal);
            var permit=TerminalSupervisorProof.FixturePermit(pair.ChildReadHandle,pair.ChildWriteHandle,(uint)parent.Id,plan,Hash(token));prepermitTrace.Passed();
            stage="READY";
            try
            {
                await child.StandardInput.BaseStream.WriteAsync(permit,ct).ConfigureAwait(false);
                await child.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally{CryptographicOperations.ZeroMemory(permit);}
            stage="LOOP_PAIR_BOOTSTRAP";
            mainPeer.Begin(PeerContext.BOOTSTRAP,PeerStep.PIPE_BOOTSTRAP_RETAINED);
            var loopPair=await pair.ReadLoopPairAsync(instanceId,Port,RequireRetained,mainPeer,ct).ConfigureAwait(false);
            Require(loopPair.ValidFor(expected),"TERMINAL_PROOF_LOOP_PAIR_LAUNCH");
            EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_LOOP_BOOTSTRAP=PASS; PRIVATE_BOUND; NO_AUTHORITY");
            stage="READY";
            Require(await PreparedDirectorRuntimePipe.ReadMarkerAsync(child.StandardOutput,128,ct).ConfigureAwait(false)
                =="WINDOWS_CORE_TERMINAL_PROOF_READY "+instanceId,"TERMINAL_PROOF_READY");
            RequireRetained();
            EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_READY_RETAINED");
            stage="PEER";
            EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_PEER_BEGIN");
            mainPeer.Begin(PeerContext.CONNECT,PeerStep.TCP_CONNECT);
            EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_SOCKET_CREATE_BEGIN");
            using(var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp))
            {
                EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_TCP_CONNECT_BEGIN");
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback,Port),ct).ConfigureAwait(false);
                EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_TCP_CONNECT_END");
                LocalCoreHeldProcessEvidence HeldServer()=>new((ulong)(nuint)child.SafeHandle.DangerousGetHandle(),true,true,Observe());
                LocalCoreSocketEvidence SocketRow()
                {
                    var local=(IPEndPoint)socket.LocalEndPoint!;var remote=(IPEndPoint)socket.RemoteEndPoint!;
                    return new((ulong)(nuint)socket.Handle,parent.Id,owner,socket.Connected,socket.AddressFamily,
                        socket.SocketType,socket.ProtocolType,local.Address,local.Port,remote.Address,remote.Port);
                }
                LocalCorePeerEvidence Peer(TerminalPeerTrace trace,PeerContext context)
                {
                    trace.Begin(context,PeerStep.SOCKET_BEFORE);var before=SocketRow();
                    trace.At(PeerStep.SERVER_BEFORE);var first=HeldServer();
                    trace.At(PeerStep.TCP_TABLE);
                    if(context==PeerContext.INITIAL)EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_INITIAL_TCP_TABLE_BEGIN");
                    var rows=TcpRows();
                    if(context==PeerContext.INITIAL)EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_INITIAL_TCP_TABLE_END");
                    trace.ObserveTcp(expected,before,rows);
                    trace.ObserveLoopPair(expected,loopPair,rows);
                    trace.At(PeerStep.UDP_TABLE);trace.BeginUdp();
                    foreach(var row in RawRows("UdpRows"))
                    {
                        var fixedPort=Field<int>(row,"Port")==Port;
                        // Preserve the incumbent short-circuit on the denied fixed port.
                        var coreOwner=!fixedPort&&checked((int)Field<uint>(row,"Owner"))==child.Id;
                        trace.ObserveUdp(fixedPort,coreOwner);
                        Require(!fixedPort&&!coreOwner,"TERMINAL_PROOF_UNEXPECTED_UDP");
                    }
                    trace.CompleteUdp();
                    trace.At(PeerStep.SERVER_AFTER);var after=HeldServer();
                    trace.At(PeerStep.SOCKET_AFTER);var last=SocketRow();
                    var evidence=new LocalCorePeerEvidence(before,first,true,true,rows,last,after);
                    trace.ObserveRelations(expected,evidence);trace.At(PeerStep.STRICT);
                    return evidence;
                }
                var gate=new object();var phase="connecting";TerminalSupervisorForeground? gesture=null;
                TerminalSupervisorObservation Capture()
                {
                    // A trailing synchronous proof may follow the prior WS ACK.
                    // Serialize the bounded native sample with actual client
                    // phase/gesture advancement, never hold this gate across
                    // socket/pipe I/O or awaits.
                    lock(gate)
                    {
                        try
                        {
                            workerPeer.Begin(PeerContext.WORKER,PeerStep.CLIENT_BEFORE);
                            var before=HeldClient();var peer=Peer(workerPeer,PeerContext.WORKER);
                            workerPeer.At(PeerStep.CLIENT_AFTER);var after=HeldClient();
                            workerPeer.At(PeerStep.PIPE_CURRENT);
                            return new(peer,before,after,terminalScope,principal,phase,gesture);
                        }
                        catch(Exception error){workerPeer.Fail(error);throw;}
                    }
                }
                EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_INITIAL_SAMPLE_BEGIN");
                var initialEvidence=Peer(mainPeer,PeerContext.INITIAL);
                EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_STAGE_INITIAL_SAMPLE_COMPLETE");
                TerminalSupervisorProof.RequireTerminalPeer(expected,initialEvidence,loopPair);
                EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_LOOP_PAIR=PASS; EXACT_TWO_CORE_WAKEUP_ROWS");
                foreach(var wrong in new[]{(expected with{ServerPid=parent.Id},PeerContext.WRONG_PID),
                    (expected with{Port=Port+1},PeerContext.WRONG_PORT),
                    (expected with{ExecutableSha256=new string('1',64)},PeerContext.WRONG_IMAGE)})
                {
                    var denied=false;
                    try{TerminalSupervisorProof.RequireTerminalPeer(wrong.Item1,Peer(mainPeer,wrong.Item2),loopPair);}
                    catch(InvalidDataException){denied=true;}
                    mainPeer.At(PeerStep.WRONG_DENIAL);
                    Require(denied,"TERMINAL_PROOF_WRONG_PEER_ACCEPTED");
                }
                mainPeer.Begin(PeerContext.UPGRADE,PeerStep.PROOF_SETUP);
                var stopwatch=Stopwatch.StartNew();
                proof=new TerminalSupervisorProof(plan,Capture,()=>stopwatch.ElapsedMilliseconds,loopPair);
                var ownedProof=proof;var ownedPair=pair??throw new InvalidDataException("TERMINAL_PROOF_PAIR_ABSENT");
                // Independent parent thread/async loop; no GUI dispatcher
                // and no WebSocket await dependency on itself.
                loop=Task.Run(async()=>
                {
                    try{return await ownedPair.ServeAsync(ownedProof,workerPeer,ct).ConfigureAwait(false);}
                    catch(Exception error){workerPeer.Fail(error);throw;}
                },CancellationToken.None);
                var connected=0;
                using var handler=new SocketsHttpHandler{AllowAutoRedirect=false,UseProxy=false,UseCookies=false,
                    PooledConnectionLifetime=TimeSpan.Zero,PooledConnectionIdleTimeout=TimeSpan.Zero,
                    ConnectCallback=(context,tokenCt)=>
                    {
                        callbackPeer.Begin(PeerContext.CALLBACK,PeerStep.CALLBACK_GATE);
                        try
                        {
                            tokenCt.ThrowIfCancellationRequested();
                            Require(context.DnsEndPoint.Host=="127.0.0.1"&&context.DnsEndPoint.Port==Port&&
                                Interlocked.Exchange(ref connected,1)==0,"TERMINAL_PROOF_NO_ALTERNATE_PEER");
                            TerminalSupervisorProof.RequireTerminalPeer(expected,Peer(callbackPeer,PeerContext.CALLBACK),loopPair);
                            return ValueTask.FromResult<Stream>(new NetworkStream(socket,ownsSocket:false));
                        }
                        catch(Exception error){callbackPeer.Fail(error);throw;}
                    }};
                using var invoker=new HttpMessageInvoker(handler,disposeHandler:false);
                using var ws=new ClientWebSocket();
                ws.Options.HttpVersion=HttpVersion.Version11;ws.Options.HttpVersionPolicy=HttpVersionPolicy.RequestVersionExact;
                ws.Options.KeepAliveInterval=Timeout.InfiniteTimeSpan;
                mainPeer.At(PeerStep.WS_CONNECT);
                await ws.ConnectAsync(new Uri("ws://127.0.0.1:8765/terminal"),invoker,ct).ConfigureAwait(false);
                mainPeer.At(PeerStep.SOCKET_USED);
                Require(Volatile.Read(ref connected)==1,"TERMINAL_PROOF_OWN_SOCKET_UNUSED");
                TerminalSupervisorProof.RequireTerminalPeer(expected,Peer(mainPeer,PeerContext.AFTER_WS),loopPair);
                mainPeer.At(PeerStep.BIND);
                _=ownedProof.RequireBoundFixtureContext(); // accepted actual invocation before token access
                async Task ReceiveExact(string value)
                {
                    var expectedBytes=Encoding.ASCII.GetBytes(value);
                    var buffer=new byte[256];var used=0;
                    while(true)
                    {
                        Require(used<buffer.Length,"TERMINAL_PROOF_WS_FRAME_CAP");
                        var message=await ws.ReceiveAsync(buffer.AsMemory(used),ct).ConfigureAwait(false);
                        Require(message.MessageType==WebSocketMessageType.Binary&&message.Count>0,"TERMINAL_PROOF_WS_TYPE");
                        used=checked(used+message.Count);
                        if(message.EndOfMessage)break;
                    }
                    Require(buffer.AsSpan(0,used).SequenceEqual(expectedBytes),"TERMINAL_PROOF_WS_REPLY");
                }
                async Task Step(string next,string command,string response)
                {
                    lock(gate)phase=next;
                    await ws.SendAsync(Encoding.ASCII.GetBytes(command).AsMemory(),WebSocketMessageType.Binary,true,ct).ConfigureAwait(false);
                    await ReceiveExact(response).ConfigureAwait(false);
                }
                stage="AUTH";
                lock(gate)phase="auth";
                // One in-RAM disposable test credential, never argv/env/log.
                await ws.SendAsync(token.AsMemory(),WebSocketMessageType.Binary,true,ct).ConfigureAwait(false);
                await ReceiveExact("authenticated").ConfigureAwait(false);
                var binding=ownedProof.RequireBoundFixtureContext();
                // One explicit synthetic gesture for this hosted fixture only;
                // no actual console gesture/owner credential or authority.
                lock(gate)
                {
                    Require(gesture is null&&phase=="auth","TERMINAL_PROOF_SYNTHETIC_GESTURE_REUSED");
                    gesture=new(binding.InstanceId,binding.ConnectionNonce,binding.InvocationNonce,
                        Hash(RandomNumberGenerator.GetBytes(32)),expected,clientPin,terminalScope,principal);
                    phase="approve";
                }
                stage="APPROVE";
                await Step("approve","approve","approved").ConfigureAwait(false);
                await Step("claim","claim","claimed").ConfigureAwait(false);
                await Step("consume","consume","consumed").ConfigureAwait(false);
                stage="BINDER";
                var checks=0;
                string[] steps=["preflight","before-current-evidence","first-cas","final-cas"];
                void Current(string scopeSha,string decisionSha,string buildSha,string pinSha)
                {
                    Require(scopeSha==terminalScope.ScopeSha256&&decisionSha==terminalScope.OwnerDecisionSha256&&
                        buildSha==terminalScope.NewBuildSha256&&pinSha==terminalScope.PinSha256&&checks<steps.Length,
                        "TERMINAL_PROOF_EXACT_BINDER_CALLBACK");
                    var step=steps[checks++];
                    Step("current-"+step,"current-"+step,"checked-"+step+"-no-authority").GetAwaiter().GetResult();
                }
                // Real reviewed binder TEMP fixture, including under the same
                // journal GPU/CAS locks; its four actual callbacks drive this
                // one live authenticated socket. Not four detached mock checks.
                await invokeBinder(Current).ConfigureAwait(false);
                Require(checks==4,"TERMINAL_PROOF_FOUR_BINDER_CHECKS");
                stage="WS_CLOSE";
                var close=await ws.ReceiveAsync(new byte[1].AsMemory(),ct).ConfigureAwait(false);
                Require(close.MessageType==WebSocketMessageType.Close&&ws.CloseStatus==WebSocketCloseStatus.NormalClosure,
                    "TERMINAL_PROOF_WS_CLOSE");
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",ct).ConfigureAwait(false);
                var frames=await loop.WaitAsync(ct).ConfigureAwait(false);
                Require(frames is >0 and <=512,"TERMINAL_PROOF_PAIR_EOF");
                Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_TRANSACTION=PASS; ONE_SOCKET; FOUR_ACTUAL_TEMP_BINDER_CALLBACKS; ONE_SYNTHETIC_GESTURE; PAIR_EOF");
            }
            stage="STOP";RequireRetained();
            await child.StandardInput.BaseStream.WriteAsync("S"u8.ToArray(),ct).ConfigureAwait(false);
            await child.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            Require(await PreparedDirectorRuntimePipe.ReadMarkerAsync(child.StandardOutput,128,ct).ConfigureAwait(false)
                =="WINDOWS_CORE_TERMINAL_PROOF_CLEAN "+instanceId,"TERMINAL_PROOF_CHILD_CLEAN");
            child.StandardInput.Close();await child.WaitForExitAsync(ct).ConfigureAwait(false);
            Require(child.ExitCode==0&&await job.WaitUntilEmptyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)&&
                job.RequireSingleProcessAccounting()==(0u,1u,0u),"TERMINAL_PROOF_CLEAN_JOB_EXIT");
            var stale=false;try{_=Observe();}catch(InvalidDataException){stale=true;}
            Require(stale,"TERMINAL_PROOF_STALE_PROCESS_DENIED");
            stage="FINAL_SLOT";RequireIdle(loopPair:loopPair);await package.RequireCurrentAsync(ct).ConfigureAwait(false);
            Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_LOOP_PAIR_CLOSED=PASS; NO_ACTIVE_WAKEUP_ROWS");
        }
        catch(Exception error)
        {
            prepermitTrace.Managed(error);
            if(stage is "PEER" or "LOOP_PAIR_BOOTSTRAP")
            {
                mainPeer.Fail(error);
                // Snapshot before explicit pair Abort/cancellation/Job stop.
                // The socket/WS using scopes may already be disposed, so
                // worker and child observations remain secondary.
                peerFailure=[mainPeer.Line('M'),callbackPeer.Line('C'),workerPeer.Line('W')];
            }
            EmitTerminalProgress("WINDOWS_CORE_TERMINAL_PROOF_PARENT_ERROR="+stage);
            throw new InvalidDataException("TERMINAL_PROOF_HELD");
        }
        finally
        {
            // Never allow pair disposal/cancellation failure to skip exact
            // retained own Job/process teardown. Report unknown, not PASS.
            try{proof?.Abort();}catch(Exception){teardownComplete=false;}
            finally
            {
                try{pair?.Dispose();}catch(Exception){teardownComplete=false;prepermitTrace.MarkLocalCleanupUnknown();}
                finally
                {
                    try{runBudget.Cancel();}catch(Exception){teardownComplete=false;}
                    finally
                    {
                        try
                        {
                            if(!child.HasExited)
                            {
                                try{job.Terminate();}catch(Exception){teardownComplete=false;}
                                finally
                                {
                                    if(!child.HasExited&&!child.WaitForExit(5000))
                                    {child.Kill(entireProcessTree:false);child.WaitForExit(5000);}
                                }
                            }
                            ownJobClosed=child.HasExited&&await job.WaitUntilEmptyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)&&
                                job.RequireSingleProcessAccounting().Item1==0;
                            teardownComplete&=ownJobClosed;
                        }
                        catch(Exception){teardownComplete=false;}
                    }
                }
            }
            if(loop is not null)
            {
                try{await loop.WaitAsync(TimeSpan.FromSeconds(5),CancellationToken.None).ConfigureAwait(false);}
                catch(Exception)
                {teardownComplete=false;prepermitTrace.MarkLocalCleanupUnknown();Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_PAIR_CLOSURE_UNVERIFIED");}
            }
            try{await stderr.WaitAsync(TimeSpan.FromSeconds(5),CancellationToken.None).ConfigureAwait(false);}catch(Exception){teardownComplete=false;}
            var captured=capture.Snapshot();
            captureComplete=captured.Completed&&!captured.Faulted&&!captured.Truncated;
            var seen=false;for(var i=0;i<=token.Length-8;i++)seen|=captured.Bytes.AsSpan().IndexOf(token.AsSpan(i,8))>=0;
            captureComplete&=!seen;
            // Only closed allowlisted stage, bounded byte count and digest.
            // Raw stderr can include handle/plan values; never persist it.
            Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_CHILD_ERROR_STAGE="+TerminalChildErrorStage(captured.Bytes));
            Console.WriteLine(TerminalPeerTrace.ChildLine(captured.Bytes,captureComplete));
            Console.WriteLine($"WINDOWS_CORE_TERMINAL_PROOF_STDERR_BYTES={captured.Bytes.Length}; COMPLETE={captureComplete}; SHA256={Hash(captured.Bytes)}");
            CryptographicOperations.ZeroMemory(captured.Bytes);CryptographicOperations.ZeroMemory(token);
            // Emit after own process/Job/pipe cleanup, never in the WAIT/G
            // critical path. The closed diagnostic does not confer readiness.
            foreach(var line in prepermitTrace.Lines())Console.WriteLine(line);
            foreach(var line in peerFailure)Console.WriteLine(line);
            if(ownJobClosed)Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_OWN_CHILD_EXITED_JOB_EMPTY");
            if(!teardownComplete)Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_TEARDOWN_UNVERIFIED");
            if(!prepermitTrace.LocalCleanupKnown)Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_LOCAL_CLEANUP_UNVERIFIED");
            if(captureComplete&&ownJobClosed&&teardownComplete&&prepermitTrace.LocalCleanupKnown)
                Console.WriteLine("WINDOWS_CORE_TERMINAL_PROOF_TEARDOWN_VERIFIED");
            Console.Out.Flush();
        }
        Require(captureComplete&&teardownComplete&&ownJobClosed&&prepermitTrace.LocalCleanupKnown,"TERMINAL_PROOF_CLOSURE_OR_STDERR_INCOMPLETE");
    }
}
