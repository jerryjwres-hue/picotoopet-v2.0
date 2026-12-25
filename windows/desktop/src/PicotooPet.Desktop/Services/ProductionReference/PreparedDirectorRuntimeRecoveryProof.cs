using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Exact candidate-only local receipts, not a signer, authorization grant, or proof the
// prior guard was clean. Actual command separately requires the current HOLD, exact
// owned marker and fresh local absence observations under the existing shared lock.
internal static class PreparedDirectorRuntimeRecoveryProof
{
    private const int HeldHResult=unchecked((int)0x80131501);
    private const int Limit=64<<10;
    private static readonly string[] OuterFields=["scope","state","source","github_run_id","build_sha256","manifest_sha256",
        "own_parent_pid","own_child_pid","child_creation_filetime","runtime_run_id","marker_phase_last","sample_count","child_samples",
        "listener_samples","parent_endpoint_samples","verified_child_marker","parent_exited","child_exited","unexpected_processes",
        "remaining_child_count","exit_code","forced_stop","elapsed_ms","protected_count","protected_unchanged","official_payload_unchanged",
        "fixed_ports_idle","runtime_uncertainty_marker_absent","no_normal_product_after","observation_sha256","diagnostic_sha256",
        "python_module_observation_sha256","diagnostic_summary","entry_failure_fixed","authorized_scope_no_install_core_key_project_media_or_post",
        "enrollment_allowed","runtime_readiness_verified","render_or_post_allowed","sampling_not_sandbox","failure"];
    private static readonly string[] TrueFields=["verified_child_marker","parent_exited","child_exited","protected_unchanged","official_payload_unchanged",
        "fixed_ports_idle","no_normal_product_after","authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static readonly string[] FalseFields=["forced_stop","runtime_uncertainty_marker_absent","enrollment_allowed","runtime_readiness_verified","render_or_post_allowed"];
    private static readonly string[] DiagnosticFields=["schema","candidate_only","stage","clean_stop_verified","guard_failed","hresult",
        "stdout_characters","stderr_characters","stdout_truncated","stderr_truncated","no_post","enrollment_allowed"];
    private static readonly string[] SummaryFields=["stage","clean_stop_verified","guard_failed","hresult","stdout_characters","stderr_characters",
        "stdout_truncated","stderr_truncated"];
    private static readonly string[] DiagnosticFlags=["candidate_only","guard_failed","no_post"];
    private static readonly string[] DiagnosticDenials=["clean_stop_verified","stdout_truncated","stderr_truncated","enrollment_allowed"];

    internal static PreparedDirectorRuntimeCandidateRecovery Parse(byte[] outerRaw,string outerSha,byte[] parentRaw,string parentSha,
        byte[] diagnosticRaw,string markerSha)
    {
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(markerSha));
        using var outerDocument=ParsePinned(outerRaw,outerSha);var outer=outerDocument.RootElement;
        PreparedDirectorJson.Exact(outer,OuterFields);
        Require(PreparedDirectorJson.Text(outer,"scope")=="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_CANDIDATE"
            && PreparedDirectorJson.Text(outer,"state")=="HELD" && PreparedDirectorJson.Text(outer,"marker_phase_last")=="OwnedWaiting");
        var source=PreparedDirectorJson.Text(outer,"source");var githubRun=PreparedDirectorJson.Text(outer,"github_run_id");
        Require(source.Length==40 && source.Any(static c=>c!='0') && source.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            && githubRun.Length is >=1 and <=20 && githubRun.All(char.IsAsciiDigit) && githubRun[0]!='0');
        var manifestSha=Hash(outer,"manifest_sha256");var priorBuild=Hash(outer,"build_sha256");
        var run=PreparedDirectorJson.Text(outer,"runtime_run_id");Require(PreparedDirectorJournalPolicy.IsId(run));
        var parentPid=PreparedDirectorJson.Integer(outer,"own_parent_pid",1,int.MaxValue);
        var childPid=PreparedDirectorJson.Integer(outer,"own_child_pid",1,int.MaxValue);Require(parentPid!=childPid);
        var childCreation=Number(outer,"child_creation_filetime",1,long.MaxValue);
        var samples=Number(outer,"sample_count",1,100000);
        _=Number(outer,"child_samples",1,samples);
        _=Number(outer,"listener_samples",0,0);_=Number(outer,"parent_endpoint_samples",0,0);
        _=Number(outer,"remaining_child_count",0,0);_=Number(outer,"exit_code",3,3);
        _=Number(outer,"elapsed_ms",1,1350000);_=Number(outer,"protected_count",40,40);
        foreach(var field in TrueFields)Flag(outer,field,true);
        foreach(var field in FalseFields)Flag(outer,field,false);
        var unexpected=outer.GetProperty("unexpected_processes");
        Require(unexpected.ValueKind==JsonValueKind.Array && unexpected.GetArrayLength()==0
            && outer.GetProperty("observation_sha256").ValueKind==JsonValueKind.Null
            && outer.GetProperty("python_module_observation_sha256").ValueKind==JsonValueKind.Null);
        var failure=outer.GetProperty("failure");PreparedDirectorJson.Exact(failure,"stage","code","hresult");
        Require(PreparedDirectorJson.Text(failure,"stage")=="actual_candidate_receipt"
            && PreparedDirectorJson.Text(failure,"code")=="R9_CANDIDATE_OBSERVATION_NOT_COMPLETE"
            && Number(failure,"hresult",HeldHResult,HeldHResult)==HeldHResult);
        var entry=outer.GetProperty("entry_failure_fixed");PreparedDirectorJson.Exact(entry,"stage","hresult_hex");
        Require(PreparedDirectorJson.Text(entry,"stage")=="owned_runtime" && PreparedDirectorJson.Text(entry,"hresult_hex")=="80131501");

        using var parentDocument=ParsePinned(parentRaw,parentSha);var parent=parentDocument.RootElement;
        PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        Require(Number(parent,"pid",1,int.MaxValue)==parentPid
            && PreparedDirectorJson.Text(parent,"mode")=="--p0-prepared-runtime-candidate" && Hash(parent,"exe_sha256")==priorBuild);
        var parentCreation=Number(parent,"creation_filetime",1,long.MaxValue);Require(parentCreation<=childCreation);

        var diagnosticSha=Hash(outer,"diagnostic_sha256");
        using var diagnosticDocument=ParsePinned(diagnosticRaw,diagnosticSha);var diagnostic=diagnosticDocument.RootElement;
        // Prior #775 format has no first-failure object. It is accepted only as the
        // already-observed candidate startup failure, not as a clean or ready witness.
        PreparedDirectorJson.Exact(diagnostic,DiagnosticFields);
        Require(PreparedDirectorJson.Text(diagnostic,"schema")=="picotoopet.prepared-director-runtime-diagnostic/1"
            && PreparedDirectorJson.Text(diagnostic,"stage")=="listener");
        foreach(var field in DiagnosticFlags)Flag(diagnostic,field,true);
        foreach(var field in DiagnosticDenials)Flag(diagnostic,field,false);
        _=Number(diagnostic,"hresult",HeldHResult,HeldHResult);
        _=Number(diagnostic,"stdout_characters",0,1<<20);_=Number(diagnostic,"stderr_characters",0,1<<20);
        var summary=outer.GetProperty("diagnostic_summary");PreparedDirectorJson.Exact(summary,SummaryFields);
        foreach(var field in SummaryFields)
            Require(summary.GetProperty(field).GetRawText()==diagnostic.GetProperty(field).GetRawText());
        return new PreparedDirectorRuntimeCandidateRecovery(run,manifestSha,priorBuild,parentPid,parentCreation,childPid,childCreation,
            markerSha,outerSha,parentSha,diagnosticSha);
    }

    private static readonly string[] ReuseFields=["prior_recovery_receipt_sha256","prior_archive_marker_sha256","prior_archive_intent_sha256",
        "prior_archive_unchanged","snapshot_reuse_requested"];
    private static readonly string[] ArchivedRecoveryFields=["scope","state","source","github_run_id","build_sha256","manifest_sha256",
        "prior_run_id","prior_outer_receipt_sha256","prior_parent_receipt_sha256","prior_diagnostic_sha256","prior_marker_sha256",
        "own_parent_pid","own_parent_creation_filetime","sample_count","exit_code","forced_stop","parent_exited","unexpected_processes",
        "remaining_child_count","protected_count","protected_unchanged","official_payload_unchanged","fixed_ports_idle","prior_identities_absent",
        "runtime_uncertainty_marker_absent","archive_marker_sha256","archive_intent_sha256","archive_verified","prior_guard_failed",
        "prior_clean_stop_verified","no_post","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed","failure",
        "entry_failure_fixed","elapsed_ms"];
    private static readonly string[] PositiveArchiveFlags=["parent_exited","protected_unchanged","official_payload_unchanged","fixed_ports_idle",
        "prior_identities_absent","runtime_uncertainty_marker_absent","archive_verified","prior_guard_failed","no_post"];
    private static readonly string[] NegativeArchiveFlags=["forced_stop","prior_clean_stop_verified","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] IntentFields=["schema","state","run_id","manifest_sha256","prior_build_sha256","marker_sha256","outer_receipt_sha256",
        "parent_receipt_sha256","diagnostic_sha256","parent_pid","parent_creation_filetime","child_pid","child_creation_filetime",
        "prior_guard_failed","prior_clean_stop_verified","no_post","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] FirstFailureFacts=["creation_filetime","process_id","job_active","job_total","job_active_limit","job_limit_terminated",
        "job_limit_flags","module_count","observed_path"];
    internal sealed record ArchivedRecovery(string RunId,string ManifestSha,string PriorBuild,string Build,string Source,string WorkflowRun,
        string PriorOuterSha,string PriorDiagnosticSha,int PriorParentPid,long PriorParentCreation,int PriorChildPid,long PriorChildCreation,
        int RecoveryPid,long RecoveryCreation,string ArchiveSha,string IntentSha);

    // Sibling, not a relaxed version of Parse. Only the exact independently
    // observed reuse failure shape is eligible; a null exit is not fabricated.
    internal static PreparedDirectorRuntimeCandidateRecovery ParseReuse(byte[] outerRaw,string outerSha,byte[] parentRaw,string parentSha,
        byte[] diagnosticRaw,string markerSha,byte[] priorRecoveryRaw,byte[] archivedMarkerRaw,byte[] archiveIntentRaw)
    {
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(markerSha));
        using var outerDocument=ParsePinned(outerRaw,outerSha);var outer=outerDocument.RootElement;
        RequireReuseOuter(outer);
        var source=PreparedDirectorJson.Text(outer,"source");var workflowRun=PreparedDirectorJson.Text(outer,"github_run_id");
        var manifest=Hash(outer,"manifest_sha256");var priorBuild=Hash(outer,"build_sha256");
        var runId=PreparedDirectorJson.Text(outer,"runtime_run_id");
        var parentPid=PreparedDirectorJson.Integer(outer,"own_parent_pid",1,int.MaxValue);
        var childPid=PreparedDirectorJson.Integer(outer,"own_child_pid",1,int.MaxValue);
        var childCreation=Number(outer,"child_creation_filetime",1,long.MaxValue);
        using var parentDocument=ParsePinned(parentRaw,parentSha);var parent=parentDocument.RootElement;
        PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        Require(Number(parent,"pid",1,int.MaxValue)==parentPid
            && PreparedDirectorJson.Text(parent,"mode")=="--p0-prepared-runtime-candidate-reuse"&&Hash(parent,"exe_sha256")==priorBuild);
        var parentCreation=Number(parent,"creation_filetime",1,long.MaxValue);Require(parentCreation<=childCreation);
        var archived=RequireArchivedRecovery(priorRecoveryRaw,Hash(outer,"prior_recovery_receipt_sha256"),archivedMarkerRaw,archiveIntentRaw);
        Require(archived.ArchiveSha==Hash(outer,"prior_archive_marker_sha256")&&archived.IntentSha==Hash(outer,"prior_archive_intent_sha256")
            && archived.ManifestSha==manifest&&archived.Build==priorBuild&&archived.Source==source&&archived.WorkflowRun==workflowRun
            && archived.RunId!=runId&&parentCreation>=archived.RecoveryCreation
            && parentPid!=archived.RecoveryPid&&childPid!=archived.RecoveryPid
            && parentPid!=archived.PriorParentPid&&parentPid!=archived.PriorChildPid
            && childPid!=archived.PriorParentPid&&childPid!=archived.PriorChildPid);
        var diagnosticSha=Hash(outer,"diagnostic_sha256");
        _=RequireReuseDiagnostic(outer,diagnosticRaw,childPid,childCreation);
        return new PreparedDirectorRuntimeCandidateRecovery(runId,manifest,priorBuild,parentPid,parentCreation,childPid,childCreation,
            markerSha,outerSha,parentSha,diagnosticSha);
    }

    private static string RequireReuseDiagnostic(JsonElement outer,byte[] diagnosticRaw,int childPid,long childCreation)
    {
        var diagnosticSha=Hash(outer,"diagnostic_sha256");
        using var diagnosticDocument=ParsePinned(diagnosticRaw,diagnosticSha);var diagnostic=diagnosticDocument.RootElement;
        PreparedDirectorJson.Exact(diagnostic,[..DiagnosticFields,"guard_first_failure"]);
        Require(PreparedDirectorJson.Text(diagnostic,"schema")=="picotoopet.prepared-director-runtime-diagnostic/1"
            && PreparedDirectorJson.Text(diagnostic,"stage")=="listener");
        foreach(var field in DiagnosticFlags)Flag(diagnostic,field,true);
        foreach(var field in DiagnosticDenials)Flag(diagnostic,field,false);
        const int canceled=unchecked((int)0x8013153b);
        _=Number(diagnostic,"hresult",canceled,canceled);
        _=Number(diagnostic,"stdout_characters",0,1<<20);_=Number(diagnostic,"stderr_characters",0,1<<20);
        var first=diagnostic.GetProperty("guard_first_failure");
        PreparedDirectorJson.Exact(first,"schema","stage","hresult","facts");
        Require(PreparedDirectorJson.Text(first,"schema")=="picotoopet.prepared-director-guard-failure/1"
            && PreparedDirectorJson.Text(first,"stage")=="module_scope"&&Number(first,"hresult",HeldHResult,HeldHResult)==HeldHResult);
        var facts=first.GetProperty("facts");PreparedDirectorJson.Exact(facts,FirstFailureFacts);
        Require(Number(facts,"creation_filetime",1,long.MaxValue)==childCreation&&Number(facts,"process_id",1,int.MaxValue)==childPid
            && Number(facts,"job_active",1,1)==1&&Number(facts,"job_total",1,1)==1&&Number(facts,"job_active_limit",1,1)==1
            && Number(facts,"job_limit_terminated",0,0)==0&&Number(facts,"job_limit_flags",8200,8200)==8200);
        _=Number(facts,"module_count",1,1024);
        var path=PreparedDirectorJson.Text(facts,"observed_path");
        Require(path.Length<=4096&&PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(path));
        var summary=outer.GetProperty("diagnostic_summary");PreparedDirectorJson.Exact(summary,[..SummaryFields,"guard_first_failure"]);
        foreach(var field in SummaryFields)Require(summary.GetProperty(field).GetRawText()==diagnostic.GetProperty(field).GetRawText());
        var firstSummary=summary.GetProperty("guard_first_failure");PreparedDirectorJson.Exact(firstSummary,"stage","hresult","fact_count");
        Require(PreparedDirectorJson.Text(firstSummary,"stage")=="module_scope"&&Number(firstSummary,"hresult",HeldHResult,HeldHResult)==HeldHResult
            && Number(firstSummary,"fact_count",FirstFailureFacts.Length,FirstFailureFacts.Length)==FirstFailureFacts.Length);
        return path;
    }

    private static void RequireReuseOuter(JsonElement outer)
    {
        PreparedDirectorJson.Exact(outer,[..OuterFields,..ReuseFields]);
        Require(PreparedDirectorJson.Text(outer,"scope")=="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_REUSE"
            && PreparedDirectorJson.Text(outer,"state")=="HELD"&&PreparedDirectorJson.Text(outer,"marker_phase_last")=="OwnedWaiting");
        RequireSource(PreparedDirectorJson.Text(outer,"source"),PreparedDirectorJson.Text(outer,"github_run_id"));
        _=Hash(outer,"manifest_sha256");_=Hash(outer,"build_sha256");
        Require(PreparedDirectorJournalPolicy.IsId(PreparedDirectorJson.Text(outer,"runtime_run_id")));
        var parent=PreparedDirectorJson.Integer(outer,"own_parent_pid",1,int.MaxValue);
        Require(parent!=PreparedDirectorJson.Integer(outer,"own_child_pid",1,int.MaxValue));
        _=Number(outer,"child_creation_filetime",1,long.MaxValue);
        var samples=Number(outer,"sample_count",1,100000);_=Number(outer,"child_samples",1,samples);
        _=Number(outer,"listener_samples",0,0);_=Number(outer,"parent_endpoint_samples",0,0);
        _=Number(outer,"remaining_child_count",0,0);_=Number(outer,"elapsed_ms",1,1350000);_=Number(outer,"protected_count",40,40);
        foreach(var field in TrueFields)Flag(outer,field,true);
        foreach(var field in FalseFields)Flag(outer,field,false);
        Flag(outer,"prior_archive_unchanged",true);Flag(outer,"snapshot_reuse_requested",true);
        var unexpected=outer.GetProperty("unexpected_processes");
        Require(unexpected.ValueKind==JsonValueKind.Array&&unexpected.GetArrayLength()==0
            && outer.GetProperty("exit_code").ValueKind==JsonValueKind.Null&&outer.GetProperty("entry_failure_fixed").ValueKind==JsonValueKind.Null
            && outer.GetProperty("observation_sha256").ValueKind==JsonValueKind.Null
            && outer.GetProperty("python_module_observation_sha256").ValueKind==JsonValueKind.Null);
        var failure=outer.GetProperty("failure");PreparedDirectorJson.Exact(failure,"stage","code","hresult");
        Require(PreparedDirectorJson.Text(failure,"stage")=="watchdog"
            && PreparedDirectorJson.Text(failure,"code")=="R9_OWN_PARENT_IDENTITY_CHANGED"
            && Number(failure,"hresult",HeldHResult,HeldHResult)==HeldHResult);
    }
    private static void RequireSource(string source,string workflowRun)
        =>Require(source.Length==40&&source.Any(static c=>c!='0')&&source.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            && workflowRun.Length is >=1 and <=20&&workflowRun.All(char.IsAsciiDigit)&&workflowRun[0]!='0');

    // Validates the actual byte-identical prior archived marker and durable intent,
    // not merely the external wrapper's claim. No historical cleanup/authority claim.
    internal static ArchivedRecovery RequireArchivedRecovery(byte[] recoveryRaw,string recoverySha,byte[] archiveRaw,byte[] intentRaw)
    {
        using var recoveryDocument=ParsePinned(recoveryRaw,recoverySha);var recovery=recoveryDocument.RootElement;
        PreparedDirectorJson.Exact(recovery,ArchivedRecoveryFields);
        Require(PreparedDirectorJson.Text(recovery,"scope")=="R9_OFFICIAL_EXACT_CANDIDATE_RECOVERY"
            && PreparedDirectorJson.Text(recovery,"state")=="ARCHIVED_PENDING_INDEPENDENT_REVIEW");
        var run=PreparedDirectorJson.Text(recovery,"prior_run_id");Require(PreparedDirectorJournalPolicy.IsId(run));
        var source=PreparedDirectorJson.Text(recovery,"source");var workflowRun=PreparedDirectorJson.Text(recovery,"github_run_id");
        RequireSource(source,workflowRun);var build=Hash(recovery,"build_sha256");var manifest=Hash(recovery,"manifest_sha256");
        var recoveryPid=PreparedDirectorJson.Integer(recovery,"own_parent_pid",1,int.MaxValue);
        var recoveryCreation=Number(recovery,"own_parent_creation_filetime",1,long.MaxValue);
        _=Number(recovery,"sample_count",1,100000);_=Number(recovery,"exit_code",0,0);_=Number(recovery,"remaining_child_count",0,0);
        _=Number(recovery,"protected_count",40,40);_=Number(recovery,"elapsed_ms",1,1350000);
        foreach(var field in PositiveArchiveFlags)Flag(recovery,field,true);
        foreach(var field in NegativeArchiveFlags)Flag(recovery,field,false);
        var unexpected=recovery.GetProperty("unexpected_processes");
        Require(unexpected.ValueKind==JsonValueKind.Array&&unexpected.GetArrayLength()==0
            && recovery.GetProperty("failure").ValueKind==JsonValueKind.Null&&recovery.GetProperty("entry_failure_fixed").ValueKind==JsonValueKind.Null);
        var archiveSha=Hash(recovery,"archive_marker_sha256");var intentSha=Hash(recovery,"archive_intent_sha256");
        Require(archiveSha==Hash(recovery,"prior_marker_sha256")&&archiveRaw.Length<=4096);
        using var archiveDocument=ParsePinned(archiveRaw,archiveSha);var archive=archiveDocument.RootElement;
        PreparedDirectorJson.Exact(archive,"Schema","RunId","ManifestSha256","RevisionDigest","Phase","Pid","CreationFiletime");
        Require(PreparedDirectorJson.Text(archive,"Schema")=="picotoopet.prepared-director-runtime-in-progress/1"
            && PreparedDirectorJson.Text(archive,"RunId")==run&&Hash(archive,"ManifestSha256")==manifest
            && archive.GetProperty("RevisionDigest").ValueKind==JsonValueKind.Null&&PreparedDirectorJson.Text(archive,"Phase")=="OwnedWaiting");
        var child=PreparedDirectorJson.Integer(archive,"Pid",1,int.MaxValue);
        var childTime=Number(archive,"CreationFiletime",1,long.MaxValue);
        Require(archiveRaw.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(new PreparedDirectorRuntimeMarker(
            "picotoopet.prepared-director-runtime-in-progress/1",run,manifest,null,"OwnedWaiting",child,childTime))));
        using var intentDocument=ParsePinned(intentRaw,intentSha);var intent=intentDocument.RootElement;PreparedDirectorJson.Exact(intent,IntentFields);
        Require(PreparedDirectorJson.Text(intent,"schema")=="picotoopet.prepared-director-runtime-candidate-reconciliation/1"
            && PreparedDirectorJson.Text(intent,"state")=="CANDIDATE_HOLD_ARCHIVE_INTENT"&&PreparedDirectorJson.Text(intent,"run_id")==run
            && Hash(intent,"manifest_sha256")==manifest&&Hash(intent,"marker_sha256")==archiveSha
            && Hash(intent,"outer_receipt_sha256")==Hash(recovery,"prior_outer_receipt_sha256")
            && Hash(intent,"parent_receipt_sha256")==Hash(recovery,"prior_parent_receipt_sha256")
            && Hash(intent,"diagnostic_sha256")==Hash(recovery,"prior_diagnostic_sha256")
            && Number(intent,"child_pid",1,int.MaxValue)==child&&Number(intent,"child_creation_filetime",1,long.MaxValue)==childTime);
        Flag(intent,"prior_guard_failed",true);Flag(intent,"prior_clean_stop_verified",false);Flag(intent,"no_post",true);
        Flag(intent,"runtime_readiness_verified",false);Flag(intent,"enrollment_allowed",false);Flag(intent,"render_or_post_allowed",false);
        var parent=PreparedDirectorJson.Integer(intent,"parent_pid",1,int.MaxValue);var parentTime=Number(intent,"parent_creation_filetime",1,long.MaxValue);
        Require(parent!=child&&recoveryPid!=parent&&recoveryPid!=child&&parentTime<=childTime&&childTime<=recoveryCreation);
        return new ArchivedRecovery(run,manifest,Hash(intent,"prior_build_sha256"),build,source,workflowRun,
            Hash(intent,"outer_receipt_sha256"),Hash(intent,"diagnostic_sha256"),parent,parentTime,child,childTime,recoveryPid,recoveryCreation,archiveSha,intentSha);
    }

    internal static async Task<(ArchivedRecovery Evidence,byte[] Recovery,byte[] Archive,byte[] Intent)> ReadArchivedRecoveryAsync(
        RuntimeFileScope scope,string path,string expectedSha,CancellationToken ct)
    {
        path=PreparedDirectorRuntimeCandidatePaths.Local(path);
        var recovery=await scope.Pin(path,null,1,Limit).ReadBytesAsync(Limit,ct).ConfigureAwait(false);
        using var document=ParsePinned(recovery,expectedSha);
        var run=PreparedDirectorJson.Text(document.RootElement,"prior_run_id");Require(PreparedDirectorJournalPolicy.IsId(run));
        var root=ProductionSubmissionJournal.DefaultRoot;var rootPin=scope.DirectoryFor(root);
        var archive=await scope.Pin(Path.Combine(root,"prepared-director-runtime-reconciled-"+run+".marker.json"),rootPin,1,4096)
            .ReadBytesAsync(4096,ct).ConfigureAwait(false);
        var intent=await scope.Pin(Path.Combine(root,"prepared-director-runtime-reconciled-"+run+".receipt.json"),rootPin,1,Limit)
            .ReadBytesAsync(Limit,ct).ConfigureAwait(false);
        return (RequireArchivedRecovery(recovery,expectedSha,archive,intent),recovery,archive,intent);
    }

    internal static string RequireReconciledReuseOuter(byte[] raw,byte[] diagnosticRaw,ArchivedRecovery recovered)
    {
        using var document=ParsePinned(raw,recovered.PriorOuterSha);var outer=document.RootElement;
        RequireReuseOuter(outer);
        Require(PreparedDirectorJson.Text(outer,"runtime_run_id")==recovered.RunId
            && Hash(outer,"manifest_sha256")==recovered.ManifestSha&&Hash(outer,"build_sha256")==recovered.PriorBuild
            && Number(outer,"own_parent_pid",1,int.MaxValue)==recovered.PriorParentPid
            && Number(outer,"own_child_pid",1,int.MaxValue)==recovered.PriorChildPid
            && Number(outer,"child_creation_filetime",1,long.MaxValue)==recovered.PriorChildCreation
            && Hash(outer,"diagnostic_sha256")==recovered.PriorDiagnosticSha);
        return RequireReuseDiagnostic(outer,diagnosticRaw,recovered.PriorChildPid,recovered.PriorChildCreation);
    }


    private static JsonDocument ParsePinned(byte[] bytes,string expected)
    {
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(expected));
        var frozen=(byte[])bytes.Clone();Require(PreparedDirectorJson.Digest(frozen)==expected);
        var document=PreparedDirectorJson.Parse(frozen,Limit);
        try{FinalVideoQaMediaProbe.RejectDuplicates(document.RootElement);return document;}catch{document.Dispose();throw;}
    }
    private static long Number(JsonElement root,string key,long min,long max)
    {
        var value=root.GetProperty(key);
        Require(value.ValueKind==JsonValueKind.Number && value.TryGetInt64(out _) && value.GetInt64()>=min && value.GetInt64()<=max);
        return value.GetInt64();
    }
    private static string Hash(JsonElement root,string key)
    {var value=PreparedDirectorJson.Hash(root,key);Require(PreparedDirectorRuntimeCandidatePins.IsHash(value));return value;}
    private static void Flag(JsonElement root,string key,bool expected)
        =>Require(root.GetProperty(key).ValueKind==(expected?JsonValueKind.True:JsonValueKind.False));
    private static void Require(bool condition){if(!condition)throw new InvalidDataException("PREPARED_DIRECTOR_CANDIDATE_RECOVERY_PROOF_INVALID");}
}

internal static class PreparedDirectorRuntimeRecoveryCommand
{
    // Explicit local reviewed exact receipt and marker only. No general repair/delete,
    // no runtime start, Core/key, user media, or new authority.
    internal static Task<int> RunAsync(string receiptPath,string receiptSha,string parentSha,string markerSha,CancellationToken ct)
        =>RunCoreAsync(receiptPath,receiptSha,parentSha,markerSha,null,null,ct);

    internal static Task<int> RunReuseAsync(string receiptPath,string receiptSha,string parentSha,string markerSha,
        string priorRecoveryPath,string priorRecoverySha,CancellationToken ct)
        =>RunCoreAsync(receiptPath,receiptSha,parentSha,markerSha,priorRecoveryPath,priorRecoverySha,ct);

    private static async Task<int> RunCoreAsync(string receiptPath,string receiptSha,string parentSha,string markerSha,
        string? priorRecoveryPath,string? priorRecoverySha,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(60));
        ct=deadline.Token;
        try
        {
            using var image=await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
            using var hold=P0ThreeShotAcceptanceGate.RequireRecoveryHoldAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
            receiptPath=PreparedDirectorRuntimeCandidatePaths.Local(receiptPath);
            PreparedDirectorRuntimeCandidatePaths.Require(Path.GetFileName(receiptPath)=="outer-acceptance-private.json");
            var root=Path.GetDirectoryName(receiptPath)!;
            using var scope=new RuntimeFileScope();
            var rootPin=scope.DirectoryFor(root);
            var outer=await scope.Pin(receiptPath,rootPin,1,64<<10).ReadBytesAsync(64<<10,ct).ConfigureAwait(false);
            var parent=await scope.Pin(Path.Combine(root,"own-parent.json"),rootPin,1,64<<10).ReadBytesAsync(64<<10,ct).ConfigureAwait(false);
            var diagnostic=await scope.Pin(Path.Combine(root,"candidate-run","candidate-diagnostic.json"),rootPin,1,64<<10)
                .ReadBytesAsync(64<<10,ct).ConfigureAwait(false);
            PreparedDirectorRuntimeRecoveryProof.ArchivedRecovery? previous=null;
            PreparedDirectorRuntimeCandidateRecovery evidence;
            if(priorRecoveryPath is null)
                evidence=PreparedDirectorRuntimeRecoveryProof.Parse(outer,receiptSha,parent,parentSha,diagnostic,markerSha);
            else
            {
                PreparedDirectorRuntimeCandidatePaths.Require(priorRecoverySha is not null);
                var prior=await PreparedDirectorRuntimeRecoveryProof.ReadArchivedRecoveryAsync(scope,priorRecoveryPath,priorRecoverySha!,ct).ConfigureAwait(false);
                previous=prior.Evidence;
                evidence=PreparedDirectorRuntimeRecoveryProof.ParseReuse(outer,receiptSha,parent,parentSha,diagnostic,markerSha,
                    prior.Recovery,prior.Archive,prior.Intent);
            }
            await image.RequireCurrentAsync(ct).ConfigureAwait(false);
            var journal=new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            journal.ReconcilePreparedDirectorCandidateRuntime(evidence,()=>
            {
                ct.ThrowIfCancellationRequested();scope.Recheck(ct);
                WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent(evidence.ParentPid,evidence.ChildPid);
                PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle(evidence.ParentPid,evidence.ChildPid);
                if(previous is not null)
                {
                    WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent(previous.PriorParentPid,previous.PriorChildPid);
                    WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent(previous.RecoveryPid,previous.PriorChildPid);
                    PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle(previous.PriorParentPid,previous.PriorChildPid);
                    PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle(previous.RecoveryPid,previous.PriorChildPid);
                }
                ct.ThrowIfCancellationRequested();
            });
            await image.RequireCurrentAsync(ct).ConfigureAwait(false);
            Console.Out.WriteLine("PREPARED_DIRECTOR_RUNTIME_CANDIDATE_RECOVERY=ARCHIVED; PRIOR_GUARD_FAILURE_RETAINED; NO_AUTHORITY");
            return 0;
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
        {
            Console.Error.WriteLine($"PREPARED_DIRECTOR_RUNTIME_CANDIDATE_RECOVERY=HELD; HRESULT=0x{error.HResult:X8}; NO_AUTHORITY");
            return 3;
        }
    }
}
