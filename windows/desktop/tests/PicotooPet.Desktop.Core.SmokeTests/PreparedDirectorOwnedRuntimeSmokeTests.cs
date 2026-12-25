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
    private static MethodInfo? _create,_adopt,_active,_idle,_ownership,_endpoint,_readMarker;
    private static Type? _phase;

    internal static async Task RunAsync()
    {
        _create=typeof(WindowsProcessJob).GetMethod("TryCreateSingleProcess",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_create is not null,"PREPARED_DIRECTOR_OWNED_RUNTIME_RED: strict Windows job absent");
        _adopt=typeof(WindowsProcessJob).GetMethod("AdoptSingle",BindingFlags.NonPublic|BindingFlags.Instance);
        _active=typeof(WindowsProcessJob).GetMethod("RequireActiveProcessCount",BindingFlags.NonPublic|BindingFlags.Instance);
        var assembly=typeof(WindowsProcessJob).Assembly;
        var network=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeNetworkOwnership");
        _phase=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePhase");
        _idle=network?.GetMethod("RequirePortsIdle",BindingFlags.NonPublic|BindingFlags.Static);
        _ownership=network?.GetMethod("RequireOwned",BindingFlags.NonPublic|BindingFlags.Static);
        _endpoint=network?.GetMethod("RequireTcpEndpoint",BindingFlags.NonPublic|BindingFlags.Static);
        _readMarker=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePipe")
            ?.GetMethod("ReadMarkerAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_adopt is not null && _active is not null && _phase is not null && _idle is not null && _ownership is not null && _endpoint is not null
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
            SmokeAssert.True((bool)_adopt!.Invoke(job,[child])!,"real job assigned to known waiting child");
            SmokeAssert.Equal(1u,Active(job),"actual strict job has exactly one process before permit");
            Ownership(child.Id,"BeforePermit");
            Idle();
            await child.StandardInput.WriteLineAsync("permit").ConfigureAwait(false);
            await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal("FIXTURE_GRANDCHILD_BLOCKED",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),
                "real Job denied execution of harmless grandchild");
            SmokeAssert.Equal("FIXTURE_LISTENER_READY",await ReadMarker(child.StandardOutput,64,ct).ConfigureAwait(false),"actual owned loopback listener");
            SmokeAssert.Equal(1u,Active(job),"no additional active process");
            Ownership(child.Id,"Ready");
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
        try
        {
            using var grandchild=Process.Start(Start(GrandchildArg))??throw new InvalidOperationException("grandchild start failed without OS denial");
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                var data=new char[64];var length=await grandchild.StandardOutput.ReadAsync(data.AsMemory(),budget.Token).ConfigureAwait(false);
                await grandchild.WaitForExitAsync(budget.Token).ConfigureAwait(false);
                if(new string(data,0,length).Contains("FIXTURE_GRANDCHILD_EXECUTED",StringComparison.Ordinal) || grandchild.ExitCode==0)return 4;
            }
            finally{if(!grandchild.HasExited){grandchild.Kill(entireProcessTree:false);grandchild.WaitForExit(3000);}}
        }
        catch(Win32Exception error)when(error.NativeErrorCode is 5 or 1816){} // Windows Job active process limit can reject CreateProcess itself.
        Console.WriteLine("FIXTURE_GRANDCHILD_BLOCKED");Console.Out.Flush();
        using var listener=new TcpListener(IPAddress.Loopback,Port);listener.Start();
        UdpClient? udp=null;TcpListener? extra=null;
        try
        {
            Console.WriteLine("FIXTURE_LISTENER_READY");Console.Out.Flush();
            while(await Console.In.ReadLineAsync().ConfigureAwait(false) is string command)
            {
                switch(command)
                {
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
        finally{udp?.Dispose();extra?.Stop();}
    }

    internal static int Grandchild()
    {RequireHosted();Console.WriteLine("FIXTURE_GRANDCHILD_EXECUTED");return 0;}
}
