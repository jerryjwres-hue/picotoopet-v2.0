using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Core.Production;

// Internal data-only contract. A separate trusted Desktop binder must hold the
// actual evidence paths, independently check the explicit owner decision and
// current protection/absence twice, and invoke the journal under that custody.
// A digest here is a binding, NOT authentication, readiness or authorization.
internal sealed class PreparedDirectorTerminalDiagnosticDisposition
{
    private const string ProofSchema="picotoopet.prepared-director-terminal-diagnostic-disposition/1";
    private const string ReceiptSchema="picotoopet.prepared-director-terminal-diagnostic-disposition-receipt/1";
    private const string Scope="R9_OFFICIAL_ISOLATED_CONTROLLED_GUI_INSTALLED_ABORT_CONTINUATION";
    private const string Mode="--p0-prepared-runtime-installed-profile-abort-continuation";
    private const string TerminalFailure="R9_UNEXPECTED_GRANDCHILD";
    private const int Limit=64<<10;
    private static readonly string[] Authority=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] ProofHashes=["profile_manifest_sha256","original_manifest_sha256","build_sha256","marker_sha256",
        "original_consumed_use_sha256","continuation_use_sha256","owner_decision_sha256","current_observation_sha256","historical_evidence_sha256","settled_baseline_sha256",
        "outer_receipt_sha256","parent_receipt_sha256","precheck_sha256","progress_verification_sha256","mirror_marker_sha256","continuation_pin_sha256",
        "prior_successor_pin_sha256","failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256","installed_recovery_outer_sha256","original_aborted_outer_sha256"];
    private static readonly string[] ProofTrue=["candidate_only","no_post","forced_stop"];
    private static readonly string[] ProofFalse=[..Authority,"prior_clean_stop_verified","prior_closure_verified","successor_allowed"];
    private static readonly string[] ProofFields=[..ProofHashes,..ProofTrue,..ProofFalse,"schema","decision","run_id","predecessor_run_id","source","github_run_id","fresh_run_root",
        "parent_pid","parent_creation_filetime","child_pid","child_creation_filetime"];
    private static readonly string[] BoundHistory=["prior_successor_pin_sha256","failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256",
        "installed_recovery_outer_sha256","original_aborted_outer_sha256"];
    private static readonly string[] ReceiptFields=[..ProofFields,"state","proof_sha256","prior_exit_code","prior_remaining_child_count","prior_unexpected_process_count","prior_failure","prior_wait_or_permit_observed"];
    private static readonly string[] OuterTrue=["reviewed_pin_and_proof_unchanged","continuation_use_verified","historical_census_verified","prior_archive_unchanged",
        "verified_child_marker","parent_exited","child_exited","forced_stop","protected_unchanged","official_payload_unchanged","fixed_ports_idle",
        "authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static readonly string[] OuterFalse=[..Authority,"remaining_census_verified","snapshot_reuse_requested","historical_cui_equivalence_claimed",
        "runtime_uncertainty_marker_absent","no_normal_product_after"];
    private static readonly string[] OuterNull=["remaining_child_count","product_historical_blocker","observation_sha256","diagnostic_sha256",
        "python_module_observation_sha256","diagnostic_summary","entry_failure_fixed"];
    private static readonly string[] OuterHashes=["reviewed_host_security_pin_sha256","failed_transition_pin_sha256","failed_prior_outer_receipt_sha256",
        "failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256","installed_recovery_outer_sha256","original_consumed_use_sha256",
        "original_aborted_outer_sha256","partial_observation_sha256","post_observation_sha256","continuation_use_sha256","build_sha256","manifest_sha256",
        "original_runtime_manifest_sha256","prior_recovery_receipt_sha256","prior_archive_marker_sha256","prior_archive_intent_sha256","historical_pin_sha256",
        "terminal_outer_receipt_sha256"];
    private static readonly string[] OuterFields=[..OuterTrue,..OuterFalse,..OuterNull,..OuterHashes,"scope","state","failed_prior_run_id","continuation_use_state",
        "historical_blockers","product_historical_blocker_state","source","github_run_id","launch_profile","site_policy","base_site_policy","own_parent_pid",
        "own_child_pid","child_creation_filetime","runtime_run_id","marker_phase_last","sample_count","child_samples","listener_samples","parent_endpoint_samples",
        "unexpected_processes","exit_code","elapsed_ms","protected_count","failure"];
    private static readonly string[] ChainFields=["failed_transition_pin_sha256","failed_prior_outer_receipt_sha256","failed_prior_archive_marker_sha256",
        "failed_prior_archive_intent_sha256","installed_recovery_outer_sha256","original_consumed_use_sha256","original_aborted_outer_sha256",
        "partial_observation_sha256","post_observation_sha256","reviewed_host_security_pin_sha256"];
    private static readonly string[] PrecheckOtherHashes=["official_verification_receipt_sha256","completed_history_pin_sha256","completed_history_outer_sha256",
        "completed_history_progress_sha256","prior_runtime_marker_sha256","prior_clean_stop_outer_receipt_sha256","prior_clean_stop_parent_receipt_sha256",
        "prior_clean_stop_diagnostic_sha256","recent_clean_stop_outer_receipt_sha256","recent_startup_progress_sha256","latest_clean_stop_outer_receipt_sha256",
        "latest_startup_progress_sha256","latest_bootstrap_progress_sha256","recovery_receipt_sha256"];
    private static readonly string[] PrecheckTrue=["fixed_ports_idle","continuation_use_absent_before_start","candidate_only","no_install","no_post"];
    private static readonly string[] PrecheckFields=[..PrecheckOtherHashes,..ChainFields,..PrecheckTrue,..Authority,"scope","source","run","exe_sha256",
        "runtime_candidate_manifest_sha256","installed_launch_profile_sha256","current","rollback","protected_count","journal_count","failed_prior_run_id"];
    private static readonly string[] ContinuationHashes=["profile_manifest_sha256","original_manifest_sha256","build_sha256","consumed_successor_pin_sha256",
        "consumed_use_sha256","aborted_outer_receipt_sha256","aborted_parent_receipt_sha256","aborted_precheck_sha256","aborted_progress_verification_sha256",
        "partial_observation_sha256","post_observation_sha256"];
    private static readonly string[] ContinuationFields=[..ContinuationHashes,..Authority,"schema","candidate_only","profile_manifest_path","source","github_run_id",
        "fresh_run_root","consumed_successor_pin_path","aborted_outer_receipt_path","partial_observation_path","post_observation_path"];

    private readonly byte[] _receipt;
    private readonly Dictionary<string,string> _hashes;
    internal string RunId{get;}
    internal string PredecessorRunId{get;}
    internal string FreshRunRoot{get;}
    internal string ProfileSha=>Digest("profile_manifest_sha256");
    internal string OriginalManifestSha=>Digest("original_manifest_sha256");
    internal bool HasFullProof{get;}
    internal string MarkerSha=>Digest("marker_sha256");
    internal int ParentPid{get;}
    internal long ParentCreation{get;}
    internal int ChildPid{get;}
    internal long ChildCreation{get;}
    internal string Digest(string field)=>_hashes[field];
    internal byte[] IntentBytes()=>(byte[])_receipt.Clone();
    internal byte[] MarkerBytes()=>JsonSerializer.SerializeToUtf8Bytes(new PreparedDirectorRuntimeMarker(
        "picotoopet.prepared-director-runtime-in-progress/1",RunId,ProfileSha,null,"OwnedWaiting",ChildPid,ChildCreation));
    private PreparedDirectorTerminalDiagnosticDisposition(JsonElement receipt,byte[] bytes,bool hasFullProof)
    {
        HasFullProof=hasFullProof;
        _receipt=(byte[])bytes.Clone();
        _hashes=ProofHashes.Append("proof_sha256").ToDictionary(static key=>key,key=>Hash(receipt,key),StringComparer.Ordinal);
        RunId=Text(receipt,"run_id");PredecessorRunId=Text(receipt,"predecessor_run_id");FreshRunRoot=Text(receipt,"fresh_run_root");
        ParentPid=(int)Number(receipt,"parent_pid",1,int.MaxValue);ParentCreation=Number(receipt,"parent_creation_filetime",1,long.MaxValue);
        ChildPid=(int)Number(receipt,"child_pid",1,int.MaxValue);ChildCreation=Number(receipt,"child_creation_filetime",ParentCreation,long.MaxValue);
        Require(ParentPid!=ChildPid&&PreparedDirectorJson.Digest(MarkerBytes())==MarkerSha);
    }

    // Pure parser; does not open a file, start a process, obtain a GPU lease or
    // infer current state from historical absence/forced-stop observations.
    internal static PreparedDirectorTerminalDiagnosticDisposition Parse(byte[] proofRaw,string proofSha,byte[] outerRaw,
        byte[] parentRaw,byte[] precheckRaw,byte[] verifierRaw,byte[] mirrorRaw,byte[] continuationRaw)
    {
        Require(PreparedDirectorJson.Digest(proofRaw)==proofSha);
        using var proofDoc=PreparedDirectorJson.Parse(proofRaw,Limit);var proof=proofDoc.RootElement;
        PreparedDirectorJson.Exact(proof,ProofFields);RequireProof(proof,ProofSchema);
        Require(proofRaw.AsSpan().SequenceEqual(CanonicalJson.Serialize(JsonNode.Parse(proofRaw)!)));
        using var outerDoc=Pinned(outerRaw,proof,"outer_receipt_sha256");var outer=outerDoc.RootElement;
        PreparedDirectorJson.Exact(outer,OuterFields);Flags(outer,OuterTrue,true);Flags(outer,OuterFalse,false);
        foreach(var name in OuterNull)Null(outer,name);foreach(var name in OuterHashes)_=Hash(outer,name);
        Require(Text(outer,"scope")==Scope&&Text(outer,"state")=="HELD"&&Text(outer,"continuation_use_state")=="VERIFIED_CONSUMED_NO_AUTHORITY"
            &&Text(outer,"marker_phase_last")=="OwnedWaiting"&&Text(outer,"product_historical_blocker_state")=="ABSENT"
            &&Text(outer,"launch_profile")=="standalone-gui-closed-selected-layout-v1"&&Text(outer,"site_policy")=="NO_SITE_USER_OR_PTH"
            &&Text(outer,"base_site_policy")=="EMPTY_NO_FALLBACK"&&Text(outer,"runtime_run_id")==Text(proof,"run_id")
            &&Text(outer,"failed_prior_run_id")==Text(proof,"predecessor_run_id")&&Text(outer,"source")==Text(proof,"source")
            &&Text(outer,"github_run_id")==Text(proof,"github_run_id")&&Hash(outer,"build_sha256")==Hash(proof,"build_sha256")
            &&Hash(outer,"manifest_sha256")==Hash(proof,"profile_manifest_sha256")&&Hash(outer,"original_runtime_manifest_sha256")==Hash(proof,"original_manifest_sha256")
            &&Hash(outer,"reviewed_host_security_pin_sha256")==Hash(proof,"continuation_pin_sha256")
            &&Hash(outer,"original_consumed_use_sha256")==Hash(proof,"original_consumed_use_sha256")&&Hash(outer,"continuation_use_sha256")==Hash(proof,"continuation_use_sha256"));
        var samples=Number(outer,"sample_count",1,100000);_=Number(outer,"child_samples",1,samples);
        _=Number(outer,"listener_samples",0,0);_=Number(outer,"parent_endpoint_samples",0,0);_=Number(outer,"exit_code",-1,-1);
        _=Number(outer,"elapsed_ms",1,22*60*1000);_=Number(outer,"protected_count",40,40);
        var failure=outer.GetProperty("failure");PreparedDirectorJson.Exact(failure,"stage","code","hresult");
        Require(Text(failure,"stage")=="watchdog"&&Text(failure,"code")==TerminalFailure);
        _=Number(failure,"hresult",unchecked((int)0x80131501),unchecked((int)0x80131501));
        using var parentDoc=Pinned(parentRaw,proof,"parent_receipt_sha256");var parent=parentDoc.RootElement;
        PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        var pid=Number(parent,"pid",1,int.MaxValue);var creation=Number(parent,"creation_filetime",1,long.MaxValue);
        var child=Number(outer,"own_child_pid",1,int.MaxValue);var childCreation=Number(outer,"child_creation_filetime",creation,long.MaxValue);
        Require(pid!=child&&Number(outer,"own_parent_pid",1,int.MaxValue)==pid&&Text(parent,"mode")==Mode&&Hash(parent,"exe_sha256")==Hash(proof,"build_sha256"));
        Require(Number(proof,"parent_pid",1,int.MaxValue)==pid&&Number(proof,"parent_creation_filetime",1,long.MaxValue)==creation
            &&Number(proof,"child_pid",1,int.MaxValue)==child&&Number(proof,"child_creation_filetime",1,long.MaxValue)==childCreation);
        RequireUnexpected(outer,pid,child,childCreation);
        using var preDoc=Pinned(precheckRaw,proof,"precheck_sha256");var pre=preDoc.RootElement;
        PreparedDirectorJson.Exact(pre,PrecheckFields);Flags(pre,PrecheckTrue,true);Flags(pre,Authority,false);
        foreach(var hash in PrecheckOtherHashes)_=Hash(pre,hash);foreach(var hash in ChainFields)Require(Hash(pre,hash)==Hash(outer,hash));
        Require(Text(pre,"scope")=="R9_OFFICIAL_EXACT_GUI_INSTALLED_ABORT_CONTINUATION"&&Text(pre,"source")==Text(proof,"source")
            &&Text(pre,"run")==Text(proof,"github_run_id")&&Hash(pre,"exe_sha256")==Hash(proof,"build_sha256")
            &&Hash(pre,"runtime_candidate_manifest_sha256")==Hash(proof,"original_manifest_sha256")&&Hash(pre,"installed_launch_profile_sha256")==Hash(proof,"profile_manifest_sha256")
            &&Text(pre,"failed_prior_run_id")==Text(proof,"predecessor_run_id")&&Hash(pre,"completed_history_pin_sha256")==Hash(outer,"historical_pin_sha256")
            &&Hash(pre,"completed_history_outer_sha256")==Hash(outer,"terminal_outer_receipt_sha256")
            &&Hash(pre,"prior_runtime_marker_sha256")==Hash(outer,"prior_archive_marker_sha256")&&Hash(pre,"recovery_receipt_sha256")==Hash(outer,"prior_recovery_receipt_sha256"));
        var current=Text(pre,"current");var rollback=Text(pre,"rollback");Require(Label(current,128)&&Label(rollback,128)&&current!=rollback);
        _=Number(pre,"protected_count",40,40);_=Number(pre,"journal_count",28,28);
        using var verifierDoc=Pinned(verifierRaw,proof,"progress_verification_sha256");var verifier=verifierDoc.RootElement;
        PreparedDirectorJson.Exact(verifier,"schema","state","source","github_run_id","build_sha256","manifest_sha256","reviewed_host_security_pin_sha256",
            "outer_receipt_sha256","progress_sha256","progress_bytes","candidate_only","diagnostic_only","runtime_readiness_verified","enrollment_allowed",
            "render_or_post_allowed","measurement_note","facts");
        Require(Text(verifier,"schema")=="picotoopet.prepared-director-outer-startup-progress-verification/1"
            &&Text(verifier,"state")=="HELD_PROCESS_CLOSURE_UNVERIFIED"&&Text(verifier,"source")==Text(proof,"source")
            &&Text(verifier,"github_run_id")==Text(proof,"github_run_id")&&Hash(verifier,"build_sha256")==Hash(proof,"build_sha256")
            &&Hash(verifier,"manifest_sha256")==Hash(proof,"profile_manifest_sha256")&&Hash(verifier,"reviewed_host_security_pin_sha256")==Hash(proof,"continuation_pin_sha256")
            &&Hash(verifier,"outer_receipt_sha256")==Hash(proof,"outer_receipt_sha256")
            &&Text(verifier,"measurement_note")=="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION");
        Flags(verifier,["candidate_only","diagnostic_only"],true);Flags(verifier,Authority,false);
        foreach(var name in new[]{"progress_sha256","progress_bytes","facts"})Null(verifier,name);
        using var mirrorDoc=Pinned(mirrorRaw,proof,"mirror_marker_sha256");var mirror=mirrorDoc.RootElement;
        PreparedDirectorJson.Exact(mirror,"schema","manifest_sha256","files_count","bytes");
        Require(Text(mirror,"schema")=="picotoopet.prepared-runtime-installed-mirror/1"&&Hash(mirror,"manifest_sha256")==Hash(proof,"profile_manifest_sha256"));
        _=Number(mirror,"files_count",1,100000);_=Number(mirror,"bytes",1,100L<<30);
        using var continuationDoc=Pinned(continuationRaw,proof,"continuation_pin_sha256");var continuation=continuationDoc.RootElement;
        PreparedDirectorJson.Exact(continuation,ContinuationFields);Flags(continuation,["candidate_only"],true);Flags(continuation,Authority,false);
        foreach(var hash in ContinuationHashes)_=Hash(continuation,hash);
        Require(Text(continuation,"schema")=="picotoopet.prepared-director-installed-profile-abort-continuation/1"
            &&Text(continuation,"source")==Text(proof,"source")&&Text(continuation,"github_run_id")==Text(proof,"github_run_id")
            &&Text(continuation,"fresh_run_root")==Text(proof,"fresh_run_root")&&Hash(continuation,"build_sha256")==Hash(proof,"build_sha256")
            &&Hash(continuation,"profile_manifest_sha256")==Hash(proof,"profile_manifest_sha256")&&Hash(continuation,"original_manifest_sha256")==Hash(proof,"original_manifest_sha256")
            &&Hash(continuation,"consumed_use_sha256")==Hash(proof,"original_consumed_use_sha256")
            &&Hash(continuation,"aborted_outer_receipt_sha256")==Hash(outer,"original_aborted_outer_sha256")
            &&Hash(continuation,"partial_observation_sha256")==Hash(outer,"partial_observation_sha256")
            &&Hash(continuation,"post_observation_sha256")==Hash(outer,"post_observation_sha256"));
        foreach(var key in new[]{"profile_manifest_path","consumed_successor_pin_path","aborted_outer_receipt_path","partial_observation_path","post_observation_path"})
            Require(SafePath(Text(continuation,key)));
        Require(Hash(proof,"prior_successor_pin_sha256")==Hash(continuation,"consumed_successor_pin_sha256"));
        foreach(var hash in BoundHistory.Skip(1))Require(Hash(proof,hash)==Hash(outer,hash));
        var receipt=JsonNode.Parse(proofRaw)!.AsObject();
        receipt["schema"]=ReceiptSchema;receipt["state"]="CANDIDATE_TERMINAL_QUARANTINE_INTENT_NO_AUTHORITY";receipt["proof_sha256"]=proofSha;
        receipt["prior_successor_pin_sha256"]=Hash(continuation,"consumed_successor_pin_sha256");
        foreach(var hash in BoundHistory.Skip(1))receipt[hash]=Hash(outer,hash);
        receipt["parent_pid"]=pid;receipt["parent_creation_filetime"]=creation;receipt["child_pid"]=child;receipt["child_creation_filetime"]=childCreation;
        receipt["prior_exit_code"]=-1;receipt["prior_remaining_child_count"]=null;receipt["prior_unexpected_process_count"]=2;
        receipt["prior_failure"]=TerminalFailure;receipt["prior_wait_or_permit_observed"]=null;
        return ParseReceipt(CanonicalJson.Serialize(receipt),hasFullProof:true);
    }

    private static void RequireUnexpected(JsonElement outer,long parent,long child,long childCreation)
    {
        var rows=outer.GetProperty("unexpected_processes");Require(rows.ValueKind==JsonValueKind.Array&&rows.GetArrayLength()==2);
        var observed=new Dictionary<long,string>();
        foreach(var row in rows.EnumerateArray())
        {
            PreparedDirectorJson.Exact(row,"pid","parent","name","observed_cim_creation_filetime","observed_cim_image_path_sha256","classification");
            var pid=Number(row,"pid",1,int.MaxValue);var name=Text(row,"name");
            Require(pid!=parent&&pid!=child&&Number(row,"parent",1,int.MaxValue)==child&&Label(name,255)
                &&Text(row,"classification")=="UNEXPECTED_OWN_TREE_ROW"&&observed.TryAdd(pid,name));
            _=Number(row,"observed_cim_creation_filetime",childCreation,long.MaxValue);
            if(row.GetProperty("observed_cim_image_path_sha256").ValueKind!=JsonValueKind.Null)_=Hash(row,"observed_cim_image_path_sha256");
        }
        var blockers=outer.GetProperty("historical_blockers");Require(blockers.ValueKind==JsonValueKind.Array&&blockers.GetArrayLength()==1);
        var b=blockers[0];PreparedDirectorJson.Exact(b,"classification","expected_pid","expected_creation_filetime","observed_pid","observed_parent_pid",
            "observed_creation_filetime","observed_toolhelp_basename","image_basename","image_path_sha256","query_hresult");
        Require(Text(b,"classification")=="HISTORICAL_PARENT_ROW"&&Number(b,"expected_pid",1,int.MaxValue)==child
            &&Number(b,"expected_creation_filetime",1,long.MaxValue)==childCreation&&Number(b,"observed_parent_pid",1,int.MaxValue)==child
            &&observed.TryGetValue(Number(b,"observed_pid",1,int.MaxValue),out var matchedName)&&matchedName==Text(b,"observed_toolhelp_basename"));
        foreach(var name in new[]{"observed_creation_filetime","image_basename","image_path_sha256","query_hresult"})Null(b,name);
    }

    // Receipt/index parsing never supplies evidence for a new mutation.
    internal static PreparedDirectorTerminalDiagnosticDisposition ParseIntent(byte[] bytes)
        =>ParseReceipt(bytes,hasFullProof:false);
    private static PreparedDirectorTerminalDiagnosticDisposition ParseReceipt(byte[] bytes,bool hasFullProof)
    {
        using var doc=PreparedDirectorJson.Parse(bytes,Limit);var value=doc.RootElement;
        PreparedDirectorJson.Exact(value,ReceiptFields);RequireProof(value,ReceiptSchema);
        Require(Text(value,"state")=="CANDIDATE_TERMINAL_QUARANTINE_INTENT_NO_AUTHORITY"&&Text(value,"prior_failure")==TerminalFailure);
        _=Number(value,"prior_exit_code",-1,-1);_=Number(value,"prior_unexpected_process_count",2,2);Null(value,"prior_remaining_child_count");Null(value,"prior_wait_or_permit_observed");
        foreach(var hash in BoundHistory)_=Hash(value,hash);
        var canonical=JsonNode.Parse(bytes)!.AsObject();
        Require(bytes.AsSpan().SequenceEqual(CanonicalJson.Serialize(canonical)));
        var original=new JsonObject();
        foreach(var field in ProofFields)original[field]=canonical[field]?.DeepClone();
        original["schema"]=ProofSchema;
        Require(PreparedDirectorJson.Digest(CanonicalJson.Serialize(original))==Hash(value,"proof_sha256"));
        return new(value,bytes,hasFullProof);
    }
    private static void RequireProof(JsonElement value,string schema)
    {
        Require(Text(value,"schema")==schema&&Text(value,"decision")=="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY");
        Flags(value,ProofTrue,true);Flags(value,ProofFalse,false);
        foreach(var hash in ProofHashes)_=Hash(value,hash);
        var parent=Number(value,"parent_pid",1,int.MaxValue);var parentCreation=Number(value,"parent_creation_filetime",1,long.MaxValue);
        Require(Number(value,"child_pid",1,int.MaxValue)!=parent);_=Number(value,"child_creation_filetime",parentCreation,long.MaxValue);
        var run=Text(value,"run_id");var prior=Text(value,"predecessor_run_id");
        var source=Text(value,"source");var workflow=Text(value,"github_run_id");var root=Text(value,"fresh_run_root");
        Require(PreparedDirectorJournalPolicy.IsId(run)&&PreparedDirectorJournalPolicy.IsId(prior)&&run!=prior
            &&source.Length==40&&source.Any(static c=>c!='0')&&source.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            &&workflow.Length is >=1 and <=20&&workflow[0]!='0'&&workflow.All(char.IsAsciiDigit)
            &&SafePath(root)&&Path.GetFileName(root)=="candidate-run"
            &&Path.GetFileName(Path.GetDirectoryName(root))=="installed-abort-continuation-"+Hash(value,"original_consumed_use_sha256")
            &&Hash(value,"original_manifest_sha256")!=Hash(value,"profile_manifest_sha256"));
    }
    private static bool SafePath(string path)=>path.Length is >0 and <=4096&&Path.IsPathFullyQualified(path)&&path.Length>3
        &&char.IsAsciiLetter(path[0])&&path[1]==':'&&path[2]==Path.DirectorySeparatorChar&&!path[2..].Contains(':')&&!path.Contains('~')
        &&!path.Contains('/')&&!path.Any(char.IsControl)&&Path.GetFullPath(path)==path;
    private static bool Label(string text,int limit)=>text.Length>0&&text.Length<=limit&&!text.Any(char.IsControl)&&!text.Contains('/')&&!text.Contains('\\');
    private static JsonDocument Pinned(byte[] raw,JsonElement proof,string hash)
    {Require(PreparedDirectorJson.Digest(raw)==Hash(proof,hash));return PreparedDirectorJson.Parse(raw,Limit);}
    private static string Text(JsonElement value,string key)=>PreparedDirectorJson.Text(value,key);
    private static string Hash(JsonElement value,string key){var result=PreparedDirectorJson.Hash(value,key);Require(result.Any(static c=>c!='0'));return result;}
    private static long Number(JsonElement value,string key,long min,long max)
    {var row=value.GetProperty(key);var n=0L;Require(row.ValueKind==JsonValueKind.Number&&row.TryGetInt64(out n)&&n>=min&&n<=max);return n;}
    private static void Flags(JsonElement value,string[] fields,bool expected)
    {foreach(var field in fields)Require(value.GetProperty(field).ValueKind==(expected?JsonValueKind.True:JsonValueKind.False));}
    private static void Null(JsonElement value,string key)=>Require(value.GetProperty(key).ValueKind==JsonValueKind.Null);
    private static void Require(bool condition)=>PreparedDirectorJson.Require(condition,"MEDIA_PREPARED_DIRECTOR_TERMINAL_DISPOSITION_INVALID");
}
