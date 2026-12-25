using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Actual Windows single-process Job and owner-PID loopback accounting on a disposable hosted
/// smoke child. No Comfy/Python/runtime/media/device/key or external network. The harmless child
/// waits before opening the test listener, and no grandchild code is allowed to execute.</summary>
internal static class PreparedDirectorOwnedRuntimeSmokeTests
{
    private const string ChildArg="--prepared-director-owned-runtime-fixture-child";
    private const string GrandchildArg="--prepared-director-owned-runtime-fixture-grandchild";
    private const int Port=8190;
    private static MethodInfo? _create,_adopt,_active,_limits,_terminated,_idle,_ownership,_endpoint,_readMarker;
    private static Type? _phase;

    internal static async Task RunAsync()
    {
        _create=typeof(WindowsProcessJob).GetMethod("TryCreateSingleProcess",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_create is not null,"PREPARED_DIRECTOR_OWNED_RUNTIME_RED: strict Windows job absent");
        _adopt=typeof(WindowsProcessJob).GetMethod("AdoptSingle",BindingFlags.NonPublic|BindingFlags.Instance);
        _active=typeof(WindowsProcessJob).GetMethod("RequireActiveProcessCount",BindingFlags.NonPublic|BindingFlags.Instance);
        _limits=typeof(WindowsProcessJob).GetMethod("RequireSingleProcessLimits",BindingFlags.NonPublic|BindingFlags.Instance);
        _terminated=typeof(WindowsProcessJob).GetMethod("RequireTerminatedProcessCount",BindingFlags.NonPublic|BindingFlags.Instance);
        var assembly=typeof(WindowsProcessJob).Assembly;
        var network=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeNetworkOwnership");
        _phase=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePhase");
        _idle=network?.GetMethod("RequirePortsIdle",BindingFlags.NonPublic|BindingFlags.Static);
        _ownership=network?.GetMethod("RequireOwned",BindingFlags.NonPublic|BindingFlags.Static);
        _endpoint=network?.GetMethod("RequireTcpEndpoint",BindingFlags.NonPublic|BindingFlags.Static);
        _readMarker=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePipe")
            ?.GetMethod("ReadMarkerAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_adopt is not null && _active is not null && _limits is not null && _terminated is not null && _phase is not null && _idle is not null && _ownership is not null && _endpoint is not null
            && _readMarker is not null,"PREPARED_DIRECTOR_OWNED_RUNTIME_RED: actual owner/pipe guard absent");
        RequireHosted();
        await CheckBoundedPipeAsync().ConfigureAwait(false);
        // Pure shape negatives for addresses the fixture never binds or contacts.
        Endpoint(IPAddress.Loopback,Port,IPAddress.Any,0,2u);
        Endpoint(IPAddress.Loopback,Port,IPAddress.Loopback,52123,5u);
        Reject(()=>Endpoint(IPAddress.Any,Port,IPAddress.Any,0,2u),"all-interface listener prohibited");
        Reject(()=>Endpoint(IPAddress.IPv6Loopback,Port,IPAddress.IPv6Any,0,2u),"IPv6 listener prohibited");
        Reject(()=>Endpoint(IPAddress.Loopback,53123,IPAddress.Loopback,Port,3u),"outgoing loopback TCP prohibited");
        Reject(()=>Endpoint(IPAddress.Loopback,Port,IPAddress.Parse("192.0.2.1"),52123,5u),"nonloopback peer prohibited");
        Reject(()=>Endpoint(IPAddress.Loopback,Port,IPAddress.Loopback,52123,99u),"unknown TCP state prohibited");
        Idle();
        // A real foreign listener in the parent is not an owned renderer even on the exact port.
        using(var foreign=new TcpListener(IPAddress.Loopback,Port))
        {
            foreign.Start();
            Reject(Idle,"preexisting foreign loopback listener cannot be adopted");
        }
        Idle();
        using var job=(WindowsProcessJob)(_create!.Invoke(null,null)
            ??throw new InvalidOperationException("strict Windows job creation failed on hosted fixture"));
        using var child=Process.Start(Start(ChildArg))??throw new InvalidOperationException("fixture child failed to start");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));var ct=timeout.Token;
        try
        {
            SmokeAssert.Equal("FIXTURE_WAITING",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"real before-permit handshake");
            Ownership(child.Id,"BeforePermit");
            SmokeAssert.True(job.Adopt(child),"strict public adopt routes only to the known waiting child");
            SmokeAssert.Equal(1u,Active(job),"actual strict job has exactly one process before permit");
            var limits=((uint LimitFlags,uint ActiveLimit))_limits!.Invoke(job,null)!;
            SmokeAssert.Equal(0x2008u,limits.LimitFlags,"actual Windows KILL_ON_CLOSE and ACTIVE_PROCESS limit flags, no breakaway");
            SmokeAssert.Equal(1u,limits.ActiveLimit,"actual active process limit is one");
            var terminatedBefore=Terminated(job);
            Ownership(child.Id,"BeforePermit");
            Idle();
            await child.StandardInput.WriteLineAsync("permit").ConfigureAwait(false);
            await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            var denial=await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false);
            SmokeAssert.True(denial is "FIXTURE_GRANDCHILD_DENIED_BY_OS" or "FIXTURE_GRANDCHILD_TERMINATED",
                "actual OS denial or Job termination, not a generic grandchild failure");
            if(denial=="FIXTURE_GRANDCHILD_TERMINATED")
                SmokeAssert.True(Terminated(job)>terminatedBefore,"actual Windows Job limit termination counter increased");
            SmokeAssert.Equal("FIXTURE_LISTENER_READY",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual owned loopback listener");
            SmokeAssert.Equal(1u,Active(job),"no additional active process");
            Ownership(child.Id,"Ready");
            // Real parent-to-child established loopback row, no application data sent.
            using(var connection=new TcpClient(AddressFamily.InterNetwork))
            {
                await child.StandardInput.WriteLineAsync("accept").ConfigureAwait(false);
                await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                await connection.ConnectAsync(IPAddress.Loopback,Port,ct).ConfigureAwait(false);
                SmokeAssert.Equal("FIXTURE_CONNECTED",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual accepted TCP row exists");
                Ownership(child.Id,"Ready");
                Reject(()=>Ownership(Environment.ProcessId,"Ready"),"actual outgoing parent socket is not the renderer listener");
                connection.Client.Shutdown(SocketShutdown.Send); // parent initiates FIN, no server TIME_WAIT on 8190
                await child.StandardInput.WriteLineAsync("close-connection").ConfigureAwait(false);
                await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                SmokeAssert.Equal("FIXTURE_CONNECTION_CLOSED",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual TCP connection disposed");
            }
            Reject(()=>Ownership(Environment.ProcessId,"Ready"),"actual listener belongs only to fixture child PID");
            Reject(()=>Ownership(child.Id,"BeforePermit"),"actual listener is forbidden before permit");
            Reject(Idle,"actual owned listener still occupies exclusive port");
            await child.StandardInput.WriteLineAsync("udp").ConfigureAwait(false);
            await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal("FIXTURE_UDP_READY",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual child owns UDP endpoint");
            Reject(()=>Ownership(child.Id,"Ready"),"even loopback UDP is prohibited");
            await child.StandardInput.WriteLineAsync("close-udp").ConfigureAwait(false);
            await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal("FIXTURE_UDP_CLOSED",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual UDP disposed");
            Ownership(child.Id,"Ready");
            await child.StandardInput.WriteLineAsync("extra-listener").ConfigureAwait(false);
            await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal("FIXTURE_EXTRA_READY",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual unexpected additional TCP port");
            Reject(()=>Ownership(child.Id,"Ready"),"only the one exact TCP listener is authorized");
            await child.StandardInput.WriteLineAsync("close-extra").ConfigureAwait(false);
            await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal("FIXTURE_EXTRA_CLOSED",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual extra listener removed");
            Ownership(child.Id,"Ready");
            await child.StandardInput.WriteLineAsync("exit").ConfigureAwait(false);
            await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            await child.WaitForExitAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal(0,child.ExitCode,"actual own fixture clean exit");
            SmokeAssert.Equal(0u,Active(job),"actual strict job empty after child clean exit");
            SmokeAssert.True(await job.WaitUntilEmptyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false),"strict public wait verifies real job empty");
            Idle();
        }
        finally
        {
            // Only this known test-owned process/job and its own fixture, never a global kill.
            if(!child.HasExited)
            {
                job.Terminate();
                if(!child.WaitForExit(5000)){child.Kill(entireProcessTree:false);child.WaitForExit(5000);}
            }
        }
    }

    private static void RequireHosted()
    {
        if(!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("CI")!="true"
            || Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted"
            || Path.GetFileName(Environment.ProcessPath)!="PicotooPet.Desktop.Core.SmokeTests.exe")
            throw new InvalidOperationException("OWNED_RUNTIME_FIXTURE_REQUIRES_DISPOSABLE_WINDOWS_CI");
    }
    private static ProcessStartInfo Start(string arg)
    {
        RequireHosted();
        var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        start.ArgumentList.Add(arg);return start;
    }
    private static Task<string> ReadMarker(TextReader reader,int maximum,CancellationToken ct)
        =>(Task<string>)_readMarker!.Invoke(null,[reader,maximum,ct])!;
    private static uint Active(WindowsProcessJob job)=>(uint)_active!.Invoke(job,null)!;
    private static uint Terminated(WindowsProcessJob job)=>(uint)_terminated!.Invoke(job,null)!;
    private static void Idle()=>_idle!.Invoke(null,null);
    private static void Ownership(int pid,string phase)=>_ownership!.Invoke(null,[pid,Enum.Parse(_phase!,phase)]);
    private static void Endpoint(IPAddress local,int port,IPAddress remote,int remotePort,uint state)
        =>_endpoint!.Invoke(null,[local,port,remote,remotePort,state]);
    private static void Reject(Action action,string reason)
    {
        try{action();}
        catch(ProductionWorkerException){return;}catch(InvalidDataException){return;}
        catch(TargetInvocationException e)when(e.InnerException is ProductionWorkerException or InvalidDataException){return;}
        throw new InvalidOperationException("OWNED_RUNTIME_UNSAFE_ACCEPTANCE: "+reason);
    }
    private static async Task CheckBoundedPipeAsync()
    {
        using var exact=new StringReader("ready\r\nrest");
        SmokeAssert.Equal("ready",await ReadMarker(exact,5,CancellationToken.None).ConfigureAwait(false),"bounded CRLF exact length");
        using var tooLong=new StringReader(new string('x',1024)+"\n");
        try{_=await ReadMarker(tooLong,64,CancellationToken.None).ConfigureAwait(false);throw new InvalidOperationException("unbounded marker accepted");}
        catch(InvalidDataException){}
        using var truncated=new StringReader("truncated");
        try{_=await ReadMarker(truncated,64,CancellationToken.None).ConfigureAwait(false);throw new InvalidOperationException("truncated marker accepted");}
        catch(InvalidDataException){}
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        using var cancelled=new StringReader("ready\n");
        try{_=await ReadMarker(cancelled,64,cancel.Token).ConfigureAwait(false);throw new InvalidOperationException("cancelled marker accepted");}
        catch(OperationCanceledException){}
    }

    // These exact modes exist ONLY in this hosted smoke executable. No actual application,
    // renderer, private file, runtime, credential, GPU, or external service can be opened.
    internal static async Task<int> ChildAsync()
    {
        RequireHosted();Console.WriteLine("FIXTURE_WAITING");Console.Out.Flush();
        if(await Console.In.ReadLineAsync().ConfigureAwait(false)!="permit")return 3;
        var denial="FIXTURE_GRANDCHILD_TERMINATED";
        Process? launched=null;
        try{launched=Process.Start(Start(GrandchildArg))??throw new InvalidOperationException("grandchild start failed without OS denial");}
        catch(Win32Exception error)when(error.NativeErrorCode is 5 or 1816){denial="FIXTURE_GRANDCHILD_DENIED_BY_OS";}
        if(launched is not null)
        {
            using var grandchild=launched;
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                var data=new char[64];var length=await grandchild.StandardOutput.ReadAsync(data.AsMemory(),budget.Token).ConfigureAwait(false);
                await grandchild.WaitForExitAsync(budget.Token).ConfigureAwait(false);
                if(new string(data,0,length).Contains("FIXTURE_GRANDCHILD_EXECUTED",StringComparison.Ordinal) || grandchild.ExitCode==0)return 4;
            }
            finally{if(!grandchild.HasExited){grandchild.Kill(entireProcessTree:false);grandchild.WaitForExit(3000);}}
        }
        Console.WriteLine(denial);Console.Out.Flush();
        using var listener=new TcpListener(IPAddress.Loopback,Port);listener.Start();
        UdpClient? udp=null;TcpListener? extra=null;TcpClient? connection=null;
        try
        {
            Console.WriteLine("FIXTURE_LISTENER_READY");Console.Out.Flush();
            while(await Console.In.ReadLineAsync().ConfigureAwait(false) is string command)
            {
                switch(command)
                {
                    case "accept": connection=await listener.AcceptTcpClientAsync().ConfigureAwait(false);Console.WriteLine("FIXTURE_CONNECTED");break;
                    case "close-connection":
                        if(connection is null || await connection.GetStream().ReadAsync(new byte[1]).ConfigureAwait(false)!=0)return 7;
                        connection.Dispose();connection=null;Console.WriteLine("FIXTURE_CONNECTION_CLOSED");break;
                    case "udp": udp=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));Console.WriteLine("FIXTURE_UDP_READY");break;
                    case "close-udp": udp?.Dispose();udp=null;Console.WriteLine("FIXTURE_UDP_CLOSED");break;
                    case "extra-listener": extra=new TcpListener(IPAddress.Loopback,0);extra.Start();Console.WriteLine("FIXTURE_EXTRA_READY");break;
                    case "close-extra": extra?.Stop();extra=null;Console.WriteLine("FIXTURE_EXTRA_CLOSED");break;
                    case "exit": return 0;
                    default:return 5;
                }
                Console.Out.Flush();
            }
            return 6;
        }
        finally{connection?.Dispose();udp?.Dispose();extra?.Stop();}
    }

    internal static int Grandchild()
    {RequireHosted();Console.WriteLine("FIXTURE_GRANDCHILD_EXECUTED");return 0;}
    // One explicit hosted diagnostic on the unchanged strict production Job. Never releases
    // the fixture permit (no listener, runtime, grandchild, render, or production operation).
    internal static async Task<int> IdentityOnlyAsync()
    {
        RequireHosted();Idle();
        using var job=(WindowsProcessJob)(CreateForIdentity()??throw new InvalidOperationException("diagnostic strict job unavailable"));
        using var child=Process.Start(Start(ChildArg))??throw new InvalidOperationException("diagnostic fixture start failed");
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(20));var ct=budget.Token;
        try
        {
            var read=typeof(WindowsProcessJob).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePipe")!
                .GetMethod("ReadMarkerAsync",BindingFlags.NonPublic|BindingFlags.Static)!;
            var marker=await ((Task<string>)read.Invoke(null,[child.StandardOutput,64,ct])!).ConfigureAwait(false);
            SmokeAssert.Equal("FIXTURE_WAITING",marker,"actual diagnostic prepermit marker");
            var network=typeof(WindowsProcessJob).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeNetworkOwnership")!;
            var phase=typeof(WindowsProcessJob).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePhase")!;
            network.GetMethod("RequireOwned",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[child.Id,Enum.Parse(phase,"BeforePermit")]);
            var rootIdentity=ReadIdentity(child.SafeHandle,child.Id);
            if(rootIdentity.Created is not ulong start || !rootIdentity.Active || rootIdentity.Name!="PicotooPet.Desktop.Core.SmokeTests.exe")throw new InvalidOperationException("diagnostic root identity unavailable");
            Console.WriteLine($"OWNED_RUNTIME_IDENTITY_ROOT; pid={child.Id}; actual_name={rootIdentity.Name}; creation_filetime={start}");
            CaptureDirectRows(child.Id,start,"before");
            try
            {
                var adopted=job.Adopt(child);
                Console.WriteLine($"OWNED_RUNTIME_PREPERMIT_ADOPT; {(adopted?"ADOPTED_NO_PERMIT":"REFUSED_NO_PERMIT")}");
            }
            catch(InvalidDataException error)when(error.Message=="PREPARED_DIRECTOR_UNEXPECTED_CHILD")
            {
                Console.WriteLine("OWNED_RUNTIME_PREPERMIT_ADOPT; REJECTED_UNEXPECTED_CHILD");
            }
            catch(InvalidDataException)
            {
                Console.WriteLine("OWNED_RUNTIME_PREPERMIT_ADOPT; OTHER_GUARD_DENIAL");
            }
            CaptureDirectRows(child.Id,start,"after");
            var after=ReadIdentity(child.SafeHandle,child.Id);
            SmokeAssert.Equal(start,after.Created.GetValueOrDefault(),"known fixture PID identity retained");
            SmokeAssert.True(after.Active,"fixture remains waiting, no permit sent");
            network.GetMethod("RequireOwned",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[child.Id,Enum.Parse(phase,"BeforePermit")]);
            // EOF causes the fixed fixture to return before it does any socket/child work.
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal(3,child.ExitCode,"fixture received EOF without permit");
        }
        finally
        {
            if(!child.HasExited)
            {
                job.Terminate();
                if(!child.WaitForExit(3000)){child.Kill(entireProcessTree:false);child.WaitForExit(3000);}
            }
        }
        SmokeAssert.True(child.HasExited,"only owned fixture closed");
        // Initialize the exact existing network idle helper in this diagnostic-only entry.
        Idle();
        Console.WriteLine("PREPARED_DIRECTOR_OWNED_RUNTIME_IDENTITY_DIAGNOSTIC=COMPLETE; NO_PERMIT; NO_LISTENER; OWN_FIXTURE_EXITED");
        return 0;

        static object? CreateForIdentity()=>typeof(WindowsProcessJob).GetMethod("TryCreateSingleProcess",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,null);
        static void Idle()=>typeof(WindowsProcessJob).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeNetworkOwnership")!
            .GetMethod("RequirePortsIdle",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,null);
    }

    private static void CaptureDirectRows(int parentPid,ulong parentCreated,string sample)
    {
        var snapshot=DiagnosticCreateToolhelp32Snapshot(2,0);
        if(snapshot.IsInvalid){snapshot.Dispose();throw new InvalidOperationException("diagnostic process snapshot unavailable");}
        using(snapshot)
        {
            var row=new DiagnosticProcessEntry{Size=(uint)System.Runtime.InteropServices.Marshal.SizeOf<DiagnosticProcessEntry>()};
            if(!DiagnosticProcess32First(snapshot,ref row))throw new InvalidOperationException("diagnostic process snapshot unavailable");
            var count=0;
            do
            {
                if(row.ParentPid!=(uint)parentPid || row.Pid==(uint)parentPid)continue;
                if(++count>16)throw new InvalidOperationException("diagnostic direct candidate count exceeded");
                using var handle=DiagnosticOpenProcess(0x101000,false,row.Pid);
                if(handle.IsInvalid)
                {
                    var error=System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    Console.WriteLine($"OWNED_RUNTIME_DIRECT_ROW; sample={sample}; pid={row.Pid}; parent_pid={parentPid}; snapshot_name={SafeName(row.Name)}; actual_identity=UNVERIFIED; win32={error}");
                    continue;
                }
                var identity=ReadIdentity(handle,checked((int)row.Pid));
                var created=identity.Created;
                var relation=created is null?"UNVERIFIED":created.Value<parentCreated?"OLDER_THAN_ROOT":"SAME_OR_LATER";
                Console.WriteLine($"OWNED_RUNTIME_DIRECT_ROW; sample={sample}; pid={row.Pid}; parent_pid={parentPid}; snapshot_name={SafeName(row.Name)}; actual_name={identity.Name}; creation_filetime={created?.ToString(System.Globalization.CultureInfo.InvariantCulture)??"UNVERIFIED"}; active={identity.Active}; relation={relation}");
            }while(DiagnosticProcess32Next(snapshot,ref row));
            if(System.Runtime.InteropServices.Marshal.GetLastWin32Error()!=18)throw new InvalidOperationException("diagnostic process table incomplete");
            Console.WriteLine($"OWNED_RUNTIME_DIRECT_COUNT; sample={sample}; count={count}");
        }
    }

    private static (string Name,ulong? Created,bool Active) ReadIdentity(Microsoft.Win32.SafeHandles.SafeProcessHandle handle,int pid)
    {
        if(DiagnosticGetProcessId(handle)!=(uint)pid)return ("UNVERIFIED",null,false);
        ulong? creation=null;
        if(DiagnosticGetProcessTimes(handle,out var time,out _,out _,out _))
            creation=((ulong)(uint)time.dwHighDateTime<<32)|(uint)time.dwLowDateTime;
        var name="UNVERIFIED";var buffer=new char[32768];var length=buffer.Length;
        if(DiagnosticQueryFullProcessImageNameW(handle,0,buffer,ref length) && length>0 && length<=buffer.Length)
            name=SafeName(Path.GetFileName(new string(buffer,0,length)));
        var wait=DiagnosticWaitForSingleObject(handle,0);
        return (name,wait is 0u or 258u?creation:null,wait==258);
    }
    private static string SafeName(string? value)=>value is {Length:>0 and <=96}
        && value.All(static c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ')?value:"UNVERIFIED";

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential,CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    private struct DiagnosticProcessEntry
    {
        public uint Size,Usage,Pid;public UIntPtr DefaultHeapId;public uint ModuleId,Threads,ParentPid;
        public int Priority;public uint Flags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr,SizeConst=260)]public string Name;
    }

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="CreateToolhelp32Snapshot",ExactSpelling=true,SetLastError=true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle DiagnosticCreateToolhelp32Snapshot(uint flags,uint pid);
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="Process32FirstW",ExactSpelling=true,CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
    [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DiagnosticProcess32First(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot,ref DiagnosticProcessEntry row);
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="Process32NextW",ExactSpelling=true,CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
    [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DiagnosticProcess32Next(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot,ref DiagnosticProcessEntry row);
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="OpenProcess",ExactSpelling=true,SetLastError=true)]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle DiagnosticOpenProcess(uint access,[System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]bool inherit,uint pid);
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="GetProcessId",ExactSpelling=true,SetLastError=true)]
    private static extern uint DiagnosticGetProcessId(Microsoft.Win32.SafeHandles.SafeProcessHandle process);
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="GetProcessTimes",ExactSpelling=true,SetLastError=true)]
    [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DiagnosticGetProcessTimes(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        out System.Runtime.InteropServices.ComTypes.FILETIME creation,out System.Runtime.InteropServices.ComTypes.FILETIME exit,
        out System.Runtime.InteropServices.ComTypes.FILETIME kernel,out System.Runtime.InteropServices.ComTypes.FILETIME user);
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="QueryFullProcessImageNameW",ExactSpelling=true,CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
    [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DiagnosticQueryFullProcessImageNameW(Microsoft.Win32.SafeHandles.SafeProcessHandle process,uint flags,
        [System.Runtime.InteropServices.Out]char[] name,ref int length);
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="WaitForSingleObject",ExactSpelling=true,SetLastError=true)]
    private static extern uint DiagnosticWaitForSingleObject(Microsoft.Win32.SafeHandles.SafeProcessHandle process,uint timeout);

}
