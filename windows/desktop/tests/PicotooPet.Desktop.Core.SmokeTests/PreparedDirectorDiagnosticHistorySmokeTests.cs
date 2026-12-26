using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Actual temporary held archive/evidence paths; only invented process, registry,
// timing and trust observations. No runtime, real marker, or provider loaded.
internal static class PreparedDirectorDiagnosticHistorySmokeTests
{
    private const string Schema="picotoopet.prepared-director-reviewed-host-security-clean-stop-diagnostic-history/2";
    private const string Mode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-diagnostics";
    private const string HistoricalSuccessorMode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-successor";
    private const string AnchorMode="reviewed_v1";
    private const string SuccessorMode="successor_v1";
    private const string HistoryMode="diagnostic_history_v2";
    private static readonly string[] AnchorFields=["reconciled_outer_receipt_sha256","reconciled_diagnostic_sha256","recovery_receipt_sha256",
        "archived_marker_sha256","archive_intent_sha256"];
    private static readonly string[] Denials=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] LinkDigests=["pin_sha256","outer_receipt_sha256","parent_receipt_sha256","diagnostic_sha256",
        "progress_sha256","progress_verification_sha256"];
    private static MethodInfo? _open,_classify,_installedOpen;
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Pin(string label)=>ProductionSubmissionJournal.Hash("invented-diagnostic-history-"+label);
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static JsonObject Copy(JsonObject value)=>value.DeepClone().AsObject();
    private static string Text(JsonObject value,string field)=>value[field]!.GetValue<string>();
    private static bool Denial(Exception error)=>error is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or JsonException;
    private static async Task Deny(Func<Task> action,string reason)
    {
        try{await action().ConfigureAwait(false);}
        catch(TargetInvocationException error)when(error.InnerException is not null&&Denial(error.InnerException)){return;}
        catch(Exception error)when(Denial(error)){return;}
        throw new InvalidOperationException("DIAGNOSTIC_HISTORY_ACCEPTED_INVALID: "+reason);
    }

    internal static void Run()
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        var lease=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease");
        _open=lease?.GetMethod("OpenDiagnosticHistoryCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        _classify=desktop.GetType("PicotooPet.Desktop.Program")?.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_open is not null&&_classify is not null,"PREPARED_DIRECTOR_DIAGNOSTIC_HISTORY_RED: bounded diagnostic history lease absent");
        PreparedDirectorCleanStopSuccessorSmokeTests.Run(forDiagnosticHistory:true);
    }


    internal static void RunInstalledTransition()
    {
        var lease=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease");
        _installedOpen=lease?.GetMethod("OpenInstalledTransitionCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_installedOpen is not null,"PREPARED_DIRECTOR_INSTALLED_PROFILE_RED: completed historical transition absent");
        try{Run();}finally{_installedOpen=null;}
    }
    private static JsonObject Progress()
    {
        static JsonObject Counter()=>new(){["count"]=2,["max_ms"]=2,["total_ms"]=3};
        static JsonObject Group()=>new(){["pre_g"]=Counter(),["post_g"]=Counter()};
        return new JsonObject{["schema"]="picotoopet.prepared-director-startup-progress/1",["candidate_only"]=true,["diagnostic_only"]=true,
            ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
            ["incomplete"]=true,["deadline_cancellation_requested"]=true,["caller_cancellation_requested"]=false,
            ["offsets_ms"]=new JsonObject{["deadline_started"]=0,["start_issued"]=100,["child_started"]=150,["identity_recorded"]=160,
                ["job_adopted"]=180,["waiting_received"]=200,["permit_checks_started"]=220,["permit_checks_completed"]=16000,
                ["g_flushed"]=16001,["listener_observed"]=null,["stop_requested"]=240001,["cancellation_observed"]=240001,
                ["child_exit_confirmed"]=240002,["monitor_joined"]=240002,["stdout_joined"]=240003,["stderr_joined"]=240003,
                ["marker_retired"]=240004,["cleanup_finished"]=240004},
            ["guard_check"]=Group(),["security_require_current"]=Group()};
    }
    private static JsonObject TimingVerification(JsonObject pin,JsonObject outer,JsonObject progress)=>new(){
        ["schema"]="picotoopet.prepared-director-outer-startup-progress-verification/1",["state"]="VERIFIED_DIAGNOSTIC_ONLY",
        ["source"]=Text(outer,"source"),["github_run_id"]=Text(outer,"github_run_id"),["build_sha256"]=Text(outer,"build_sha256"),
        ["manifest_sha256"]=Text(outer,"manifest_sha256"),["reviewed_host_security_pin_sha256"]=Hash(Raw(pin)),
        ["outer_receipt_sha256"]=Hash(Raw(outer)),["progress_sha256"]=Hash(Raw(progress)),["progress_bytes"]=Raw(progress).Length,
        ["candidate_only"]=true,["diagnostic_only"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
        ["measurement_note"]="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION",["facts"]=Copy(progress)};
    private sealed record Link(JsonObject Pin,JsonObject Outer,JsonObject Parent,JsonObject Diagnostic,JsonObject? Progress,JsonObject? Timing,string Kind,string Root)
    {
        internal JsonObject Row()=>new(){["kind"]=Kind,["source"]=Text(Outer,"source"),["github_run_id"]=Text(Outer,"github_run_id"),
            ["build_sha256"]=Text(Outer,"build_sha256"),["runtime_run_id"]=Text(Outer,"runtime_run_id"),["run_root"]=Root,
            ["pin_sha256"]=Hash(Raw(Pin)),["outer_receipt_sha256"]=Hash(Raw(Outer)),["parent_receipt_sha256"]=Hash(Raw(Parent)),
            ["diagnostic_sha256"]=Hash(Raw(Diagnostic)),["progress_sha256"]=Progress is null?null:Hash(Raw(Progress)),
            ["progress_verification_sha256"]=Timing is null?null:Hash(Raw(Timing))};
    }
    internal static async Task CheckAsync(string root,string journalRoot,ProductionSubmissionJournal journal,string proofRoot,string snapshot,
        string priorSuccessorRoot,JsonObject priorSuccessorPin,JsonObject priorReviewedPin,JsonObject priorReviewedOuter,
        JsonObject priorReviewedParent,JsonObject priorReviewedDiagnostic,Func<string,SafeFileHandle,JsonObject> verify,
        Func<string,JsonObject> registry,Func<SafeFileHandle,string> heldName,Action<int,int> absences,Action<int,int> ports,string archivePath,string intentPath)
    {
        var evidence=Path.Combine(root,"diagnostic-proof");Directory.CreateDirectory(evidence);
        var originalArchive=File.ReadAllBytes(archivePath);var originalIntent=File.ReadAllBytes(intentPath);
        var manifest=Text(priorSuccessorPin,"manifest_sha256");var anchor=new JsonObject();
        foreach(var field in AnchorFields)anchor[field]=Text(priorSuccessorPin,field);
        var first=new Link(priorReviewedPin,priorReviewedOuter,priorReviewedParent,priorReviewedDiagnostic,null,null,AnchorMode,Text(priorReviewedPin,"fresh_run_root"));
        var priorOuter=Copy(priorReviewedOuter);priorOuter["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_CLEAN_STOP_SUCCESSOR";
        priorOuter["source"]=new string('d',40);priorOuter["github_run_id"]="1234570";priorOuter["build_sha256"]=Text(priorSuccessorPin,"build_sha256");
        priorOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(priorSuccessorPin));priorOuter["runtime_run_id"]="30000000-0000-4000-8000-000000000203";
        priorOuter["own_parent_pid"]=15001;priorOuter["own_child_pid"]=15002;priorOuter["child_creation_filetime"]=134000000000090000L;
        var priorParent=new JsonObject{["pid"]=15001,["creation_filetime"]=134000000000080000L,["mode"]=HistoricalSuccessorMode,
            ["exe_sha256"]=Text(priorSuccessorPin,"build_sha256")};
        var priorDiag=Copy(priorReviewedDiagnostic);priorOuter["diagnostic_sha256"]=Hash(Raw(priorDiag));
        var progress=Progress();var previous=new Link(priorSuccessorPin,priorOuter,priorParent,priorDiag,progress,
            TimingVerification(priorSuccessorPin,priorOuter,progress),SuccessorMode,priorSuccessorRoot);
        var nextRoot=Path.Combine(root,"diagnostic-future");var newBuild=Pin("new-actual-exe");
        var pinPath=Path.Combine(evidence,"reviewed-host-security-clean-stop-diagnostic-history-pin.json");
        JsonObject NewPin(string newRoot,string build,Link[] links,string source,string workflow)=>new(){
            ["schema"]=Schema,["candidate_only"]=true,["diagnostic_only"]=true,["runtime_readiness_verified"]=false,
            ["enrollment_allowed"]=false,["render_or_post_allowed"]=false,["manifest_sha256"]=manifest,["build_sha256"]=build,
            ["source"]=source,["github_run_id"]=workflow,["snapshot_root"]=snapshot,["fresh_run_root"]=newRoot,
            ["anchor"]=Copy(anchor),["module"]=priorSuccessorPin["module"]!.DeepClone(),
            ["history"]=new JsonArray(links.Select(static l=>(JsonNode?)l.Row()).ToArray())};
        var valid=NewPin(nextRoot,newBuild,[first,previous],new string('e',40),"1234571");
        string[] anchors=["prior-reviewed-host-security-pin.json","clean-stop-outer-receipt.json","clean-stop-parent-receipt.json","clean-stop-diagnostic.json",
            "recovery-receipt.json","reconciled-outer-receipt.json","reconciled-diagnostic.json"];
        foreach(var leaf in anchors)File.Copy(Path.Combine(proofRoot,leaf),Path.Combine(evidence,leaf));
        void Write(int index,Link link)
        {
            string Leaf(string name)=>Path.Combine(evidence,FormattableString.Invariant($"history-{index:D2}-{name}.json"));
            File.WriteAllBytes(Leaf("pin"),Raw(link.Pin));File.WriteAllBytes(Leaf("outer-receipt"),Raw(link.Outer));
            File.WriteAllBytes(Leaf("parent-receipt"),Raw(link.Parent));File.WriteAllBytes(Leaf("diagnostic"),Raw(link.Diagnostic));
            File.WriteAllBytes(Leaf("startup-progress"),Raw(link.Progress!));File.WriteAllBytes(Leaf("startup-progress-verification"),Raw(link.Timing!));
        }
        var currentPairs=new HashSet<(int,int)>();var portPairs=new HashSet<(int,int)>();var activePid=0;var blockedPid=0;
        var trustCalls=0;Func<string,SafeFileHandle,JsonObject> measure=(path,handle)=>{trustCalls++;return verify(path,handle);};
        Action<int,int> processCheck=(p,c)=>{currentPairs.Add((p,c));absences(p,c);if(p==activePid||c==activePid)throw new InvalidDataException("invented latest process");};
        Action<int,int> portCheck=(p,c)=>{portPairs.Add((p,c));ports(p,c);if(p==blockedPid||c==blockedPid)throw new InvalidDataException("invented latest port");};
        async Task Open(JsonObject newPin,Link link,string? actualBuild=null,string? currentRoot=null,Link? later=null,Link? fourth=null,Action<IDisposable,ProductionSubmissionJournal.GpuLease>? after=null)
        {
            File.WriteAllBytes(pinPath,Raw(newPin));Write(1,link);if(later is not null)Write(2,later);if(fourth is not null)Write(3,fourth);
            using var gpu=journal.AcquireGpu();
            var task=(Task)_open!.Invoke(null,[pinPath,Hash(Raw(newPin)),manifest,actualBuild??newBuild,snapshot,currentRoot??nextRoot,
                journalRoot,journal,gpu,measure,registry,heldName,processCheck,portCheck,CancellationToken.None])!;
            await task.ConfigureAwait(false);
            using var lease=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;after?.Invoke(lease,gpu);
        }
        async Task Bad(JsonObject p,string why)=>await Deny(()=>Open(p,previous),why).ConfigureAwait(false);
        async Task BadLink(Link link,string why)=>await Deny(()=>Open(NewPin(nextRoot,newBuild,[first,link],new string('e',40),"1234571"),link),why).ConfigureAwait(false);
        var manifestPath=Path.Combine(root,"manifest.json");
        string[] args=[Mode,manifestPath,manifest,snapshot,nextRoot,pinPath,Hash(Raw(valid))];
        string Classify(string[] v)=>_classify!.Invoke(null,[v])!.ToString()!;
        SmokeAssert.Equal("PreparedRuntimeCandidateCleanStopDiagnostics",Classify(args),"diagnostic-only exact route");
        SmokeAssert.Equal("Invalid",Classify(args[..^1]),"diagnostic history pin requires digest");
        SmokeAssert.Equal("Invalid",Classify([Mode.ToUpperInvariant(),..args[1..]]),"canonical exact flag");
        SmokeAssert.Equal("Invalid",Classify([..args,"--production"]),"no mixed mode");
        SmokeAssert.Equal("PreparedRuntimeCandidateCleanStopSuccessor",Classify([HistoricalSuccessorMode,..args[1..]]),"prior explicit route unchanged");
        await Open(valid,previous).ConfigureAwait(false);
        SmokeAssert.True(currentPairs.Contains((15001,15002))&&portPairs.Contains((15001,15002))&&currentPairs.Count>=4&&portPairs.Count>=4,
            "actual latest plus all earlier retained identity pairs checked");
        SmokeAssert.True(!Directory.Exists(nextRoot),"no proof creates new runtime root");
        var extra=Path.Combine(evidence,"history-02-outer-receipt.json");File.WriteAllText(extra,"invented unlisted historical witness");
        try
        {
            await Bad(valid,"otherwise valid bounded pin cannot omit an extra historical proof leaf").ConfigureAwait(false);
            SmokeAssert.Equal("invented unlisted historical witness",File.ReadAllText(extra),"unlisted history bytes never edited");
        }
        finally{File.Delete(extra);}
        foreach(var field in Denials){var p=Copy(valid);p[field]=true;await Bad(p,"authority "+field).ConfigureAwait(false);}
        var malformed=Copy(valid);malformed["diagnostic_only"]=false;await Bad(malformed,"explicit diagnostic-only").ConfigureAwait(false);
        malformed=Copy(valid);malformed["history"]=new JsonArray(first.Row());await Bad(malformed,"cannot skip latest clean stop").ConfigureAwait(false);
        malformed=Copy(valid);malformed["history"]=new JsonArray(first.Row(),previous.Row(),previous.Row(),previous.Row(),previous.Row());await Bad(malformed,"bounded cap then HOLD").ConfigureAwait(false);
        malformed=Copy(valid);malformed["history"]=new JsonArray(previous.Row(),first.Row());await Bad(malformed,"ordered distinct historical links").ConfigureAwait(false);
        foreach(var field in LinkDigests){var p=Copy(valid);p["history"]![1]![field]=Pin("changed-"+field);await Bad(p,"latest binding "+field).ConfigureAwait(false);}
        foreach(var field in AnchorFields){var p=Copy(valid);p["anchor"]![field]=Pin("other-"+field);await Bad(p,"original archive anchor "+field).ConfigureAwait(false);}
        malformed=Copy(valid);malformed["build_sha256"]=Text(priorSuccessorPin,"build_sha256");
        await Deny(()=>Open(malformed,previous,actualBuild:Text(priorSuccessorPin,"build_sha256")),"new measured build must be distinct").ConfigureAwait(false);
        var changedOuter=Copy(previous.Outer);changedOuter["exit_code"]=null;await BadLink(previous with{Outer=changedOuter,Timing=TimingVerification(previous.Pin,changedOuter,previous.Progress!)},"latest actual exit must be3").ConfigureAwait(false);
        changedOuter=Copy(previous.Outer);changedOuter["runtime_uncertainty_marker_absent"]=false;await BadLink(previous with{Outer=changedOuter,Timing=TimingVerification(previous.Pin,changedOuter,previous.Progress!)},"latest marker not absent").ConfigureAwait(false);
        changedOuter=Copy(previous.Outer);changedOuter["listener_samples"]=1;await BadLink(previous with{Outer=changedOuter,Timing=TimingVerification(previous.Pin,changedOuter,previous.Progress!)},"latest observed listener contradiction").ConfigureAwait(false);
        var changedDiag=Copy(previous.Diagnostic);changedDiag["guard_failed"]=true;changedOuter=Copy(previous.Outer);
        changedOuter["diagnostic_sha256"]=Hash(Raw(changedDiag));changedOuter["diagnostic_summary"]!["guard_failed"]=true;
        await BadLink(previous with{Outer=changedOuter,Diagnostic=changedDiag,Timing=TimingVerification(previous.Pin,changedOuter,previous.Progress!)},"latest guard failure cannot become clean stop").ConfigureAwait(false);
        var changedParent=Copy(previous.Parent);changedParent["mode"]="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security";
        await BadLink(previous with{Parent=changedParent},"latest exact successor parent mode").ConfigureAwait(false);
        var changedProgress=Copy(previous.Progress!);changedProgress["caller_cancellation_requested"]=true;
        await BadLink(previous with{Progress=changedProgress,Timing=TimingVerification(previous.Pin,previous.Outer,changedProgress)},"caller stop not exact deadline").ConfigureAwait(false);
        changedProgress=Copy(previous.Progress!);changedProgress["offsets_ms"]!["g_flushed"]=null;
        await BadLink(previous with{Progress=changedProgress,Timing=TimingVerification(previous.Pin,previous.Outer,changedProgress)},"latest permit not actually flushed").ConfigureAwait(false);
        changedProgress=Copy(previous.Progress!);changedProgress["offsets_ms"]!["marker_retired"]=null;
        await BadLink(previous with{Progress=changedProgress,Timing=TimingVerification(previous.Pin,previous.Outer,changedProgress)},"marker retirement evidence absent").ConfigureAwait(false);
        var changedTiming=Copy(previous.Timing!);changedTiming["build_sha256"]=newBuild;
        await BadLink(previous with{Timing=changedTiming},"timing independently bound exact previous outer/build").ConfigureAwait(false);
        // Rehashed previous /1 pin still must independently bind the actual
        // first reviewed clean-stop anchor, not a newly chosen predecessor.
        var alteredPrior=Copy(previous.Pin);alteredPrior["prior_clean_stop_outer_receipt_sha256"]=Pin("wrong-predecessor");
        changedOuter=Copy(previous.Outer);changedOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(alteredPrior));
        await BadLink(previous with{Pin=alteredPrior,Outer=changedOuter,Timing=TimingVerification(alteredPrior,changedOuter,previous.Progress!)},
            "self-consistent historical /1 pin cannot change actual anchor").ConfigureAwait(false);
        var modulePath=Text(priorSuccessorPin["module"]!.AsObject(),"canonical_path");
        var alternateDir=Path.Combine(root,"diagnostic-alternate-module");Directory.CreateDirectory(alternateDir);
        var alternate=Path.Combine(alternateDir,Path.GetFileName(modulePath));File.Copy(modulePath,alternate);
        malformed=Copy(valid);malformed["module"]!["canonical_path"]=alternate;
        var beforeTrust=trustCalls;
        await Bad(malformed,"same-byte alternate new module path cannot change reviewed identity").ConfigureAwait(false);
        SmokeAssert.Equal(beforeTrust,trustCalls,"alternate module denied before current trust");
        alteredPrior=Copy(previous.Pin);alteredPrior["module"]!["canonical_path"]=alternate;
        changedOuter=Copy(previous.Outer);changedOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(alteredPrior));
        var alteredLink=previous with{Pin=alteredPrior,Outer=changedOuter,Timing=TimingVerification(alteredPrior,changedOuter,previous.Progress!)};
        var alteredCurrent=NewPin(nextRoot,newBuild,[first,alteredLink],new string('e',40),"1234571");
        alteredCurrent["module"]!["canonical_path"]=alternate;
        await Deny(()=>Open(alteredCurrent,alteredLink),"both new and historical pins rehashed but archived observed module unchanged").ConfigureAwait(false);
        SmokeAssert.Equal(beforeTrust,trustCalls,"historical alternate module denied before current trust");
        activePid=15002;try{await Bad(valid,"actual current latest prior process denial").ConfigureAwait(false);}finally{activePid=0;}
        blockedPid=15001;try{await Bad(valid,"actual current latest prior port denial").ConfigureAwait(false);}finally{blockedPid=0;}

        var currentCheck=_open!.DeclaringType!.GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
        await Open(valid,previous,after:(lease,gpu)=>{
            activePid=15002;
            try{Deny(()=>{currentCheck.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late latest identity before own start").GetAwaiter().GetResult();}
            finally{activePid=0;}
        }).ConfigureAwait(false);
        await Open(valid,previous,after:(lease,gpu)=>{
            File.WriteAllText(extra,"late invented history witness");
            try{
                Deny(()=>{currentCheck.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late unlisted proof leaf before start").GetAwaiter().GetResult();
                SmokeAssert.Equal("late invented history witness",File.ReadAllText(extra),"late extra proof retained");
            }finally{File.Delete(extra);}
        }).ConfigureAwait(false);
        var flux=Path.Combine(journalRoot,"flux-draft-in-progress.json");
        await Open(valid,previous,after:(lease,gpu)=>{
            File.WriteAllText(flux,"late invented flux");
            try{
                Deny(()=>{currentCheck.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late actual flux marker after shared GPU").GetAwaiter().GetResult();
                SmokeAssert.Equal("late invented flux",File.ReadAllText(flux),"unknown flux untouched");
            }finally{File.Delete(flux);}
        }).ConfigureAwait(false);
        var liveMarker=Path.Combine(journalRoot,"prepared-director-runtime-in-progress.json");
        await Open(valid,previous,after:(lease,gpu)=>{
            File.WriteAllText(liveMarker,"late invented unknown runtime");
            try{
                Deny(()=>{using var rejected=journal.BeginPreparedDirectorRuntime(gpu,"30000000-0000-4000-8000-000000000209",manifest,null);
                    return Task.CompletedTask;},"actual existing Begin still denies an unknown late marker").GetAwaiter().GetResult();
                SmokeAssert.Equal("late invented unknown runtime",File.ReadAllText(liveMarker),"unknown marker not reset");
            }finally{File.Delete(liveMarker);}
        }).ConfigureAwait(false);

        // A later /2 link validates the exact older /2 prefix rather than a recursive
        // arbitrary new schema. It must keep the original archive and both prior links.
        Directory.CreateDirectory(nextRoot);
        var thirdOuter=Copy(previous.Outer);thirdOuter["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_CLEAN_STOP_DIAGNOSTICS";
        thirdOuter["source"]=Text(valid,"source");thirdOuter["github_run_id"]=Text(valid,"github_run_id");thirdOuter["build_sha256"]=newBuild;
        thirdOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(valid));thirdOuter["runtime_run_id"]="30000000-0000-4000-8000-000000000204";
        thirdOuter["own_parent_pid"]=16001;thirdOuter["own_child_pid"]=16002;thirdOuter["child_creation_filetime"]=134000000000110000L;
        var thirdParent=new JsonObject{["pid"]=16001,["creation_filetime"]=134000000000100000L,["mode"]=Mode,["exe_sha256"]=newBuild};
        var thirdProgress=Progress();var third=new Link(valid,thirdOuter,thirdParent,Copy(previous.Diagnostic),thirdProgress,
            TimingVerification(valid,thirdOuter,thirdProgress),HistoryMode,nextRoot);
        var fourthRoot=Path.Combine(root,"diagnostic-future-next");var fourthBuild=Pin("fourth-build");
        var valid3=NewPin(fourthRoot,fourthBuild,[first,previous,third],new string('f',40),"1234572");
        await Open(valid3,previous,actualBuild:fourthBuild,currentRoot:fourthRoot,later:third).ConfigureAwait(false);
        SmokeAssert.True(currentPairs.Contains((16001,16002))&&portPairs.Contains((16001,16002)),"sequential later /2 prior identities checked");
        var brokenPrefix=Copy(valid);brokenPrefix["history"]=new JsonArray(first.Row());var rehashedOuter=Copy(thirdOuter);
        rehashedOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(brokenPrefix));
        var rehashedThird=third with{Pin=brokenPrefix,Outer=rehashedOuter,Timing=TimingVerification(brokenPrefix,rehashedOuter,thirdProgress)};
        var bad3=NewPin(fourthRoot,fourthBuild,[first,previous,rehashedThird],new string('f',40),"1234572");
        await Deny(()=>Open(bad3,previous,fourthBuild,fourthRoot,rehashedThird),"historical /2 exact prefix cannot be reordered/truncated even if rehashed").ConfigureAwait(false);
        // Actual four-link positive then fifth-link cap. All historical /2 pins
        // retain exact sequential prefixes rather than recursively opening proofs.
        Directory.CreateDirectory(fourthRoot);
        var fourthOuter=Copy(thirdOuter);fourthOuter["source"]=Text(valid3,"source");fourthOuter["github_run_id"]=Text(valid3,"github_run_id");
        fourthOuter["build_sha256"]=fourthBuild;fourthOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(valid3));
        fourthOuter["runtime_run_id"]="30000000-0000-4000-8000-000000000205";
        fourthOuter["own_parent_pid"]=17001;fourthOuter["own_child_pid"]=17002;fourthOuter["child_creation_filetime"]=134000000000130000L;
        var fourthParent=new JsonObject{["pid"]=17001,["creation_filetime"]=134000000000120000L,["mode"]=Mode,["exe_sha256"]=fourthBuild};
        var fourthProgress=Progress();var fourth=new Link(valid3,fourthOuter,fourthParent,Copy(previous.Diagnostic),fourthProgress,
            TimingVerification(valid3,fourthOuter,fourthProgress),HistoryMode,fourthRoot);

        if(_installedOpen is not null)
        {
            // The real historical /2 pin's fresh root exists after its actual fourth run.
            // The new profile binds the original preceding three links and terminal fourth
            // as completed evidence, not a fabricated fifth old-manifest admission.
            File.WriteAllBytes(pinPath,Raw(valid3));Write(1,previous);Write(2,third);
            var installedRoot=Path.Combine(root,"installed-future");
            var newProfile=Pin("installed-profile-manifest");var installedBuild=Pin("installed-build");
            var transitionDir=Path.Combine(root,"installed-transition");Directory.CreateDirectory(transitionDir);
            var transitionPath=Path.Combine(transitionDir,"installed-profile-transition-pin.json");
            JsonObject Transition(Link terminal)=>new(){
                ["schema"]="picotoopet.prepared-director-installed-profile-transition/1",
                ["candidate_only"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
                ["profile_manifest_sha256"]=newProfile,["original_manifest_sha256"]=manifest,
                ["build_sha256"]=installedBuild,["source"]=new string('2',40),["github_run_id"]="1234580",["fresh_run_root"]=installedRoot,
                ["historical_snapshot_root"]=snapshot,["historical_pin_path"]=pinPath,["historical_pin_sha256"]=Hash(Raw(terminal.Pin)),
                ["terminal_outer_receipt_sha256"]=Hash(Raw(terminal.Outer)),["terminal_parent_receipt_sha256"]=Hash(Raw(terminal.Parent)),
                ["terminal_diagnostic_sha256"]=Hash(Raw(terminal.Diagnostic)),["terminal_progress_sha256"]=Hash(Raw(terminal.Progress!)),
                ["terminal_progress_verification_sha256"]=Hash(Raw(terminal.Timing!))};
            void WriteCompleted(Link l)
            {
                File.WriteAllBytes(Path.Combine(transitionDir,"completed-outer-receipt.json"),Raw(l.Outer));
                File.WriteAllBytes(Path.Combine(transitionDir,"completed-parent-receipt.json"),Raw(l.Parent));
                File.WriteAllBytes(Path.Combine(transitionDir,"completed-diagnostic.json"),Raw(l.Diagnostic));
                File.WriteAllBytes(Path.Combine(transitionDir,"completed-startup-progress.json"),Raw(l.Progress!));
                File.WriteAllBytes(Path.Combine(transitionDir,"completed-startup-progress-verification.json"),Raw(l.Timing!));
            }
            async Task OpenInstalled(JsonObject pin,Link terminal,string? fresh=null,Action<IDisposable>? after=null)
            {
                WriteCompleted(terminal);File.WriteAllBytes(transitionPath,Raw(pin));
                using var gpu=journal.AcquireGpu();
                var task=(Task)_installedOpen!.Invoke(null,[transitionPath,Hash(Raw(pin)),newProfile,manifest,installedBuild,fresh??installedRoot,
                    journalRoot,journal,gpu,measure,registry,heldName,processCheck,portCheck,CancellationToken.None])!;
                await task.ConfigureAwait(false);
                using var lease=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;after?.Invoke(lease);
            }
            var next=Transition(fourth);currentPairs.Clear();portPairs.Clear();
            await OpenInstalled(next,fourth).ConfigureAwait(false);
            SmokeAssert.True(currentPairs.Contains((17001,17002))&&portPairs.Contains((17001,17002))
                &&currentPairs.Contains((16001,16002))&&portPairs.Contains((16001,16002))&&!Directory.Exists(installedRoot),
                "terminal fourth and preceding pairs proven absent without creating runtime root");
            var wrong=Copy(next);wrong["profile_manifest_sha256"]=manifest;
            await Deny(()=>OpenInstalled(wrong,fourth),"old manifest cannot be claimed as new profile").ConfigureAwait(false);
            wrong=Copy(next);wrong["historical_pin_sha256"]=Pin("changed-installed-history");
            await Deny(()=>OpenInstalled(wrong,fourth),"actual terminal exact prior pin required").ConfigureAwait(false);
            wrong=Copy(next);wrong["fresh_run_root"]=Path.Combine(journalRoot,"installed-alias");
            await Deny(()=>OpenInstalled(wrong,fourth,Text(wrong,"fresh_run_root")),"installed fresh root cannot alias journal").ConfigureAwait(false);
            var incomplete=Copy(fourth.Outer);incomplete["clean_stop_verified"]=false;
            incomplete["diagnostic_summary"]!["clean_stop_verified"]=false;
            var deniedDiag=Copy(fourth.Diagnostic);deniedDiag["clean_stop_verified"]=false;
            incomplete.Remove("clean_stop_verified");incomplete["diagnostic_sha256"]=Hash(Raw(deniedDiag));
            var badTerminal=fourth with{Outer=incomplete,Diagnostic=deniedDiag,Timing=TimingVerification(fourth.Pin,incomplete,fourth.Progress!)};
            await Deny(()=>OpenInstalled(Transition(badTerminal),badTerminal),"rehashed unclean actual terminal cannot admit new profile").ConfigureAwait(false);
            var additional=Path.Combine(transitionDir,"unexpected.json");File.WriteAllText(additional,"invented extra proof");
            try{await Deny(()=>OpenInstalled(next,fourth),"closed transition proof membership").ConfigureAwait(false);}
            finally{File.Delete(additional);}
            activePid=17002;try{await Deny(()=>OpenInstalled(next,fourth),"terminal current process must remain absent").ConfigureAwait(false);}finally{activePid=0;}
            blockedPid=17001;try{await Deny(()=>OpenInstalled(next,fourth),"terminal current ports must remain idle").ConfigureAwait(false);}finally{blockedPid=0;}
            await OpenInstalled(next,fourth,after:lease=>{
                var current=lease.GetType().GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
                var flux=Path.Combine(journalRoot,"flux-draft-in-progress.json");File.WriteAllText(flux,"invented late flux");
                try{
                    Deny(()=>{current.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"installed transition late flux denied").GetAwaiter().GetResult();
                    SmokeAssert.Equal("invented late flux",File.ReadAllText(flux),"unknown flux retained");
                }finally{File.Delete(flux);}
            }).ConfigureAwait(false);
            await OpenInstalled(next,fourth,after:lease=>{
                var current=lease.GetType().GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
                activePid=17002;try{Deny(()=>{current.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},
                    "installed transition final prestart late process denial").GetAwaiter().GetResult();}finally{activePid=0;}
            }).ConfigureAwait(false);
            if(PreparedDirectorInstalledProfileRecoverySmokeTests.Active)
                await PreparedDirectorInstalledProfileRecoverySmokeTests.CheckAsync(root,journalRoot,journal,transitionPath,next,
                    manifest,archivePath,intentPath,verify,registry,heldName).ConfigureAwait(false);
        }
        var fifthRoot=Path.Combine(root,"diagnostic-future-four");var fifthBuild=Pin("fifth-build");
        var valid4=NewPin(fifthRoot,fifthBuild,[first,previous,third,fourth],new string('1',40),"1234573");
        currentPairs.Clear();portPairs.Clear();
        await Open(valid4,previous,fifthBuild,fifthRoot,third,fourth).ConfigureAwait(false);
        SmokeAssert.True(currentPairs.Contains((15001,15002))&&currentPairs.Contains((16001,16002))&&currentPairs.Contains((17001,17002))
            && portPairs.Contains((15001,15002))&&portPairs.Contains((16001,16002))&&portPairs.Contains((17001,17002)),
            "max4 exact historical links all receive fresh checks");
        Directory.CreateDirectory(fifthRoot);
        var fifthOuter=Copy(fourthOuter);fifthOuter["source"]=Text(valid4,"source");fifthOuter["github_run_id"]=Text(valid4,"github_run_id");
        fifthOuter["build_sha256"]=fifthBuild;fifthOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(valid4));
        fifthOuter["runtime_run_id"]="30000000-0000-4000-8000-000000000206";
        fifthOuter["own_parent_pid"]=18001;fifthOuter["own_child_pid"]=18002;fifthOuter["child_creation_filetime"]=134000000000150000L;
        var fifthParent=new JsonObject{["pid"]=18001,["creation_filetime"]=134000000000140000L,["mode"]=Mode,["exe_sha256"]=fifthBuild};
        var fifthProgress=Progress();var fifth=new Link(valid4,fifthOuter,fifthParent,Copy(previous.Diagnostic),fifthProgress,
            TimingVerification(valid4,fifthOuter,fifthProgress),HistoryMode,fifthRoot);
        var sixthRoot=Path.Combine(root,"diagnostic-over-cap");var sixthBuild=Pin("sixth-build");
        var overCap=NewPin(sixthRoot,sixthBuild,[first,previous,third,fourth,fifth],new string('2',40),"1234574");
        Write(4,fifth);
        await Deny(()=>Open(overCap,previous,sixthBuild,sixthRoot,third,fourth),"five actual linked rows cap then HOLD").ConfigureAwait(false);
        SmokeAssert.True(!Directory.Exists(sixthRoot),"cap did not create run root");

        SmokeAssert.True(File.ReadAllBytes(archivePath).AsSpan().SequenceEqual(originalArchive)&&File.ReadAllBytes(intentPath).AsSpan().SequenceEqual(originalIntent),
            "original actual archive and durable intent unchanged");
        SmokeAssert.True(!File.Exists(Path.Combine(journalRoot,"prepared-director-runtime-in-progress.json")),"no runtime marker manufactured");
    }
}
