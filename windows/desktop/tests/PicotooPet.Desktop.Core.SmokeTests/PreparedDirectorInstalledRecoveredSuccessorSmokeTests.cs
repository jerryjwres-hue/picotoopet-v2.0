using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Exact synthetic installed predecessor + actual TEMP recovery CAS + one
// newly pinned, read-only successor admission. No real process/provider/media.
internal static class PreparedDirectorInstalledRecoveredSuccessorSmokeTests
{
    private const string Mode="--p0-prepared-runtime-installed-profile-recovered-successor";
    private const string PriorMode="--p0-prepared-runtime-installed-profile-candidate";
    private const string RecoveryMode="--p0-reconcile-prepared-runtime-installed-profile";
    private const string PinLeaf="installed-profile-recovered-successor-pin.json";
    private const int FailedParent=18001,FailedChild=18002,RecoveryParent=18101;
    private const long RecoveryCreation=134000000002000000L;
    private static readonly string[] DigestFields=["profile_manifest_sha256","original_manifest_sha256","failed_transition_sha256","failed_outer_receipt_sha256",
        "failed_parent_receipt_sha256","failed_diagnostic_sha256","failed_progress_sha256","failed_progress_verification_sha256",
        "archived_marker_sha256","archive_intent_sha256","recovery_outer_receipt_sha256","recovery_parent_receipt_sha256"];
    private static readonly string[] RecoveryTrueFields=["prior_guard_failed","archive_verified","remaining_census_verified","protected_unchanged","official_payload_unchanged",
        "reviewed_proof_unchanged","fixed_ports_idle","prior_identities_absent","runtime_uncertainty_marker_absent","parent_exited","no_post"];
    private static readonly string[] RecoveryFalseFields=["prior_clean_stop_verified","forced_stop","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly int[] PreviousPids=[FailedParent,FailedChild,RecoveryParent,17002];
    private static MethodInfo? _open;
    internal static bool Active=>_open is not null;
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string HashFile(string path)=>Hash(File.ReadAllBytes(path));
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static string Pin(string value)=>ProductionSubmissionJournal.Hash("synthetic-installed-recovered-successor-"+value);
    private static JsonObject Copy(JsonObject value)=>value.DeepClone().AsObject();
    private static JsonObject Read(string path)=>JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    private static string Text(JsonObject value,string key)=>value[key]!.GetValue<string>();
    private static void Write(string path,JsonNode value)=>File.WriteAllBytes(path,Raw(value));
    private static bool Denial(Exception e)=>e is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or JsonException or ObjectDisposedException;
    private static async Task Deny(Func<Task> action,string why)
    {
        try{await action().ConfigureAwait(false);}
        catch(TargetInvocationException e)when(e.InnerException is not null&&Denial(e.InnerException)){return;}
        catch(Exception e)when(Denial(e)){return;}
        throw new InvalidOperationException("INSTALLED_RECOVERED_SUCCESSOR_ACCEPTED_INVALID: "+why);
    }
    internal static void Run()
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        _open=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease")?
            .GetMethod("OpenInstalledRecoveredSuccessorCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_open is not null,"PREPARED_DIRECTOR_INSTALLED_RECOVERED_SUCCESSOR_RED: exact archived predecessor transition absent");
        try{PreparedDirectorInstalledProfileRecoverySmokeTests.Run();}
        finally{_open=null;}
    }

    internal static async Task CheckAsync(string root,string journalRoot,ProductionSubmissionJournal journal,string profilePath,
        string transitionPath,string failedOuterPath,string failedParentPath,string diagnosticPath,string progressPath,string verifierPath,
        string archivePath,string intentPath,Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,
        Func<SafeFileHandle,string> heldName)
    {
        var profileSha=HashFile(profilePath);var originalSha=Text(Read(profilePath),"runtime_manifest_sha256");
        var failed=Read(failedOuterPath);var archived=Read(intentPath);var failedRoot=Path.Combine(Path.GetDirectoryName(failedOuterPath)!,"candidate-run");
        var markerPath=Path.Combine(journalRoot,"prepared-director-runtime-in-progress.json");
        var fluxPath=Path.Combine(journalRoot,"flux-draft-in-progress.json");
        SmokeAssert.True(!File.Exists(markerPath)&&File.Exists(archivePath)&&File.Exists(intentPath),"prior actual TEMP CAS completed before successor");
        var recoveryWitness=Path.Combine(root,"installed-recovered-closure");Directory.CreateDirectory(recoveryWitness);
        var recoveryPath=Path.Combine(recoveryWitness,"outer-recovery-private.json");var recoveryParentPath=Path.Combine(recoveryWitness,"own-parent.json");
        var recoveryBuild=Pin("recovery-build");var newBuild=Pin("successor-build");
        var recoveryParent=new JsonObject{["pid"]=RecoveryParent,["creation_filetime"]=RecoveryCreation,["mode"]=RecoveryMode,["exe_sha256"]=recoveryBuild};
        var recovery=new JsonObject{
            ["scope"]="R9_OFFICIAL_EXACT_INSTALLED_PROFILE_RECOVERY",["state"]="ARCHIVED_PENDING_INDEPENDENT_REVIEW",
            ["source"]=new string('3',40),["github_run_id"]="1234581",["build_sha256"]=recoveryBuild,["manifest_sha256"]=profileSha,
            ["original_runtime_manifest_sha256"]=originalSha,["transition_pin_sha256"]=HashFile(transitionPath),
            ["prior_run_id"]=Text(failed,"runtime_run_id"),["prior_outer_receipt_sha256"]=HashFile(failedOuterPath),
            ["prior_parent_receipt_sha256"]=HashFile(failedParentPath),["prior_diagnostic_sha256"]=HashFile(diagnosticPath),
            ["prior_progress_sha256"]=HashFile(progressPath),["prior_progress_verification_sha256"]=HashFile(verifierPath),
            ["prior_marker_sha256"]=HashFile(archivePath),["retained_marker_sha256"]=null,["own_parent_pid"]=RecoveryParent,
            ["own_parent_creation_filetime"]=RecoveryCreation,["sample_count"]=1,["exit_code"]=0,["forced_stop"]=false,
            ["parent_exited"]=true,["unexpected_processes"]=new JsonArray(),["remaining_child_count"]=0,["remaining_census_verified"]=true,
            ["protected_count"]=40,["protected_unchanged"]=true,["official_payload_unchanged"]=true,["reviewed_proof_unchanged"]=true,
            ["fixed_ports_idle"]=true,["prior_identities_absent"]=true,["runtime_uncertainty_marker_absent"]=true,
            ["archive_marker_sha256"]=HashFile(archivePath),["archive_intent_sha256"]=HashFile(intentPath),["archive_verified"]=true,
            ["prior_guard_failed"]=true,["prior_clean_stop_verified"]=false,["no_post"]=true,["runtime_readiness_verified"]=false,
            ["enrollment_allowed"]=false,["render_or_post_allowed"]=false,["failure"]=null,["entry_failure_fixed"]=null,["elapsed_ms"]=300};
        Write(recoveryPath,recovery);Write(recoveryParentPath,recoveryParent);
        var fresh=Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(failedOuterPath)!)!,
            "installed-recovered-successor-"+Text(failed,"runtime_run_id"),"candidate-run");
        Directory.CreateDirectory(Path.GetDirectoryName(fresh)!);
        var useIntent=Path.Combine(journalRoot,"prepared-director-installed-successor-"+Text(failed,"runtime_run_id")+".intent.json");
        var proofDir=Path.Combine(root,"installed-recovered-new-proof");Directory.CreateDirectory(proofDir);
        var pinPath=Path.Combine(proofDir,PinLeaf);
        JsonObject NewPin(string? freshRoot=null)=>new(){
            ["schema"]="picotoopet.prepared-director-installed-profile-recovered-successor/1",
            ["candidate_only"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
            ["profile_manifest_path"]=profilePath,["profile_manifest_sha256"]=profileSha,["original_manifest_sha256"]=originalSha,
            ["build_sha256"]=newBuild,["source"]=new string('4',40),["github_run_id"]="1234582",["fresh_run_root"]=freshRoot??fresh,
            ["failed_transition_path"]=transitionPath,["failed_transition_sha256"]=HashFile(transitionPath),
            ["failed_outer_receipt_path"]=failedOuterPath,["failed_outer_receipt_sha256"]=HashFile(failedOuterPath),
            ["failed_parent_receipt_sha256"]=HashFile(failedParentPath),["failed_diagnostic_sha256"]=HashFile(diagnosticPath),
            ["failed_progress_sha256"]=HashFile(progressPath),["failed_progress_verification_sha256"]=HashFile(verifierPath),
            ["archived_marker_sha256"]=HashFile(archivePath),["archive_intent_sha256"]=HashFile(intentPath),
            ["recovery_outer_receipt_path"]=recoveryPath,["recovery_outer_receipt_sha256"]=HashFile(recoveryPath),
            ["recovery_parent_receipt_sha256"]=HashFile(recoveryParentPath)};
        var baseline=NewPin();Write(pinPath,baseline);
        var saved=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        foreach(var path in new[]{profilePath,transitionPath,failedOuterPath,failedParentPath,diagnosticPath,progressPath,verifierPath,
            archivePath,intentPath,recoveryPath,recoveryParentPath})saved.Add(path,File.ReadAllBytes(path));
        void Unchanged()
        {
            foreach(var entry in saved)SmokeAssert.True(entry.Value.AsSpan().SequenceEqual(File.ReadAllBytes(entry.Key)),"retained predecessor proof unchanged");
            SmokeAssert.True(!File.Exists(markerPath)&&!Directory.Exists(fresh),"successor admission never creates startup marker or target");
        }
        var processPairs=new HashSet<(int,int)>();var portPairs=new HashSet<(int,int)>();
        var live=0;var busy=0;var trustCalls=0;
        void Processes(int p,int c){processPairs.Add((p,c));if(live==p||live==c)throw new InvalidDataException("invented active prior identity");}
        void Ports(int p,int c){portPairs.Add((p,c));if(busy==p||busy==c)throw new InvalidDataException("invented occupied endpoint");}
        Func<string,SafeFileHandle,JsonObject> measure=(path,handle)=>{trustCalls++;return verify(path,handle);};
        async Task WithLease(JsonObject p,ProductionSubmissionJournal.GpuLease gpu,string? build=null,string? runRoot=null,string? digest=null,Action<IDisposable>? after=null,byte[]? rawPin=null)
        {
            var raw=rawPin??Raw(p);File.WriteAllBytes(pinPath,raw);
            var task=(Task)_open!.Invoke(null,[pinPath,digest??Hash(raw),profilePath,profileSha,originalSha,build??newBuild,runRoot??fresh,
                journalRoot,journal,gpu,measure,registry,heldName,(Action<int,int>)Processes,(Action<int,int>)Ports,CancellationToken.None])!;
            await task.ConfigureAwait(false);
            using var lease=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;after?.Invoke(lease);
        }
        async Task Open(JsonObject p,string? build=null,string? runRoot=null,string? digest=null,Action<IDisposable>? after=null,byte[]? rawPin=null)
        {using var gpu=journal.AcquireGpu();await WithLease(p,gpu,build,runRoot,digest,after,rawPin).ConfigureAwait(false);}
        async Task Bad(JsonObject p,string why,string? build=null,string? runRoot=null,string? digest=null,byte[]? rawPin=null)
        {var count=trustCalls;await Deny(()=>Open(p,build,runRoot,digest,rawPin:rawPin),why).ConfigureAwait(false);SmokeAssert.Equal(count,trustCalls,"invalid prior evidence denied before provider trust");}
        async Task ChangePin(string field,JsonNode? value)
        {var p=Copy(baseline);p[field]=value;await Bad(p,"closed successor field "+field).ConfigureAwait(false);}
        async Task ChangeRecovery(string field,JsonNode? value)
        {
            var bad=Copy(recovery);bad[field]=value;Write(recoveryPath,bad);
            try{await Bad(NewPin(),"rehashed recovery field "+field).ConfigureAwait(false);}
            finally{File.WriteAllBytes(recoveryPath,saved[recoveryPath]);}
        }

        var oldTransitionDir=Path.Combine(root,"installed-bypass-transition");Directory.CreateDirectory(oldTransitionDir);
        foreach(var oldFile in Directory.EnumerateFiles(Path.GetDirectoryName(transitionPath)!))
            File.Copy(oldFile,Path.Combine(oldTransitionDir,Path.GetFileName(oldFile)));
        var oldTransitionPath=Path.Combine(oldTransitionDir,"installed-profile-transition-pin.json");
        var repinned=Read(oldTransitionPath);var bypassRoot=Path.Combine(root,"installed-bypass-future");
        repinned["fresh_run_root"]=bypassRoot;repinned["build_sha256"]=newBuild;repinned["source"]=new string('4',40);repinned["github_run_id"]="1234582";
        Write(oldTransitionPath,repinned);
        var oldOpen=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease")!
            .GetMethod("OpenInstalledTransitionCoreAsync",BindingFlags.NonPublic|BindingFlags.Static)!;
        async Task OldRepinDenied(string why)
        {
            var beforeBypass=trustCalls;
            using var gpu=journal.AcquireGpu();
            await Deny(async ()=>{
                var task=(Task)oldOpen.Invoke(null,[oldTransitionPath,HashFile(oldTransitionPath),profileSha,originalSha,newBuild,bypassRoot,
                    journalRoot,journal,gpu,measure,registry,heldName,(Action<int,int>)Processes,(Action<int,int>)Ports,CancellationToken.None])!;
                await task.ConfigureAwait(false);using var lease=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
            },why).ConfigureAwait(false);
            SmokeAssert.Equal(beforeBypass,trustCalls,"old /1 bypass rejected before provider trust");
        }
        await OldRepinDenied("old /1 valid fresh repin cannot omit archived same-profile predecessor").ConfigureAwait(false);
        var classify=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Program")!.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static)!;
        string Classify(string[] args)=>classify.Invoke(null,[args])!.ToString()!;
        string[] command=[Mode,profilePath,profileSha,fresh,pinPath,Hash(Raw(baseline))];
        SmokeAssert.Equal("PreparedRuntimeInstalledProfileRecoveredSuccessor",Classify(command),"exact new early candidate-only route");
        SmokeAssert.Equal("Invalid",Classify(command[..^1]),"missing pin digest");
        SmokeAssert.Equal("Invalid",Classify([..command,RecoveryMode]),"mixed recovery/start rejected");
        var malformed=(string[])command.Clone();malformed[0]=Mode.ToUpperInvariant();SmokeAssert.Equal("Invalid",Classify(malformed),"alternate command case rejected");
        malformed=(string[])command.Clone();malformed[5]=new string('0',64);SmokeAssert.Equal("Invalid",Classify(malformed),"zero pin digest rejected");
        malformed=(string[])command.Clone();malformed[4]=profilePath;SmokeAssert.Equal("Invalid",Classify(malformed),"profile cannot alias proof");
        SmokeAssert.Equal("PreparedRuntimeInstalledProfileCandidate",Classify([PriorMode,profilePath,profileSha,fresh,transitionPath,HashFile(transitionPath)]),"old exact route unchanged");
        await Bad(baseline,"wrong raw pin SHA",digest:Pin("wrong")).ConfigureAwait(false);
        await Bad(baseline,"wrong current build",build:Pin("other-build")).ConfigureAwait(false);
        foreach(var field in DigestFields)
            await ChangePin(field,Pin("wrong-"+field)).ConfigureAwait(false);
        await ChangePin("candidate_only",false).ConfigureAwait(false);
        await ChangePin("github_run_id",1234582).ConfigureAwait(false);
        var rawText=Encoding.UTF8.GetString(Raw(baseline));
        var duplicate=Encoding.UTF8.GetBytes(rawText.Replace("\"candidate_only\":true","\"candidate_only\":true,\"candidate_only\":true",StringComparison.Ordinal));
        SmokeAssert.True(duplicate.Length>Raw(baseline).Length,"constructed duplicate new pin");
        await Bad(baseline,"duplicate successor pin despite correct raw SHA",rawPin:duplicate).ConfigureAwait(false);
        await ChangePin("runtime_readiness_verified",true).ConfigureAwait(false);
        await ChangePin("enrollment_allowed",true).ConfigureAwait(false);
        await ChangePin("render_or_post_allowed",true).ConfigureAwait(false);
        await ChangePin("schema","picotoopet.prepared-director-installed-profile-transition/1").ConfigureAwait(false);
        await ChangePin("unlisted",true).ConfigureAwait(false);
        await ChangePin("profile_manifest_path",failedOuterPath).ConfigureAwait(false);
        await ChangePin("failed_transition_path",pinPath).ConfigureAwait(false);
        await Bad(NewPin(failedRoot),"failed root cannot be selected again",runRoot:failedRoot).ConfigureAwait(false);
        await Bad(NewPin(Path.Combine(root,"alternate-successor")),"same predecessor cannot choose a second sibling",runRoot:Path.Combine(root,"alternate-successor")).ConfigureAwait(false);
        Directory.CreateDirectory(fresh);
        try{await Bad(baseline,"existing deterministic target cannot be reopened").ConfigureAwait(false);}
        finally{Directory.Delete(fresh);}
        await Bad(NewPin(Path.Combine(journalRoot,"future")),"future cannot alias journal",runRoot:Path.Combine(journalRoot,"future")).ConfigureAwait(false);
        await Bad(NewPin(Path.Combine(failedRoot,"future")),"future cannot nest in failed root",runRoot:Path.Combine(failedRoot,"future")).ConfigureAwait(false);
        await Bad(NewPin(Path.Combine(proofDir,"future")),"future cannot nest in new proof",runRoot:Path.Combine(proofDir,"future")).ConfigureAwait(false);
        var same=Copy(baseline);same["build_sha256"]=recoveryBuild;
        await Bad(same,"recovery executable is not successor build",build:recoveryBuild).ConfigureAwait(false);
        same=Copy(baseline);same["source"]=Text(recovery,"source");same["github_run_id"]=Text(recovery,"github_run_id");
        await Bad(same,"recovery source and run cannot be successor").ConfigureAwait(false);
        var extra=Path.Combine(proofDir,"unlisted.json");File.WriteAllText(extra,"invented extra");
        try{await Bad(baseline,"closed new proof membership").ConfigureAwait(false);}finally{File.Delete(extra);}
        foreach(var field in RecoveryTrueFields)
            await ChangeRecovery(field,false).ConfigureAwait(false);
        foreach(var field in RecoveryFalseFields)
            await ChangeRecovery(field,true).ConfigureAwait(false);
        await ChangeRecovery("exit_code",3).ConfigureAwait(false);
        await ChangeRecovery("remaining_child_count",1).ConfigureAwait(false);
        await ChangeRecovery("unexpected_processes",new JsonArray(new JsonObject{["pid"]=FailedChild})).ConfigureAwait(false);
        await ChangeRecovery("prior_marker_sha256",Pin("other-marker")).ConfigureAwait(false);
        await ChangeRecovery("scope","R9_OFFICIAL_EXACT_CANDIDATE_RECOVERY").ConfigureAwait(false);
        await ChangeRecovery("state","HELD").ConfigureAwait(false);
        await ChangeRecovery("exit_code","0").ConfigureAwait(false);
        await ChangeRecovery("own_parent_pid",FailedChild).ConfigureAwait(false);
        await ChangeRecovery("own_parent_creation_filetime",1).ConfigureAwait(false);
        await ChangeRecovery("failure",new JsonObject{["stage"]="invented"}).ConfigureAwait(false);
        var mismatch=Copy(recoveryParent);mismatch["mode"]=PriorMode;Write(recoveryParentPath,mismatch);
        try{await Bad(NewPin(),"rehashed recovery parent must be recovery-only mode").ConfigureAwait(false);}
        finally{File.WriteAllBytes(recoveryParentPath,saved[recoveryParentPath]);}
        // Rehashed recovery receipt AND parent cannot identify a former child as the recovery process.
        mismatch=Copy(recoveryParent);mismatch["pid"]=FailedChild;Write(recoveryParentPath,mismatch);
        var alias=Copy(recovery);alias["own_parent_pid"]=FailedChild;Write(recoveryPath,alias);
        try{await Bad(NewPin(),"coherent recovery PID alias denied").ConfigureAwait(false);}
        finally{File.WriteAllBytes(recoveryParentPath,saved[recoveryParentPath]);File.WriteAllBytes(recoveryPath,saved[recoveryPath]);}

        // Coherently rehash a forged failure classification through the outer and archive intent.
        // Thus a hash-only reader cannot pass these negatives.
        async Task RewriteFailure(Action<JsonObject> mutate,string why)
        {
            var d=Read(diagnosticPath);mutate(d);Write(diagnosticPath,d);
            var o=Copy(failed);o["diagnostic_sha256"]=HashFile(diagnosticPath);Write(failedOuterPath,o);
            var v=Read(verifierPath);v["outer_receipt_sha256"]=HashFile(failedOuterPath);Write(verifierPath,v);
            var a=Copy(archived);a["diagnostic_sha256"]=HashFile(diagnosticPath);a["outer_receipt_sha256"]=HashFile(failedOuterPath);Write(intentPath,a);
            var r=Copy(recovery);r["prior_diagnostic_sha256"]=HashFile(diagnosticPath);r["prior_outer_receipt_sha256"]=HashFile(failedOuterPath);
            r["prior_progress_verification_sha256"]=HashFile(verifierPath);r["archive_intent_sha256"]=HashFile(intentPath);Write(recoveryPath,r);
            try{await Bad(NewPin(),why).ConfigureAwait(false);}
            finally{foreach(var path in new[]{diagnosticPath,failedOuterPath,verifierPath,intentPath,recoveryPath})File.WriteAllBytes(path,saved[path]);}
        }
        await RewriteFailure(d=>d["guard_first_failure"]!["facts"]!["observed_path"]=Path.Combine(failedRoot,"standalone-env","other.dll"),
            "coherently rehashed wrong native failure path denied").ConfigureAwait(false);
        await RewriteFailure(d=>d["guard_first_failure"]!["facts"]!["job_active"]=2,"coherently rehashed conflicting job count denied").ConfigureAwait(false);
        var badArchive=Read(archivePath);badArchive["Phase"]="StartIssued";Write(archivePath,badArchive);
        try{await Bad(NewPin(),"archived raw marker no longer exact").ConfigureAwait(false);}finally{File.WriteAllBytes(archivePath,saved[archivePath]);}
        File.Delete(archivePath);
        try{
            await Bad(baseline,"missing archived marker cannot substitute no current marker").ConfigureAwait(false);
            await OldRepinDenied("orphaned same-profile durable intent is still HOLD for old /1").ConfigureAwait(false);
        }
        finally{File.WriteAllBytes(archivePath,saved[archivePath]);}
        File.Delete(intentPath);
        try{
            await Bad(baseline,"missing durable archive intent cannot substitute no current marker").ConfigureAwait(false);
            await OldRepinDenied("orphaned same-profile raw archive is still HOLD for old /1").ConfigureAwait(false);
        }
        finally{File.WriteAllBytes(intentPath,saved[intentPath]);}
        // Even another separately valid, same-profile candidate archive makes
        // this proposed predecessor stale/ambiguous. No arbitrary selection.
        const string otherRun="30000000-0000-4000-8000-000000000252";
        var otherArchive=Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+otherRun+".marker.json");
        var otherIntent=Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+otherRun+".receipt.json");
        using(var gpu=journal.AcquireGpu())
        using(var owned=journal.BeginPreparedDirectorRuntime(gpu,otherRun,profileSha,null))
        {owned.MarkStartIssued();owned.RecordOwnedProcess(FailedChild+10,RecoveryCreation+20);}
        var otherEvidence=new PreparedDirectorRuntimeCandidateRecovery(otherRun,profileSha,Text(archived,"prior_build_sha256"),
            FailedParent+10,RecoveryCreation+10,FailedChild+10,RecoveryCreation+20,HashFile(markerPath),
            Pin("other-outer"),Pin("other-parent"),Pin("other-diagnostic"));
        journal.ReconcilePreparedDirectorCandidateRuntime(otherEvidence,()=>{_=journal.Pending(pruneSettled:false);});
        var otherIntentRaw=File.ReadAllBytes(otherIntent);
        try{
            File.Delete(otherIntent);
            await Bad(baseline,"secondary same-profile orphan archive denied").ConfigureAwait(false);
            File.WriteAllBytes(otherIntent,otherIntentRaw);
            await Bad(baseline,"secondary same-profile valid archive denied").ConfigureAwait(false);
        }
        finally{File.Delete(otherArchive);File.Delete(otherIntent);}
        // A valid retained consumer of another run of the same exact
        // profile also blocks the new route, even if its archive pair is gone.
        var otherUse=Path.Combine(journalRoot,"prepared-director-installed-successor-"+otherRun+".intent.json");
        JsonObject OtherUse(string manifest)=>new(){
            ["schema"]="picotoopet.prepared-director-installed-successor-use/1",["state"]="CANDIDATE_SUCCESSOR_RESERVED_NO_AUTHORITY",
            ["predecessor_run_id"]=otherRun,["successor_pin_sha256"]=Pin("other-successor-pin"),["profile_manifest_sha256"]=manifest,
            ["build_sha256"]=Pin("other-successor-build"),["fresh_run_root"]=Path.Combine(root,"installed-recovered-successor-"+otherRun,"candidate-run"),
            ["archived_marker_sha256"]=otherEvidence.MarkerSha256,["archive_intent_sha256"]=Hash(otherIntentRaw),
            ["recovery_outer_receipt_sha256"]=Pin("other-recovery-outer"),["candidate_only"]=true,["no_post"]=true,
            ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false};
        Write(otherUse,OtherUse(profileSha));
        try{
            await Bad(baseline,"other-run same-profile retained consumer without archive denied").ConfigureAwait(false);
            Write(otherUse,OtherUse(Pin("independent-consumed-profile")));
            await Open(baseline).ConfigureAwait(false); // valid unrelated consumer is not a global block
        }
        finally{File.Delete(otherUse);}
        await Open(baseline,after:lease=>{
            var reserve=lease.GetType().GetMethod("ReserveRecoveredSuccessor",BindingFlags.NonPublic|BindingFlags.Instance)!;
            Write(otherUse,OtherUse(profileSha));
            try{Deny(()=>{reserve.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late other-run consumer before reserve").GetAwaiter().GetResult();}
            finally{File.Delete(otherUse);}
        }).ConfigureAwait(false);
        SmokeAssert.True(!File.Exists(useIntent),"late retained consumer cannot reserve selected predecessor");
        File.WriteAllText(markerPath,"invented retained current marker");
        try{await Bad(baseline,"unresolved current runtime marker").ConfigureAwait(false);
            SmokeAssert.Equal("invented retained current marker",File.ReadAllText(markerPath),"unresolved marker not cleared");}
        finally{File.Delete(markerPath);}
        File.WriteAllText(fluxPath,"invented unknown flux");
        try{await Bad(baseline,"unresolved flux").ConfigureAwait(false);SmokeAssert.Equal("invented unknown flux",File.ReadAllText(fluxPath),"flux not cleared");}
        finally{File.Delete(fluxPath);}
        var priorJournals=Directory.GetFiles(journalRoot,"*.submission.json").ToHashSet(StringComparer.Ordinal);
        journal.Save(new ProductionSubmission("synthetic-successor-pending","synthetic-task",Pin("pending-plan"),Pin("pending-graph"),"Submitting",null));
        var added=Directory.GetFiles(journalRoot,"*.submission.json").Single(path=>!priorJournals.Contains(path));var pending=File.ReadAllBytes(added);
        try{await Bad(baseline,"pending protected submission").ConfigureAwait(false);SmokeAssert.True(pending.AsSpan().SequenceEqual(File.ReadAllBytes(added)),"pending unchanged");}
        finally{File.Delete(added);}
        using(var busyGpu=new FileStream(Path.Combine(journalRoot,"gpu.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            await Bad(baseline,"actual GPU lock conflict").ConfigureAwait(false);
        using(var released=journal.AcquireGpu())
        {released.Dispose();await Deny(()=>WithLease(baseline,released),"released GPU lease cannot admit successor").ConfigureAwait(false);}
        foreach(var pid in PreviousPids)
        {
            live=pid;try{await Bad(baseline,"live historical/recovery identity").ConfigureAwait(false);}finally{live=0;}
            busy=pid;try{await Bad(baseline,"busy historical/recovery endpoint").ConfigureAwait(false);}finally{busy=0;}
        }
        processPairs.Clear();portPairs.Clear();var verifiedTrust=trustCalls;
        await Open(baseline,after:lease=>{
            var current=lease.GetType().GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
            current.Invoke(lease,[CancellationToken.None]);
            live=RecoveryParent;
            try{Deny(()=>{current.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late recovery PID/descendant ambiguity").GetAwaiter().GetResult();}
            finally{live=0;}
        }).ConfigureAwait(false);
        SmokeAssert.True(trustCalls>verifiedTrust&&processPairs.Contains((FailedParent,FailedChild))&&portPairs.Contains((FailedParent,FailedChild))
            &&processPairs.Any(pair=>pair.Item1==RecoveryParent||pair.Item2==RecoveryParent)
            &&portPairs.Any(pair=>pair.Item1==RecoveryParent||pair.Item2==RecoveryParent)&&processPairs.Contains((17001,17002)),
            "actual complete historical and recovered predecessor identities checked before new candidate");
        await Open(baseline,after:lease=>{
            var current=lease.GetType().GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
            File.WriteAllText(fluxPath,"invented late flux");
            try{Deny(()=>{current.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late flux cannot enter start").GetAwaiter().GetResult();}
            finally{File.Delete(fluxPath);}
        }).ConfigureAwait(false);
        Unchanged();
        await Open(baseline,after:lease=>{
            Deny(()=>{File.WriteAllBytes(archivePath,[7]);return Task.CompletedTask;},"actual archive leaf held against write").GetAwaiter().GetResult();
            Deny(()=>{File.WriteAllBytes(transitionPath,[7]);return Task.CompletedTask;},"actual predecessor transition held against write").GetAwaiter().GetResult();
            var reserve=lease.GetType().GetMethod("ReserveRecoveredSuccessor",BindingFlags.NonPublic|BindingFlags.Instance)!;
            busy=RecoveryParent;
            try{Deny(()=>{reserve.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late prior recovery endpoint before reserve").GetAwaiter().GetResult();}
            finally{busy=0;}
        }).ConfigureAwait(false);
        Unchanged();
        SmokeAssert.True(!File.Exists(useIntent),"all read-only opens/denials leave one-use intent absent");
        await Open(baseline,after:lease=>{
            var reserve=lease.GetType().GetMethod("ReserveRecoveredSuccessor",BindingFlags.NonPublic|BindingFlags.Instance)!;
            reserve.Invoke(lease,[CancellationToken.None]);
            SmokeAssert.True(File.Exists(useIntent),"actual durable predecessor-use intent before mirror copy");
            var initial=File.ReadAllBytes(useIntent);
            var current=lease.GetType().GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
            current.Invoke(lease,[CancellationToken.None]); // must still admit this same owner after its own reserve
            Deny(()=>{File.WriteAllBytes(useIntent,[9]);return Task.CompletedTask;},"actual exact one-use intent is held before start").GetAwaiter().GetResult();
            current.Invoke(lease,[CancellationToken.None]);
            Deny(()=>{reserve.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"same lease cannot reserve twice").GetAwaiter().GetResult();
            SmokeAssert.True(initial.AsSpan().SequenceEqual(File.ReadAllBytes(useIntent)),"one-use intent cannot be overwritten");
        }).ConfigureAwait(false);
        var consumed=Read(useIntent);SmokeAssert.Equal(Text(failed,"runtime_run_id"),Text(consumed,"predecessor_run_id"),"one-use predecessor identity");
        SmokeAssert.Equal(Hash(Raw(baseline)),Text(consumed,"successor_pin_sha256"),"exact successor pin digest");
        SmokeAssert.Equal(fresh,Text(consumed,"fresh_run_root"),"exact deterministic target");
        SmokeAssert.Equal(profileSha,Text(consumed,"profile_manifest_sha256"),"one-use profile digest");
        SmokeAssert.Equal(newBuild,Text(consumed,"build_sha256"),"one-use successor executable");
        SmokeAssert.Equal(HashFile(archivePath),Text(consumed,"archived_marker_sha256"),"one-use exact raw archive");
        SmokeAssert.Equal(HashFile(intentPath),Text(consumed,"archive_intent_sha256"),"one-use exact durable recovery intent");
        SmokeAssert.Equal(HashFile(recoveryPath),Text(consumed,"recovery_outer_receipt_sha256"),"one-use exact recovery receipt");
        SmokeAssert.True(!consumed["runtime_readiness_verified"]!.GetValue<bool>()&&!consumed["enrollment_allowed"]!.GetValue<bool>()
            &&!consumed["render_or_post_allowed"]!.GetValue<bool>(),"durable reservation never grants authority");
        var useRaw=File.ReadAllBytes(useIntent);
        await Bad(baseline,"reserved predecessor cannot replay even without any created target").ConfigureAwait(false);
        await Bad(NewPin(Path.Combine(root,"alternate-after-reserve")),"reserved predecessor cannot select an alternate root",runRoot:Path.Combine(root,"alternate-after-reserve")).ConfigureAwait(false);
        File.Delete(archivePath);File.Delete(intentPath);
        try{
            await OldRepinDenied("old /1 denied by retained same-profile one-use receipt even without both archive documents").ConfigureAwait(false);
            SmokeAssert.True(useRaw.AsSpan().SequenceEqual(File.ReadAllBytes(useIntent)),"consumed receipt itself still retained");
        }
        finally{File.WriteAllBytes(archivePath,saved[archivePath]);File.WriteAllBytes(intentPath,saved[intentPath]);}
        // A separately pinned unrelated descriptor still uses the unchanged
        // first-admission contract; no global disable or broader approval.
        var unrelatedProfile=Pin("unrelated-profile");var unrelated=Copy(repinned);unrelated["profile_manifest_sha256"]=unrelatedProfile;
        Write(oldTransitionPath,unrelated);
        using(var gpu=journal.AcquireGpu())
        {
            var task=(Task)oldOpen.Invoke(null,[oldTransitionPath,HashFile(oldTransitionPath),unrelatedProfile,originalSha,newBuild,bypassRoot,
                journalRoot,journal,gpu,measure,registry,heldName,(Action<int,int>)Processes,(Action<int,int>)Ports,CancellationToken.None])!;
            await task.ConfigureAwait(false);using var lease=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
        }
        SmokeAssert.True(useRaw.AsSpan().SequenceEqual(File.ReadAllBytes(useIntent)),"reserved predecessor receipt remains byte identical");Unchanged();
        if(PreparedDirectorInstalledAbortContinuationSmokeTests.Active)
        {
            Write(pinPath,baseline); // restore exact original consumed pin, never repin it
            async Task DenyOldInitial()
            {
                Write(oldTransitionPath,repinned);
                await OldRepinDenied("retained continuation consumer alone denies old first admission").ConfigureAwait(false);
            }
            async Task DenyOldRecovered()=>await Bad(baseline,"retained continuation consumer denies old recovered repin").ConfigureAwait(false);
            async Task AllowOtherProfile()
            {
                Write(oldTransitionPath,unrelated);using var gpu=journal.AcquireGpu();
                var task=(Task)oldOpen.Invoke(null,[oldTransitionPath,HashFile(oldTransitionPath),unrelatedProfile,originalSha,newBuild,bypassRoot,
                    journalRoot,journal,gpu,measure,registry,heldName,(Action<int,int>)Processes,(Action<int,int>)Ports,CancellationToken.None])!;
                await task.ConfigureAwait(false);using var admitted=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
            }
            await PreparedDirectorInstalledAbortContinuationSmokeTests.CheckAsync(root,journalRoot,journal,profilePath,pinPath,useIntent,
                fresh,verify,registry,heldName,DenyOldInitial,DenyOldRecovered,AllowOtherProfile,archivePath,intentPath).ConfigureAwait(false);
        }
    }
}
