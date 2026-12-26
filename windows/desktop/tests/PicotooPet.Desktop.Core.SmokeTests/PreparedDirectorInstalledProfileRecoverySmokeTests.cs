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

// Exact installed-layout before-permit failure data, invented identities, and a
// real TEMP-only marker/journal. No renderer, actual recovery CLI, keys or media.
internal static class PreparedDirectorInstalledProfileRecoverySmokeTests
{
    private const string Mode="--p0-reconcile-prepared-runtime-installed-profile";
    private const string PriorMode="--p0-prepared-runtime-installed-profile-candidate";
    private const string RunId="30000000-0000-4000-8000-000000000251";
    private const int Parent=18001,Child=18002;
    private const long ParentTime=134000000001000000L,ChildTime=134000000001010000L;
    private const int Held=unchecked((int)0x80131501),Canceled=unchecked((int)0x8013153b);
    private const string MarkerName="prepared-director-runtime-in-progress.json";
    private static readonly string[] UnexpectedObservations=["candidate-observation.json","python-module-observation.json","python-module-observation.tmp"];
    private static MethodInfo? _recover;
    internal static bool Active=>_recover is not null;
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Pin(string value)=>ProductionSubmissionJournal.Hash("synthetic-installed-recovery-"+value);
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static JsonObject Copy(JsonObject value)=>value.DeepClone().AsObject();
    private static string Text(JsonObject value,string field)=>value[field]!.GetValue<string>();
    private static void Write(string path,JsonNode value)=>File.WriteAllBytes(path,Raw(value));
    private static bool IsDenial(Exception e)=>e is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or JsonException;
    private static async Task Deny(Func<Task> action,string name)
    {
        try{await action().ConfigureAwait(false);}
        catch(TargetInvocationException e)when(e.InnerException is not null&&IsDenial(e.InnerException)){return;}
        catch(Exception e)when(IsDenial(e)){return;}
        throw new InvalidOperationException("INSTALLED_PROFILE_RECOVERY_ACCEPTED_INVALID: "+name);
    }
    internal static void Run()
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        _recover=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorInstalledProfileRecoveryCommand")?
            .GetMethod("ReconcileCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_recover is not null,"PREPARED_DIRECTOR_INSTALLED_PROFILE_RECOVERY_RED: exact recovery-only proof absent");
        try{PreparedDirectorDiagnosticHistorySmokeTests.RunInstalledTransition();}
        finally{_recover=null;}
    }

    private static JsonObject Progress()
    {
        static JsonObject Group(int count,int max,int total)=>new(){
            ["pre_g"]=new JsonObject{["count"]=count,["max_ms"]=max,["total_ms"]=total},
            ["post_g"]=new JsonObject{["count"]=0,["max_ms"]=null,["total_ms"]=0}};
        return new JsonObject{["schema"]="picotoopet.prepared-director-startup-progress/1",["candidate_only"]=true,["diagnostic_only"]=true,
            ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
            ["incomplete"]=true,["deadline_cancellation_requested"]=false,["caller_cancellation_requested"]=false,
            ["offsets_ms"]=new JsonObject{["deadline_started"]=0,["start_issued"]=50,["child_started"]=100,["identity_recorded"]=110,
                ["job_adopted"]=120,["waiting_received"]=null,["permit_checks_started"]=null,["permit_checks_completed"]=null,
                ["g_flushed"]=null,["listener_observed"]=null,["stop_requested"]=140,["cancellation_observed"]=140,
                ["child_exit_confirmed"]=142,["monitor_joined"]=null,["stdout_joined"]=null,["stderr_joined"]=144,
                ["marker_retired"]=null,["cleanup_finished"]=160},
            ["guard_check"]=Group(2,20,30),["security_require_current"]=Group(4,10,40)};
    }
    private static JsonObject Verification(JsonObject outer,JsonObject progress)=>new(){
        ["schema"]="picotoopet.prepared-director-outer-startup-progress-verification/1",["state"]="VERIFIED_DIAGNOSTIC_ONLY",
        ["source"]=Text(outer,"source"),["github_run_id"]=Text(outer,"github_run_id"),["build_sha256"]=Text(outer,"build_sha256"),
        ["manifest_sha256"]=Text(outer,"manifest_sha256"),["reviewed_host_security_pin_sha256"]=Text(outer,"reviewed_host_security_pin_sha256"),
        ["outer_receipt_sha256"]=Hash(Raw(outer)),["progress_sha256"]=Hash(Raw(progress)),["progress_bytes"]=Raw(progress).Length,
        ["candidate_only"]=true,["diagnostic_only"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
        ["measurement_note"]="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION",["facts"]=Copy(progress)};

    internal static async Task CheckAsync(string root,string journalRoot,ProductionSubmissionJournal journal,string transitionPath,
        JsonObject transition,string originalManifestSha,string originalArchivePath,string originalIntentPath,
        Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,Func<SafeFileHandle,string> heldName)
    {
        // Reuse the genuinely complete four-link synthetic history generated by the old test.
        // The original runtime digest is invented evidence-only, not admitted runtime content.
        var originalManifestPath=PreparedDirectorInstalledAbortContinuationSmokeTests.Active
            ?PreparedDirectorInstalledAbortContinuationSmokeTests.OriginalManifestPath:Path.Combine(root,"recovery-original-manifest.json");
        if(!PreparedDirectorInstalledAbortContinuationSmokeTests.Active)
            File.WriteAllBytes(originalManifestPath,"invented-recovery-manifest"u8.ToArray());
        SmokeAssert.Equal(originalManifestSha,Hash(File.ReadAllBytes(originalManifestPath)),"actual prior fixture original digest");
        var profilePath=Path.Combine(root,"installed-recovery-profile.json");
        var descriptor=new JsonObject{["schema"]="picotoopet.prepared-director-installed-launch-profile/1",
            ["state"]="MEASURED_INSTALLED_LAYOUT_CANDIDATE_ONLY",["candidate_only"]=true,["runtime_readiness_verified"]=false,
            ["enrollment_allowed"]=false,["render_or_post_allowed"]=false,["runtime_manifest_path"]=originalManifestPath,
            ["runtime_manifest_sha256"]=originalManifestSha,["historical_runner_sha256"]=Pin("runner"),
            ["historical_queue_sha256"]=Pin("queue"),["historical_engine_log_sha256"]=Pin("log"),
            ["historical_terminal_receipt_sha256"]=Pin("terminal"),["launch_profile"]="standalone-gui-closed-selected-layout-v1",
            ["site_policy"]="NO_SITE_USER_OR_PTH",["base_site_policy"]="EMPTY_NO_FALLBACK"};
        Write(profilePath,descriptor);
        var profileSha=Hash(Raw(descriptor));
        var witness=Path.Combine(root,"installed-recovery-witness");
        var run=Path.Combine(witness,"candidate-run");
        Directory.CreateDirectory(Path.Combine(run,"standalone-env"));
        var module=Path.Combine(run,"standalone-env","vcruntime140.dll");
        File.WriteAllBytes(module,[1,2,3]);
        Write(Path.Combine(run,"prepared-runtime-snapshot.json"),new JsonObject{
            ["schema"]="picotoopet.prepared-runtime-installed-mirror/1",["manifest_sha256"]=profileSha,["files_count"]=1,["bytes"]=3});
        var pin=Copy(transition);pin["fresh_run_root"]=run;pin["profile_manifest_sha256"]=profileSha;Write(transitionPath,pin);
        var transitionSha=Hash(Raw(pin));
        var build=Text(pin,"build_sha256");
        var oldMarker=File.ReadAllBytes(originalArchivePath);var oldIntent=File.ReadAllBytes(originalIntentPath);
        using(var gpu=journal.AcquireGpu())
        using(var owned=journal.BeginPreparedDirectorRuntime(gpu,RunId,profileSha,null))
        {owned.MarkStartIssued();owned.RecordOwnedProcess(Child,ChildTime);}
        var markerPath=Path.Combine(journalRoot,MarkerName);var marker=File.ReadAllBytes(markerPath);
        var markerSha=Hash(marker);
        var archive=Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+RunId+".marker.json");
        var intent=Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+RunId+".receipt.json");
        var receipt=Path.Combine(witness,"outer-acceptance-private.json");
        var parentPath=Path.Combine(witness,"own-parent.json");
        var diagnosticPath=Path.Combine(run,"candidate-diagnostic.json");
        var progressPath=Path.Combine(run,"candidate-startup-progress-private.json");
        var verificationPath=Path.Combine(witness,"outer-startup-progress-verification-private.json");
        var parent=new JsonObject{["pid"]=Parent,["creation_filetime"]=ParentTime,["mode"]=PriorMode,["exe_sha256"]=build};
        var diagnostic=new JsonObject{["schema"]="picotoopet.prepared-director-runtime-diagnostic/1",["candidate_only"]=true,["stage"]="before_permit",
            ["clean_stop_verified"]=false,["guard_failed"]=true,["hresult"]=Canceled,["stdout_characters"]=0,["stderr_characters"]=0,
            ["stdout_truncated"]=false,["stderr_truncated"]=false,["no_post"]=true,["enrollment_allowed"]=false,
            ["guard_first_failure"]=new JsonObject{["schema"]="picotoopet.prepared-director-guard-failure/1",["stage"]="module_scope",
                ["hresult"]=Held,["facts"]=new JsonObject{["creation_filetime"]=ChildTime,["process_id"]=Child,
                    ["job_active"]=1,["job_total"]=1,["job_active_limit"]=1,["job_limit_terminated"]=0,["job_limit_flags"]=8200,["module_count"]=5,
                    ["observed_path"]=Path.Combine(run,"standalone-env","VCRUNTIME140.dll")}}};
        var summary=new JsonObject{["stage"]="before_permit",["clean_stop_verified"]=false,["guard_failed"]=true,["hresult"]=Canceled,
            ["stdout_characters"]=0,["stderr_characters"]=0,["stdout_truncated"]=false,["stderr_truncated"]=false,
            ["guard_first_failure"]=new JsonObject{["stage"]="module_scope",["hresult"]=Held,["fact_count"]=9}};
        var oldPin=JsonNode.Parse(File.ReadAllBytes(Text(pin,"historical_pin_path")))!.AsObject();
        var anchor=oldPin["anchor"]!.AsObject();
        var outer=new JsonObject{
            ["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_GUI_INSTALLED_PROFILE_CANDIDATE",["state"]="HELD",
            ["reviewed_host_security_pin_sha256"]=transitionSha,["reviewed_pin_and_proof_unchanged"]=true,
            ["prior_recovery_receipt_sha256"]=Text(anchor,"recovery_receipt_sha256"),["prior_archive_marker_sha256"]=Text(anchor,"archived_marker_sha256"),
            ["prior_archive_intent_sha256"]=Text(anchor,"archive_intent_sha256"),["prior_archive_unchanged"]=true,["snapshot_reuse_requested"]=false,
            ["source"]=Text(pin,"source"),["github_run_id"]=Text(pin,"github_run_id"),["build_sha256"]=build,
            ["manifest_sha256"]=profileSha,["original_runtime_manifest_sha256"]=originalManifestSha,["launch_profile"]="standalone-gui-closed-selected-layout-v1",
            ["historical_cui_equivalence_claimed"]=false,["historical_pin_sha256"]=Text(pin,"historical_pin_sha256"),
            ["terminal_outer_receipt_sha256"]=Text(pin,"terminal_outer_receipt_sha256"),["site_policy"]="NO_SITE_USER_OR_PTH",["base_site_policy"]="EMPTY_NO_FALLBACK",
            ["own_parent_pid"]=Parent,["own_child_pid"]=0,["child_creation_filetime"]=0,["runtime_run_id"]=RunId,["marker_phase_last"]="OwnedWaiting",
            ["sample_count"]=12,["child_samples"]=0,["listener_samples"]=0,["parent_endpoint_samples"]=0,["verified_child_marker"]=false,
            ["parent_exited"]=true,["child_exited"]=true,["unexpected_processes"]=new JsonArray(),["remaining_child_count"]=0,["exit_code"]=3,
            ["forced_stop"]=false,["elapsed_ms"]=300,["protected_count"]=40,["protected_unchanged"]=true,["official_payload_unchanged"]=true,
            ["fixed_ports_idle"]=true,["runtime_uncertainty_marker_absent"]=false,["no_normal_product_after"]=true,["observation_sha256"]=null,
            ["diagnostic_sha256"]=Hash(Raw(diagnostic)),["python_module_observation_sha256"]=null,["diagnostic_summary"]=summary,
            ["entry_failure_fixed"]=new JsonObject{["stage"]="owned_runtime",["hresult_hex"]="80131501"},
            ["authorized_scope_no_install_core_key_project_media_or_post"]=true,["enrollment_allowed"]=false,["runtime_readiness_verified"]=false,
            ["render_or_post_allowed"]=false,["sampling_not_sandbox"]=true,
            ["failure"]=new JsonObject{["stage"]="actual_candidate_receipt",["code"]="R9_CANDIDATE_OBSERVATION_NOT_COMPLETE",["hresult"]=Held}};
        var progress=Progress();
        var processPairs=new HashSet<(int,int)>();var portPairs=new HashSet<(int,int)>();
        var live=0;var busy=0;var callbacks=0;Action? late=null;
        void Processes(int p,int c){processPairs.Add((p,c));if(p==live||c==live)throw new InvalidDataException("synthetic live identity");}
        void Ports(int p,int c){portPairs.Add((p,c));if(p==busy||c==busy)throw new InvalidDataException("synthetic occupied endpoint");}
        void Current(){_=journal.Pending(pruneSettled:false);callbacks++;late?.Invoke();}
        void Files(JsonObject o,JsonObject p,JsonObject d,JsonObject t,JsonObject? verified=null)
        {Write(receipt,o);Write(parentPath,p);Write(diagnosticPath,d);Write(progressPath,t);Write(verificationPath,verified??Verification(o,t));}
        Task Recover(string? receiptHash=null,string? parentHash=null,string? progressHash=null,string? verificationHash=null,
            string? markerHash=null,string? descriptorHash=null,string? pinHash=null)
            =>(Task)_recover!.Invoke(null,[receipt,receiptHash??Hash(File.ReadAllBytes(receipt)),parentHash??Hash(File.ReadAllBytes(parentPath)),
                progressHash??Hash(File.ReadAllBytes(progressPath)),verificationHash??Hash(File.ReadAllBytes(verificationPath)),markerHash??markerSha,
                profilePath,descriptorHash??profileSha,transitionPath,pinHash??transitionSha,journalRoot,journal,
                (Action<int,int>)Processes,(Action<int,int>)Ports,(Action)Current,CancellationToken.None])!;
        void StillHeld(){SmokeAssert.True(File.ReadAllBytes(markerPath).AsSpan().SequenceEqual(marker)&&!File.Exists(archive)&&!File.Exists(intent),
            "exact synthetic marker retained, no archive or intent on denial");}
        async Task Reject(Func<Task> action,string reason)
        {await Deny(action,reason).ConfigureAwait(false);StillHeld();}
        async Task Change(string field,JsonNode? value)
        {
            var wrong=Copy(outer);wrong[field]=value;Files(wrong,parent,diagnostic,progress);
            await Reject(()=>Recover(),"closed installed outer field "+field).ConfigureAwait(false);
            Files(outer,parent,diagnostic,progress);
        }
        Files(outer,parent,diagnostic,progress);
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        var classify=desktop.GetType("PicotooPet.Desktop.Program")!.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static)!;
        string Classify(string[] args)=>classify.Invoke(null,[args])!.ToString()!;
        string[] command=[Mode,receipt,Hash(Raw(outer)),Hash(Raw(parent)),Hash(Raw(progress)),Hash(Raw(Verification(outer,progress))),
            markerSha,profilePath,profileSha,transitionPath,transitionSha];
        SmokeAssert.Equal("PreparedRuntimeInstalledProfileRecovery",Classify(command),"distinct exact recovery-only early route");
        SmokeAssert.Equal("Invalid",Classify(command[..^1]),"missing pin digest denied before GUI");
        SmokeAssert.Equal("Invalid",Classify([..command,"extra"]),"extra recovery argument denied");
        var malformed=(string[])command.Clone();malformed[0]=Mode.ToUpperInvariant();SmokeAssert.Equal("Invalid",Classify(malformed),"alternate switch case denied");
        malformed=(string[])command.Clone();malformed[8]=new string('0',64);SmokeAssert.Equal("Invalid",Classify(malformed),"zero profile digest denied");
        malformed=(string[])command.Clone();malformed[7]=receipt;SmokeAssert.Equal("Invalid",Classify(malformed),"receipt cannot alias profile path");
        var old=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeRecoveryProof")!
            .GetMethod("Parse",BindingFlags.NonPublic|BindingFlags.Static)!;
        await Reject(()=>{old.Invoke(null,[Raw(outer),Hash(Raw(outer)),Raw(parent),Hash(Raw(parent)),Raw(diagnostic),markerSha]);return Task.CompletedTask;},
            "old recovery parser remains closed").ConfigureAwait(false);
        await Reject(()=>Recover(receiptHash:Pin("wrong-outer")),"outer raw SHA").ConfigureAwait(false);
        await Reject(()=>Recover(parentHash:Pin("wrong-parent")),"parent raw SHA").ConfigureAwait(false);
        await Reject(()=>Recover(progressHash:Pin("wrong-progress")),"progress raw SHA").ConfigureAwait(false);
        await Reject(()=>Recover(verificationHash:Pin("wrong-verifier")),"verification raw SHA").ConfigureAwait(false);
        await Reject(()=>Recover(markerHash:Pin("wrong-marker")),"marker raw SHA").ConfigureAwait(false);
        await Reject(()=>Recover(descriptorHash:Pin("wrong-profile")),"descriptor raw SHA").ConfigureAwait(false);
        await Reject(()=>Recover(pinHash:Pin("wrong-transition")),"transition raw SHA").ConfigureAwait(false);
        await Change("own_child_pid",Child).ConfigureAwait(false);
        await Change("child_creation_filetime",ChildTime).ConfigureAwait(false);
        await Change("child_samples",1).ConfigureAwait(false);
        await Change("verified_child_marker",true).ConfigureAwait(false);
        await Change("listener_samples",1).ConfigureAwait(false);
        await Change("parent_endpoint_samples",1).ConfigureAwait(false);
        await Change("remaining_child_count",1).ConfigureAwait(false);
        await Change("forced_stop",true).ConfigureAwait(false);
        await Change("parent_exited",false).ConfigureAwait(false);
        await Change("child_exited",false).ConfigureAwait(false);
        await Change("protected_count",39).ConfigureAwait(false);
        await Change("prior_archive_unchanged",false).ConfigureAwait(false);
        await Change("render_or_post_allowed",true).ConfigureAwait(false);
        await Change("runtime_uncertainty_marker_absent",true).ConfigureAwait(false);
        await Change("historical_pin_sha256",Pin("wrong-history")).ConfigureAwait(false);
        await Change("profile_manifest_sha256",Pin("unknown-field")).ConfigureAwait(false);
        await Change("snapshot_reuse_requested",true).ConfigureAwait(false);
        await Change("scope","R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_CANDIDATE").ConfigureAwait(false);
        await Change("manifest_sha256",originalManifestSha).ConfigureAwait(false);
        await Change("unexpected_processes",new JsonArray(new JsonObject{["pid"]=Child})).ConfigureAwait(false);
        var bad=Copy(diagnostic);bad["guard_first_failure"]!["facts"]!["process_id"]=Child+1;
        var newOuter=Copy(outer);newOuter["diagnostic_sha256"]=Hash(Raw(bad));Files(newOuter,parent,bad,progress);
        await Reject(()=>Recover(),"rehashed diagnostic child contradicts marker").ConfigureAwait(false);
        bad=Copy(diagnostic);bad["guard_first_failure"]!["facts"]!["creation_filetime"]=ChildTime+1;
        newOuter["diagnostic_sha256"]=Hash(Raw(bad));Files(newOuter,parent,bad,progress);
        await Reject(()=>Recover(),"rehashed diagnostic creation contradicts marker").ConfigureAwait(false);
        bad=Copy(parent);bad["creation_filetime"]=ChildTime+1;Files(outer,bad,diagnostic,progress);
        await Reject(()=>Recover(),"parent creation cannot follow child").ConfigureAwait(false);
        bad=Copy(progress);bad["offsets_ms"]!["g_flushed"]=130;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"rehashed progress cannot imply G").ConfigureAwait(false);
        bad=Copy(progress);bad["offsets_ms"]!["waiting_received"]=130;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"rehashed progress cannot imply WAIT").ConfigureAwait(false);
        bad=Copy(progress);bad["offsets_ms"]!["child_exit_confirmed"]=null;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"synthetic default child_exited cannot replace actual exit milestone").ConfigureAwait(false);
        bad=Copy(progress);bad["offsets_ms"]!["listener_observed"]=130;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"listener observation not before-permit recovery").ConfigureAwait(false);
        bad=Copy(progress);bad["offsets_ms"]!["marker_retired"]=145;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"marker retirement contradicts retained marker").ConfigureAwait(false);
        bad=Copy(progress);bad["deadline_cancellation_requested"]=true;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"deadline cancellation contradicts before-permit guard stop").ConfigureAwait(false);
        bad=Copy(progress);bad["caller_cancellation_requested"]=true;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"caller cancellation contradicts before-permit guard stop").ConfigureAwait(false);
        bad=Copy(progress);bad["guard_check"]!["post_g"]!["count"]=1;Files(outer,parent,diagnostic,bad);
        await Reject(()=>Recover(),"post-G counters denied").ConfigureAwait(false);
        var mismatch=Verification(outer,progress);mismatch["facts"]!["offsets_ms"]!["cleanup_finished"]=161;Files(outer,parent,diagnostic,progress,mismatch);
        await Reject(()=>Recover(),"rehashed verifier facts mismatch").ConfigureAwait(false);
        Files(outer,parent,diagnostic,progress);
        var rawOuter=Encoding.UTF8.GetString(Raw(outer));
        var duplicate=Encoding.UTF8.GetBytes(rawOuter.Replace("\"state\":\"HELD\"","\"state\":\"HELD\",\"state\":\"HELD\"",StringComparison.Ordinal));
        SmokeAssert.True(duplicate.Length>Raw(outer).Length,"constructed duplicate outer");
        File.WriteAllBytes(receipt,duplicate);var duplicateVerifier=Verification(outer,progress);duplicateVerifier["outer_receipt_sha256"]=Hash(duplicate);Write(verificationPath,duplicateVerifier);
        await Reject(()=>Recover(),"duplicate outer even with correct digest").ConfigureAwait(false);Files(outer,parent,diagnostic,progress);
        var completed=Path.Combine(Path.GetDirectoryName(transitionPath)!,"completed-diagnostic.json");var originalCompleted=File.ReadAllBytes(completed);
        File.WriteAllBytes(completed,[7,7,7]);try{await Reject(()=>Recover(),"tampered sixth proof directory content").ConfigureAwait(false);}
        finally{File.WriteAllBytes(completed,originalCompleted);}
        var extra=Path.Combine(Path.GetDirectoryName(transitionPath)!,"unlisted.json");File.WriteAllText(extra,"synthetic");
        try{await Reject(()=>Recover(),"closed six proof membership").ConfigureAwait(false);}finally{File.Delete(extra);}
        live=Child;try{await Reject(()=>Recover(),"live internal child denied despite zero outer child").ConfigureAwait(false);}finally{live=0;}
        live=17002;try{await Reject(()=>Recover(),"live final historical child denied").ConfigureAwait(false);}finally{live=0;}
        busy=Parent;try{await Reject(()=>Recover(),"current endpoint active").ConfigureAwait(false);}finally{busy=0;}
        busy=16001;try{await Reject(()=>Recover(),"historical endpoint active").ConfigureAwait(false);}finally{busy=0;}
        foreach(var leaf in UnexpectedObservations)
        {
            var unexpected=Path.Combine(run,leaf);File.WriteAllText(unexpected,"invented unexpected observation");
            try{await Reject(()=>Recover(),"actual observation file contradicts unpermitted runtime").ConfigureAwait(false);
                SmokeAssert.Equal("invented unexpected observation",File.ReadAllText(unexpected),"unexpected observation retained");}
            finally{File.Delete(unexpected);}
        }
        using(var busyGpu=new FileStream(Path.Combine(journalRoot,"gpu.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            await Reject(()=>Recover(),"actual held GPU journal lock blocks recovery").ConfigureAwait(false);
        var flux=Path.Combine(journalRoot,"flux-draft-in-progress.json");File.WriteAllText(flux,"invented unknown runtime");
        try{await Reject(()=>Recover(),"flux precedence").ConfigureAwait(false);SmokeAssert.Equal("invented unknown runtime",File.ReadAllText(flux),"flux not touched");}
        finally{File.Delete(flux);}
        var priorJournals=Directory.GetFiles(journalRoot,"*.submission.json").ToHashSet(StringComparer.Ordinal);
        journal.Save(new ProductionSubmission("synthetic-installed-pending","synthetic-task",Pin("pending-plan"),Pin("pending-graph"),"Submitting",null));
        var added=Directory.GetFiles(journalRoot,"*.submission.json").Single(path=>!priorJournals.Contains(path));
        var pending=File.ReadAllBytes(added);
        try{await Reject(()=>Recover(),"pending submission precedence").ConfigureAwait(false);
            SmokeAssert.True(pending.AsSpan().SequenceEqual(File.ReadAllBytes(added)),"pending record unchanged");}
        finally{File.Delete(added);}
        callbacks=0;var changedMarker="invented late different marker"u8.ToArray();late=()=>{if(callbacks==2)File.WriteAllBytes(markerPath,changedMarker);};
        try{await Deny(()=>Recover(),"second current callback late marker drift").ConfigureAwait(false);
            SmokeAssert.True(File.ReadAllBytes(markerPath).AsSpan().SequenceEqual(changedMarker)&&!File.Exists(archive)&&!File.Exists(intent),"late drift preserved, no archival");}
        finally{late=null;File.WriteAllBytes(markerPath,marker);}
        callbacks=0;processPairs.Clear();portPairs.Clear();
        await Recover().ConfigureAwait(false);
        SmokeAssert.Equal(2,callbacks,"existing journal CAS two current proof callbacks");
        SmokeAssert.True(processPairs.Contains((Parent,Child))&&portPairs.Contains((Parent,Child))
            &&processPairs.Contains((17001,17002))&&portPairs.Contains((17001,17002)),"diagnostic and exact historical process pairs checked");
        SmokeAssert.True(!File.Exists(markerPath)&&File.ReadAllBytes(archive).AsSpan().SequenceEqual(marker),"actual temp old marker archived byte-identically");
        var archivedIntent=JsonNode.Parse(File.ReadAllBytes(intent))!.AsObject();
        SmokeAssert.Equal(profileSha,Text(archivedIntent,"manifest_sha256"),"archive binds new profile digest");
        SmokeAssert.Equal(Child,archivedIntent["child_pid"]!.GetValue<int>(),"archive derives internal diagnostic child, not fabricated outer PID");
        SmokeAssert.True(archivedIntent["prior_guard_failed"]!.GetValue<bool>()&&!archivedIntent["prior_clean_stop_verified"]!.GetValue<bool>()
            &&!archivedIntent["render_or_post_allowed"]!.GetValue<bool>(),"prior failure and no authority retained");
        SmokeAssert.True(File.ReadAllBytes(originalArchivePath).AsSpan().SequenceEqual(oldMarker)&&File.ReadAllBytes(originalIntentPath).AsSpan().SequenceEqual(oldIntent),
            "old archived history is unchanged");
        await Deny(()=>Recover(),"repeat cannot overwrite archive").ConfigureAwait(false);
        SmokeAssert.True(!File.Exists(markerPath)&&File.ReadAllBytes(archive).AsSpan().SequenceEqual(marker),"repeat retains archive");
        if(PreparedDirectorInstalledRecoveredSuccessorSmokeTests.Active)
            await PreparedDirectorInstalledRecoveredSuccessorSmokeTests.CheckAsync(root,journalRoot,journal,profilePath,transitionPath,
                receipt,parentPath,diagnosticPath,progressPath,verificationPath,archive,intent,verify,registry,heldName).ConfigureAwait(false);
    }
}
