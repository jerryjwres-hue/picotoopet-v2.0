using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

internal static class PreparedDirectorInstalledProfileGuiSmokeTests
{
    private const string ChildMode="--prepared-director-installed-profile-gui-child";
    private const string Waiting="PREPARED_DIRECTOR_INSTALLED_GUI_WAITING";
    private const string Granted="PREPARED_DIRECTOR_INSTALLED_GUI_G_RECEIVED";
    private static void RequireHosted()
    {
        SmokeAssert.True(OperatingSystem.IsWindows()&&Environment.GetEnvironmentVariable("CI")=="true"
            &&Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true"
            &&Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted"
            &&Environment.GetEnvironmentVariable("GITHUB_REPOSITORY")=="jerryjwres-hue/picotoopet-v2.0"
            &&Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME")=="workflow_dispatch","hosted disposable fixture only");
    }
    private static void CheckImage(string path,Subsystem expected)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var pe=new PEReader(file);
        var header=pe.PEHeaders.PEHeader;
        SmokeAssert.True(header is not null&&header.Subsystem==expected&&header.AddressOfEntryPoint>0&&pe.PEHeaders.CoffHeader.Machine==Machine.Amd64
            &&(pe.PEHeaders.CoffHeader.Characteristics&Characteristics.Dll)==0,"actual dedicated fixture PE subsystem");
    }
    private static MethodInfo Method(string name,BindingFlags flags)
        =>typeof(WindowsProcessJob).GetMethod(name,flags)??throw new InvalidOperationException("STRICT_JOB_FIXTURE_METHOD_ABSENT");
    internal static async Task RunAsync()
    {
        RequireHosted();SmokeAssert.True(PreparedDirectorOwnedRuntimeSmokeTests.IsHostedGuiFixture(),"actual GUI parent only");
        CheckImage(Environment.ProcessPath!,Subsystem.WindowsGui);
        var runner=Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")??throw new InvalidDataException("host temp absent"));
        var full=Path.GetFullPath(Environment.ProcessPath!);
        SmokeAssert.True(full==Environment.ProcessPath&&full.StartsWith(Path.TrimEndingDirectorySeparator(runner)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
            &&Path.GetFileName(full)=="PicotooPet.Desktop.Core.SmokeTests.exe"
            &&(File.GetAttributes(full)&(FileAttributes.Directory|FileAttributes.ReparsePoint))==0,"only exact hosted GUI parent apphost reused for harmless child");
        CheckImage(full,Subsystem.WindowsGui);
        using var pinned=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read);
        const BindingFlags instance=BindingFlags.NonPublic|BindingFlags.Instance,stat=BindingFlags.NonPublic|BindingFlags.Static;
        using var job=(WindowsProcessJob)(Method("TryCreateSingleProcess",stat).Invoke(null,null)??throw new InvalidDataException("strict job absent"));
        var accounting=Method("RequireSingleProcessAccounting",instance);
        var limits=Method("RequireSingleProcessLimits",instance);
        var noChildren=Method("RequireNoObservedChild",stat);
        var network=typeof(WindowsProcessJob).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeNetworkOwnership")!;
        var idle=network.GetMethod("RequirePortsIdle",stat)!;
        var owned=network.GetMethod("RequireOwned",stat)!;
        var phase=typeof(WindowsProcessJob).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePhase")!;
        var marker=typeof(WindowsProcessJob).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimePipe")!
            .GetMethod("ReadMarkerAsync",stat)!;
        idle.Invoke(null,null);
        var start=new ProcessStartInfo(full){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(full)!};
        start.ArgumentList.Add(ChildMode);
        using var child=Process.Start(start)??throw new InvalidOperationException("GUI fixture start failed");
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(20));var ct=budget.Token;
        try
        {
            _=child.SafeHandle;var creation=child.StartTime.ToUniversalTime().ToFileTimeUtc();
            SmokeAssert.Equal(full,child.MainModule!.FileName,"actual owned GUI process identity");
            SmokeAssert.True(job.Adopt(child),"actual strict adopt, no unexpected/foreign child");
            SmokeAssert.Equal(Waiting,await ((Task<string>)marker.Invoke(null,[child.StandardOutput,64,ct])!).ConfigureAwait(false),"exact actual WAIT with no permit");
            void RequireOne()
            {
                noChildren.Invoke(null,[child.Id]);idle.Invoke(null,null);owned.Invoke(null,[child.Id,Enum.Parse(phase,"BeforePermit")]);
                SmokeAssert.Equal((1u,1u,0u),((uint,uint,uint))accounting.Invoke(job,null)!,"strict actual job active1 total1 terminated0");
                SmokeAssert.Equal((0x2008u,1u),((uint,uint))limits.Invoke(job,null)!,"unchanged strict flags");
                SmokeAssert.Equal(creation,child.StartTime.ToUniversalTime().ToFileTimeUtc(),"retained actual creation identity");
            }
            RequireOne();
            await child.StandardInput.BaseStream.WriteAsync("G"u8.ToArray(),ct).ConfigureAwait(false);
            await child.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal(Granted,await ((Task<string>)marker.Invoke(null,[child.StandardOutput,64,ct])!).ConfigureAwait(false),"only exact G permits benign child");
            RequireOne();
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct).ConfigureAwait(false);
            SmokeAssert.Equal(0,child.ExitCode,"own actual GUI child clean exit");
            SmokeAssert.True(await job.WaitUntilEmptyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false),"bounded actual strict job empty");
            SmokeAssert.Equal(0u,(uint)Method("RequireActiveProcessCount",instance).Invoke(job,null)!,"no active child");
            SmokeAssert.Equal(1u,(uint)Method("RequireTotalProcessCount",instance).Invoke(job,null)!,"one total child");
            SmokeAssert.Equal(0u,(uint)Method("RequireTerminatedProcessCount",instance).Invoke(job,null)!,"no child-limit termination");
            SmokeAssert.Equal(string.Empty,await child.StandardError.ReadToEndAsync(ct).ConfigureAwait(false),"no unexpected child stderr");
            idle.Invoke(null,null);
        }
        finally
        {
            if(!child.HasExited)
            {
                job.Terminate();if(!child.WaitForExit(5000)){child.Kill(entireProcessTree:false);child.WaitForExit(5000);}
            }
        }
    }
    internal static int Child()
    {
        RequireHosted();CheckImage(Environment.ProcessPath!,Subsystem.WindowsGui);
        Console.WriteLine(Waiting);Console.Out.Flush();
        if(Console.In.Read()!='G')return 3;
        Console.WriteLine(Granted);Console.Out.Flush();
        return Console.In.Read()==-1?0:4;
    }
}
