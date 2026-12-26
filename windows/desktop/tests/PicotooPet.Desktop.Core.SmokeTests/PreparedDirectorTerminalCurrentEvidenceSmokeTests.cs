using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Actual ordinary TEMP file handles and settled journal; only injected
// process/endpoint facts. No current OS process or network census.
internal static class PreparedDirectorTerminalCurrentEvidenceSmokeTests
{
    private static MethodInfo? _open,_current,_row,_tcp,_udp;
    private const int OwnPid=21000,OldPid=21001,OldChild=21002;
    private const long OwnCreation=134000000001000000L;
    private static string H(string value)=>ProductionSubmissionJournal.Hash("synthetic-terminal-current-"+value);
    private static string Hash(string path)=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Save(string path,JsonNode node)=>File.WriteAllBytes(path,CanonicalJson.Serialize(node));
    private static bool Denial(Exception e)=>e is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ObjectDisposedException;
    private static async Task Deny(Func<Task> action,string name)
    {
        try{await action().ConfigureAwait(false);}
        catch(TargetInvocationException e)when(e.InnerException is not null&&Denial(e.InnerException)){return;}
        catch(Exception e)when(Denial(e)){return;}
        throw new InvalidOperationException("TERMINAL_CURRENT_ACCEPTED_INVALID: "+name);
    }
    private static Task Sync(Action action){action();return Task.CompletedTask;}
    internal static async Task RunAsync()
    {
        var assembly=typeof(P0MediaWorkerHost).Assembly;
        var adapter=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorTerminalCurrentEvidence");
        _open=adapter?.GetMethod("OpenCoreAsync",BindingFlags.Static|BindingFlags.NonPublic);
        _current=adapter?.GetMethod("RequireCurrent",BindingFlags.Instance|BindingFlags.NonPublic);
        _row=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorHistoricalProcessCensus")?
            .GetMethod("IsTerminalProcessRowClear",BindingFlags.Static|BindingFlags.NonPublic);
        var net=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeNetworkOwnership");
        _tcp=net?.GetMethod("IsTerminalTcpIdle",BindingFlags.Static|BindingFlags.NonPublic);_udp=net?.GetMethod("IsTerminalUdpIdle",BindingFlags.Static|BindingFlags.NonPublic);
        SmokeAssert.True(_open is not null&&_current is not null&&_row is not null&&_tcp is not null&&_udp is not null,
            "PREPARED_DIRECTOR_TERMINAL_CURRENT_EVIDENCE_RED: verified current adapter/strict terminal census absent");
        try{CheckTables();await CheckHeldAsync().ConfigureAwait(false);await CheckInvalidAsync().ConfigureAwait(false);}
        finally{_open=null;_current=null;_row=null;_tcp=null;_udp=null;}
    }
    private static void CheckTables()
    {
        int[] ids=[OldPid,OldChild];var retained=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"synthetic-terminal-retained"));
        var own=Path.Combine(retained,"Picotoo Pet AI.exe");var outside=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"synthetic-unrelated","ordinary.exe"));
        bool Row(int pid,int ppid,string name,string? image,long? creation,bool ownVerified=false)
            =>(bool)_row!.Invoke(null,[ids,new[]{retained},OwnPid,OwnCreation,own,pid,ppid,name,image,creation,ownVerified])!;
        SmokeAssert.True(Row(OwnPid,0,"Picotoo Pet AI.exe",own,OwnCreation,true),"only exact held own image/identity");
        SmokeAssert.True(!Row(OwnPid,0,"Picotoo Pet AI.exe",own,OwnCreation+1,true)&&!Row(OwnPid,0,"Picotoo Pet AI.exe",outside,OwnCreation,true)
            &&!Row(OwnPid,0,"Picotoo Pet AI.exe",own,OwnCreation,false),"own identity/path/evidence exact");
        SmokeAssert.True(!Row(OldPid,0,"ordinary.exe",outside,OwnCreation+10)&&!Row(OldChild,0,"ordinary.exe",outside,OwnCreation+10),"no later-incarnation exception");
        SmokeAssert.True(!Row(21005,OldPid,"ordinary.exe",outside,OwnCreation+10)&&!Row(21005,OwnPid,"ordinary.exe",outside,OwnCreation+10),"historic PPID and unexpected own child held");
        SmokeAssert.True(!Row(21005,0,"pythonw.exe",null,null)&&!Row(21005,0,"ComfyUI-test.exe",outside,OwnCreation)
            &&!Row(21005,0,"PicotooLocalPet.exe",outside,OwnCreation),"relevant name/unknown image held");
        SmokeAssert.True(!Row(21005,0,"ordinary.exe",Path.Combine(retained,"renamed.exe"),OwnCreation)
            &&!Row(21005,0,"ordinary.exe",retained.ToUpperInvariant()+"\\renamed.exe",OwnCreation),"observed relevant path held");
        SmokeAssert.True(!Row(21005,0,"ordinary.exe",@"C:\SYNTH~1\a.exe",OwnCreation),"reported alias ambiguous");
        SmokeAssert.True(Row(21005,0,"ordinary.exe",outside,OwnCreation)&&Row(21005,0,"unrelated-os.exe",null,null),"only unrelated observation outside scope; no global absence claim");
        bool Tcp(uint owner,int local,int remote,uint state)=>(bool)_tcp!.Invoke(null,[ids,OwnPid,owner,local,remote,state])!;
        bool Udp(uint owner,int local)=>(bool)_udp!.Invoke(null,[ids,OwnPid,owner,local])!;
        foreach(var port in new[]{8188,8190})
        {
            SmokeAssert.True(!Tcp(999,port,1000,2)&&!Tcp(999,1000,port,5)&&!Udp(999,port),"both fixed endpoint directions; any address/family");
            SmokeAssert.True(Tcp(999,1000,port,11),"closed TIME_WAIT not active");
        }
        foreach(var pid in ids.Append(OwnPid))SmokeAssert.True(!Tcp((uint)pid,2345,443,5)&&!Udp((uint)pid,2345),"all historic and own active endpoints held");
        SmokeAssert.True(Tcp(999,2345,443,5)&&Udp(999,2345)&&!Tcp(999,2345,443,99),"unrelated active port allowed; invalid TCP state held");
    }
    private sealed class Fixture:IDisposable
    {
        internal readonly string Root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"synthetic-terminal-current-"+Guid.NewGuid().ToString("N")));
        internal readonly string App,Settings,JournalRoot,Hold,Armed,Run,Active,Rollback,CurrentPointer,PreviousPointer,Flux;
        internal readonly ProductionSubmissionJournal Journal;
        private readonly List<string> _expected=[];
        internal int OwnChecks,ProcessChecks,PortChecks;internal bool LateProcess;
        internal Fixture()
        {
            App=Path.Combine(Root,"DesktopApp");Settings=Path.Combine(Root,"Desktop","settings.json");JournalRoot=Path.Combine(Root,"MediaWorker","v1");
            Hold=Path.Combine(JournalRoot,"three-shot-acceptance.json");Armed=Hold+".armed";Flux=Path.Combine(JournalRoot,"flux-draft-in-progress.json");
            Run=Path.Combine(Root,"retained","candidate-run");
            Active=Path.Combine(App,"versions","synthetic-current");Rollback=Path.Combine(App,"versions","synthetic-rollback");
            CurrentPointer=Path.Combine(App,"current_version.json");PreviousPointer=Path.Combine(App,"previous_version.json");
            foreach(var path in new[]{App,Path.GetDirectoryName(Settings)!,JournalRoot,Active,Rollback,Run,Path.Combine(Run,"input"),Path.Combine(Run,"output"),Path.Combine(Run,"previews")})
                Directory.CreateDirectory(path);
            Journal=new(JournalRoot);
            // Independently serialize exact known settled fixture docs at the
            // canonical journal filename. The real journal reader validates
            // them below; no unrelated fixture atomic rename loop is needed.
            for(var i=0;i<28;i++)
            {
                var row=new ProductionSubmission("synthetic-job-"+i,"synthetic-task",H("plan-"+i),H("graph-"+i),"Settled",null);
                File.WriteAllBytes(Path.Combine(JournalRoot,ProductionSubmissionJournal.Hash(row.JobId+"\n"+row.TaskId)+".submission.json"),
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row));
            }
            _expected.AddRange(Directory.GetFiles(JournalRoot,"*.submission.json"));
            Write(Settings,"synthetic-settings");Write(Path.Combine(App,"maintenance-exit-policy.v1"),"PICOTOOPET_MAINTENANCE_EXIT_V1=ENABLED");
            Write(Hold,"{\"schema_version\":\"1.0\",\"mode\":\"hold\"}");Write(Armed,"armed");
            WritePointer(CurrentPointer,Active);WritePointer(PreviousPointer,Rollback);
            SmokeAssert.Equal(40,_expected.Count,"exact TEMP protected count");
        }
        private void Write(string path,string text)
        {Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,text);_expected.Add(path);}
        private void WritePointer(string path,string version)
        {
            var exe=Path.Combine(version,"Picotoo Pet AI.exe");var diag=Path.Combine(version,"tools","diagnostics","PicotooPet.Desktop.Diagnostics.exe");
            Write(exe,"synthetic-exe-"+version);Write(diag,"synthetic-diag-"+version);
            Write(Path.Combine(version,"media-native","PicotooPet.LocalEditorialMedia.v1.dll"),"synthetic-native-"+version);
            Save(path,new JsonObject{["version"]=Path.GetFileName(version),["product_version"]="2.3.0",["path"]=version,["executable"]=exe,
                ["activated_at"]="2026-01-01T00:00:00Z",["executable_sha256"]=Hash(exe),["diagnostic_sha256"]=Hash(diag),["shortcut_state"]=new JsonArray()});
            _expected.Add(path);
        }
        internal (string Path,long Bytes,string Sha)[] Expected()=>_expected.OrderBy(static s=>s,StringComparer.Ordinal)
            .Select(path=>(path,new FileInfo(path).Length,Hash(path))).ToArray();
        internal async Task<IDisposable> OpenAsync((string Path,long Bytes,string Sha)[] expected)
        {
            void Own()=>OwnChecks++;
            void Rows(int[] ids,string[] roots)
            {
                SmokeAssert.True(ids.SequenceEqual([OldPid,OldChild])&&roots.Contains(Run,StringComparer.Ordinal),"exact injected relevant process scope");
                ProcessChecks++;if(LateProcess&&ProcessChecks==2)throw new InvalidDataException("synthetic late process");
            }
            void Ports(int[] ids){SmokeAssert.True(ids.SequenceEqual([OldPid,OldChild]),"exact injected port scope");PortChecks++;}
            var t=(Task)_open!.Invoke(null,[App,Settings,Hold,JournalRoot,Journal,Run,Active,Rollback,Path.GetFileName(Active),Path.GetFileName(Rollback),
                expected,new[]{OldPid,OldChild},new[]{Run,App},(Action)Own,(Action<int[],string[]>)Rows,(Action<int[]>)Ports,CancellationToken.None])!;
            await t.ConfigureAwait(false);return (IDisposable)t.GetType().GetProperty("Result")!.GetValue(t)!;
        }
        internal static void Current(IDisposable adapter)=>_current!.Invoke(adapter,[CancellationToken.None]);
        public void Dispose()
        {
            var parent=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if(!string.Equals(Path.GetDirectoryName(Root),parent,StringComparison.OrdinalIgnoreCase)||!Path.GetFileName(Root).StartsWith("synthetic-terminal-current-",StringComparison.Ordinal))
                throw new InvalidOperationException("synthetic root mismatch");
            Directory.Delete(Root,recursive:true);
        }
    }
    private static async Task CheckHeldAsync()
    {
        using(var f=new Fixture())
        {
            var expected=f.Expected();
            using(var adapter=await f.OpenAsync(expected).ConfigureAwait(false))
            {
                await Deny(()=>Sync(()=>{using var _=new FileStream(f.Hold,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);}),"exclusive same HOLD stream").ConfigureAwait(false);
                await Deny(()=>Sync(()=>File.WriteAllText(f.Settings,"drift")),"protected file held against writes").ConfigureAwait(false);
                Fixture.Current(adapter);Fixture.Current(adapter);
                SmokeAssert.Equal(2,f.ProcessChecks,"two current process samples");SmokeAssert.Equal(2,f.PortChecks,"two current endpoint samples");
                SmokeAssert.True(f.OwnChecks>=2,"same own identity recheck");
                await Deny(()=>Sync(()=>Fixture.Current(adapter)),"no third sample").ConfigureAwait(false);
            }
            SmokeAssert.True(f.Expected().SequenceEqual(expected),"read-only protected bytes unchanged after release");
            using var reopened=new FileStream(f.Hold,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        }
        using(var f=new Fixture())
        {
            f.LateProcess=true;using var adapter=await f.OpenAsync(f.Expected()).ConfigureAwait(false);Fixture.Current(adapter);
            await Deny(()=>Sync(()=>Fixture.Current(adapter)),"late current process blocker").ConfigureAwait(false);
            f.LateProcess=false;await Deny(()=>Sync(()=>Fixture.Current(adapter)),"failed lease cannot be reused").ConfigureAwait(false);
        }
    }
    private static async Task CheckInvalidAsync()
    {
        using(var f=new Fixture())
        {
            var expected=f.Expected();File.WriteAllText(f.Settings,"synthetic wrong hash");await Deny(async()=>{using var _=await f.OpenAsync(expected).ConfigureAwait(false);},"protected hash mismatch").ConfigureAwait(false);
        }
        using(var f=new Fixture())
        {
            File.WriteAllText(f.Hold,"{\"schema_version\":\"1.0\",\"mode\":\"delegated_wan\"}");
            await Deny(async()=>{using var _=await f.OpenAsync(f.Expected()).ConfigureAwait(false);},"explicit HOLD not waived by rehashed bytes").ConfigureAwait(false);
        }
        using(var f=new Fixture())
        {
            var pointer=JsonNode.Parse(File.ReadAllBytes(f.CurrentPointer))!.AsObject();pointer["executable_sha256"]=H("wrong-exe");
            Save(f.CurrentPointer,pointer);await Deny(async()=>{using var _=await f.OpenAsync(f.Expected()).ConfigureAwait(false);},"rehash cannot waive pointer payload binding").ConfigureAwait(false);
        }
        foreach(var problem in new[]{"flux","media","extra-journal"})
        {
            using var f=new Fixture();using var adapter=await f.OpenAsync(f.Expected()).ConfigureAwait(false);Fixture.Current(adapter);
            var path=problem switch{"flux"=>f.Flux,"media"=>Path.Combine(f.Run,"previews","synthetic.txt"),_=>Path.Combine(f.JournalRoot,"unexpected.submission.json")};
            File.WriteAllText(path,"synthetic");await Deny(()=>Sync(()=>Fixture.Current(adapter)),"late "+problem).ConfigureAwait(false);
        }
    }
}
