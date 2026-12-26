using System.Buffers.Binary;
using System.ComponentModel;
using static PicotooPet.Desktop.Core.OwnerReview.TerminalPrepermitTrace;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PicotooPet.Desktop.Core.OwnerReview;

// Hosted-only future proof channel. No process launch, lookup, reopen by PID,
// pipe-name handoff, inherited ambient handles or public transport. The caller
// must retain the exact already-started GUI process/Job and independently
// revalidate the held launch before/after each duplication. The child owns only
// two duplicated, already-connected handles, never any named endpoint.
[SupportedOSPlatform("windows")]
internal sealed class TerminalSupervisorNativePair : IDisposable
{
    // Documented GetNamedPipeInfo / GetNamedPipeHandleState access. A connected
    // write client has FILE_APPEND_DATA/CREATE_INSTANCE alias 0x4 only as part
    // of documented FILE_GENERIC_WRITE, not an exposed name/server factory.
    // Opposite data right absent, no full control, no new instance/reconnect.
    internal const uint ChildReadMask=0x120089, ChildWriteMask=0x120196;
    private const uint FirstInstance=0x00080000, Overlapped=0x40000000, RejectRemote=8;
    private readonly NamedPipeServerStream _requestReader, _replyWriter;
    private int _disposed, _started, _bootstrapRead;
    internal ulong ChildReadHandle {get;}
    internal ulong ChildWriteHandle {get;}

    private TerminalSupervisorNativePair(NamedPipeServerStream requestReader,NamedPipeServerStream replyWriter,
        ulong childRead,ulong childWrite)
    { _requestReader=requestReader;_replyWriter=replyWriter;ChildReadHandle=childRead;ChildWriteHandle=childWrite; }

    private static void Need([DoesNotReturnIf(false)]bool condition)
    { if(!condition)throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED"); }
    private static void Need([DoesNotReturnIf(false)]bool condition,TerminalPrepermitTrace trace)
    { trace.Logical(condition);Need(condition); }
    private static void Hosted()
    {
        Need(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true" &&
             Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted" &&
             Environment.GetEnvironmentVariable("RUNNER_OS")=="Windows" &&
             Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME")=="workflow_dispatch" &&
             Environment.GetEnvironmentVariable("GITHUB_REF")=="refs/heads/validation/windows-core-terminal-proof-eval-20261226-r7");
    }

    // This launch-specific adapter receives exact retained handle, NOT a PID
    // lookup. requireRetained must prove actual held PID/time/SID/image/Job
    // and that the child is still waiting before the permit. On any failure
    // caller terminates only its own retained Job; no arbitrary remote handle
    // close/reopen or retry even if first duplicate succeeded.
    internal static async Task<TerminalSupervisorNativePair> DuplicateBeforePermitAsync(
        SafeProcessHandle retainedChild,int expectedChildPid,string ownerSid,Action requireRetained,
        TerminalPrepermitTrace trace,CancellationToken cancellationToken)
    {
        trace.Begin(Direction.PARENT,Operation.PAIR_HOSTED);Hosted();trace.Passed();
        trace.Begin(Direction.PARENT,Operation.PAIR_CHILD_HANDLE);
        Need(expectedChildPid>0 && expectedChildPid!=Environment.ProcessId &&
            retainedChild is not null && !retainedChild.IsInvalid && !retainedChild.IsClosed,trace);
        trace.Begin(Direction.PARENT,Operation.PAIR_OWNER_SID);
        var owner=new SecurityIdentifier(ownerSid);
        Need(owner.Value==ownerSid&&EffectiveUserMatches(owner),trace);
        // Non-authorizing comparison only: .NET CurrentUserOnly checks
        // WindowsIdentity.Owner, while our protected DACL names TokenUser.
        trace.Begin(Direction.PARENT,Operation.TOKEN_OWNER_MATCH);
        try
        {
            using var identity=WindowsIdentity.GetCurrent();
            trace.ObservedOwnerMatch(identity.Owner==owner);
        }
        catch(Exception error){trace.Managed(error);}
        trace.Begin(Direction.PARENT,Operation.PAIR_DEADLINE);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));var ct=deadline.Token;trace.Passed();
        NamedPipeServerStream? reader=null,writer=null;
        NamedPipeClientStream? childWriter=null,childReader=null;
        TerminalSupervisorNativePair result;
        Exception? cleanup=null;
        try
        {
            trace.Begin(Direction.PARENT,Operation.RETAINED_BEFORE_PAIR);requireRetained();trace.Passed();
            RequireProcessId(retainedChild,expectedChildPid,trace,Direction.PARENT);
            (reader,childWriter)=await PairAsync(PipeDirection.In,ChildWriteMask,owner,trace,Direction.WRITE,ct).ConfigureAwait(false);
            (writer,childReader)=await PairAsync(PipeDirection.Out,ChildReadMask,owner,trace,Direction.READ,ct).ConfigureAwait(false);
            RequireLocalPair(reader,childWriter,trace,Direction.WRITE);RequireLocalPair(writer,childReader,trace,Direction.READ);
            trace.Begin(Direction.READ,Operation.RETAINED_BEFORE_DUPLICATE);ct.ThrowIfCancellationRequested();requireRetained();trace.Passed();
            RequireProcessId(retainedChild,expectedChildPid,trace,Direction.READ);
            var remoteRead=DuplicateExact(writer.SafePipeHandle,childReader.SafePipeHandle,owner,
                retainedChild,ChildReadMask,trace,Direction.READ,ct);
            trace.Begin(Direction.WRITE,Operation.RETAINED_BEFORE_DUPLICATE);ct.ThrowIfCancellationRequested();requireRetained();trace.Passed();
            RequireProcessId(retainedChild,expectedChildPid,trace,Direction.WRITE);
            var remoteWrite=DuplicateExact(reader.SafePipeHandle,childWriter.SafePipeHandle,owner,
                retainedChild,ChildWriteMask,trace,Direction.WRITE,ct);
            // Parent copies of child ends must be closed before permit, so EOF
            // cannot be faked by a lingering parent-side client handle.
            if(CloseLocal(childReader,trace,Direction.READ,Operation.CLOSE_PARENT_CLIENT) is not null)
                throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED");
            childReader=null;
            if(CloseLocal(childWriter,trace,Direction.WRITE,Operation.CLOSE_PARENT_CLIENT) is not null)
                throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED");
            childWriter=null;
            trace.Begin(Direction.PARENT,Operation.RETAINED_AFTER_DUPLICATE);ct.ThrowIfCancellationRequested();requireRetained();trace.Passed();
            RequireProcessId(retainedChild,expectedChildPid,trace,Direction.PARENT);
            trace.Begin(Direction.PARENT,Operation.DIFFERENT_HANDLES);Need(remoteRead!=remoteWrite,trace);
            trace.Begin(Direction.PARENT,Operation.PAIR_RESULT);
            result=new TerminalSupervisorNativePair(reader,writer,remoteRead,remoteWrite);
            reader=null;writer=null;trace.Passed();
        }
        catch(Exception error)
        { trace.Managed(error);throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED"); }
        finally
        {
            try{cleanup=CloseLocal(childReader,trace,Direction.READ,Operation.CLEANUP_CLIENT,cleanup);}
            finally
            {
                try{cleanup=CloseLocal(childWriter,trace,Direction.WRITE,Operation.CLEANUP_CLIENT,cleanup);}
                finally
                {
                    try{cleanup=CloseLocal(reader,trace,Direction.WRITE,Operation.CLEANUP_SERVER,cleanup);}
                    finally{cleanup=CloseLocal(writer,trace,Direction.READ,Operation.CLEANUP_SERVER,cleanup);}
                }
            }
        }
        // A primary exception skips this return. A local close failure
        // without a primary exception also denies; never throw from finally.
        if(cleanup is not null)throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED");
        return result;
    }

    private static async Task<(NamedPipeServerStream Server,NamedPipeClientStream Client)> PairAsync(
        PipeDirection serverDirection,uint clientMask,SecurityIdentifier owner,TerminalPrepermitTrace trace,Direction direction,CancellationToken ct)
    {
        // Unpredictable local-only single instance; names never leave parent.
        trace.Begin(direction,Operation.RANDOM_NAME);
        var name="PicotooPet-TerminalFixture-"+Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));trace.Passed();
        NamedPipeServerStream? server=null;NamedPipeClientStream? client=null;
        Task? wait=null,connect=null;
        var observed=false;var waitStarted=false;var connectStarted=false;
        (NamedPipeServerStream Server,NamedPipeClientStream Client) result;
        Exception? cleanup=null;
        try
        {
            server=CreateServer(name,serverDirection,owner,trace,direction);
            trace.Begin(direction,Operation.CREATE_CLIENT);
            client=new NamedPipeClientStream(".",name,(PipeAccessRights)clientMask,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Anonymous,HandleInheritability.None);trace.Passed();
            // Both native operations on own ordinary asynchronous handles;
            // cancellation is delivered to the pending server wait.
            trace.Begin(direction,Operation.START_WAIT);waitStarted=true;wait=server.WaitForConnectionAsync(ct);trace.Passed();
            trace.Begin(direction,Operation.START_CONNECT);connectStarted=true;connect=client.ConnectAsync(5000,ct);trace.Passed();
            // Same combined await; inspect completed tasks without another wait.
            try{await Task.WhenAll(wait,connect).ConfigureAwait(false);}
            finally
            {
                trace.TaskResult(direction,Operation.WAIT_CONNECTION,wait);
                trace.TaskResult(direction,Operation.CONNECT,connect);
                observed=true;
            }
            RequireLocalPair(server,client,trace,direction);
            // The runtime's CurrentUserOnly is a managed default-Owner check.
            // It is replaced by exact measured TokenUser ownership and raw
            // DACL proof from BOTH actual connected held handles.
            RequirePipeAcl(server.SafePipeHandle,owner,trace,direction,Operation.SERVER_ACL_AFTER_CONNECT);
            RequirePipeAcl(client.SafePipeHandle,owner,trace,direction,Operation.CLIENT_ACL_AFTER_CONNECT);
            result=(server,client);server=null;client=null;
        }
        catch(Exception error){trace.Managed(error);throw;}
        finally
        {
            // A synchronous ConnectAsync failure may leave the already
            // issued server wait unresolved. Observe state only, never
            // wait again; an unresolved task permanently invalidates the
            // positive local closure diagnostic.
            if(!observed)
            {
                if(wait is not null)trace.TaskResult(direction,Operation.WAIT_CONNECTION,wait);
                else if(waitStarted)trace.MarkLocalCleanupUnknown();
                if(connect is not null)trace.TaskResult(direction,Operation.CONNECT,connect);
                else if(connectStarted)trace.MarkLocalCleanupUnknown();
            }
            try{cleanup=CloseLocal(client,trace,direction,Operation.CLEANUP_CLIENT,cleanup);}
            finally{cleanup=CloseLocal(server,trace,direction,Operation.CLEANUP_SERVER,cleanup);}
        }
        if(cleanup is not null)throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED");
        return result;
    }

    private static NamedPipeServerStream CreateServer(string name,PipeDirection direction,SecurityIdentifier owner,TerminalPrepermitTrace trace,Direction role)
    {
        trace.Begin(role,Operation.SERVER_DIRECTION);
        Need(((role==Direction.WRITE&&direction==PipeDirection.In)||
            (role==Direction.READ&&direction==PipeDirection.Out))&&EffectiveUserMatches(owner),trace);
        // Exactly current owner SID, protected DACL, noninheritable handle.
        // The caller has already checked canonical actual primary token SID.
        trace.Begin(role,Operation.SECURITY_DESCRIPTOR);
        var sid=owner.Value;
        var converted=ConvertStringSecurityDescriptorToSecurityDescriptorW(
            "O:"+sid+"D:P(A;;GA;;;"+sid+")",1,out var descriptor,IntPtr.Zero);
        Need(trace.Native(converted,converted?0:Marshal.GetLastPInvokeError()));
        SafePipeHandle? handle=null;var freeFailed=false;
        try
        {
            var attributes=new SecurityAttributes{Length=Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor=descriptor,Inherit=0};
            var access=direction==PipeDirection.In?1u:2u;
            trace.Begin(role,Operation.CREATE_PIPE);
            handle=CreateNamedPipeW(@"\\.\pipe\"+name,access|FirstInstance|Overlapped,
                RejectRemote,1,4096,4096,5000,ref attributes);
            var created=!handle.IsInvalid;
            Need(trace.Native(created,created?0:Marshal.GetLastPInvokeError()));
            trace.Begin(role,Operation.SERVER_HANDLE);Need(!handle.IsClosed,trace);
            RequireNonInheritable(handle,trace,role,Operation.SERVER_HANDLE_INFO);
            RequirePipeAcl(handle,owner,trace,role,Operation.SERVER_ACL_PRECONNECT);
        }
        catch(Exception error){trace.Managed(error);_=CloseLocal(handle,trace,role,Operation.CLEANUP_SERVER);throw;}
        finally
        {
            // No credential bytes in descriptor; nevertheless free exact owner.
            trace.Begin(role,Operation.LOCAL_FREE);var freed=false;
            try
            {
                freed=LocalFree(descriptor)==IntPtr.Zero;
                trace.Native(freed,freed?0:Marshal.GetLastPInvokeError());
            }
            catch(Exception error){trace.Managed(error);}
            if(!freed)
            {
                trace.MarkLocalCleanupUnknown();
                _=CloseLocal(handle,trace,role,Operation.CLEANUP_SERVER);
                freeFailed=true;
            }
        }
        // Preserve an earlier primary refusal; on ordinary return require
        // exact descriptor closure before wrapping the server.
        Need(!freeFailed);
        trace.Begin(role,Operation.WRAP_SERVER);
        try
        {
            var result=new NamedPipeServerStream(direction,isAsync:true,isConnected:false,handle);
            trace.Passed();return result;
        }
        catch(Exception error){trace.Managed(error);_=CloseLocal(handle,trace,role,Operation.CLEANUP_SERVER);throw;}
    }

    private static Exception? CloseLocal(IDisposable? value,TerminalPrepermitTrace trace,Direction role,
        Operation operation,Exception? prior=null)
    {
        if(value is null)return prior;
        trace.Begin(role,operation);
        try{value.Dispose();trace.Passed();}
        catch(Exception error){trace.MarkLocalCleanupUnknown();trace.Managed(error);return prior??error;}
        return prior;
    }
    private static void RequireLocalPair(NamedPipeServerStream server,NamedPipeClientStream client,
        TerminalPrepermitTrace trace,Direction role)
    {
        var parent=(uint)Environment.ProcessId;
        trace.Begin(role,Operation.CONNECTED_HANDLES);
        var s=server.SafePipeHandle;var c=client.SafePipeHandle;
        Need(server.IsConnected&&client.IsConnected&&
            ((role==Direction.WRITE&&server.CanRead&&!server.CanWrite&&!client.CanRead&&client.CanWrite)||
            (role==Direction.READ&&!server.CanRead&&server.CanWrite&&client.CanRead&&!client.CanWrite)),trace);
        RequireNonInheritable(s,trace,role,Operation.SERVER_HANDLE_INFO);
        RequireNonInheritable(c,trace,role,Operation.CLIENT_HANDLE_INFO);
        trace.Begin(role,Operation.SERVER_PID_QUERY);
        var serverKnown=GetNamedPipeServerProcessId(s,out var serverPid);
        Need(trace.Native(serverKnown,serverKnown?0:Marshal.GetLastPInvokeError()));
        trace.Begin(role,Operation.SERVER_PID_MATCH);Need(serverPid==parent,trace);
        trace.Begin(role,Operation.CLIENT_PID_QUERY);
        var clientKnown=GetNamedPipeClientProcessId(s,out var clientPid);
        Need(trace.Native(clientKnown,clientKnown?0:Marshal.GetLastPInvokeError()));
        trace.Begin(role,Operation.CLIENT_PID_MATCH);Need(clientPid==parent,trace);
        // The Windows HLK Named Pipe Reject Remote Clients test expects
        // GetNamedPipeInfo to report PIPE_REJECT_REMOTE_CLIENTS (8). Require
        // exact byte/client (8) flags and max/current one for both clients.
        // The WRITE-role parent server is inbound (GENERIC_READ), so query
        // its byte/server (9) flags and max/current one too. The READ-role
        // parent server is outbound/write-only: Win32 documents that these
        // queries require FILE_READ_ATTRIBUTES in addition to GENERIC_WRITE,
        // which its original creation mask does not establish. Do not widen
        // it. The exact role/direction, successful FIRST/max1/remote-reject
        // creation, held parent PID/noninherit/ACL, and paired read client
        // metadata remain mandatory. Explicitly record this sole omission.
        trace.Begin(role,Operation.PIPE_INFO);
        var clientInfo=GetNamedPipeInfo(c,out var cf,out _,out _,out var cm);
        var clientInfoError=clientInfo?0:Marshal.GetLastPInvokeError();
        var clientState=GetNamedPipeHandleStateW(c,IntPtr.Zero,out var cc,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,0);
        var clientStateError=clientState?0:Marshal.GetLastPInvokeError();
        var queryServer=role==Direction.WRITE;
        var serverInfo=false;var serverState=false;
        uint sf=0,sm=0,sc=0;var serverInfoError=0;var serverStateError=0;
        if(queryServer)
        {
            serverInfo=GetNamedPipeInfo(s,out sf,out _,out _,out sm);
            serverInfoError=serverInfo?0:Marshal.GetLastPInvokeError();
            serverState=GetNamedPipeHandleStateW(s,IntPtr.Zero,out sc,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,0);
            serverStateError=serverState?0:Marshal.GetLastPInvokeError();
        }
        // Keep each actual unsigned result (or explicit unobserved value),
        // even on failure. Native errors are separate from logical mismatch.
        trace.ObservePipeMetadata(role,clientInfo?cf:null,clientInfo?cm:null,clientState?cc:null,
            serverInfo?sf:null,serverInfo?sm:null,serverState?sc:null);
        trace.Native(clientInfo,clientInfoError);
        if(!clientState){trace.Begin(role,Operation.CLIENT_PIPE_CURRENT);trace.Native(false,clientStateError);}
        if(queryServer&&!serverInfo){trace.Begin(role,Operation.SERVER_PIPE_INFO);trace.Native(false,serverInfoError);}
        if(queryServer&&!serverState){trace.Begin(role,Operation.SERVER_PIPE_CURRENT);trace.Native(false,serverStateError);}
        Need(clientInfo&&clientState&&(!queryServer||serverInfo&&serverState));
        trace.Begin(role,Operation.PIPE_END_INSTANCE);
        Need(queryServer?TerminalPipeMetadataPolicy.Matches(cf,cm,cc,sf,sm,sc):
            TerminalPipeMetadataPolicy.MatchesOutboundServerOmitted(cf,cm,cc),trace);
    }
    private static bool EffectiveUserMatches(SecurityIdentifier owner)
    {
        using var impersonating=WindowsIdentity.GetCurrent(ifImpersonating:true);
        if(impersonating is not null)return false;
        using var effective=WindowsIdentity.GetCurrent();
        return effective.User==owner;
    }
    private static void RequirePipeAcl(SafePipeHandle handle,SecurityIdentifier owner,TerminalPrepermitTrace trace,
        Direction role,Operation operation)
    {
        trace.Begin(role,operation);
        IntPtr descriptor=IntPtr.Zero;var ownsDescriptor=false;var freeFailed=false;
        try
        {
            // Do not substitute TokenOwner/default group. The independently
            // retained parent/child TokenUser was measured by the caller.
            // No impersonated context, and no effective-vs-primary drift.
            if(!EffectiveUserMatches(owner)||handle.IsInvalid||handle.IsClosed)
            { trace.Logical(false);Need(false); }
            // SE_KERNEL_OBJECT=6, OWNER_SECURITY_INFORMATION|DACL_SECURITY_INFORMATION=5.
            // GetSecurityInfo returns Win32 DWORD directly, not GetLastError.
            var status=GetSecurityInfo(handle,6,5,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,ref descriptor);
            if(status!=0)
            {
                if(descriptor!=IntPtr.Zero)trace.MarkLocalCleanupUnknown();
                trace.Native(false,unchecked((int)status));Need(false);
            }
            ownsDescriptor=descriptor!=IntPtr.Zero;
            if(!ownsDescriptor)
            { trace.MarkLocalCleanupUnknown();trace.Logical(false);Need(false); }
            if(!IsValidSecurityDescriptor(descriptor))
            { trace.Logical(false);Need(false); }
            // Do not copy an absolute descriptor as a contiguous byte blob,
            // even though GetSecurityInfo's documented output is self-relative.
            var controlled=GetSecurityDescriptorControl(descriptor,out var control,out var revision);
            if(!controlled)
            { trace.Native(false,Marshal.GetLastPInvokeError());Need(false); }
            if(revision!=1||(control&0x8000)==0)
            { trace.Logical(false);Need(false); }
            var bytes=GetSecurityDescriptorLength(descriptor);
            if(bytes is <20 or >4096)
            { trace.Logical(false);Need(false); }
            var raw=new byte[checked((int)bytes)];
            try
            {
                Marshal.Copy(descriptor,raw,0,raw.Length);
                if(!TerminalPipeAclPolicy.Matches(raw,owner))
                { trace.Logical(false);Need(false); }
            }
            finally{CryptographicOperations.ZeroMemory(raw);}
        }
        catch(Exception error)
        {
            if(!ownsDescriptor&&descriptor!=IntPtr.Zero)trace.MarkLocalCleanupUnknown();
            trace.Managed(error);throw;
        }
        finally
        {
            if(ownsDescriptor)
            {
                // Free exactly the successful GetSecurityInfo output. Failure
                // invalidates known cleanup, and cannot replace primary error.
                try
                {
                    var freed=LocalFree(descriptor)==IntPtr.Zero;
                    if(!freed)
                    {
                        var error=Marshal.GetLastPInvokeError();
                        trace.MarkLocalCleanupUnknown();
                        trace.Begin(role,Operation.ACL_DESCRIPTOR_FREE);trace.Native(false,error);freeFailed=true;
                    }
                }
                catch(Exception error)
                {
                    trace.MarkLocalCleanupUnknown();
                    trace.Begin(role,Operation.ACL_DESCRIPTOR_FREE);trace.Managed(error);freeFailed=true;
                }
            }
        }
        Need(!freeFailed);trace.Passed();
    }
    // Retained servers only: original client handles are already closed and
    // transferred to the exact child. Recheck immediately before G; no lookup
    // or reopening of the remote handle, no name or descriptor in output.
    internal void RequireHeldServerAcl(string ownerSid,TerminalPrepermitTrace trace,CancellationToken ct)
    {
        var owner=new SecurityIdentifier(ownerSid);
        ct.ThrowIfCancellationRequested();
        RequirePipeAcl(_requestReader.SafePipeHandle,owner,trace,Direction.WRITE,Operation.SERVER_ACL_BEFORE_G);
        RequirePipeAcl(_replyWriter.SafePipeHandle,owner,trace,Direction.READ,Operation.SERVER_ACL_BEFORE_G);
        ct.ThrowIfCancellationRequested();
    }
    private static ulong DuplicateExact(SafePipeHandle server,SafePipeHandle source,SecurityIdentifier owner,
        SafeProcessHandle target,uint desired,TerminalPrepermitTrace trace,Direction role,CancellationToken ct)
    {
        trace.Begin(role,Operation.DUPLICATE_MASK);Need(desired is ChildReadMask or ChildWriteMask,trace);
        RequireNonInheritable(source,trace,role,Operation.DUPLICATE_SOURCE_INFO);
        RequirePipeAcl(server,owner,trace,role,Operation.SERVER_ACL_BEFORE_DUPLICATE);
        RequirePipeAcl(source,owner,trace,role,Operation.CLIENT_ACL_BEFORE_DUPLICATE);
        trace.Begin(role,Operation.DUPLICATE_HANDLE);ct.ThrowIfCancellationRequested();
        var duplicated=DuplicateHandle(GetCurrentProcess(),source,target,out var remote,desired,false,0);
        Need(trace.Native(duplicated,duplicated?0:Marshal.GetLastPInvokeError()));
        var value=(ulong)(nuint)remote;
        trace.Begin(role,Operation.DUPLICATE_VALUE);Need(value>0&&value<=long.MaxValue,trace);
        return value;
    }
    private static void RequireProcessId(SafeProcessHandle process,int expected,TerminalPrepermitTrace trace,Direction role)
    {
        trace.Begin(role,Operation.PROCESS_ID_QUERY);
        var pid=GetProcessId(process);
        var known=pid!=0;
        Need(trace.Native(known,known?0:Marshal.GetLastPInvokeError()));
        trace.Begin(role,Operation.PROCESS_ID_MATCH);Need(pid==(uint)expected,trace);
    }
    private static void RequireNonInheritable(SafePipeHandle handle,TerminalPrepermitTrace trace,Direction role,Operation op)
    {
        trace.Begin(role,Operation.VALID_HANDLE);Need(!handle.IsInvalid&&!handle.IsClosed,trace);
        trace.Begin(role,op);
        var info=GetHandleInformation(handle,out var flags);
        Need(trace.Native(info,info?0:Marshal.GetLastPInvokeError()));
        trace.Begin(role,Operation.NONINHERITABLE);Need(flags==0,trace);
    }

    // One serial independent parent loop; never run on the GUI dispatcher or
    // block the WebSocket client which needs this reply to progress. Header
    // idle wait is bounded by total deadline; body/capture/write by per-frame
    // five seconds. Capture uses existing strict same-socket/held process
    // evidence; no caller-supplied native facts. No raw data is logged.
    // One fixed bootstrap record from the measured child after G, before
    // READY and before normal request sequence1. No ACK, credential, extra
    // handle, name, reconnect or alternate route. The incumbent cancellation
    // budget covers this same held read and all subsequent phases.
    internal async Task<TerminalLoopPairPin> ReadLoopPairAsync(string instance,int fixedPort,Action requireRetained,
        TerminalPeerTrace trace,CancellationToken cancellationToken)
    {
        Hosted();
        Need(Volatile.Read(ref _started)==0&&Interlocked.CompareExchange(ref _bootstrapRead,1,0)==0);
        trace.At(TerminalPeerTrace.Step.PIPE_BOOTSTRAP_RETAINED);
        requireRetained();
        var bytes=new byte[TerminalLoopPairPin.BootstrapBytes];
        try
        {
            trace.At(TerminalPeerTrace.Step.PIPE_BOOTSTRAP_READ);
            await _requestReader.ReadExactlyAsync(bytes,cancellationToken).ConfigureAwait(false);
            trace.At(TerminalPeerTrace.Step.PIPE_BOOTSTRAP_PARSE);
            var pin=TerminalLoopPairPin.Parse(bytes,instance,fixedPort);
            trace.At(TerminalPeerTrace.Step.PIPE_BOOTSTRAP_PEEK);
            var peek=PeekNamedPipe(_requestReader.SafePipeHandle,IntPtr.Zero,0,IntPtr.Zero,out var available,IntPtr.Zero);
            if(!peek)trace.FailNative(Marshal.GetLastPInvokeError());
            Need(peek&&available==0);
            cancellationToken.ThrowIfCancellationRequested();
            trace.At(TerminalPeerTrace.Step.PIPE_BOOTSTRAP_RETAINED);
            requireRetained();
            Volatile.Write(ref _bootstrapRead,2);
            return pin;
        }
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }

    internal async Task<int> ServeAsync(TerminalSupervisorProof proof,TerminalPeerTrace peerTrace,CancellationToken cancellationToken)
    {
        peerTrace.Begin(TerminalPeerTrace.Context.WORKER,TerminalPeerTrace.Step.PIPE_SETUP);
        Hosted();
        if(Volatile.Read(ref _bootstrapRead)!=2||Interlocked.Exchange(ref _started,1)!=0)throw new InvalidDataException("TERMINAL_FIXTURE_PAIR_REUSED");
        using var total=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(TimeSpan.FromSeconds(180));
        var count=0;var header=new byte[4];
        try
        {
            while(true)
            {
                peerTrace.At(TerminalPeerTrace.Step.PIPE_READ_HEADER);
                var first=await _requestReader.ReadAsync(header,total.Token).ConfigureAwait(false);
                if(first==0)
                {
                    peerTrace.At(TerminalPeerTrace.Step.PIPE_EOF);
                    Need(count>0&&proof.FinalFixtureProofObserved());
                    return count;
                }
                using var frameDeadline=CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                frameDeadline.CancelAfter(TimeSpan.FromSeconds(5));var ct=frameDeadline.Token;
                peerTrace.At(TerminalPeerTrace.Step.PIPE_READ_BODY);
                await _requestReader.ReadExactlyAsync(header.AsMemory(first),ct).ConfigureAwait(false);
                var size=BinaryPrimitives.ReadUInt32LittleEndian(header);
                Need(size is >0 and <=4096&&++count<=512);
                var frame=new byte[checked(4+(int)size)];header.CopyTo(frame,0);
                await _requestReader.ReadExactlyAsync(frame.AsMemory(4),ct).ConfigureAwait(false);
                // A serial child must not send another frame until it receives
                // this exact reply. Extra bytes, disconnected pipe, or failed
                // Peek deny (do not drain/make a second request).
                peerTrace.At(TerminalPeerTrace.Step.PIPE_PEEK);
                var peek=PeekNamedPipe(_requestReader.SafePipeHandle,IntPtr.Zero,0,IntPtr.Zero,out var available,IntPtr.Zero);
                if(!peek)peerTrace.FailNative(Marshal.GetLastPInvokeError());
                Need(peek&&available==0);
                ct.ThrowIfCancellationRequested();
                peerTrace.At(TerminalPeerTrace.Step.PIPE_PROOF);
                var reply=proof.HandleFixtureFrame(frame);
                ct.ThrowIfCancellationRequested();
                peerTrace.At(TerminalPeerTrace.Step.PIPE_REPLY);
                await proof.BeginFixtureReply(()=>_replyWriter.WriteAsync(reply,ct)).ConfigureAwait(false);
                peerTrace.At(TerminalPeerTrace.Step.PIPE_CHECK);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch(Exception error)
        { peerTrace.Fail(error);throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED"); }
        finally { proof.Abort();Dispose(); }
    }

    // Cancellation or EOF aborts the private pair irrevocably. Disposing
    // asynchronous handles cancels pending reads/writes. Never wait on user,
    // read arbitrary handles, reconnect, or treat uncertain closure as PASS.
    public void Dispose()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0)return;
        try{_requestReader.Dispose();}finally{_replyWriter.Dispose();}
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;internal IntPtr SecurityDescriptor;internal int Inherit;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll",ExactSpelling=true)]
    private static extern uint GetSecurityInfo(SafePipeHandle handle,uint objectType,uint securityInfo,
        IntPtr owner,IntPtr group,IntPtr dacl,IntPtr sacl,ref IntPtr descriptor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsValidSecurityDescriptor(IntPtr descriptor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorControl(IntPtr descriptor,out ushort control,out uint revision);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll",ExactSpelling=true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string text,uint revision,out IntPtr descriptor,IntPtr size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name,uint openMode,uint pipeMode,
        uint instances,uint outBuffer,uint inBuffer,uint timeout,ref SecurityAttributes attributes);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern IntPtr GetCurrentProcess();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    private static extern uint GetProcessId(SafeProcessHandle process);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(SafePipeHandle handle,out uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint processId);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint processId);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeInfo(SafePipeHandle pipe,out uint flags,out uint outBuffer,
        out uint inBuffer,out uint instances);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeHandleStateW(SafePipeHandle pipe,IntPtr state,out uint currentInstances,
        IntPtr maxCollection,IntPtr collectionTimeout,IntPtr userName,uint maxUserNameSize);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess,SafePipeHandle source,SafeProcessHandle targetProcess,
        out IntPtr target,uint desiredAccess,[MarshalAs(UnmanagedType.Bool)]bool inherit,uint options);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe,IntPtr buffer,uint size,IntPtr read,
        out uint available,IntPtr left);
}


// Fixed bounded volatile PRE_G diagnostic; never an admission predicate.
// No Exception.Message/ToString, names, SIDs, PIDs, handles, or token.
internal sealed class TerminalPrepermitTrace
{
    internal enum Direction { PARENT, READ, WRITE }
    internal enum Operation
    {
        TOKEN, IDLE, ROOT_ABSENT, PAIR_HOSTED, PAIR_CHILD_HANDLE, PAIR_OWNER_SID,
        TOKEN_OWNER_MATCH, PAIR_DEADLINE, RETAINED_BEFORE_PAIR, PROCESS_ID_QUERY,
        PROCESS_ID_MATCH, RANDOM_NAME, SERVER_DIRECTION, SECURITY_DESCRIPTOR,
        CREATE_PIPE, SERVER_HANDLE, VALID_HANDLE, SERVER_HANDLE_INFO, CLIENT_HANDLE_INFO,
        NONINHERITABLE, LOCAL_FREE, WRAP_SERVER, CREATE_CLIENT, START_WAIT, START_CONNECT,
        WAIT_CONNECTION, CONNECT, CONNECTED_HANDLES, SERVER_PID_QUERY, SERVER_PID_MATCH,
        CLIENT_PID_QUERY, CLIENT_PID_MATCH, PIPE_INFO, CLIENT_PIPE_CURRENT, SERVER_PIPE_INFO, SERVER_PIPE_CURRENT, PIPE_END_INSTANCE,
        RETAINED_BEFORE_DUPLICATE, DUPLICATE_MASK, DUPLICATE_SOURCE_INFO, DUPLICATE_HANDLE,
        DUPLICATE_VALUE, CLOSE_PARENT_CLIENT, RETAINED_AFTER_DUPLICATE, DIFFERENT_HANDLES,
        PAIR_RESULT, PACKAGE_RECHECK, FINAL_WAIT, BUILD_PERMIT, CLEANUP_CLIENT, CLEANUP_SERVER,
        SERVER_ACL_PRECONNECT, SERVER_ACL_AFTER_CONNECT, CLIENT_ACL_AFTER_CONNECT,
        SERVER_ACL_BEFORE_DUPLICATE, CLIENT_ACL_BEFORE_DUPLICATE, SERVER_ACL_BEFORE_G, ACL_DESCRIPTOR_FREE
    }
    private enum Outcome
    {
        OK, LOGICAL_MISMATCH, WIN32, MANAGED_UNAUTHORIZED, MANAGED_CANCELLED, MANAGED_TIMEOUT,
        MANAGED_WIN32, MANAGED_IO, MANAGED_INVALID_DATA, MANAGED_ARGUMENT, MANAGED_DISPOSED, MANAGED_INVALID_STATE,
        MANAGED_OTHER, TASK_CANCELLED, TASK_PENDING, OWNER_MATCH, OWNER_MISMATCH
    }
    private readonly record struct Row(Direction Direction,Operation Operation,Outcome Outcome,uint Code);
    private readonly Row[] _rows=new Row[136];
    // At most two checks per direction (after connect and repeated held pair).
    // Values are unsigned data, not native status; null means unobserved.
    private readonly record struct PipeMetadata(Direction Direction,uint? ClientFlags,uint? ClientMax,uint? ClientCurrent,
        uint? ServerFlags,uint? ServerMax,uint? ServerCurrent);
    private readonly PipeMetadata[] _pipeRows=new PipeMetadata[4];
    private int _used,_pipeUsed;
    private bool _overflow,_pending,_localCleanupUnknown;
    internal bool LocalCleanupKnown=>!_localCleanupUnknown&&!_overflow;
    internal void MarkLocalCleanupUnknown()=>_localCleanupUnknown=true;
    private Direction _direction;
    private Operation _operation;
    internal void Begin(Direction direction,Operation operation)
    { _direction=direction;_operation=operation;_pending=true; }
    private void Add(Outcome outcome,uint code=0)
    {
        if(!_pending)return;
        _pending=false;
        if(_used==_rows.Length){_overflow=true;return;}
        _rows[_used++]=new(_direction,_operation,outcome,code);
    }
    internal void Passed()=>Add(Outcome.OK);
    internal bool Logical(bool result){Add(result?Outcome.OK:Outcome.LOGICAL_MISMATCH);return result;}
    // Caller reads GetLastPInvokeError immediately following its failed native
    // return. Success is deliberately zero (never a stale last error).
    internal bool Native(bool result,int error){Add(result?Outcome.OK:Outcome.WIN32,result?0:unchecked((uint)error));return result;}
    internal void ObservedOwnerMatch(bool result)=>Add(result?Outcome.OWNER_MATCH:Outcome.OWNER_MISMATCH);
    internal void Managed(Exception error)
    {
        var category=error switch
        {
            UnauthorizedAccessException=>Outcome.MANAGED_UNAUTHORIZED,
            OperationCanceledException=>Outcome.MANAGED_CANCELLED,
            TimeoutException=>Outcome.MANAGED_TIMEOUT,
            Win32Exception=>Outcome.MANAGED_WIN32,
            InvalidDataException=>Outcome.MANAGED_INVALID_DATA,
            IOException=>Outcome.MANAGED_IO,
            ArgumentException=>Outcome.MANAGED_ARGUMENT,
            ObjectDisposedException=>Outcome.MANAGED_DISPOSED,
            InvalidOperationException=>Outcome.MANAGED_INVALID_STATE,
            _=>Outcome.MANAGED_OTHER
        };
        Add(category,unchecked((uint)error.HResult));
    }
    internal void TaskResult(Direction direction,Operation operation,Task task)
    {
        Begin(direction,operation);
        if(task.IsCompletedSuccessfully)Passed();
        else if(task.IsCanceled)Add(Outcome.TASK_CANCELLED);
        else if(task.IsFaulted&&task.Exception?.InnerException is Exception error)Managed(error);
        else { MarkLocalCleanupUnknown();Add(Outcome.TASK_PENDING); }
    }
    internal void ObservePipeMetadata(Direction direction,uint? clientFlags,uint? clientMax,uint? clientCurrent,
        uint? serverFlags,uint? serverMax,uint? serverCurrent)
    {
        if(direction is not (Direction.READ or Direction.WRITE)||_pipeUsed==_pipeRows.Length||
            (direction==Direction.READ&&(serverFlags.HasValue||serverMax.HasValue||serverCurrent.HasValue)))
        { _overflow=true;return; }
        _pipeRows[_pipeUsed++]=new(direction,clientFlags,clientMax,clientCurrent,serverFlags,serverMax,serverCurrent);
    }
    private static string Dword(uint? value)=>value.HasValue?FormattableString.Invariant($"{value.Value:X8}"):"--------";
    internal string[] Lines()
    {
        var lines=new string[_used+_pipeUsed+(_overflow?1:0)];
        for(var i=0;i<_used;i++)
        {
            var row=_rows[i];
            lines[i]=FormattableString.Invariant($"WINDOWS_CORE_TERMINAL_PROOF_PRE_G_TRACE={i:D3},{row.Direction},{row.Operation},{row.Outcome},{row.Code:X8}");
        }
        // Client flags/max/current fixed uints. WRITE-role server has three
        // further uints; READ outbound server is explicitly not queried
        // for documented access, never represented as measured or failed.
        // No handles, PID, names, or bytes.
        for(var i=0;i<_pipeUsed;i++)
        {
            var row=_pipeRows[i];
            var server=row.Direction==Direction.READ?"NOT_QUERIED_DOCUMENTED_ACCESS":
                FormattableString.Invariant($"{Dword(row.ServerFlags)},{Dword(row.ServerMax)},{Dword(row.ServerCurrent)}");
            lines[_used+i]=FormattableString.Invariant($"WINDOWS_CORE_TERMINAL_PROOF_PIPE_META={i},{row.Direction},{Dword(row.ClientFlags)},{Dword(row.ClientMax)},{Dword(row.ClientCurrent)},{server}");
        }
        if(_overflow)lines[^1]="WINDOWS_CORE_TERMINAL_PROOF_PRE_G_TRACE_OVERFLOW";
        return lines;
    }
}


// The kernel maps the explicit SDDL GA to FILE_ALL_ACCESS for this pipe.
// Only this exact plain ACE is admitted; do not normalize/merge access rules.
[SupportedOSPlatform("windows")]
internal static class TerminalPipeAclPolicy
{
    internal static bool Matches(byte[] raw,SecurityIdentifier owner)
    {
        if(raw.Length is <20 or >4096)return false;
        try
        {
            var descriptor=new RawSecurityDescriptor(raw,0);
            const ControlFlags required=ControlFlags.SelfRelative|ControlFlags.DiscretionaryAclPresent|ControlFlags.DiscretionaryAclProtected;
            var flags=descriptor.ControlFlags;
            var acl=descriptor.DiscretionaryAcl;
            return descriptor.BinaryLength==raw.Length&&(flags&required)==required&&
                (flags&ControlFlags.DiscretionaryAclDefaulted)==0&&descriptor.Owner==owner&&
                acl is not null&&acl.Revision==GenericAcl.AclRevision&&acl.Count==1&&
                acl[0] is CommonAce ace&&ace.AceType==AceType.AccessAllowed&&ace.AceQualifier==AceQualifier.AccessAllowed&&
                ace.AceFlags==AceFlags.None&&!ace.IsCallback&&ace.OpaqueLength==0&&
                ace.AccessMask==0x001F01FF&&ace.SecurityIdentifier==owner;
        }
        catch(Exception error) when(error is ArgumentException or IndexOutOfRangeException or OverflowException)
        { return false; }
    }
}

// Pure exact numeric contract; zero/other pipe flags, different max/current,
// or an unknown queried native outcome never qualify. Only the documented
// outbound WRITE-only server has no numeric query; its source role is bound
// separately to exact creation/held identity, never arbitrary server data.
internal static class TerminalPipeMetadataPolicy
{
    internal static bool Matches(uint clientFlags,uint clientMax,uint clientCurrent,
        uint serverFlags,uint serverMax,uint serverCurrent)=>
        MatchesOutboundServerOmitted(clientFlags,clientMax,clientCurrent)&&
        serverFlags==9&&serverMax==1&&serverCurrent==1;
    internal static bool MatchesOutboundServerOmitted(uint clientFlags,uint clientMax,uint clientCurrent)=>
        clientFlags==8&&clientMax==1&&clientCurrent==1;
}
