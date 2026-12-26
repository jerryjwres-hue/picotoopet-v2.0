using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Synthetic private TEMP journal only. No executable launch, actual profile,
// production data, runtime, live GPU lease, provider, or network request.
internal static class PreparedDirectorTerminalDiagnosticDispositionSmokeTests
{
    private const string Prefix="prepared-director-runtime-terminal-disposition-";
    private const string MarkerLeaf="prepared-director-runtime-in-progress.json";
    private const string PriorId="11111111-2222-3333-4444-555555555551";
    private const string RunId="11111111-2222-3333-4444-555555555552";
    private const int Parent=19001,Child=19002,Unexpected1=19003,Unexpected2=19004;
    private const long Created=134000000000000000;
    private const string Source="1111111111111111111111111111111111111111",Workflow="123456";
    private const string Mode="--p0-prepared-runtime-installed-profile-abort-continuation";
    private const string Profile="standalone-gui-closed-selected-layout-v1";
    private const string Scope="R9_OFFICIAL_ISOLATED_CONTROLLED_GUI_INSTALLED_ABORT_CONTINUATION";
    private const string ProofSchema="picotoopet.prepared-director-terminal-diagnostic-disposition/1";
    private static readonly string[] Authority=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static MethodInfo? _parse,_quarantine;
    private static string H(string label)=>ProductionSubmissionJournal.Hash("synthetic-terminal-"+label);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Raw(JsonNode node)=>CanonicalJson.Serialize(node);
    private static JsonObject Read(byte[] bytes)=>JsonNode.Parse(bytes)!.AsObject();
    private static string S(JsonObject obj,string field)=>obj[field]!.GetValue<string>();
    private static void Flags(JsonObject row,string[] names,bool value){foreach(var name in names)row[name]=value;}
    private static void Hashes(JsonObject row,string[] names){foreach(var name in names)row[name]=H(name);}
    private static bool IsDenial(Exception error)=>error is InvalidDataException or ProductionWorkerException or IOException
        or UnauthorizedAccessException or JsonException or ObjectDisposedException;
    private static void Deny(Action action,string why)
    {
        try{action();}
        catch(TargetInvocationException error)when(error.InnerException is not null&&IsDenial(error.InnerException)){return;}
        catch(Exception error)when(IsDenial(error)){return;}
        throw new InvalidOperationException("TERMINAL_DIAGNOSTIC_DISPOSITION_ACCEPTED_INVALID: "+why);
    }
    internal static void Run()
    {
        var core=typeof(ProductionSubmissionJournal).Assembly;
        var type=core.GetType("PicotooPet.Desktop.Core.Production.PreparedDirectorTerminalDiagnosticDisposition");
        _parse=type?.GetMethod("Parse",BindingFlags.NonPublic|BindingFlags.Static);
        _quarantine=typeof(ProductionSubmissionJournal).GetMethod("QuarantinePreparedDirectorTerminalDiagnostic",BindingFlags.NonPublic|BindingFlags.Instance);
        SmokeAssert.True(_parse is not null&&_quarantine is not null,
            "PREPARED_DIRECTOR_TERMINAL_DIAGNOSTIC_DISPOSITION_RED: exact terminal quarantine absent");
        try{CheckPositive();CheckProofDenials();CheckCurrentDenials();CheckCrashAndReplay();CheckReviewedProvenanceAndLegacy();CheckLateSettledInsertion();}
        finally{_parse=null;_quarantine=null;}
    }
    private sealed class Fixture:IDisposable
    {
        internal readonly string Root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"synthetic-terminal-disposition-"+Guid.NewGuid().ToString("N")));
        internal readonly string JournalRoot,Marker,Archive,Intent,OldUsePath,NewUsePath,FreshRoot;
        internal readonly ProductionSubmissionJournal Journal;
        internal readonly byte[] Original,OldUse,NewUse;
        internal readonly (string FileName,string Sha256)[] ExpectedSettled;
        internal readonly JsonObject Outer,ParentReceipt,Precheck,Verifier,Mirror,ContinuationPin,Proof;
        internal Fixture()
        {
            JournalRoot=Path.Combine(Root,"journal");Directory.CreateDirectory(JournalRoot);Journal=new(JournalRoot);
            for(var i=0;i<28;i++)
            {
                var row=new ProductionSubmission("synthetic-baseline-job-"+i,"synthetic-task",H("baseline-plan-"+i),H("baseline-graph-"+i),"Settled",null);
                File.WriteAllBytes(Path.Combine(JournalRoot,ProductionSubmissionJournal.Hash(row.JobId+"\n"+row.TaskId)+".submission.json"),
                    JsonSerializer.SerializeToUtf8Bytes(row));
            }
            ExpectedSettled=Directory.GetFiles(JournalRoot,"*.submission.json").OrderBy(static path=>path,StringComparer.Ordinal)
                .Select(path=>(Path.GetFileName(path),Hash(File.ReadAllBytes(path)))).ToArray();
            Marker=Path.Combine(JournalRoot,MarkerLeaf);Archive=Path.Combine(JournalRoot,Prefix+RunId+".marker.json");
            Intent=Path.Combine(JournalRoot,Prefix+RunId+".receipt.json");
            using(var gpu=Journal.AcquireGpu())
            using(var prior=Journal.BeginPreparedDirectorRuntime(gpu,PriorId,H("profile"),null))
            {prior.MarkStartIssued();prior.RecordOwnedProcess(18002,Created-100);}
            var priorEvidence=new PreparedDirectorRuntimeCandidateRecovery(PriorId,H("profile"),H("old-build"),
                18001,Created-200,18002,Created-100,Hash(File.ReadAllBytes(Marker)),H("failed_prior_outer_receipt_sha256"),
                H("old-parent"),H("old-diagnostic"));
            // Actual old journal CAS and two actual durable one-use reservations.
            // No previous or current runtime was ever started.
            Journal.ReconcilePreparedDirectorCandidateRuntime(priorEvidence,()=>{_=Journal.Pending(pruneSettled:false);});
            var archived=Path.Combine(JournalRoot,"prepared-director-runtime-reconciled-"+PriorId+".receipt.json");
            var archiveIntentSha=Hash(File.ReadAllBytes(archived));var oldRoot=Path.Combine(Root,"installed-recovered-successor-"+PriorId,"candidate-run");
            using(var gpu=Journal.AcquireGpu())
            {
                OldUse=Journal.ReserveInstalledRecoveredSuccessor(gpu,priorEvidence,H("old-pin"),H("predecessor-build"),oldRoot,
                    archiveIntentSha,H("installed_recovery_outer_sha256"));
                FreshRoot=Path.Combine(Root,"installed-abort-continuation-"+Hash(OldUse),"candidate-run");
                ContinuationPin=new JsonObject{
                    ["schema"]="picotoopet.prepared-director-installed-profile-abort-continuation/1",["candidate_only"]=true,
                    ["profile_manifest_path"]=Path.Combine(Root,"profile.json"),["profile_manifest_sha256"]=H("profile"),
                    ["original_manifest_sha256"]=H("original"),["build_sha256"]=H("build"),["source"]=Source,["github_run_id"]=Workflow,
                    ["fresh_run_root"]=FreshRoot,["consumed_successor_pin_path"]=Path.Combine(Root,"previous-pin.json"),
                    ["aborted_outer_receipt_path"]=Path.Combine(Root,"previous-outer.json"),["partial_observation_path"]=Path.Combine(Root,"partial.json"),
                    ["post_observation_path"]=Path.Combine(Root,"post.json"),["consumed_successor_pin_sha256"]=H("old-pin"),
                    ["consumed_use_sha256"]=Hash(OldUse),["aborted_outer_receipt_sha256"]=H("original_aborted_outer_sha256")};
                Hashes(ContinuationPin,["aborted_parent_receipt_sha256","aborted_precheck_sha256","aborted_progress_verification_sha256","partial_observation_sha256","post_observation_sha256"]);
                Flags(ContinuationPin,Authority,false);
                NewUse=Journal.ReserveInstalledAbortContinuation(gpu,PriorId,Hash(OldUse),H("original_aborted_outer_sha256"),
                    Hash(Raw(ContinuationPin)),H("profile"),H("build"),FreshRoot);
                using var marker=Journal.BeginPreparedDirectorRuntime(gpu,RunId,H("profile"),null);
                marker.MarkStartIssued();marker.RecordOwnedProcess(Child,Created+10);
            }
            OldUsePath=Journal.InstalledSuccessorIntentPath(PriorId);NewUsePath=Journal.InstalledAbortContinuationIntentPath(PriorId);
            Original=File.ReadAllBytes(Marker);
            Outer=new JsonObject{
                ["scope"]=Scope,["state"]="HELD",["reviewed_host_security_pin_sha256"]=Hash(Raw(ContinuationPin)),
                ["failed_prior_run_id"]=PriorId,["failed_prior_archive_marker_sha256"]=priorEvidence.MarkerSha256,
                ["failed_prior_archive_intent_sha256"]=archiveIntentSha,["original_consumed_use_sha256"]=Hash(OldUse),
                ["continuation_use_state"]="VERIFIED_CONSUMED_NO_AUTHORITY",["continuation_use_sha256"]=Hash(NewUse),
                ["source"]=Source,["github_run_id"]=Workflow,["build_sha256"]=H("build"),["manifest_sha256"]=H("profile"),
                ["original_runtime_manifest_sha256"]=H("original"),["launch_profile"]=Profile,["site_policy"]="NO_SITE_USER_OR_PTH",
                ["base_site_policy"]="EMPTY_NO_FALLBACK",["own_parent_pid"]=Parent,["own_child_pid"]=Child,
                ["child_creation_filetime"]=Created+10,["runtime_run_id"]=RunId,["marker_phase_last"]="OwnedWaiting",
                ["sample_count"]=31,["child_samples"]=4,["listener_samples"]=0,["parent_endpoint_samples"]=0,
                ["remaining_child_count"]=null,["exit_code"]=-1,["elapsed_ms"]=120000,["protected_count"]=40,
                ["product_historical_blocker_state"]="ABSENT",["product_historical_blocker"]=null,
                ["failure"]=new JsonObject{["stage"]="watchdog",["code"]="R9_UNEXPECTED_GRANDCHILD",["hresult"]=unchecked((int)0x80131501)},
                ["unexpected_processes"]=new JsonArray(
                    Unexpected(Unexpected1,"pythonw.exe",Created+20,null),Unexpected(Unexpected2,"WerFault.exe",Created+21,H("untrusted-image"))),
                ["historical_blockers"]=new JsonArray(new JsonObject{["classification"]="HISTORICAL_PARENT_ROW",["expected_pid"]=Child,
                    ["expected_creation_filetime"]=Created+10,["observed_pid"]=Unexpected1,["observed_parent_pid"]=Child,
                    ["observed_creation_filetime"]=null,["observed_toolhelp_basename"]="pythonw.exe",["image_basename"]=null,["image_path_sha256"]=null,["query_hresult"]=null})};
            Hashes(Outer,["failed_transition_pin_sha256","failed_prior_outer_receipt_sha256","installed_recovery_outer_sha256",
                "original_aborted_outer_sha256","partial_observation_sha256","post_observation_sha256","prior_recovery_receipt_sha256",
                "prior_archive_marker_sha256","prior_archive_intent_sha256","historical_pin_sha256","terminal_outer_receipt_sha256"]);
            Flags(Outer,["reviewed_pin_and_proof_unchanged","continuation_use_verified","historical_census_verified","prior_archive_unchanged",
                "verified_child_marker","parent_exited","child_exited","forced_stop","protected_unchanged","official_payload_unchanged","fixed_ports_idle",
                "authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"],true);
            Flags(Outer,[..Authority,"remaining_census_verified","snapshot_reuse_requested","historical_cui_equivalence_claimed",
                "runtime_uncertainty_marker_absent","no_normal_product_after"],false);
            foreach(var key in new[]{"observation_sha256","diagnostic_sha256","python_module_observation_sha256","diagnostic_summary","entry_failure_fixed"})Outer[key]=null;
            ParentReceipt=new JsonObject{["pid"]=Parent,["creation_filetime"]=Created,["mode"]=Mode,["exe_sha256"]=H("build")};
            Precheck=new JsonObject{["scope"]="R9_OFFICIAL_EXACT_GUI_INSTALLED_ABORT_CONTINUATION",["source"]=Source,["run"]=Workflow,
                ["exe_sha256"]=H("build"),["runtime_candidate_manifest_sha256"]=H("original"),["installed_launch_profile_sha256"]=H("profile"),
                ["current"]="synthetic-current",["rollback"]="synthetic-rollback",["protected_count"]=40,["journal_count"]=28,
                ["failed_prior_run_id"]=PriorId};
            Hashes(Precheck,["official_verification_receipt_sha256","completed_history_pin_sha256","completed_history_outer_sha256","completed_history_progress_sha256",
                "prior_runtime_marker_sha256","prior_clean_stop_outer_receipt_sha256","prior_clean_stop_parent_receipt_sha256","prior_clean_stop_diagnostic_sha256",
                "recent_clean_stop_outer_receipt_sha256","recent_startup_progress_sha256","latest_clean_stop_outer_receipt_sha256",
                "latest_startup_progress_sha256","latest_bootstrap_progress_sha256","recovery_receipt_sha256"]);
            foreach(var key in new[]{"reviewed_host_security_pin_sha256","failed_transition_pin_sha256","failed_prior_outer_receipt_sha256",
                "failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256","installed_recovery_outer_sha256","original_consumed_use_sha256",
                "original_aborted_outer_sha256","partial_observation_sha256","post_observation_sha256"})Precheck[key]=Outer[key]!.DeepClone();
            Precheck["completed_history_pin_sha256"]=Outer["historical_pin_sha256"]!.DeepClone();
            Precheck["completed_history_outer_sha256"]=Outer["terminal_outer_receipt_sha256"]!.DeepClone();
            Precheck["prior_runtime_marker_sha256"]=Outer["prior_archive_marker_sha256"]!.DeepClone();
            Precheck["recovery_receipt_sha256"]=Outer["prior_recovery_receipt_sha256"]!.DeepClone();
            Flags(Precheck,["fixed_ports_idle","continuation_use_absent_before_start","candidate_only","no_install","no_post"],true);Flags(Precheck,Authority,false);
            Verifier=new JsonObject{["schema"]="picotoopet.prepared-director-outer-startup-progress-verification/1",
                ["state"]="HELD_PROCESS_CLOSURE_UNVERIFIED",["source"]=Source,["github_run_id"]=Workflow,["build_sha256"]=H("build"),
                ["manifest_sha256"]=H("profile"),["reviewed_host_security_pin_sha256"]=Hash(Raw(ContinuationPin)),["outer_receipt_sha256"]=Hash(Raw(Outer)),
                ["progress_sha256"]=null,["progress_bytes"]=null,["facts"]=null,["candidate_only"]=true,["diagnostic_only"]=true,
                ["measurement_note"]="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION"};Flags(Verifier,Authority,false);
            Mirror=new JsonObject{["schema"]="picotoopet.prepared-runtime-installed-mirror/1",["manifest_sha256"]=H("profile"),
                ["bytes"]=12000L,["files_count"]=5};
            Proof=new JsonObject{["schema"]=ProofSchema,["decision"]="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY",["run_id"]=RunId,
                ["predecessor_run_id"]=PriorId,["profile_manifest_sha256"]=H("profile"),["original_manifest_sha256"]=H("original"),
                ["build_sha256"]=H("build"),["source"]=Source,["github_run_id"]=Workflow,["fresh_run_root"]=FreshRoot,
                ["marker_sha256"]=Hash(Original),["original_consumed_use_sha256"]=Hash(OldUse),["continuation_use_sha256"]=Hash(NewUse),
                ["owner_decision_sha256"]=H("separate-explicit-owner-decision"),["current_observation_sha256"]=H("separate-current-observation"),
                ["historical_evidence_sha256"]=H("held-historical-evidence"),["candidate_only"]=true,["no_post"]=true,["forced_stop"]=true,
                ["prior_clean_stop_verified"]=false,["prior_closure_verified"]=false,["successor_allowed"]=false};
            Proof["parent_pid"]=Parent;Proof["parent_creation_filetime"]=Created;Proof["child_pid"]=Child;Proof["child_creation_filetime"]=Created+10;
            Proof["prior_successor_pin_sha256"]=H("old-pin");
            foreach(var key in new[]{"failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256","installed_recovery_outer_sha256","original_aborted_outer_sha256"})Proof[key]=Outer[key]!.DeepClone();
            var baseline=new JsonArray();foreach(var row in ExpectedSettled)baseline.Add(new JsonObject{["filename"]=row.FileName,["sha256"]=row.Sha256});
            Proof["settled_baseline_sha256"]=Hash(Raw(baseline));
            Flags(Proof,Authority,false);
            Directory.CreateDirectory(FreshRoot);
        }
        private static JsonObject Unexpected(int pid,string name,long creation,string? imageSha)=>new(){
            ["pid"]=pid,["parent"]=Child,["name"]=name,["observed_cim_creation_filetime"]=creation,
            ["observed_cim_image_path_sha256"]=imageSha,["classification"]="UNEXPECTED_OWN_TREE_ROW"};
        internal object Parse(Action<JsonObject>? change=null,bool badDigest=false)
        {
            // Rebind raw digests after semantic mutations, so a mere hash check
            // cannot satisfy the denial tests.
            var proof=Proof.DeepClone().AsObject();Verifier["outer_receipt_sha256"]=Hash(Raw(Outer));
            proof["outer_receipt_sha256"]=Hash(Raw(Outer));proof["parent_receipt_sha256"]=Hash(Raw(ParentReceipt));
            proof["precheck_sha256"]=Hash(Raw(Precheck));proof["progress_verification_sha256"]=Hash(Raw(Verifier));
            proof["mirror_marker_sha256"]=Hash(Raw(Mirror));proof["continuation_pin_sha256"]=Hash(Raw(ContinuationPin));
            change?.Invoke(proof);var bytes=Raw(proof);
            return _parse!.Invoke(null,[bytes,badDigest?H("wrong-proof"):Hash(bytes),Raw(Outer),Raw(ParentReceipt),
                Raw(Precheck),Raw(Verifier),Raw(Mirror),Raw(ContinuationPin)])!;
        }
        internal void Quarantine(object evidence,Action? current=null)
            =>_quarantine!.Invoke(Journal,[evidence,ExpectedSettled,current??(()=>{_=Journal.Pending(pruneSettled:false);})]);
        internal void RequireHeld()
        {
            SmokeAssert.True(File.ReadAllBytes(Marker).AsSpan().SequenceEqual(Original)&&!File.Exists(Archive)&&!File.Exists(Intent),
                "denial leaves original marker, no disposition pair");
            SmokeAssert.True(File.ReadAllBytes(OldUsePath).AsSpan().SequenceEqual(OldUse)&&File.ReadAllBytes(NewUsePath).AsSpan().SequenceEqual(NewUse),
                "both durable uses unchanged");
        }
        public void Dispose()
        {
            var parent=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if(!string.Equals(Path.GetDirectoryName(Root),parent,StringComparison.OrdinalIgnoreCase)
                ||!Path.GetFileName(Root).StartsWith("synthetic-terminal-disposition-",StringComparison.Ordinal))throw new InvalidOperationException("synthetic cleanup root mismatch");
            Directory.Delete(Root,recursive:true);
        }
    }

    private static void CheckPositive()
    {
        using var f=new Fixture();var proof=f.Parse();var calls=0;
        Deny(()=>{using var _=f.Journal.AcquireGpu();},"ordinary lease before disposition");
        f.Quarantine(proof,()=>{calls++;_=f.Journal.Pending(pruneSettled:false);SmokeAssert.True(File.Exists(f.Marker),"current callback before commit");});
        SmokeAssert.Equal(2,calls,"two current callbacks under exclusive GPU, outside journal lock");
        SmokeAssert.True(!File.Exists(f.Marker)&&File.ReadAllBytes(f.Archive).AsSpan().SequenceEqual(f.Original)
            &&File.ReadAllBytes(f.OldUsePath).AsSpan().SequenceEqual(f.OldUse)&&File.ReadAllBytes(f.NewUsePath).AsSpan().SequenceEqual(f.NewUse),"archive preserves exact marker and both consumed uses");
        var receipt=Read(File.ReadAllBytes(f.Intent));
        SmokeAssert.Equal("CANDIDATE_TERMINAL_QUARANTINE_INTENT_NO_AUTHORITY",S(receipt,"state"),"distinct terminal-only state");
        SmokeAssert.Equal(Hash(f.Original),S(receipt,"marker_sha256"),"raw marker hash");
        SmokeAssert.Equal(Hash(f.OldUse),S(receipt,"original_consumed_use_sha256"),"old use binding");
        SmokeAssert.Equal(Hash(f.NewUse),S(receipt,"continuation_use_sha256"),"new use binding");
        SmokeAssert.Equal(H("separate-explicit-owner-decision"),S(receipt,"owner_decision_sha256"),"decision binding not authority");
        SmokeAssert.True(receipt["forced_stop"]!.GetValue<bool>()&&!receipt["prior_clean_stop_verified"]!.GetValue<bool>()
            &&!receipt["prior_closure_verified"]!.GetValue<bool>()&&!receipt["successor_allowed"]!.GetValue<bool>()
            &&Authority.All(key=>!receipt[key]!.GetValue<bool>()),"forced and unresolved historical disposition, no readiness or retry");
        Deny(()=>f.Quarantine(proof),"one disposition only");
        using var gpu=f.Journal.AcquireGpu(); // Other existing work still uses ordinary gate and separate authority.
        Deny(()=>f.Journal.RequireInstalledArchiveLineage(gpu,H("profile"),null),"same lineage not a fresh initial admission");
        Deny(()=>f.Journal.RequireInstalledSuccessorAvailable(gpu,H("profile"),PriorId),"same lineage not a successor");
        Deny(()=>f.Journal.RequireInstalledAbortContinuation(gpu,H("profile"),PriorId,Hash(f.OldUse)),"same lineage not recursive continuation");
        f.Journal.RequireInstalledArchiveLineage(gpu,H("unrelated-profile"),null);
        // Even if both prior consumed uses and old archive were removed
        // out-of-band, the distinct terminal pair retains same-profile denial.
        File.Delete(f.OldUsePath);File.Delete(f.NewUsePath);
        File.Delete(Path.Combine(f.JournalRoot,"prepared-director-runtime-reconciled-"+PriorId+".marker.json"));
        File.Delete(Path.Combine(f.JournalRoot,"prepared-director-runtime-reconciled-"+PriorId+".receipt.json"));
        Deny(()=>f.Journal.RequireInstalledArchiveLineage(gpu,H("profile"),null),"retained terminal pair prevents fresh repin after older evidence removed");
        f.Journal.RequireInstalledArchiveLineage(gpu,H("unrelated-profile"),null);
    }
    private static void CheckReviewedProvenanceAndLegacy()
    {
        using var f=new Fixture();var evidence=f.Parse();f.Quarantine(evidence);
        var failures=new List<string>();
        void Check(Action test,string name)
        {
            try{test();}
            catch(InvalidOperationException){failures.Add(name);}
        }
        var indexMethod=evidence.GetType().GetMethod("ParseIntent",BindingFlags.NonPublic|BindingFlags.Static)!;
        var index=indexMethod.Invoke(null,[File.ReadAllBytes(f.Intent)])!;
        // Controlled TEMP restoration constructs the exact dangerous case:
        // receipt-only deserialization, original marker and both uses intact,
        // no existing archive or intent to make a replay fail incidentally.
        File.Move(f.Archive,f.Marker);File.Delete(f.Intent);
        var calls=0;
        Check(()=>{
            Deny(()=>f.Quarantine(index,()=>calls++),"receipt-only evidence must not mutate");
            SmokeAssert.Equal(0,calls,"receipt-only rejected before any current callback");
            f.RequireHeld();
        },"receipt-only provenance");
        // On the old defective implementation the receipt-only attempt may
        // have archived the synthetic marker again. Continue to independently
        // witness the legacy admission defect in the same RED invocation.
        if(File.Exists(f.Marker))f.Quarantine(evidence);
        using var gpu=f.Journal.AcquireGpu();
        const string freshRun="11111111-2222-3333-4444-555555555553";
        foreach(var digest in new[]{H("profile"),H("original")})
        {
            Check(()=>Deny(()=>{using var _=f.Journal.BeginPreparedDirectorRuntime(gpu,freshRun,digest,null);},
                "candidate Begin must honor terminal lineage"),"legacy candidate Begin "+digest);
            Check(()=>Deny(()=>f.Journal.RequireInstalledArchiveLineage(gpu,digest,null),
                "installed lineage must honor both terminal manifest digests"),"both manifest digests "+digest);
        }
        // Early API is a prerequisite for future caller wiring; no caller or
        // runtime is exercised here. Never silently skip absent API on GREEN.
        var early=typeof(ProductionSubmissionJournal).GetMethod("RequireCandidateRuntimeAdmission",BindingFlags.NonPublic|BindingFlags.Instance);
        Check(()=>{
            SmokeAssert.True(early is not null,"explicit pre-copy candidate gate missing");
            foreach(var digest in new[]{H("profile"),H("original")})
                Deny(()=>early!.Invoke(f.Journal,[gpu,digest]),"early gate denies terminal manifest");
            early!.Invoke(f.Journal,[gpu,H("unrelated-profile")]);
        },"early candidate gate");
        using(var other=f.Journal.BeginPreparedDirectorRuntime(gpu,freshRun,H("unrelated-profile"),null)){}
        // A production-bound revision still follows the existing distinct
        // journal path; this synthetic Prepared intent is immediately disposed.
        using(var prod=f.Journal.BeginPreparedDirectorRuntime(gpu,freshRun,H("original"),H("synthetic-revision"))){}
        SmokeAssert.True(!File.Exists(f.Marker)&&File.ReadAllBytes(f.Archive).AsSpan().SequenceEqual(f.Original),
            "unrelated and revision-bound Prepared lifecycles preserve terminal pair");
        SmokeAssert.True(failures.Count==0,"PREPARED_DIRECTOR_TERMINAL_REVIEW_RED: "+string.Join("; ",failures));
    }
    private static void CheckProofDenials()
    {
        using var f=new Fixture();
        Deny(()=>f.Parse(badDigest:true),"pin digest");f.RequireHeld();
        var wrongBaseline=f.Parse(row=>row["settled_baseline_sha256"]=H("wrong-settled-baseline"));
        Deny(()=>f.Quarantine(wrongBaseline),"unapproved settled filename/hash commitment");f.RequireHeld();
        foreach(var key in new[]{"marker_sha256","original_consumed_use_sha256","continuation_use_sha256","owner_decision_sha256",
            "current_observation_sha256","historical_evidence_sha256"})
        {Deny(()=>f.Parse(row=>row[key]=new string('0',64)),"zero "+key);f.RequireHeld();}
        foreach(var key in Authority.Concat(["prior_clean_stop_verified","prior_closure_verified","successor_allowed"]))
        {Deny(()=>f.Parse(row=>row[key]=true),"false authority "+key);f.RequireHeld();}
        Deny(()=>f.Parse(row=>row["decision"]="RETRY"),"wrong decision");
        Deny(()=>f.Parse(row=>row["candidate_only"]=false),"not candidate");
        Deny(()=>f.Parse(row=>row["fresh_run_root"]=Path.Combine(f.Root,"elsewhere","candidate-run")),"different future/retained root");
        Deny(()=>f.Parse(row=>row["fresh_run_root"]=Path.Combine(f.Root,"..","alias","candidate-run")),"root alias");
        Deny(()=>f.Parse(row=>row["unexpected_extra"]=true),"closed decision schema");
        foreach(var (key,value) in new (string,JsonNode?)[]{
            ("state",JsonValue.Create("PASS")),("forced_stop",JsonValue.Create(false)),("remaining_census_verified",JsonValue.Create(true)),
            ("remaining_child_count",JsonValue.Create(0)),("exit_code",JsonValue.Create(0)),("verified_child_marker",JsonValue.Create(false)),
            ("marker_phase_last",JsonValue.Create("Prepared")),("runtime_uncertainty_marker_absent",JsonValue.Create(true)),
            ("listener_samples",JsonValue.Create(1)),("diagnostic_sha256",JsonValue.Create(H("fabricated"))),("no_normal_product_after",JsonValue.Create(true)),
            ("unexpected_processes",new JsonArray()),("observation_sha256",JsonValue.Create(H("fabricated"))),("runtime_readiness_verified",JsonValue.Create(true))})
        {
            var old=f.Outer[key]?.DeepClone();f.Outer[key]=value;
            Deny(()=>f.Parse(),"outer terminal fact "+key);f.Outer[key]=old;f.RequireHeld();
        }
        var row=f.Outer["unexpected_processes"]!.AsArray()[0]!.AsObject();
        row["parent"]=Parent;Deny(()=>f.Parse(),"unexpected row unbound");row["parent"]=Child;
        row["observed_cim_image_path_sha256"]="not-a-digest";Deny(()=>f.Parse(),"malformed optional image digest");row["observed_cim_image_path_sha256"]=null;
        f.ParentReceipt["pid"]=Parent+99;Deny(()=>f.Parse(),"wrong parent");f.ParentReceipt["pid"]=Parent;
        f.ParentReceipt["mode"]="--normal";Deny(()=>f.Parse(),"wrong historical executable mode");f.ParentReceipt["mode"]=Mode;
        f.Precheck["no_post"]=false;Deny(()=>f.Parse(),"prior scope");f.Precheck["no_post"]=true;
        f.Verifier["state"]="VERIFIED_DIAGNOSTIC_ONLY";Deny(()=>f.Parse(),"fabricated verifier");f.Verifier["state"]="HELD_PROCESS_CLOSURE_UNVERIFIED";
        f.Mirror["manifest_sha256"]=H("other-profile");Deny(()=>f.Parse(),"foreign mirror");f.Mirror["manifest_sha256"]=H("profile");
        f.ContinuationPin["successor_allowed"]=true;Deny(()=>f.Parse(),"extra continuation authority");f.ContinuationPin.Remove("successor_allowed");
        f.RequireHeld();
    }
    private static void CheckCurrentDenials()
    {
        using var f=new Fixture();var proof=f.Parse();var calls=0;
        Deny(()=>f.Quarantine(proof,()=>throw new InvalidDataException("synthetic live PID")),"current process census");f.RequireHeld();
        Deny(()=>f.Quarantine(proof,()=>{if(++calls==2)throw new InvalidDataException("synthetic late endpoint");}),"late current endpoint");f.RequireHeld();
        using(var held=new FileStream(Path.Combine(f.JournalRoot,"gpu.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            Deny(()=>f.Quarantine(proof),"GPU lock held by other owner");
        f.RequireHeld();
        var flux=Path.Combine(f.JournalRoot,"flux-draft-in-progress.json");File.WriteAllText(flux,"held");Deny(()=>f.Quarantine(proof),"flux marker");File.Delete(flux);
        f.Journal.Save(new ProductionSubmission("synthetic-job","synthetic-task",H("plan"),H("graph"),"Prepared",null));
        Deny(()=>f.Quarantine(proof),"pending submission");
        f.RequireHeld();
    }
    private static void CheckLateSettledInsertion()
    {
        using var f=new Fixture();var proof=f.Parse();var calls=0;var inserted=false;
        Deny(()=>f.Quarantine(proof,()=>{
            SmokeAssert.Equal(0,f.Journal.Pending(pruneSettled:false).Count,"current reader sees only settled records");
            if(++calls!=2)return;
            // Real ordinary journal API takes journal.lock, not GPU lock.
            // Insert AFTER the second callback's exact prior observation.
            var late=new ProductionSubmission("synthetic-late-settled","synthetic-task",H("late-plan"),H("late-graph"),"Settled",null);
            f.Journal.Save(late);inserted=f.Journal.Read(late.JobId,late.TaskId)==late;
        }),"late extra Settled record must prevent terminal Move");
        SmokeAssert.True(inserted&&calls==2,"actual late settled record was inserted; not an I/O denial substitute");
        SmokeAssert.Equal(29,Directory.GetFiles(f.JournalRoot,"*.submission.json").Length,"late extra settled remains untouched");
        f.RequireHeld();
    }
    private static void CheckCrashAndReplay()
    {
        using(var f=new Fixture())
        {
            var proof=f.Parse();File.WriteAllBytes(f.Marker,Encoding.UTF8.GetBytes("{}"));
            Deny(()=>f.Quarantine(proof),"marker raw tampered");SmokeAssert.True(!File.Exists(f.Archive)&&!File.Exists(f.Intent),"foreign marker not archived");
            File.WriteAllBytes(f.Marker,f.Original);File.WriteAllBytes(f.NewUsePath,Encoding.UTF8.GetBytes("{}"));
            Deny(()=>f.Quarantine(proof),"new durable use tamper");SmokeAssert.True(File.ReadAllBytes(f.Marker).AsSpan().SequenceEqual(f.Original),"tampered use retains marker");
            File.WriteAllBytes(f.NewUsePath,f.NewUse);File.WriteAllBytes(f.OldUsePath,Encoding.UTF8.GetBytes("{}"));
            Deny(()=>f.Quarantine(proof),"old durable use tamper");File.WriteAllBytes(f.OldUsePath,f.OldUse);f.RequireHeld();
        }
        using(var f=new Fixture())
        {
            var proof=f.Parse();
            // Actual sharing conflict permits raw comparison but denies atomic Move.
            using(var read=new FileStream(f.Marker,FileMode.Open,FileAccess.Read,FileShare.Read))
                Deny(()=>f.Quarantine(proof),"failed exact marker move");
            SmokeAssert.True(File.Exists(f.Marker)&&File.Exists(f.Intent)&&!File.Exists(f.Archive),"failed move leaves durable orphan intent and original marker");
            Deny(()=>f.Quarantine(proof),"orphan cannot overwrite or retry");
            // Simulated out-of-band marker removal, TEMP only: orphan is not an
            // ordinary lease grant, even when the global marker is missing.
            File.Delete(f.Marker);
            Deny(()=>{using var _=f.Journal.AcquireGpu();},"orphan holds ordinary acquisition");
        }
        using(var f=new Fixture())
        {
            f.Quarantine(f.Parse());File.Delete(f.Intent);
            Deny(()=>{using var _=f.Journal.AcquireGpu();},"opposite orphan marker holds");
        }
        using(var f=new Fixture())
        {
            f.Quarantine(f.Parse());File.WriteAllBytes(f.Intent,Encoding.UTF8.GetBytes("{}"));
            Deny(()=>{using var _=f.Journal.AcquireGpu();},"malformed terminal receipt holds");
        }
        using(var f=new Fixture())
        {
            f.Quarantine(f.Parse());var raw=File.ReadAllBytes(f.Intent);var receipt=Read(raw);
            receipt["parent_creation_filetime"]=Created+1;File.WriteAllBytes(f.Intent,Raw(receipt));
            Deny(()=>{using var _=f.Journal.AcquireGpu();},"canonical terminal receipt parent identity tampered");
            receipt=Read(raw);receipt["prior_successor_pin_sha256"]=H("tampered-old-pin");File.WriteAllBytes(f.Intent,Raw(receipt));
            Deny(()=>{using var _=f.Journal.AcquireGpu();},"canonical terminal receipt derived lineage tampered");
        }
    }
}
