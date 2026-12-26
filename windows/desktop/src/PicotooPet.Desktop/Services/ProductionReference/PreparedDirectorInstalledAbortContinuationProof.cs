using System.Globalization;
using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// The ONLY continuation of a consumed installed successor whose original
// private observation proves it stopped before any runtime child/marker.
// This is not recursive, not a clean-stop claim, and never reuses code/media.
internal static class PreparedDirectorInstalledAbortContinuationProof
{
    private const int Limit=64<<10;
    private const string PinLeaf="installed-profile-abort-continuation-pin.json";
    private static readonly string[] Authority=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] PinHashes=["profile_manifest_sha256","original_manifest_sha256","build_sha256","consumed_successor_pin_sha256","consumed_use_sha256",
        "aborted_outer_receipt_sha256","aborted_parent_receipt_sha256","aborted_precheck_sha256","aborted_progress_verification_sha256",
        "partial_observation_sha256","post_observation_sha256"];
    private static readonly string[] PinFields=[..Authority,..PinHashes,"schema","candidate_only","profile_manifest_path","source","github_run_id","fresh_run_root",
        "consumed_successor_pin_path","aborted_outer_receipt_path","partial_observation_path","post_observation_path"];
    private static readonly string[] OuterTrue=["reviewed_pin_and_proof_unchanged","predecessor_use_verified","remaining_census_verified","prior_archive_unchanged",
        "parent_exited","child_exited","forced_stop","official_payload_unchanged","fixed_ports_idle","runtime_uncertainty_marker_absent","no_normal_product_after",
        "authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static readonly string[] OuterFalse=["snapshot_reuse_requested","historical_cui_equivalence_claimed","verified_child_marker","protected_unchanged"];
    private static readonly string[] OuterZero=["own_child_pid","child_creation_filetime","child_samples","listener_samples","parent_endpoint_samples","remaining_child_count"];
    private static readonly string[] OuterNull=["observation_sha256","diagnostic_sha256","python_module_observation_sha256","diagnostic_summary","entry_failure_fixed"];
    private static readonly string[] OuterFields=[..Authority,..OuterTrue,..OuterFalse,..OuterZero,..OuterNull,"scope","state","reviewed_host_security_pin_sha256","failed_transition_pin_sha256",
        "failed_prior_run_id","failed_prior_outer_receipt_sha256","failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256","installed_recovery_outer_sha256",
        "predecessor_use_state","predecessor_use_sha256","prior_recovery_receipt_sha256","prior_archive_marker_sha256","prior_archive_intent_sha256",
        "source","github_run_id","build_sha256","manifest_sha256","original_runtime_manifest_sha256","launch_profile","historical_pin_sha256","terminal_outer_receipt_sha256",
        "site_policy","base_site_policy","own_parent_pid","runtime_run_id","marker_phase_last","sample_count","unexpected_processes","exit_code","elapsed_ms","protected_count","failure"];
    private static readonly string[] PrecheckFields=["scope","source","run","exe_sha256","official_verification_receipt_sha256","runtime_candidate_manifest_sha256",
        "installed_launch_profile_sha256","completed_history_pin_sha256","completed_history_outer_sha256","completed_history_progress_sha256","current","rollback",
        "protected_count","journal_count","fixed_ports_idle","prior_runtime_marker_sha256","prior_clean_stop_outer_receipt_sha256","prior_clean_stop_parent_receipt_sha256",
        "prior_clean_stop_diagnostic_sha256","recent_clean_stop_outer_receipt_sha256","recent_startup_progress_sha256","latest_clean_stop_outer_receipt_sha256",
        "latest_startup_progress_sha256","latest_bootstrap_progress_sha256","recovery_receipt_sha256","reviewed_host_security_pin_sha256","failed_transition_pin_sha256",
        "failed_prior_run_id","failed_prior_outer_receipt_sha256","failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256","installed_recovery_outer_sha256",
        "predecessor_use_absent_before_start","no_install","no_post"];
    private static readonly string[] PostTrue=["candidate_only","no_post","protected_unchanged","journal_unchanged","installed_unchanged","rollback_unchanged",
        "hold_unchanged","prior_evidence_unchanged","prior_identities_absent","retained_paths_idle","fixed_ports_idle","runtime_marker_absent","flux_marker_absent","observations_absent"];
    private static readonly string[] WitnessLeaves=["candidate-run","outer-exe-cache","outer-exe-temp","outer-acceptance-private.json","own-parent.json","precheck.json","outer-startup-progress-verification-private.json"];
    internal sealed record Context(PreparedDirectorInstalledRecoveredSuccessorProof.Context Prior,PreparedDirectorInstalledPartialPrefix Prefix,
        LocalEditorialDirectoryChain ProofRoot,LocalEditorialDirectoryChain FutureParent,LocalEditorialDirectoryChain AbortedWitness,
        string FreshRoot,string ProfileSha,string PinSha,string BuildSha,string UseSha,string OuterSha,
        (int Pid,long Creation)[] Identities,(int Parent,int Child)[] Pairs,string[] ProtectedRoots,string[] RetainedCacheMembers);
    internal sealed record Documents(PreparedDirectorInstalledRecoveredSuccessorProof.Context Prior,LocalEditorialDirectoryChain ProofRoot,
        LocalEditorialDirectoryChain FutureParent,LocalEditorialDirectoryChain AbortedWitness,string FreshRoot,string ProfileSha,string PinSha,string BuildSha,
        string UseSha,string OuterSha,(int Pid,long Creation)[] Identities,(int Parent,int Child)[] Pairs,string[] ProtectedRoots,string[] RetainedCacheMembers,
        JsonElement Partial,string AbortedRoot);
    internal static async Task<Context> ReadAsync(RuntimeFileScope scope,RuntimeFileScope prefixScope,string pinPath,string pinSha,PreparedDirectorInstalledLaunchProfile profile,
        string build,string fresh,string journal,CancellationToken ct)
    {
        var docs=await ReadDocumentsAsync(scope,pinPath,pinSha,profile.ManifestPath,profile.ManifestSha256,profile.OriginalManifestSha256,
            build,fresh,journal,profile.RuntimePins.MirrorFileCount,profile.RuntimePins.MirrorBytes,profile.RuntimePins.OriginalRootPaths,false,ct).ConfigureAwait(false);
        var measured=await profile.RuntimePins.OpenRetainedInstalledPrefixAsync(prefixScope,docs.AbortedRoot,docs.Partial,ct).ConfigureAwait(false);
        var context=new Context(docs.Prior,measured,docs.ProofRoot,docs.FutureParent,docs.AbortedWitness,docs.FreshRoot,docs.ProfileSha,docs.PinSha,docs.BuildSha,
            docs.UseSha,docs.OuterSha,docs.Identities,docs.Pairs,docs.ProtectedRoots,docs.RetainedCacheMembers);
        RequireCurrent(scope,context,ct);return context;
    }
    // Distinct terminal data-only route: never returns launch context or a
    // physical prefix lease. The normal admission above still requires absent
    // target and freshly verified full runtime and physical retained prefix.
    internal static Task<Documents> ReadForTerminalAsync(RuntimeFileScope scope,string pinPath,string pinSha,PreparedDirectorInstalledLaunchProfile.Descriptor profile,
        PreparedDirectorRuntimeCandidatePins.DocumentSummary summary,string build,string retainedRoot,string journal,CancellationToken ct)
        =>ReadDocumentsAsync(scope,pinPath,pinSha,profile.ManifestPath,profile.ManifestSha256,profile.OriginalSha256,build,retainedRoot,journal,
            summary.MirrorFileCount,summary.MirrorBytes,summary.OriginalRootPaths,true,ct);
    private static async Task<Documents> ReadDocumentsAsync(RuntimeFileScope scope,string pinPath,string pinSha,string profilePath,string profileSha,
        string originalSha,string build,string fresh,string journal,int mirrorCount,long mirrorBytes,string[] originalRoots,bool terminalRetained,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();pinPath=Local(pinPath);fresh=Local(fresh);journal=Local(journal);
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(pinSha)&&PreparedDirectorRuntimeCandidatePins.IsHash(build)
            &&Path.GetFileName(pinPath)==PinLeaf&&PreparedDirectorRuntimeCandidatePins.PathExists(fresh)==terminalRetained);
        var proof=scope.DirectoryFor(Path.GetDirectoryName(pinPath)!);var future=scope.DirectoryFor(Path.GetDirectoryName(fresh)!);
        Require(proof.Last.FinalPath==Path.GetDirectoryName(pinPath)&&Path.Combine(future.Last.FinalPath,Path.GetFileName(fresh))==fresh
            &&Path.GetFileName(fresh)=="candidate-run"&&!future.HasAncestor(proof.Last)&&!proof.HasAncestor(future.Last));
        if(terminalRetained)Require(scope.DirectoryFor(fresh).Last.FinalPath==fresh);
        RequireProofMembership(proof,ct);
        using var pinDoc=await ReadJsonAsync(scope,pinPath,pinSha,ct).ConfigureAwait(false);var pin=pinDoc.RootElement;
        PreparedDirectorJson.Exact(pin,PinFields);Flags(pin,"picotoopet.prepared-director-installed-profile-abort-continuation/1");
        Require(Text(pin,"profile_manifest_path")==profilePath&&Hash(pin,"profile_manifest_sha256")==profileSha
            &&Hash(pin,"original_manifest_sha256")==originalSha&&Hash(pin,"build_sha256")==build&&Text(pin,"fresh_run_root")==fresh);
        foreach(var hash in PinHashes)_=Hash(pin,hash);Source(pin);
        var priorPath=ExactPath(pin,"consumed_successor_pin_path");var outerPath=ExactPath(pin,"aborted_outer_receipt_path");
        var prefixPath=ExactPath(pin,"partial_observation_path");var postPath=ExactPath(pin,"post_observation_path");
        Require(Path.GetFileName(outerPath)=="outer-acceptance-private.json"&&new[]{pinPath,priorPath,outerPath,prefixPath,postPath,profilePath}
            .Distinct(StringComparer.OrdinalIgnoreCase).Count()==6);
        using var priorDoc=await ReadJsonAsync(scope,priorPath,Hash(pin,"consumed_successor_pin_sha256"),ct).ConfigureAwait(false);var priorPin=priorDoc.RootElement;
        var abortedRoot=ExactPath(priorPin,"fresh_run_root");var abortedWitness=scope.DirectoryFor(Path.GetDirectoryName(outerPath)!);
        Require(abortedWitness.Last.FinalPath==Path.GetDirectoryName(outerPath)&&Path.Combine(abortedWitness.Last.FinalPath,"candidate-run")==abortedRoot);
        var old=await PreparedDirectorInstalledRecoveredSuccessorProof.ReadForConsumedAbortAsync(scope,priorPath,Hash(pin,"consumed_successor_pin_sha256"),
            profilePath,profileSha,originalSha,Hash(priorPin,"build_sha256"),abortedRoot,journal,ct).ConfigureAwait(false);
        var failed=old.Failed.Recovery;var transition=old.Failed.Transition;var useSha=Hash(pin,"consumed_use_sha256");var outerSha=Hash(pin,"aborted_outer_receipt_sha256");
        Require(fresh==Path.Combine(Path.GetDirectoryName(abortedWitness.Last.FinalPath)!,"installed-abort-continuation-"+useSha,"candidate-run"));
        var priorRoot=scope.DirectoryFor(abortedRoot);
        foreach(var dir in old.HeldDirectories.Append(abortedWitness))
        {
            Require(!future.HasAncestor(dir.Last)&&!dir.HasAncestor(future.Last)&&!proof.HasAncestor(dir.Last)&&!dir.HasAncestor(proof.Last));
            Require(!Inside(prefixPath,dir.Last.FinalPath)&&!Inside(postPath,dir.Last.FinalPath));
        }
        Require(!Inside(prefixPath,fresh)&&!Inside(postPath,fresh)&&!Inside(prefixPath,proof.Last.FinalPath)&&!Inside(postPath,proof.Last.FinalPath)
            &&!Inside(profilePath,fresh)&&!Inside(profilePath,proof.Last.FinalPath)&&priorRoot.HasAncestor(abortedWitness.Last));
        Require(build!=old.BuildSha&&build!=old.RecoveryBuild&&build!=failed.PriorBuildSha256&&!transition.HistoricalBuilds.Contains(build,StringComparer.Ordinal)
            &&Text(pin,"source")!=old.Source&&Text(pin,"source")!=old.RecoverySource&&Text(pin,"source")!=old.Failed.Source&&!transition.HistoricalSources.Contains(Text(pin,"source"),StringComparer.Ordinal)
            &&Text(pin,"github_run_id")!=old.WorkflowRun&&Text(pin,"github_run_id")!=old.RecoveryWorkflow&&Text(pin,"github_run_id")!=old.Failed.WorkflowRun
            &&!transition.HistoricalWorkflows.Contains(Text(pin,"github_run_id"),StringComparer.Ordinal));
        var usePath=Path.Combine(journal,"prepared-director-installed-successor-"+failed.RunId+".intent.json");
        var use=await ReadRawAsync(scope,usePath,useSha,ct).ConfigureAwait(false);
        Require(use.AsSpan().SequenceEqual(ProductionSubmissionJournal.ExpectedInstalledSuccessorUse(failed.RunId,old.PinSha,profileSha,old.BuildSha,
            abortedRoot,failed.MarkerSha256,old.ArchiveIntentSha,old.RecoveryOuterSha)));
        using var outerDoc=await ReadJsonAsync(scope,outerPath,outerSha,ct).ConfigureAwait(false);var outer=outerDoc.RootElement;PreparedDirectorJson.Exact(outer,OuterFields);
        Require(Text(outer,"scope")=="R9_OFFICIAL_ISOLATED_CONTROLLED_GUI_INSTALLED_RECOVERED_SUCCESSOR"&&Text(outer,"state")=="HELD"
            &&Text(outer,"predecessor_use_state")=="VERIFIED_CONSUMED_NO_AUTHORITY"&&Text(outer,"runtime_run_id")==""&&Text(outer,"marker_phase_last")==""
            &&Text(outer,"launch_profile")=="standalone-gui-closed-selected-layout-v1"&&Text(outer,"site_policy")=="NO_SITE_USER_OR_PTH"&&Text(outer,"base_site_policy")=="EMPTY_NO_FALLBACK"
            &&Text(outer,"source")==old.Source&&Text(outer,"github_run_id")==old.WorkflowRun&&Hash(outer,"build_sha256")==old.BuildSha
            &&Hash(outer,"manifest_sha256")==profileSha&&Hash(outer,"original_runtime_manifest_sha256")==originalSha
            &&Hash(outer,"reviewed_host_security_pin_sha256")==old.PinSha&&Hash(outer,"predecessor_use_sha256")==useSha
            &&Hash(outer,"failed_transition_pin_sha256")==old.Failed.TransitionSha&&Text(outer,"failed_prior_run_id")==failed.RunId
            &&Hash(outer,"failed_prior_outer_receipt_sha256")==failed.OuterReceiptSha256&&Hash(outer,"failed_prior_archive_marker_sha256")==failed.MarkerSha256
            &&Hash(outer,"failed_prior_archive_intent_sha256")==old.ArchiveIntentSha&&Hash(outer,"installed_recovery_outer_sha256")==old.RecoveryOuterSha);
        foreach(var field in OuterTrue)Flag(outer,field,true);foreach(var field in OuterFalse.Concat(Authority))Flag(outer,field,false);
        foreach(var field in OuterZero)_=Number(outer,field,0,0);foreach(var field in OuterNull)Null(outer,field);
        _=Number(outer,"sample_count",1,100000);_=Number(outer,"exit_code",-1,-1);_=Number(outer,"elapsed_ms",1,22*60*1000);_=Number(outer,"protected_count",40,40);
        var unhandled=outer.GetProperty("unexpected_processes");Require(unhandled.ValueKind==JsonValueKind.Array&&unhandled.GetArrayLength()==0);
        var failure=outer.GetProperty("failure");PreparedDirectorJson.Exact(failure,"stage","code","hresult");
        Require(Text(failure,"stage")=="watchdog"&&Text(failure,"code")=="R9_PRIOR_PROCESS_REAPPEARED");
        _=Number(failure,"hresult",unchecked((int)0x80131501),unchecked((int)0x80131501));
        using var parentDoc=await ReadJsonAsync(scope,Path.Combine(abortedWitness.Last.FinalPath,"own-parent.json"),Hash(pin,"aborted_parent_receipt_sha256"),ct).ConfigureAwait(false);
        var parent=parentDoc.RootElement;PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        var pid=(int)Number(parent,"pid",1,int.MaxValue);var creation=Number(parent,"creation_filetime",1,long.MaxValue);
        Require(Number(outer,"own_parent_pid",1,int.MaxValue)==pid&&Text(parent,"mode")=="--p0-prepared-runtime-installed-profile-recovered-successor"
            &&Hash(parent,"exe_sha256")==old.BuildSha&&old.Identities.All(item=>item.Pid!=pid&&item.Creation<creation));
        using var transitionDoc=await ReadJsonAsync(scope,ExactPath(priorPin,"failed_transition_path"),old.Failed.TransitionSha,ct).ConfigureAwait(false);
        var transitionPin=transitionDoc.RootElement;
        using var historicDoc=await ReadJsonAsync(scope,ExactPath(transitionPin,"historical_pin_path"),Hash(transitionPin,"historical_pin_sha256"),ct).ConfigureAwait(false);
        var historic=historicDoc.RootElement;var anchor=historic.GetProperty("anchor");var links=historic.GetProperty("history");
        Require(links.ValueKind==JsonValueKind.Array&&links.GetArrayLength()==3);
        Require(Hash(outer,"historical_pin_sha256")==Hash(transitionPin,"historical_pin_sha256")&&Hash(outer,"terminal_outer_receipt_sha256")==Hash(transitionPin,"terminal_outer_receipt_sha256")
            &&Hash(outer,"prior_recovery_receipt_sha256")==Hash(anchor,"recovery_receipt_sha256")&&Hash(outer,"prior_archive_marker_sha256")==Hash(anchor,"archived_marker_sha256")
            &&Hash(outer,"prior_archive_intent_sha256")==Hash(anchor,"archive_intent_sha256"));
        using var preDoc=await ReadJsonAsync(scope,Path.Combine(abortedWitness.Last.FinalPath,"precheck.json"),Hash(pin,"aborted_precheck_sha256"),ct).ConfigureAwait(false);
        var pre=preDoc.RootElement;PreparedDirectorJson.Exact(pre,PrecheckFields);
        Require(Text(pre,"scope")=="R9_OFFICIAL_EXACT_GUI_INSTALLED_RECOVERED_SUCCESSOR"&&Text(pre,"source")==old.Source&&Text(pre,"run")==old.WorkflowRun
            &&Hash(pre,"exe_sha256")==old.BuildSha&&Hash(pre,"runtime_candidate_manifest_sha256")==originalSha&&Hash(pre,"installed_launch_profile_sha256")==profileSha
            &&Hash(pre,"completed_history_pin_sha256")==Hash(transitionPin,"historical_pin_sha256")&&Hash(pre,"completed_history_outer_sha256")==Hash(transitionPin,"terminal_outer_receipt_sha256")
            &&Hash(pre,"completed_history_progress_sha256")==Hash(transitionPin,"terminal_progress_sha256")&&Hash(pre,"prior_runtime_marker_sha256")==Hash(anchor,"archived_marker_sha256")
            &&Hash(pre,"prior_clean_stop_outer_receipt_sha256")==Hash(links[0],"outer_receipt_sha256")&&Hash(pre,"prior_clean_stop_parent_receipt_sha256")==Hash(links[0],"parent_receipt_sha256")
            &&Hash(pre,"prior_clean_stop_diagnostic_sha256")==Hash(links[0],"diagnostic_sha256")&&Hash(pre,"recent_clean_stop_outer_receipt_sha256")==Hash(links[1],"outer_receipt_sha256")
            &&Hash(pre,"recent_startup_progress_sha256")==Hash(links[1],"progress_sha256")&&Hash(pre,"latest_clean_stop_outer_receipt_sha256")==Hash(links[2],"outer_receipt_sha256")
            &&Hash(pre,"latest_startup_progress_sha256")==Hash(links[2],"progress_sha256")&&Hash(pre,"recovery_receipt_sha256")==Hash(anchor,"recovery_receipt_sha256")
            &&Hash(pre,"reviewed_host_security_pin_sha256")==old.PinSha&&Hash(pre,"failed_transition_pin_sha256")==old.Failed.TransitionSha&&Text(pre,"failed_prior_run_id")==failed.RunId
            &&Hash(pre,"failed_prior_outer_receipt_sha256")==failed.OuterReceiptSha256&&Hash(pre,"failed_prior_archive_marker_sha256")==failed.MarkerSha256
            &&Hash(pre,"failed_prior_archive_intent_sha256")==old.ArchiveIntentSha&&Hash(pre,"installed_recovery_outer_sha256")==old.RecoveryOuterSha);
        _=Hash(pre,"official_verification_receipt_sha256");_=Hash(pre,"latest_bootstrap_progress_sha256");_=Number(pre,"protected_count",40,40);_=Number(pre,"journal_count",28,28);
        var current=Text(pre,"current");var rollback=Text(pre,"rollback");Require(current.Length is >0 and <=128&&rollback.Length is >0 and <=128&&current!=rollback);
        foreach(var flag in new[]{"fixed_ports_idle","predecessor_use_absent_before_start","no_install","no_post"})Flag(pre,flag,true);
        using var verifierDoc=await ReadJsonAsync(scope,Path.Combine(abortedWitness.Last.FinalPath,"outer-startup-progress-verification-private.json"),
            Hash(pin,"aborted_progress_verification_sha256"),ct).ConfigureAwait(false);
        var verifier=verifierDoc.RootElement;PreparedDirectorJson.Exact(verifier,"schema","state","source","github_run_id","build_sha256","manifest_sha256",
            "reviewed_host_security_pin_sha256","outer_receipt_sha256","progress_sha256","progress_bytes","candidate_only","diagnostic_only","runtime_readiness_verified",
            "enrollment_allowed","render_or_post_allowed","measurement_note","facts");
        Flags(verifier,"picotoopet.prepared-director-outer-startup-progress-verification/1");Flag(verifier,"diagnostic_only",true);
        Require(Text(verifier,"state")=="ABSENT"&&Text(verifier,"source")==old.Source&&Text(verifier,"github_run_id")==old.WorkflowRun
            &&Hash(verifier,"build_sha256")==old.BuildSha&&Hash(verifier,"manifest_sha256")==profileSha
            &&Hash(verifier,"reviewed_host_security_pin_sha256")==old.PinSha&&Hash(verifier,"outer_receipt_sha256")==outerSha
            &&Text(verifier,"measurement_note")=="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION");
        Null(verifier,"progress_sha256");Null(verifier,"progress_bytes");Null(verifier,"facts");
        var prefixSha=Hash(pin,"partial_observation_sha256");
        using var prefixDoc=await ReadJsonAsync(scope,prefixPath,prefixSha,ct).ConfigureAwait(false);var prefix=prefixDoc.RootElement;
        PreparedDirectorJson.Exact(prefix,"schema","state","observed_utc_start","observed_utc_end","source","manifest_sha256","outer_acceptance_sha256","consumed_use_sha256",
            "copy_sequence_selected_count","copy_sequence_selected_bytes","partial","candidate_only","no_post","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed","partial_reuse_allowed");
        Flags(prefix,"picotoopet.private-installed-mirror-prefix-observation/1");Flag(prefix,"no_post",true);Flag(prefix,"partial_reuse_allowed",false);
        Require(Text(prefix,"state")=="READ_ONLY_PARTIAL_PREFIX_VERIFIED_NO_AUTHORITY"&&Text(prefix,"source")==old.Source
            &&Hash(prefix,"manifest_sha256")==originalSha&&Hash(prefix,"outer_acceptance_sha256")==outerSha&&Hash(prefix,"consumed_use_sha256")==useSha);
        _=Number(prefix,"copy_sequence_selected_count",mirrorCount,mirrorCount);
        _=Number(prefix,"copy_sequence_selected_bytes",mirrorBytes,mirrorBytes);
        var start=Utc(prefix,"observed_utc_start");var end=Utc(prefix,"observed_utc_end");Require(end>=start&&start.UtcDateTime.ToFileTimeUtc()>=creation);
        using var postDoc=await ReadJsonAsync(scope,postPath,Hash(pin,"post_observation_sha256"),ct).ConfigureAwait(false);var post=postDoc.RootElement;
        PreparedDirectorJson.Exact(post,[..Authority,..PostTrue,"schema","state","outer_acceptance_sha256","consumed_use_sha256","partial_observation_sha256","protected_count","journal_count"]);
        Flags(post,"picotoopet.private-installed-abort-post-observation/1");foreach(var flag in PostTrue)Flag(post,flag,true);
        Require(Text(post,"state")=="READ_ONLY_POST_STATE_VERIFIED_NO_AUTHORITY"&&Hash(post,"outer_acceptance_sha256")==outerSha
            &&Hash(post,"consumed_use_sha256")==useSha&&Hash(post,"partial_observation_sha256")==prefixSha);
        _=Number(post,"protected_count",40,40);_=Number(post,"journal_count",28,28);
        RequireWitnessMembership(abortedWitness,ct);
        // The outer launcher created its own self-contained EXE extraction and temp dirs before
        // the abort. Current bounded ordinary membership is held/rechecked only; no prior
        // cache bytes are asserted, admitted, or reused as import/runtime/authority evidence.
        var retainedCache=ReadCacheMembers(scope,abortedWitness,ct);
        var roots=old.HeldDirectories.Select(static item=>item.Last.FinalPath).Concat(originalRoots)
            .Concat([Path.GetDirectoryName(abortedWitness.Last.FinalPath)!,abortedWitness.Last.FinalPath,abortedRoot,fresh,proof.Last.FinalPath,journal,
                Path.GetDirectoryName(Path.GetDirectoryName(ProductionSubmissionJournal.DefaultRoot)!)!,AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var context=new Documents(old,proof,future,abortedWitness,fresh,profileSha,pinSha,build,useSha,outerSha,
            [..old.Identities,(pid,creation)],[..old.Pairs,(pid,failed.ChildPid)],roots,retainedCache,prefix.GetProperty("partial").Clone(),abortedRoot);
        RequireDocumentsCurrent(scope,context,ct);return context;
    }
    internal static void RequireDocumentsCurrent(RuntimeFileScope scope,Documents context,CancellationToken ct)
    {
        PreparedDirectorInstalledRecoveredSuccessorProof.RequireCurrent(scope,context.Prior,ct);
        RequireProofMembership(context.ProofRoot,ct);RequireWitnessMembership(context.AbortedWitness,ct);
        Require(ReadCacheMembers(scope,context.AbortedWitness,ct).SequenceEqual(context.RetainedCacheMembers,StringComparer.Ordinal));
        context.FutureParent.Recheck();ct.ThrowIfCancellationRequested();
    }
    internal static void RequireCurrent(RuntimeFileScope scope,Context context,CancellationToken ct)
    {
        PreparedDirectorInstalledRecoveredSuccessorProof.RequireCurrent(scope,context.Prior,ct);
        RequireProofMembership(context.ProofRoot,ct);RequireWitnessMembership(context.AbortedWitness,ct);
        Require(ReadCacheMembers(scope,context.AbortedWitness,ct).SequenceEqual(context.RetainedCacheMembers,StringComparer.Ordinal));
        context.FutureParent.Recheck();context.Prefix.RequireCurrent(ct);ct.ThrowIfCancellationRequested();
    }
    private static void RequireProofMembership(LocalEditorialDirectoryChain proof,CancellationToken ct)
    {
        proof.Recheck();ct.ThrowIfCancellationRequested();
        var paths=Directory.EnumerateFileSystemEntries(proof.Last.FinalPath).Take(2).ToArray();
        Require(paths.Length==1&&Path.GetFileName(paths[0])==PinLeaf&&(File.GetAttributes(paths[0])&(FileAttributes.Directory|FileAttributes.ReparsePoint))==0);
        proof.Recheck();
    }
    internal static void RequireWitnessMembership(LocalEditorialDirectoryChain witness,CancellationToken ct)
    {
        witness.Recheck();var expected=WitnessLeaves.ToHashSet(StringComparer.Ordinal);
        foreach(var path in Directory.EnumerateFileSystemEntries(witness.Last.FinalPath).Take(WitnessLeaves.Length+1))
        {
            ct.ThrowIfCancellationRequested();var leaf=Path.GetFileName(path);var attr=File.GetAttributes(path);
            Require(expected.Remove(leaf)&&(attr&FileAttributes.ReparsePoint)==0&&((attr&FileAttributes.Directory)!=0)==(leaf is "candidate-run" or "outer-exe-cache" or "outer-exe-temp"));
        }
        Require(expected.Count==0);witness.Recheck();
    }
    internal static string[] ReadCacheMembers(RuntimeFileScope scope,LocalEditorialDirectoryChain witness,CancellationToken ct)
    {
        var temp=scope.DirectoryFor(Path.Combine(witness.Last.FinalPath,"outer-exe-temp"));Require(temp.HasAncestor(witness.Last)&&!Directory.EnumerateFileSystemEntries(temp.Last.FinalPath).Any());
        var cache=scope.DirectoryFor(Path.Combine(witness.Last.FinalPath,"outer-exe-cache"));Require(cache.HasAncestor(witness.Last));
        var pending=new Stack<string>();pending.Push(cache.Last.FinalPath);var members=new List<string>();
        while(pending.Count>0)
        {
            ct.ThrowIfCancellationRequested();var path=pending.Pop();var directory=scope.DirectoryFor(path);
            Require(directory.Last.FinalPath==path&&directory.HasAncestor(cache.Last));
            foreach(var child in Directory.EnumerateFileSystemEntries(path))
            {
                ct.ThrowIfCancellationRequested();Require(members.Count<64);members.Add(child);var attr=File.GetAttributes(child);
                Require((attr&FileAttributes.ReparsePoint)==0);
                if((attr&FileAttributes.Directory)!=0)pending.Push(child);
                else Require(scope.Pin(child,cache,0,256L<<20).Identity.FinalPath==child);
            }
        }
        temp.Recheck();cache.Recheck();return members.OrderBy(static value=>value,StringComparer.Ordinal).ToArray();
    }
    private static bool Inside(string path,string root)=>path.Equals(root,StringComparison.OrdinalIgnoreCase)||path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static string ExactPath(JsonElement value,string key){var path=Local(Text(value,key));Require(path==Text(value,key));return path;}
    private static async Task<byte[]> ReadRawAsync(RuntimeFileScope scope,string path,string digest,CancellationToken ct)
    {
        var root=scope.DirectoryFor(Path.GetDirectoryName(path)!);var pin=scope.Pin(path,root,1,Limit);
        Require(pin.Identity.FinalPath==path);var raw=await pin.ReadBytesAsync(Limit,ct).ConfigureAwait(false);
        Require(PreparedDirectorJson.Digest(raw)==digest);return raw;
    }
    private static async Task<JsonDocument> ReadJsonAsync(RuntimeFileScope scope,string path,string digest,CancellationToken ct)
    {
        var doc=PreparedDirectorJson.Parse(await ReadRawAsync(scope,path,digest,ct).ConfigureAwait(false),Limit);
        try{FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);return doc;}catch{doc.Dispose();throw;}
    }
    private static string Text(JsonElement value,string key)=>PreparedDirectorJson.Text(value,key);
    private static string Hash(JsonElement value,string key){var hash=PreparedDirectorJson.Hash(value,key);Require(PreparedDirectorRuntimeCandidatePins.IsHash(hash));return hash;}
    private static void Flag(JsonElement value,string key,bool expected)=>Require(value.GetProperty(key).ValueKind==(expected?JsonValueKind.True:JsonValueKind.False));
    private static void Null(JsonElement value,string key)=>Require(value.GetProperty(key).ValueKind==JsonValueKind.Null);
    private static long Number(JsonElement value,string key,long min,long max)
    {var v=value.GetProperty(key);var n=0L;Require(v.ValueKind==JsonValueKind.Number&&v.TryGetInt64(out n)&&n>=min&&n<=max);return n;}
    private static void Flags(JsonElement value,string schema)
    {Require(Text(value,"schema")==schema);Flag(value,"candidate_only",true);foreach(var field in Authority)Flag(value,field,false);}
    private static void Source(JsonElement value)
    {
        var source=Text(value,"source");var run=Text(value,"github_run_id");
        Require(source.Length==40&&source.Any(static c=>c!='0')&&source.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            &&run.Length is >=1 and <=20&&run[0]!='0'&&run.All(char.IsAsciiDigit));
    }
    private static DateTimeOffset Utc(JsonElement value,string field)
    {
        var text=Text(value,field);DateTimeOffset result=default;
        Require(text.Length is >=20 and <=32&&text.EndsWith('Z')&&DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out result)&&result.Offset==TimeSpan.Zero);
        return result;
    }
}
