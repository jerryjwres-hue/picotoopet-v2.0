using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// A distinct, explicitly selected candidate-only context. A clean historical stop
// is not recovery, readiness, an enrollment capability, or a mutable v1 receipt.
// All evidence is ordinary held local bytes; the old archive/intent remain read-only.
internal static class PreparedDirectorRuntimeCleanStopSuccessorProof
{
    private const int Limit=64<<10;
    private const int Held=unchecked((int)0x80131501),Canceled=unchecked((int)0x8013153b);
    private const string Schema="picotoopet.prepared-director-reviewed-host-security-clean-stop-successor/1";
    private const string PinName="reviewed-host-security-clean-stop-successor-pin.json";
    private static readonly string[] ContextHashes=["manifest_sha256","build_sha256","prior_build_sha256","prior_reviewed_pin_sha256",
        "prior_clean_stop_outer_receipt_sha256","prior_clean_stop_parent_receipt_sha256","prior_clean_stop_diagnostic_sha256",
        "reconciled_outer_receipt_sha256","reconciled_diagnostic_sha256","recovery_receipt_sha256","archived_marker_sha256","archive_intent_sha256"];
    private static readonly string[] Denials=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] PinFields=[..ContextHashes,..Denials,"schema","candidate_only","prior_source","prior_github_run_id",
        "prior_runtime_run_id","snapshot_root","prior_run_root","fresh_run_root","module"];
    private static readonly string[] OldContextHashes=["manifest_sha256","build_sha256","reconciled_outer_receipt_sha256",
        "recovery_receipt_sha256","archived_marker_sha256","archive_intent_sha256"];
    private static readonly string[] OldPinFields=[..OldContextHashes,..Denials,"schema","candidate_only","fresh_run_root","module"];
    private static readonly string[] ModuleFields=["canonical_path","bytes","sha256","provider_clsid","publisher","signer_leaf_der_sha256","threading_model"];
    private static readonly string[] OuterFlags=["reviewed_pin_and_proof_unchanged","prior_archive_unchanged","snapshot_reuse_requested",
        "verified_child_marker","parent_exited","child_exited","protected_unchanged","official_payload_unchanged","fixed_ports_idle",
        "runtime_uncertainty_marker_absent","no_normal_product_after","authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static readonly string[] OuterFields=[..OuterFlags,..Denials,"scope","state","reviewed_host_security_pin_sha256",
        "prior_recovery_receipt_sha256","prior_archive_marker_sha256","prior_archive_intent_sha256","source","github_run_id",
        "build_sha256","manifest_sha256","own_parent_pid","own_child_pid","child_creation_filetime","runtime_run_id","marker_phase_last",
        "sample_count","child_samples","listener_samples","parent_endpoint_samples","unexpected_processes","remaining_child_count",
        "exit_code","forced_stop","elapsed_ms","protected_count","observation_sha256","diagnostic_sha256","python_module_observation_sha256",
        "diagnostic_summary","entry_failure_fixed","failure"];
    private static readonly string[] SummaryFields=["stage","clean_stop_verified","guard_failed","hresult","stdout_characters","stderr_characters",
        "stdout_truncated","stderr_truncated","guard_first_failure"];
    private static readonly string[] DiagnosticFields=[..SummaryFields,"schema","candidate_only","no_post","enrollment_allowed"];
    internal sealed record Context(string FreshRoot,LocalEditorialDirectoryChain FutureParent,string JournalRoot,JsonElement Module,
        int ArchivedParentPid,int ArchivedChildPid,int RecoveryPid,int CleanParentPid,int CleanChildPid,
        long CleanChildCreation,string PriorRunRoot,(int Pid,long Creation)[] Identities);

    // The caller already holds the existing candidate HOLD and shared GPU lease.
    // The only writable future namespace is a disjoint, absent root; no old marker
    // or receipt is ever created, moved, corrected or reset by this loader.
    internal static Task<Context> ReadAsync(RuntimeFileScope scope,string pinPath,string pinSha,string manifestSha,
        string buildSha,string snapshotRoot,string freshRoot,string journalRoot,CancellationToken ct)
        =>ReadCoreAsync(scope,pinPath,pinSha,manifestSha,buildSha,snapshotRoot,freshRoot,journalRoot,historicalV1:false,ct:ct);

    // This is deliberately data-only: validate the actual prior /1 proof against
    // an existing held historical run root. No old launch mode, current lease,
    // readiness, or marker operation can call this as an alternate entry.
    internal static Task<Context> ReadHistoricalV1AnchorAsync(RuntimeFileScope scope,string pinPath,string pinSha,string manifestSha,
        string buildSha,string snapshotRoot,string historicalSuccessorRoot,string journalRoot,CancellationToken ct)
        =>ReadCoreAsync(scope,pinPath,pinSha,manifestSha,buildSha,snapshotRoot,historicalSuccessorRoot,journalRoot,historicalV1:true,ct:ct);

    private static async Task<Context> ReadCoreAsync(RuntimeFileScope scope,string pinPath,string pinSha,string manifestSha,
        string buildSha,string snapshotRoot,string freshRoot,string journalRoot,bool historicalV1,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        pinPath=Local(pinPath);snapshotRoot=Local(snapshotRoot);freshRoot=Local(freshRoot);journalRoot=Local(journalRoot);
        Require(Path.GetFileName(pinPath)==(historicalV1?"history-01-pin.json":PinName));
        var proof=scope.DirectoryFor(Path.GetDirectoryName(pinPath)!);
        var snapshot=scope.DirectoryFor(snapshotRoot);var journal=scope.DirectoryFor(journalRoot);
        var future=scope.DirectoryFor(Path.GetDirectoryName(freshRoot)!);
        Require(proof.Last.FinalPath==Path.GetDirectoryName(pinPath)&&snapshot.Last.FinalPath==snapshotRoot
            && Path.Combine(future.Last.FinalPath,Path.GetFileName(freshRoot))==freshRoot
            && PreparedDirectorRuntimeCandidatePins.PathExists(freshRoot)==historicalV1);
        if(historicalV1)
        {
            var observed=scope.DirectoryFor(freshRoot);
            Require(observed.Last.FinalPath==freshRoot&&observed.HasAncestor(future.Last));
        }
        var actualPin=scope.Pin(pinPath,proof,1,Limit);Require(actualPin.Identity.FinalPath==pinPath);
        var newRaw=await actualPin.ReadBytesAsync(Limit,ct).ConfigureAwait(false);
        using var newDocument=Parse(newRaw,pinSha);var next=newDocument.RootElement;
        PreparedDirectorJson.Exact(next,PinFields);CandidateFlags(next,Schema);
        foreach(var field in ContextHashes)_=Hash(next,field);
        Require(Hash(next,"manifest_sha256")==manifestSha&&Hash(next,"build_sha256")==buildSha
            && Hash(next,"prior_build_sha256")!=buildSha&&Text(next,"snapshot_root")==snapshotRoot
            && Text(next,"fresh_run_root")==freshRoot);
        var priorRoot=Local(Text(next,"prior_run_root"));Require(priorRoot==Text(next,"prior_run_root"));
        var historical=scope.DirectoryFor(priorRoot);Require(historical.Last.FinalPath==priorRoot);
        // Compare every held ordinary ancestry, not merely receipt-controlled
        // string prefixes. The prospective root is canonical beneath its held parent.
        LocalEditorialDirectoryChain[] existing=[proof,snapshot,journal,historical];
        foreach(var first in existing)
        {
            Require(!future.HasAncestor(first.Last)&&DistinctTree(first.Last.FinalPath,freshRoot));
            foreach(var second in existing)
                if(!ReferenceEquals(first,second))
                    Require(!first.HasAncestor(second.Last)&&!second.HasAncestor(first.Last));
        }
        // DirectoryFor may return the same object on alias/equal inputs.
        Require(existing.Select(static p=>p.Last.FinalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count()==existing.Length);
        async Task<byte[]> Read(string leaf)
            =>await scope.Pin(Path.Combine(proof.Last.FinalPath,leaf),proof,1,Limit).ReadBytesAsync(Limit,ct).ConfigureAwait(false);
        var recoveryRaw=await Read("recovery-receipt.json").ConfigureAwait(false);
        using var recoveryDocument=Parse(recoveryRaw,Hash(next,"recovery_receipt_sha256"));
        var recoveredRun=Text(recoveryDocument.RootElement,"prior_run_id");Require(PreparedDirectorJournalPolicy.IsId(recoveredRun));
        var archive=await scope.Pin(Path.Combine(journal.Last.FinalPath,"prepared-director-runtime-reconciled-"+recoveredRun+".marker.json"),
            journal,1,4096).ReadBytesAsync(4096,ct).ConfigureAwait(false);
        var intent=await scope.Pin(Path.Combine(journal.Last.FinalPath,"prepared-director-runtime-reconciled-"+recoveredRun+".receipt.json"),
            journal,1,Limit).ReadBytesAsync(Limit,ct).ConfigureAwait(false);
        var recovered=PreparedDirectorRuntimeRecoveryProof.RequireArchivedRecovery(recoveryRaw,Hash(next,"recovery_receipt_sha256"),archive,intent);
        Require(recovered.Build==Hash(next,"prior_build_sha256")&&recovered.ManifestSha==manifestSha
            && recovered.Source==Text(next,"prior_source")&&recovered.WorkflowRun==Text(next,"prior_github_run_id")
            && recovered.ArchiveSha==Hash(next,"archived_marker_sha256")&&recovered.IntentSha==Hash(next,"archive_intent_sha256"));
        var reconciledOuter=await Read("reconciled-outer-receipt.json").ConfigureAwait(false);
        var reconciledDiagnostic=await Read("reconciled-diagnostic.json").ConfigureAwait(false);
        Require(PreparedDirectorJson.Digest(reconciledOuter)==Hash(next,"reconciled_outer_receipt_sha256")
            && PreparedDirectorJson.Digest(reconciledDiagnostic)==Hash(next,"reconciled_diagnostic_sha256"));
        // Use the old exact archived failure parser as-is. In particular, the
        // independently retained first observed module path cannot be chosen anew.
        var observedPath=PreparedDirectorRuntimeRecoveryProof.RequireReconciledReuseOuter(reconciledOuter,reconciledDiagnostic,recovered);
        var oldRaw=await Read("prior-reviewed-host-security-pin.json").ConfigureAwait(false);
        using var oldDocument=Parse(oldRaw,Hash(next,"prior_reviewed_pin_sha256"));var old=oldDocument.RootElement;
        PreparedDirectorJson.Exact(old,OldPinFields);
        CandidateFlags(old,"picotoopet.prepared-director-reviewed-host-security/1");
        foreach(var field in OldContextHashes)
            Require(Hash(old,field)==Hash(next,field=="build_sha256"?"prior_build_sha256":field));
        Require(Text(old,"fresh_run_root")==priorRoot);
        var oldModule=old.GetProperty("module");var module=next.GetProperty("module");
        PreparedDirectorJson.Exact(oldModule,ModuleFields);PreparedDirectorJson.Exact(module,ModuleFields);
        foreach(var field in ModuleFields)
            Require(oldModule.GetProperty(field).GetRawText()==module.GetProperty(field).GetRawText());
        Require(Text(module,"canonical_path")==observedPath);
        var outerRaw=await Read("clean-stop-outer-receipt.json").ConfigureAwait(false);
        var parentRaw=await Read("clean-stop-parent-receipt.json").ConfigureAwait(false);
        var diagnosticRaw=await Read("clean-stop-diagnostic.json").ConfigureAwait(false);
        using var outerDocument=Parse(outerRaw,Hash(next,"prior_clean_stop_outer_receipt_sha256"));var outer=outerDocument.RootElement;
        PreparedDirectorJson.Exact(outer,OuterFields);
        Require(Text(outer,"scope")=="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_REUSE_WITH_REVIEWED_HOST_SECURITY"
            && Text(outer,"state")=="HELD"&&Text(outer,"marker_phase_last")=="OwnedWaiting");
        foreach(var field in OuterFlags)Flag(outer,field,true);
        foreach(var field in Denials)Flag(outer,field,false);
        Flag(outer,"forced_stop",false);
        Require(Text(outer,"source")==recovered.Source&&Text(outer,"github_run_id")==recovered.WorkflowRun
            && Hash(outer,"build_sha256")==recovered.Build&&Hash(outer,"manifest_sha256")==recovered.ManifestSha
            && Hash(outer,"reviewed_host_security_pin_sha256")==Hash(next,"prior_reviewed_pin_sha256")
            && Hash(outer,"prior_recovery_receipt_sha256")==Hash(next,"recovery_receipt_sha256")
            && Hash(outer,"prior_archive_marker_sha256")==recovered.ArchiveSha&&Hash(outer,"prior_archive_intent_sha256")==recovered.IntentSha);
        var run=Text(outer,"runtime_run_id");
        Require(PreparedDirectorJournalPolicy.IsId(run)&&run!=recovered.RunId&&run==Text(next,"prior_runtime_run_id"));
        var cleanParent=PreparedDirectorJson.Integer(outer,"own_parent_pid",1,int.MaxValue);
        var cleanChild=PreparedDirectorJson.Integer(outer,"own_child_pid",1,int.MaxValue);
        var childCreation=Number(outer,"child_creation_filetime",1,long.MaxValue);
        int[] identities=[recovered.PriorParentPid,recovered.PriorChildPid,recovered.RecoveryPid,cleanParent,cleanChild];
        Require(identities.Distinct().Count()==identities.Length);
        var samples=Number(outer,"sample_count",1,100000);_=Number(outer,"child_samples",1,samples);
        _=Number(outer,"listener_samples",0,0);_=Number(outer,"parent_endpoint_samples",0,0);
        _=Number(outer,"remaining_child_count",0,0);_=Number(outer,"exit_code",3,3);
        _=Number(outer,"elapsed_ms",1,1350000);_=Number(outer,"protected_count",40,40);
        Require(outer.GetProperty("unexpected_processes").ValueKind==JsonValueKind.Array
            && outer.GetProperty("unexpected_processes").GetArrayLength()==0
            && outer.GetProperty("observation_sha256").ValueKind==JsonValueKind.Null
            && outer.GetProperty("python_module_observation_sha256").ValueKind==JsonValueKind.Null);
        var failure=outer.GetProperty("failure");PreparedDirectorJson.Exact(failure,"stage","code","hresult");
        Require(Text(failure,"stage")=="actual_candidate_receipt"&&Text(failure,"code")=="R9_CANDIDATE_OBSERVATION_NOT_COMPLETE"
            && Number(failure,"hresult",Held,Held)==Held);
        var fixedEntry=outer.GetProperty("entry_failure_fixed");PreparedDirectorJson.Exact(fixedEntry,"stage","hresult_hex");
        Require(Text(fixedEntry,"stage")=="owned_runtime"&&Text(fixedEntry,"hresult_hex")=="80131501");
        using var parentDocument=Parse(parentRaw,Hash(next,"prior_clean_stop_parent_receipt_sha256"));var parent=parentDocument.RootElement;
        PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        Require(Number(parent,"pid",1,int.MaxValue)==cleanParent
            && Text(parent,"mode")=="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security"
            && Hash(parent,"exe_sha256")==recovered.Build);
        var parentCreation=Number(parent,"creation_filetime",1,long.MaxValue);
        Require(parentCreation>=recovered.RecoveryCreation&&childCreation>=parentCreation);
        var diagSha=Hash(next,"prior_clean_stop_diagnostic_sha256");
        Require(Hash(outer,"diagnostic_sha256")==diagSha);
        using var diagDocument=Parse(diagnosticRaw,diagSha);var diagnostic=diagDocument.RootElement;
        PreparedDirectorJson.Exact(diagnostic,DiagnosticFields);
        Require(Text(diagnostic,"schema")=="picotoopet.prepared-director-runtime-diagnostic/1"&&Text(diagnostic,"stage")=="listener");
        Flag(diagnostic,"candidate_only",true);Flag(diagnostic,"clean_stop_verified",true);Flag(diagnostic,"guard_failed",false);
        Flag(diagnostic,"stdout_truncated",false);Flag(diagnostic,"stderr_truncated",false);
        Flag(diagnostic,"no_post",true);Flag(diagnostic,"enrollment_allowed",false);
        _=Number(diagnostic,"hresult",Canceled,Canceled);_=Number(diagnostic,"stdout_characters",0,0);
        _=Number(diagnostic,"stderr_characters",0,1<<20);
        Require(diagnostic.GetProperty("guard_first_failure").ValueKind==JsonValueKind.Null);
        var summary=outer.GetProperty("diagnostic_summary");PreparedDirectorJson.Exact(summary,SummaryFields);
        foreach(var field in SummaryFields)
            Require(summary.GetProperty(field).GetRawText()==diagnostic.GetProperty(field).GetRawText());
        scope.Recheck(ct);
        return new Context(freshRoot,future,journal.Last.FinalPath,module.Clone(),recovered.PriorParentPid,recovered.PriorChildPid,recovered.RecoveryPid,cleanParent,cleanChild,childCreation,priorRoot,
            [(recovered.PriorParentPid,recovered.PriorParentCreation),(recovered.PriorChildPid,recovered.PriorChildCreation),
             (recovered.RecoveryPid,recovered.RecoveryCreation),(cleanParent,parentCreation),(cleanChild,childCreation)]);
    }

    private static bool DistinctTree(string first,string second)
        =>!string.Equals(first,second,StringComparison.OrdinalIgnoreCase)
        && !first.StartsWith(second+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
        && !second.StartsWith(first+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static JsonDocument Parse(byte[] raw,string sha)
    {
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha)&&PreparedDirectorJson.Digest(raw)==sha);
        return PreparedDirectorJson.Parse(raw,Limit);
    }
    private static string Text(JsonElement root,string field)=>PreparedDirectorJson.Text(root,field);
    private static string Hash(JsonElement root,string field)
    {var value=PreparedDirectorJson.Hash(root,field);Require(PreparedDirectorRuntimeCandidatePins.IsHash(value));return value;}
    private static long Number(JsonElement root,string field,long min,long max)
    {
        var value=root.GetProperty(field);
        Require(value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out _)&&value.GetInt64()>=min&&value.GetInt64()<=max);
        return value.GetInt64();
    }
    private static void Flag(JsonElement root,string field,bool value)
        =>Require(root.GetProperty(field).ValueKind==(value?JsonValueKind.True:JsonValueKind.False));
    private static void CandidateFlags(JsonElement root,string schema)
    {
        Require(Text(root,"schema")==schema);Flag(root,"candidate_only",true);
        foreach(var field in Denials)Flag(root,field,false);
    }
}
