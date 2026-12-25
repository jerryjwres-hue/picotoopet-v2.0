using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Pure invented monotonic time and temporary CreateNew evidence only. No candidate,
// renderer, provider, registry, marker, GPU lease, network, or real user root.
internal static class PreparedDirectorStartupProgressSmokeTests
{
    private static readonly string[] CheckpointNames=[
        "DeadlineStarted","StartIssued","ChildStarted","IdentityRecorded","JobAdopted","WaitingReceived",
        "PermitChecksStarted","PermitChecksCompleted","GFlushed","ListenerObserved","StopRequested",
        "CancellationObserved","ChildExitConfirmed","MonitorJoined","StdoutJoined","StderrJoined",
        "MarkerRetired","CleanupFinished"];
    private static readonly string[] OffsetKeys=[
        "deadline_started","start_issued","child_started","identity_recorded","job_adopted","waiting_received",
        "permit_checks_started","permit_checks_completed","g_flushed","listener_observed","stop_requested",
        "cancellation_observed","child_exit_confirmed","monitor_joined","stdout_joined","stderr_joined",
        "marker_retired","cleanup_finished"];
    private static readonly string[] ReportKeys=[
        "schema","candidate_only","diagnostic_only","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed",
        "incomplete","deadline_cancellation_requested","caller_cancellation_requested",
        "offsets_ms","guard_check","security_require_current"];
    private static readonly string[] CounterGroups=["guard_check","security_require_current"];
    private static readonly string[] PhaseKeys=["pre_g","post_g"];
    private static readonly string[] CounterKeys=["count","max_ms","total_ms"];
    private static Type? _type,_checkpoint,_measureKind;
    private static MethodInfo? _mark,_measure,_freeze,_write;

    internal static async Task RunAsync()
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        _type=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorStartupProgress");
        _checkpoint=_type?.GetNestedType("Checkpoint",BindingFlags.NonPublic);
        _measureKind=_type?.GetNestedType("MeasureKind",BindingFlags.NonPublic);
        _mark=_type?.GetMethod("Mark",BindingFlags.NonPublic|BindingFlags.Instance);
        _measure=_type?.GetMethod("Measure",BindingFlags.NonPublic|BindingFlags.Instance);
        _freeze=_type?.GetMethod("Freeze",BindingFlags.NonPublic|BindingFlags.Instance);
        _write=_type?.GetMethod("TryWriteFrozenAsync",BindingFlags.NonPublic|BindingFlags.Instance);
        SmokeAssert.True(_type is not null && _checkpoint is not null && _measureKind is not null &&
            _mark is not null && _measure is not null && _freeze is not null && _write is not null,
            "PREPARED_DIRECTOR_STARTUP_PROGRESS_RED: bounded parent timing absent");
        await CheckCompleteAndPrivateWriteAsync(desktop).ConfigureAwait(false);
        CheckPartialAndInvalid();
        CheckConcurrentCounters();
    }

    private static object New(Func<long> clock)=>Activator.CreateInstance(_type!,
        BindingFlags.NonPublic|BindingFlags.Instance,null,[clock],null)!;
    private static void Mark(object progress,string checkpoint)=>_mark!.Invoke(progress,[Enum.Parse(_checkpoint!,checkpoint)]);
    private static IDisposable? Measure(object progress,string kind)
        =>(IDisposable?)_measure!.Invoke(progress,[Enum.Parse(_measureKind!,kind)]);
    private static byte[] Freeze(object progress,bool monitorJoined=true,bool deadline=false,bool caller=false)
        =>(byte[])_freeze!.Invoke(progress,[monitorJoined,deadline,caller])!;
    private static Task<bool> TryWrite(object progress,string root,Func<string,byte[],CancellationToken,Task> writer)
        =>(Task<bool>)_write!.Invoke(progress,[root,writer])!;
    private static JsonObject Parse(byte[] raw)
    {
        SmokeAssert.True(raw.Length is >0 and <=8192,"bounded startup progress bytes");
        var r=JsonNode.Parse(raw)!.AsObject();Exact(r,ReportKeys);
        SmokeAssert.True(r["schema"]!.GetValue<string>()=="picotoopet.prepared-director-startup-progress/1" &&
            r["candidate_only"]!.GetValue<bool>() && r["diagnostic_only"]!.GetValue<bool>() &&
            !r["runtime_readiness_verified"]!.GetValue<bool>() && !r["enrollment_allowed"]!.GetValue<bool>() &&
            !r["render_or_post_allowed"]!.GetValue<bool>(),
            "startup progress never asserts readiness or authority");
        Exact(r["offsets_ms"]!.AsObject(),OffsetKeys);
        foreach(var kind in CounterGroups)
        {
            var group=r[kind]!.AsObject();Exact(group,PhaseKeys);
            foreach(var phase in PhaseKeys)Exact(group[phase]!.AsObject(),CounterKeys);
        }
        return r;
    }
    private static void Exact(JsonObject node,string[] keys)
        =>SmokeAssert.True(node.Count==keys.Length && node.Select(static p=>p.Key).ToHashSet(StringComparer.Ordinal).SetEquals(keys),
            "closed startup progress fields");
    private static void Counter(JsonObject r,string kind,string phase,long count,long? maximum,long total)
    {
        var c=r[kind]![phase]!.AsObject();
        SmokeAssert.True(c["count"]!.GetValue<long>()==count && c["max_ms"]?.GetValue<long>()==maximum &&
            c["total_ms"]!.GetValue<long>()==total,"actual measurement count/max/cumulative elapsed");
    }
    private static async Task CheckCompleteAndPrivateWriteAsync(Assembly desktop)
    {
        long elapsed=0;var p=New(()=>elapsed);
        Mark(p,CheckpointNames[0]);
        elapsed=10;Mark(p,CheckpointNames[1]);
        elapsed=12;Mark(p,CheckpointNames[2]);
        elapsed=13;Mark(p,CheckpointNames[3]);
        elapsed=15;Mark(p,CheckpointNames[4]);
        elapsed=16;Mark(p,CheckpointNames[5]);
        elapsed=17;Mark(p,CheckpointNames[6]);
        using(var guard=Measure(p,"GuardCheck")){elapsed=20;}
        using(var security=Measure(p,"SecurityRequireCurrent")){elapsed=24;}
        // A sample crossing the actual G flush belongs to its start phase once.
        using var crossing=Measure(p,"GuardCheck")!;
        elapsed=25;Mark(p,CheckpointNames[7]);
        elapsed=27;Mark(p,CheckpointNames[8]);
        elapsed=31;crossing.Dispose();crossing.Dispose();
        using(var guard=Measure(p,"GuardCheck")){elapsed=38;}
        using(var security=Measure(p,"SecurityRequireCurrent")){elapsed=43;}
        elapsed=50;Mark(p,CheckpointNames[9]);
        for(int i=10;i<CheckpointNames.Length;i++){elapsed+=5;if(CheckpointNames[i]!="CancellationObserved")Mark(p,CheckpointNames[i]);}
        var raw=Freeze(p);var report=Parse(raw);var offsets=report["offsets_ms"]!.AsObject();
        SmokeAssert.True(!report["incomplete"]!.GetValue<bool>() &&
            !report["deadline_cancellation_requested"]!.GetValue<bool>() &&
            !report["caller_cancellation_requested"]!.GetValue<bool>(),"complete invented lifecycle");
        SmokeAssert.True(offsets["deadline_started"]!.GetValue<long>()==0 &&
            offsets["waiting_received"]!.GetValue<long>()==16 &&
            offsets["g_flushed"]!.GetValue<long>()==27 &&
            offsets["listener_observed"]!.GetValue<long>()==50 && offsets["cancellation_observed"] is null &&
            offsets["marker_retired"]!.GetValue<long>()==85 &&
            offsets["cleanup_finished"]!.GetValue<long>()==90,"monotonic actual phase offsets");
        Counter(report,"guard_check","pre_g",2,7,10);
        Counter(report,"guard_check","post_g",1,7,7);
        Counter(report,"security_require_current","pre_g",1,4,4);
        Counter(report,"security_require_current","post_g",1,5,5);

        elapsed=100;Mark(p,"CleanupFinished");using(var after=Measure(p,"GuardCheck")){elapsed=101;}
        SmokeAssert.True(raw.SequenceEqual(Freeze(p,false,true,true)),"freeze immutable after cleanup even on late marks");
        var mutable=Freeze(p);mutable[0]^=1;
        SmokeAssert.True(raw.SequenceEqual(Freeze(p)),"frozen report copied, not mutable");

        var root=Path.Combine(Path.GetFullPath(Path.GetTempPath()),"PicotooPet-R9-startup-progress-synthetic-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);var leaf=Path.Combine(root,"candidate-startup-progress-private.json");
        try
        {
            var writer=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorOwnedRuntime")!
                .GetMethod("WritePrivateAsync",BindingFlags.NonPublic|BindingFlags.Static)!
                .CreateDelegate<Func<string,byte[],CancellationToken,Task>>();
            SmokeAssert.True(await TryWrite(p,root,writer).ConfigureAwait(false),"actual fresh private sidecar CreateNew");
            var written=await File.ReadAllBytesAsync(leaf).ConfigureAwait(false);
            SmokeAssert.True(File.Exists(leaf)&&raw.SequenceEqual(written),
                "actual sidecar exact frozen bytes and fixed leaf");
            SmokeAssert.True(!await TryWrite(p,root,writer).ConfigureAwait(false),"existing sidecar never overwritten");
            var retained=await File.ReadAllBytesAsync(leaf).ConfigureAwait(false);
            SmokeAssert.True(raw.SequenceEqual(retained),"existing bytes unchanged");
            Func<string,byte[],CancellationToken,Task> failed=static (_,_,_)=>Task.FromException(new IOException("invented write failure"));
            SmokeAssert.True(!await TryWrite(p,root,failed).ConfigureAwait(false)&&raw.SequenceEqual(Freeze(p)),
                "sidecar failure does not mutate frozen safety-independent facts");
            SmokeAssert.True(Directory.EnumerateFileSystemEntries(root).Count()==1,"only exact private evidence leaf");
        }
        finally
        {
            if(File.Exists(leaf))File.Delete(leaf);
            Directory.Delete(root);
        }
    }

    private static void CheckPartialAndInvalid()
    {
        long elapsed=0;var p=New(()=>elapsed);
        Mark(p,"DeadlineStarted");elapsed=1;Mark(p,"StartIssued");elapsed=2;Mark(p,"ChildStarted");
        elapsed=3;Mark(p,"IdentityRecorded");elapsed=4;Mark(p,"JobAdopted");elapsed=5;Mark(p,"WaitingReceived");
        elapsed=6;Mark(p,"PermitChecksStarted");elapsed=17;Mark(p,"PermitChecksCompleted");
        elapsed=20;Mark(p,"GFlushed");elapsed=240000;Mark(p,"StopRequested");
        elapsed=240001;Mark(p,"CancellationObserved");elapsed=240006;Mark(p,"ChildExitConfirmed");
        elapsed=240007;Mark(p,"MonitorJoined");elapsed=240008;Mark(p,"StdoutJoined");elapsed=240009;Mark(p,"StderrJoined");
        elapsed=240010;Mark(p,"MarkerRetired");elapsed=240011;Mark(p,"CleanupFinished");
        var partial=Parse(Freeze(p,true,true));var o=partial["offsets_ms"]!.AsObject();
        SmokeAssert.True(partial["incomplete"]!.GetValue<bool>() && partial["deadline_cancellation_requested"]!.GetValue<bool>() &&
            o["listener_observed"] is null && o["marker_retired"]!.GetValue<long>()==240010,
            "clean timeout never invents listener; actual retirement may coexist with partial startup");
        Counter(partial,"security_require_current","post_g",0,null,0);

        // Duplicate and backwards checkpoints preserve the first actual value and never throw.
        elapsed=0;p=New(()=>elapsed);Mark(p,"DeadlineStarted");elapsed=8;Mark(p,"StartIssued");
        elapsed=9;Mark(p,"StartIssued");elapsed=10;Mark(p,"DeadlineStarted");elapsed=4;Mark(p,"ChildStarted");
        elapsed=long.MaxValue;Mark(p,"IdentityRecorded");
        var invalid=Parse(Freeze(p,false,false,true));var io=invalid["offsets_ms"]!.AsObject();
        SmokeAssert.True(invalid["incomplete"]!.GetValue<bool>()&&invalid["caller_cancellation_requested"]!.GetValue<bool>()&&
            io["deadline_started"]!.GetValue<long>()==0&&io["start_issued"]!.GetValue<long>()==8&&
            io["child_started"] is null&&io["identity_recorded"] is null&&io["monitor_joined"] is null,
            "duplicate, out-of-order, backwards and overflow telemetry cannot fabricate milestones");

        elapsed=0;p=New(()=>elapsed);Mark(p,"DeadlineStarted");elapsed=1;Mark(p,"ListenerObserved");
        var skipped=Parse(Freeze(p,false));
        SmokeAssert.True(skipped["incomplete"]!.GetValue<bool>()&&skipped["offsets_ms"]!["listener_observed"] is null,
            "a listener checkpoint without preceding actual permit chain is never invented");
        elapsed=0;p=New(()=>elapsed);Mark(p,"DeadlineStarted");using var unfinished=Measure(p,"GuardCheck")!;
        elapsed=long.MaxValue;var invalidMeasure=Measure(p,"SecurityRequireCurrent");invalidMeasure?.Dispose();
        elapsed=1;var capped=Parse(Freeze(p,false));unfinished.Dispose();
        SmokeAssert.True(capped["incomplete"]!.GetValue<bool>(),"unfinished or overflow measurement explicit incomplete");
        Counter(capped,"guard_check","pre_g",0,null,0);
        Counter(capped,"security_require_current","pre_g",0,null,0);
        p=New(static ()=>throw new InvalidOperationException("invented clock failure"));
        Mark(p,"DeadlineStarted");using(var ignored=Measure(p,"GuardCheck")){}
        SmokeAssert.True(Parse(Freeze(p,false))["incomplete"]!.GetValue<bool>(),"clock failure isolated from safety");
    }

    private static void CheckConcurrentCounters()
    {
        var p=New(static ()=>0L);Mark(p,"DeadlineStarted");
        Parallel.For(0,128,_=>{using var sample=Measure(p,"GuardCheck");});
        var r=Parse(Freeze(p,false));Counter(r,"guard_check","pre_g",128,0,0);
    }
}
