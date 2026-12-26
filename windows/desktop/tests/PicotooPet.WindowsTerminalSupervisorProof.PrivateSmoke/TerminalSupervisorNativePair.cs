using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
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
    private int _disposed, _started;
    internal ulong ChildReadHandle {get;}
    internal ulong ChildWriteHandle {get;}

    private TerminalSupervisorNativePair(NamedPipeServerStream requestReader,NamedPipeServerStream replyWriter,
        ulong childRead,ulong childWrite)
    { _requestReader=requestReader;_replyWriter=replyWriter;ChildReadHandle=childRead;ChildWriteHandle=childWrite; }

    private static void Need([DoesNotReturnIf(false)]bool condition)
    { if(!condition)throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED"); }
    private static void Hosted()
    {
        Need(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true" &&
             Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted" &&
             Environment.GetEnvironmentVariable("RUNNER_OS")=="Windows" &&
             Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME")=="workflow_dispatch" &&
             Environment.GetEnvironmentVariable("GITHUB_REF")=="refs/heads/validation/windows-core-terminal-proof-eval-20261226-r2");
    }

    // This launch-specific adapter receives exact retained handle, NOT a PID
    // lookup. requireRetained must prove actual held PID/time/SID/image/Job
    // and that the child is still waiting before the permit. On any failure
    // caller terminates only its own retained Job; no arbitrary remote handle
    // close/reopen or retry even if first duplicate succeeded.
    internal static async Task<TerminalSupervisorNativePair> DuplicateBeforePermitAsync(
        SafeProcessHandle retainedChild,int expectedChildPid,string ownerSid,Action requireRetained,
        CancellationToken cancellationToken)
    {
        Hosted();Need(expectedChildPid>0 && expectedChildPid!=Environment.ProcessId &&
            retainedChild is not null && !retainedChild.IsInvalid && !retainedChild.IsClosed);
        var owner=new SecurityIdentifier(ownerSid);
        Need(owner.Value==ownerSid);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));var ct=deadline.Token;
        NamedPipeServerStream? reader=null,writer=null;
        NamedPipeClientStream? childWriter=null,childReader=null;
        try
        {
            requireRetained();
            Need(GetProcessId(retainedChild)==(uint)expectedChildPid);
            (reader,childWriter)=await PairAsync(PipeDirection.In,ChildWriteMask,ownerSid,ct).ConfigureAwait(false);
            (writer,childReader)=await PairAsync(PipeDirection.Out,ChildReadMask,ownerSid,ct).ConfigureAwait(false);
            RequireLocalPair(reader,childWriter);RequireLocalPair(writer,childReader);
            ct.ThrowIfCancellationRequested();requireRetained();
            Need(GetProcessId(retainedChild)==(uint)expectedChildPid);
            var remoteRead=DuplicateExact(childReader.SafePipeHandle,retainedChild,ChildReadMask);
            ct.ThrowIfCancellationRequested();requireRetained();
            Need(GetProcessId(retainedChild)==(uint)expectedChildPid);
            var remoteWrite=DuplicateExact(childWriter.SafePipeHandle,retainedChild,ChildWriteMask);
            // Parent copies of child ends must be closed before permit, so EOF
            // cannot be faked by a lingering parent-side client handle.
            childReader.Dispose();childReader=null;childWriter.Dispose();childWriter=null;
            ct.ThrowIfCancellationRequested();requireRetained();
            Need(GetProcessId(retainedChild)==(uint)expectedChildPid && remoteRead!=remoteWrite);
            var result=new TerminalSupervisorNativePair(reader,writer,remoteRead,remoteWrite);
            reader=null;writer=null;return result;
        }
        catch(Exception)
        { throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED"); }
        finally
        {
            childReader?.Dispose();childWriter?.Dispose();
            reader?.Dispose();writer?.Dispose();
        }
    }

    private static async Task<(NamedPipeServerStream Server,NamedPipeClientStream Client)> PairAsync(
        PipeDirection serverDirection,uint clientMask,string ownerSid,CancellationToken ct)
    {
        // Unpredictable local-only single instance; names never leave parent.
        var name="PicotooPet-TerminalFixture-"+Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        NamedPipeServerStream? server=null;NamedPipeClientStream? client=null;
        try
        {
            server=CreateServer(name,serverDirection,ownerSid);
            client=new NamedPipeClientStream(".",name,(PipeAccessRights)clientMask,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,
                TokenImpersonationLevel.Anonymous,HandleInheritability.None);
            // Both native operations on own ordinary asynchronous handles;
            // cancellation is delivered to the pending server wait.
            var wait=server.WaitForConnectionAsync(ct);var connect=client.ConnectAsync(5000,ct);
            await Task.WhenAll(wait,connect).ConfigureAwait(false);
            RequireLocalPair(server,client);
            var result=(server,client);server=null;client=null;return result;
        }
        finally { client?.Dispose();server?.Dispose(); }
    }

    private static NamedPipeServerStream CreateServer(string name,PipeDirection direction,string sid)
    {
        Need(direction is PipeDirection.In or PipeDirection.Out);
        // Exactly current owner SID, protected DACL, noninheritable handle.
        // The caller has already checked canonical actual primary token SID.
        Need(ConvertStringSecurityDescriptorToSecurityDescriptorW(
            "O:"+sid+"D:P(A;;GA;;;"+sid+")",1,out var descriptor,IntPtr.Zero));
        SafePipeHandle? handle=null;
        try
        {
            var attributes=new SecurityAttributes{Length=Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor=descriptor,Inherit=0};
            var access=direction==PipeDirection.In?1u:2u;
            handle=CreateNamedPipeW(@"\\.\pipe\"+name,access|FirstInstance|Overlapped,
                RejectRemote,1,4096,4096,5000,ref attributes);
            Need(!handle.IsInvalid&&!handle.IsClosed&&NonInheritable(handle));
        }
        catch{handle?.Dispose();throw;}
        finally
        {
            // No credential bytes in descriptor; nevertheless free exact owner.
            if(LocalFree(descriptor)!=IntPtr.Zero){handle?.Dispose();Need(false);}
        }
        try{return new NamedPipeServerStream(direction,isAsync:true,isConnected:false,handle);}
        catch{handle.Dispose();throw;}
    }

    private static void RequireLocalPair(NamedPipeServerStream server,NamedPipeClientStream client)
    {
        var parent=(uint)Environment.ProcessId;
        var s=server.SafePipeHandle;var c=client.SafePipeHandle;
        Need(server.IsConnected&&client.IsConnected&&NonInheritable(s)&&NonInheritable(c)&&
            GetNamedPipeServerProcessId(s,out var serverPid)&&serverPid==parent&&
            GetNamedPipeClientProcessId(s,out var clientPid)&&clientPid==parent&&
            GetNamedPipeInfo(c,out var cf,out _,out _,out var cm)&&cf==0&&cm==1);
    }
    private static ulong DuplicateExact(SafePipeHandle source,SafeProcessHandle target,uint desired)
    {
        Need(desired is ChildReadMask or ChildWriteMask&&NonInheritable(source));
        Need(DuplicateHandle(GetCurrentProcess(),source,target,out var remote,desired,false,0));
        var value=(ulong)(nuint)remote;
        Need(value>0&&value<=long.MaxValue);
        return value;
    }
    private static bool NonInheritable(SafePipeHandle handle)=>
        !handle.IsInvalid&&!handle.IsClosed&&GetHandleInformation(handle,out var flags)&&flags==0;

    // One serial independent parent loop; never run on the GUI dispatcher or
    // block the WebSocket client which needs this reply to progress. Header
    // idle wait is bounded by total deadline; body/capture/write by per-frame
    // five seconds. Capture uses existing strict same-socket/held process
    // evidence; no caller-supplied native facts. No raw data is logged.
    internal async Task<int> ServeAsync(TerminalSupervisorProof proof,CancellationToken cancellationToken)
    {
        Hosted();
        if(Interlocked.Exchange(ref _started,1)!=0)throw new InvalidDataException("TERMINAL_FIXTURE_PAIR_REUSED");
        using var total=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(TimeSpan.FromSeconds(180));
        var count=0;var header=new byte[4];
        try
        {
            while(true)
            {
                var first=await _requestReader.ReadAsync(header,total.Token).ConfigureAwait(false);
                if(first==0)
                {
                    Need(count>0&&proof.FinalFixtureProofObserved());
                    return count;
                }
                using var frameDeadline=CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                frameDeadline.CancelAfter(TimeSpan.FromSeconds(5));var ct=frameDeadline.Token;
                await _requestReader.ReadExactlyAsync(header.AsMemory(first),ct).ConfigureAwait(false);
                var size=BinaryPrimitives.ReadUInt32LittleEndian(header);
                Need(size is >0 and <=4096&&++count<=512);
                var frame=new byte[checked(4+(int)size)];header.CopyTo(frame,0);
                await _requestReader.ReadExactlyAsync(frame.AsMemory(4),ct).ConfigureAwait(false);
                // A serial child must not send another frame until it receives
                // this exact reply. Extra bytes, disconnected pipe, or failed
                // Peek deny (do not drain/make a second request).
                Need(PeekNamedPipe(_requestReader.SafePipeHandle,IntPtr.Zero,0,IntPtr.Zero,out var available,IntPtr.Zero)
                    &&available==0);
                ct.ThrowIfCancellationRequested();
                var reply=proof.HandleFixtureFrame(frame);
                ct.ThrowIfCancellationRequested();
                await proof.BeginFixtureReply(()=>_replyWriter.WriteAsync(reply,ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch(Exception)
        { throw new InvalidDataException("TERMINAL_FIXTURE_PRIVATE_PAIR_UNVERIFIED"); }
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
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string text,uint revision,out IntPtr descriptor,IntPtr size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name,uint openMode,uint pipeMode,
        uint instances,uint outBuffer,uint inBuffer,uint timeout,ref SecurityAttributes attributes);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true)]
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
