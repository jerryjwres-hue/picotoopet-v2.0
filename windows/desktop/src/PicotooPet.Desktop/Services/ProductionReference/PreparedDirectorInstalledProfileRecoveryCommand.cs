using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Recovery-only evidence sibling for the installed GUI candidate that stopped
// before WAIT/G. Outer zero child fields are retained as exactly unobserved.
// The independently recorded guard identity must instead match the canonical
// candidate-only marker under the existing journal's compare-and-archive CAS.
internal static class PreparedDirectorInstalledProfileRecoveryCommand
{
    private const int Limit=64<<10,ProgressLimit=8<<10,OriginalManifestLimit=16<<20;
    private const int Held=unchecked((int)0x80131501),Canceled=unchecked((int)0x8013153b);
    private const int MaximumElapsed=1350000;
    private const string Profile="standalone-gui-closed-selected-layout-v1";
    private static readonly string[] DescriptorFields=["schema","state","candidate_only","runtime_readiness_verified","enrollment_allowed",
        "render_or_post_allowed","runtime_manifest_path","runtime_manifest_sha256","historical_runner_sha256","historical_queue_sha256",
        "historical_engine_log_sha256","historical_terminal_receipt_sha256","launch_profile","site_policy","base_site_policy"];
    private static readonly string[] OuterFields=["scope","state","reviewed_host_security_pin_sha256","reviewed_pin_and_proof_unchanged",
        "prior_recovery_receipt_sha256","prior_archive_marker_sha256","prior_archive_intent_sha256","prior_archive_unchanged","snapshot_reuse_requested",
        "source","github_run_id","build_sha256","manifest_sha256","original_runtime_manifest_sha256","launch_profile","historical_cui_equivalence_claimed",
        "historical_pin_sha256","terminal_outer_receipt_sha256","site_policy","base_site_policy","own_parent_pid","own_child_pid","child_creation_filetime",
        "runtime_run_id","marker_phase_last","sample_count","child_samples","listener_samples","parent_endpoint_samples","verified_child_marker",
        "parent_exited","child_exited","unexpected_processes","remaining_child_count","exit_code","forced_stop","elapsed_ms","protected_count",
        "protected_unchanged","official_payload_unchanged","fixed_ports_idle","runtime_uncertainty_marker_absent","no_normal_product_after",
        "observation_sha256","diagnostic_sha256","python_module_observation_sha256","diagnostic_summary","entry_failure_fixed",
        "authorized_scope_no_install_core_key_project_media_or_post","enrollment_allowed","runtime_readiness_verified","render_or_post_allowed",
        "sampling_not_sandbox","failure"];
    private static readonly string[] OuterTrue=["reviewed_pin_and_proof_unchanged","prior_archive_unchanged","parent_exited","child_exited",
        "protected_unchanged","official_payload_unchanged","fixed_ports_idle","no_normal_product_after",
        "authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static readonly string[] OuterFalse=["snapshot_reuse_requested","historical_cui_equivalence_claimed","verified_child_marker","forced_stop",
        "runtime_uncertainty_marker_absent","enrollment_allowed","runtime_readiness_verified","render_or_post_allowed"];
    private static readonly string[] OuterZero=["own_child_pid","child_creation_filetime","child_samples","listener_samples","parent_endpoint_samples","remaining_child_count"];
    private static readonly string[] DiagnosticFields=["schema","candidate_only","stage","clean_stop_verified","guard_failed","hresult",
        "stdout_characters","stderr_characters","stdout_truncated","stderr_truncated","no_post","enrollment_allowed","guard_first_failure"];
    private static readonly string[] SummaryFields=["stage","clean_stop_verified","guard_failed","hresult","stdout_characters","stderr_characters",
        "stdout_truncated","stderr_truncated","guard_first_failure"];
    private static readonly string[] FirstFacts=["creation_filetime","process_id","job_active","job_total","job_active_limit","job_limit_terminated",
        "job_limit_flags","module_count","observed_path"];
    private static readonly string[] ProgressFields=["schema","candidate_only","diagnostic_only","runtime_readiness_verified","enrollment_allowed",
        "render_or_post_allowed","incomplete","deadline_cancellation_requested","caller_cancellation_requested","offsets_ms","guard_check","security_require_current"];
    private static readonly string[] Offsets=["deadline_started","start_issued","child_started","identity_recorded","job_adopted","waiting_received",
        "permit_checks_started","permit_checks_completed","g_flushed","listener_observed","stop_requested","cancellation_observed","child_exit_confirmed",
        "monitor_joined","stdout_joined","stderr_joined","marker_retired","cleanup_finished"];
    private static readonly string[] AbsentOffsets=["waiting_received","permit_checks_started","permit_checks_completed","g_flushed","listener_observed",
        "monitor_joined","stdout_joined","marker_retired"];
    private static readonly string[] VerificationFields=["schema","state","source","github_run_id","build_sha256","manifest_sha256",
        "reviewed_host_security_pin_sha256","outer_receipt_sha256","progress_sha256","progress_bytes","candidate_only","diagnostic_only",
        "runtime_readiness_verified","enrollment_allowed","render_or_post_allowed","measurement_note","facts"];
    private static readonly string[] IdentityFields=["source","github_run_id","build_sha256","manifest_sha256","reviewed_host_security_pin_sha256"];
    private static readonly string[] ProgressGroups=["guard_check","security_require_current"];
    private static readonly string[] UnexpectedObservations=["candidate-observation.json","python-module-observation.json","python-module-observation.tmp"];

    internal sealed record FailedEvidence(PreparedDirectorRuntimeCandidateRecovery Recovery,
        PreparedDirectorInstalledRuntimeTransitionProof.Context Transition,string RunRoot,string Source,string WorkflowRun,string OriginalManifestSha,
        string TransitionSha,string ProgressSha,string ProgressVerificationSha);

    internal static async Task<int> RunAsync(string receiptPath,string receiptSha,string parentSha,string progressSha,string progressVerificationSha,
        string markerSha,string profilePath,string profileSha,string transitionPath,string transitionSha,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(60));ct=deadline.Token;
        try
        {
            using var image=await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
            using var hold=P0ThreeShotAcceptanceGate.RequireRecoveryHoldAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
            var root=ProductionSubmissionJournal.DefaultRoot;var journal=new ProductionSubmissionJournal(root);
            await ReconcileCoreAsync(receiptPath,receiptSha,parentSha,progressSha,progressVerificationSha,markerSha,profilePath,profileSha,
                transitionPath,transitionSha,root,journal,WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent,
                PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle,
                ()=>image.RequireCurrentAsync(ct).GetAwaiter().GetResult(),ct).ConfigureAwait(false);
            await image.RequireCurrentAsync(ct).ConfigureAwait(false);
            Console.Out.WriteLine("PREPARED_DIRECTOR_INSTALLED_PROFILE_RECOVERY=ARCHIVED; PRIOR_GUARD_FAILURE_RETAINED; NO_AUTHORITY");
            return 0;
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
        {
            Console.Error.WriteLine($"PREPARED_DIRECTOR_INSTALLED_PROFILE_RECOVERY=HELD; HRESULT=0x{error.HResult:X8}; NO_AUTHORITY");
            return 3;
        }
    }

    // Explicit testable custody seam; only RunAsync supplies the real default
    // journal and OS absence checks. The caller cannot select another root via CLI.
    internal static async Task ReconcileCoreAsync(string receiptPath,string receiptSha,string parentSha,string progressSha,
        string progressVerificationSha,string markerSha,string profilePath,string profileSha,string transitionPath,string transitionSha,
        string journalRoot,ProductionSubmissionJournal journal,Action<int,int> requireProcessesAbsent,Action<int,int> requirePortsIdle,
        Action requireCurrent,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(requireProcessesAbsent);
        ArgumentNullException.ThrowIfNull(requirePortsIdle);ArgumentNullException.ThrowIfNull(requireCurrent);ct.ThrowIfCancellationRequested();
        using var scope=new RuntimeFileScope();
        var failed=await ReadFailedEvidenceAsync(scope,receiptPath,receiptSha,parentSha,progressSha,progressVerificationSha,markerSha,
            profilePath,profileSha,transitionPath,transitionSha,journalRoot,ct).ConfigureAwait(false);
        var evidence=failed.Recovery;
        // The journal owns the only possible marker mutation. Keep all evidence
        // and current checks under its two callbacks and outside journal.lock.
        journal.ReconcilePreparedDirectorCandidateRuntime(evidence,()=>
        {
            ct.ThrowIfCancellationRequested();scope.Recheck(ct);requireCurrent();
            requireProcessesAbsent(evidence.ParentPid,evidence.ChildPid);requirePortsIdle(evidence.ParentPid,evidence.ChildPid);
            foreach(var pair in failed.Transition.Pairs)
            {requireProcessesAbsent(pair.Parent,pair.Child);requirePortsIdle(pair.Parent,pair.Child);}
            RequireFailedEvidenceCurrent(scope,failed,ct);
        });
    }

    // Same closed, non-mutating before-permit proof for recovery and a later
    // separately pinned successor. A successor never calls the journal CAS.
    internal static async Task<FailedEvidence> ReadFailedEvidenceAsync(RuntimeFileScope scope,string receiptPath,string receiptSha,
        string parentSha,string progressSha,string progressVerificationSha,string markerSha,string profilePath,string profileSha,
        string transitionPath,string transitionSha,string journalRoot,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(markerSha));
        receiptPath=Local(receiptPath);profilePath=Local(profilePath);transitionPath=Local(transitionPath);journalRoot=Local(journalRoot);
        Require(Path.GetFileName(receiptPath)=="outer-acceptance-private.json");
        var witness=Path.GetDirectoryName(receiptPath)!;var runRoot=Path.Combine(witness,"candidate-run");
        var transitionRoot=Path.GetDirectoryName(transitionPath)!;
        Require(DistinctTree(witness,profilePath)&&DistinctTree(witness,transitionRoot)&&DistinctTree(profilePath,transitionRoot)
            &&DistinctTree(witness,journalRoot)&&DistinctTree(transitionRoot,journalRoot)&&DistinctTree(profilePath,journalRoot));
        var witnessPin=scope.DirectoryFor(witness);var runPin=scope.DirectoryFor(runRoot);
        Require(witnessPin.Last.FinalPath==witness&&runPin.Last.FinalPath==runRoot&&runPin.HasAncestor(witnessPin.Last));
        using var outerDocument=await ReadPinnedAsync(scope,receiptPath,witnessPin,receiptSha,Limit,ct).ConfigureAwait(false);
        var outer=outerDocument.RootElement;PreparedDirectorJson.Exact(outer,OuterFields);
        Require(Text(outer,"scope")=="R9_OFFICIAL_ISOLATED_CONTROLLED_GUI_INSTALLED_PROFILE_CANDIDATE"&&Text(outer,"state")=="HELD"
            &&Text(outer,"marker_phase_last")=="OwnedWaiting"&&Text(outer,"launch_profile")==Profile
            &&Text(outer,"site_policy")=="NO_SITE_USER_OR_PTH"&&Text(outer,"base_site_policy")=="EMPTY_NO_FALLBACK"
            &&Hash(outer,"manifest_sha256")==profileSha&&Hash(outer,"reviewed_host_security_pin_sha256")==transitionSha);
        foreach(var field in OuterTrue)Flag(outer,field,true);
        foreach(var field in OuterFalse)Flag(outer,field,false);
        foreach(var field in OuterZero)_=Number(outer,field,0,0);
        _=Number(outer,"sample_count",1,100000);_=Number(outer,"exit_code",3,3);_=Number(outer,"protected_count",40,40);
        var elapsed=Number(outer,"elapsed_ms",1,MaximumElapsed);
        var unexpected=outer.GetProperty("unexpected_processes");Require(unexpected.ValueKind==JsonValueKind.Array&&unexpected.GetArrayLength()==0);
        Null(outer,"observation_sha256");Null(outer,"python_module_observation_sha256");
        var failure=outer.GetProperty("failure");PreparedDirectorJson.Exact(failure,"stage","code","hresult");
        Require(Text(failure,"stage")=="actual_candidate_receipt"&&Text(failure,"code")=="R9_CANDIDATE_OBSERVATION_NOT_COMPLETE");
        _=Number(failure,"hresult",Held,Held);
        var entry=outer.GetProperty("entry_failure_fixed");PreparedDirectorJson.Exact(entry,"stage","hresult_hex");
        Require(Text(entry,"stage")=="owned_runtime"&&Text(entry,"hresult_hex")=="80131501");
        var build=Hash(outer,"build_sha256");var originalSha=Hash(outer,"original_runtime_manifest_sha256");
        var runId=Text(outer,"runtime_run_id");Require(PreparedDirectorJournalPolicy.IsId(runId));
        var parentPid=PreparedDirectorJson.Integer(outer,"own_parent_pid",1,int.MaxValue);
        using var parentDocument=await ReadPinnedAsync(scope,Path.Combine(witness,"own-parent.json"),witnessPin,parentSha,Limit,ct).ConfigureAwait(false);
        var parent=parentDocument.RootElement;PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        Require(Number(parent,"pid",1,int.MaxValue)==parentPid&&Hash(parent,"exe_sha256")==build
            &&Text(parent,"mode")=="--p0-prepared-runtime-installed-profile-candidate");
        var parentCreation=Number(parent,"creation_filetime",1,long.MaxValue);
        var diagnosticSha=Hash(outer,"diagnostic_sha256");
        using var diagnosticDocument=await ReadPinnedAsync(scope,Path.Combine(runRoot,"candidate-diagnostic.json"),runPin,diagnosticSha,Limit,ct).ConfigureAwait(false);
        var (childPid,childCreation)=RequireDiagnostic(outer,diagnosticDocument.RootElement,runRoot);
        Require(parentPid!=childPid&&childCreation>=parentCreation);
        var progressPath=Path.Combine(runRoot,"candidate-startup-progress-private.json");
        var progressRaw=await ReadRawAsync(scope,progressPath,runPin,progressSha,ProgressLimit,ct).ConfigureAwait(false);
        using var progressDoc=Parse(progressRaw,ProgressLimit);var progress=progressDoc.RootElement;RequireProgress(progress,elapsed);
        using var verificationDocument=await ReadPinnedAsync(scope,Path.Combine(witness,"outer-startup-progress-verification-private.json"),
            witnessPin,progressVerificationSha,Limit,ct).ConfigureAwait(false);
        RequireVerification(verificationDocument.RootElement,outer,progress,receiptSha,progressSha,progressRaw.Length,elapsed);

        using var descriptorDoc=await ReadPinnedAsync(scope,profilePath,null,profileSha,Limit,ct).ConfigureAwait(false);
        var descriptor=descriptorDoc.RootElement;PreparedDirectorJson.Exact(descriptor,DescriptorFields);RequireNoAuthority(descriptor);
        Require(Text(descriptor,"schema")=="picotoopet.prepared-director-installed-launch-profile/1"
            &&Text(descriptor,"state")=="MEASURED_INSTALLED_LAYOUT_CANDIDATE_ONLY"&&Text(descriptor,"launch_profile")==Profile
            &&Text(descriptor,"site_policy")=="NO_SITE_USER_OR_PTH"&&Text(descriptor,"base_site_policy")=="EMPTY_NO_FALLBACK"
            &&Hash(descriptor,"runtime_manifest_sha256")==originalSha&&originalSha!=profileSha);
        _=Hash(descriptor,"historical_runner_sha256");_=Hash(descriptor,"historical_queue_sha256");
        _=Hash(descriptor,"historical_engine_log_sha256");_=Hash(descriptor,"historical_terminal_receipt_sha256");
        // Only the historical manifest document, never the runtime/models it names.
        var originalPath=Local(Text(descriptor,"runtime_manifest_path"));
        Require(originalPath==Text(descriptor,"runtime_manifest_path")&&DistinctTree(originalPath,profilePath)
            &&DistinctTree(originalPath,witness)&&DistinctTree(originalPath,transitionRoot)&&DistinctTree(originalPath,journalRoot));
        var original=scope.Pin(originalPath,null,1,OriginalManifestLimit);Require(original.Identity.FinalPath==originalPath);
        await original.RequireHashAsync(originalSha,ct).ConfigureAwait(false);
        var proof=await PreparedDirectorInstalledRuntimeTransitionProof.ReadForRecoveryAsync(scope,transitionPath,transitionSha,profileSha,
            originalSha,build,runRoot,journalRoot,ct).ConfigureAwait(false);
        Require(proof.FreshRoot==runRoot&&proof.JournalRoot==journalRoot&&!proof.RunIds.Contains(runId,StringComparer.Ordinal)
            &&parentCreation>=proof.LastChildCreation&&proof.Pairs.All(pair=>pair.Parent!=parentPid&&pair.Child!=parentPid&&pair.Parent!=childPid&&pair.Child!=childPid));
        Require(!witnessPin.HasAncestor(proof.ProofRoot.Last)&&!proof.ProofRoot.HasAncestor(witnessPin.Last)
            &&!witnessPin.HasAncestor(proof.OldProofRoot.Last)&&!proof.OldProofRoot.HasAncestor(witnessPin.Last)
            &&DistinctTree(profilePath,proof.OldProofRoot.Last.FinalPath)&&DistinctTree(originalPath,proof.OldProofRoot.Last.FinalPath));
        using var transitionDoc=await ReadPinnedAsync(scope,transitionPath,proof.ProofRoot,transitionSha,Limit,ct).ConfigureAwait(false);
        var transition=transitionDoc.RootElement;
        Require(Text(outer,"source")==Text(transition,"source")&&Text(outer,"github_run_id")==Text(transition,"github_run_id")
            &&Hash(outer,"historical_pin_sha256")==Hash(transition,"historical_pin_sha256")
            &&Hash(outer,"terminal_outer_receipt_sha256")==Hash(transition,"terminal_outer_receipt_sha256"));
        using var oldPinDoc=await ReadPinnedAsync(scope,Text(transition,"historical_pin_path"),proof.OldProofRoot,
            Hash(transition,"historical_pin_sha256"),Limit,ct).ConfigureAwait(false);
        var anchor=oldPinDoc.RootElement.GetProperty("anchor");
        Require(Hash(outer,"prior_recovery_receipt_sha256")==Hash(anchor,"recovery_receipt_sha256")
            &&Hash(outer,"prior_archive_marker_sha256")==Hash(anchor,"archived_marker_sha256")
            &&Hash(outer,"prior_archive_intent_sha256")==Hash(anchor,"archive_intent_sha256"));
        var mirrorPath=Path.Combine(runRoot,"prepared-runtime-snapshot.json");
        var mirrorPin=scope.Pin(mirrorPath,runPin,1,Limit);Require(mirrorPin.Identity.FinalPath==mirrorPath);
        using var mirror=Parse(await mirrorPin.ReadBytesAsync(Limit,ct).ConfigureAwait(false),Limit);
        var snapshot=mirror.RootElement;PreparedDirectorJson.Exact(snapshot,"schema","manifest_sha256","files_count","bytes");
        Require(Text(snapshot,"schema")=="picotoopet.prepared-runtime-installed-mirror/1"&&Hash(snapshot,"manifest_sha256")==profileSha);
        _=Number(snapshot,"files_count",1,30000);_=Number(snapshot,"bytes",1,100L<<30);
        RequireNoObservations(runRoot);
        var evidence=new PreparedDirectorRuntimeCandidateRecovery(runId,profileSha,build,parentPid,parentCreation,childPid,childCreation,
            markerSha,receiptSha,parentSha,diagnosticSha);
        var failed=new FailedEvidence(evidence,proof,runRoot,Text(outer,"source"),Text(outer,"github_run_id"),originalSha,
            transitionSha,progressSha,progressVerificationSha);
        RequireFailedEvidenceCurrent(scope,failed,ct);return failed;
    }

    internal static void RequireFailedEvidenceCurrent(RuntimeFileScope scope,FailedEvidence failed,CancellationToken ct)
    {
        scope.Recheck(ct);RequireNoObservations(failed.RunRoot);
        PreparedDirectorRuntimeDiagnosticHistoryProof.RequireMembership(failed.Transition.OldProofRoot,failed.Transition.OldProofLeaves,ct);
        PreparedDirectorInstalledRuntimeTransitionProof.RequireMembership(failed.Transition.ProofRoot,ct);ct.ThrowIfCancellationRequested();
    }

    private static (int Pid,long Creation) RequireDiagnostic(JsonElement outer,JsonElement diagnostic,string runRoot)
    {
        PreparedDirectorJson.Exact(diagnostic,DiagnosticFields);
        Require(Text(diagnostic,"schema")=="picotoopet.prepared-director-runtime-diagnostic/1"&&Text(diagnostic,"stage")=="before_permit");
        Flag(diagnostic,"candidate_only",true);Flag(diagnostic,"guard_failed",true);Flag(diagnostic,"no_post",true);
        Flag(diagnostic,"clean_stop_verified",false);Flag(diagnostic,"enrollment_allowed",false);
        Flag(diagnostic,"stdout_truncated",false);Flag(diagnostic,"stderr_truncated",false);
        _=Number(diagnostic,"hresult",Canceled,Canceled);_=Number(diagnostic,"stdout_characters",0,0);_=Number(diagnostic,"stderr_characters",0,0);
        var first=diagnostic.GetProperty("guard_first_failure");PreparedDirectorJson.Exact(first,"schema","stage","hresult","facts");
        Require(Text(first,"schema")=="picotoopet.prepared-director-guard-failure/1"&&Text(first,"stage")=="module_scope");
        _=Number(first,"hresult",Held,Held);
        var facts=first.GetProperty("facts");PreparedDirectorJson.Exact(facts,FirstFacts);
        var child=PreparedDirectorJson.Integer(facts,"process_id",1,int.MaxValue);var creation=Number(facts,"creation_filetime",1,long.MaxValue);
        _=Number(facts,"job_active",1,1);_=Number(facts,"job_total",1,1);_=Number(facts,"job_active_limit",1,1);
        _=Number(facts,"job_limit_terminated",0,0);_=Number(facts,"job_limit_flags",8200,8200);_=Number(facts,"module_count",1,1024);
        // This strict recovery sibling covers the observed installed CRT path
        // failure only. The path string is not permission to admit an image.
        var observed=Text(facts,"observed_path");
        Require(observed==Local(observed)&&observed.Equals(Path.Combine(runRoot,"standalone-env","vcruntime140.dll"),StringComparison.OrdinalIgnoreCase));
        var summary=outer.GetProperty("diagnostic_summary");PreparedDirectorJson.Exact(summary,SummaryFields);
        foreach(var field in SummaryFields)
            if(field!="guard_first_failure")Require(summary.GetProperty(field).GetRawText()==diagnostic.GetProperty(field).GetRawText());
        var firstSummary=summary.GetProperty("guard_first_failure");PreparedDirectorJson.Exact(firstSummary,"stage","hresult","fact_count");
        Require(Text(firstSummary,"stage")=="module_scope");_=Number(firstSummary,"hresult",Held,Held);
        _=Number(firstSummary,"fact_count",FirstFacts.Length,FirstFacts.Length);return(child,creation);
    }

    private static void RequireProgress(JsonElement progress,long elapsed)
    {
        PreparedDirectorJson.Exact(progress,ProgressFields);
        Require(Text(progress,"schema")=="picotoopet.prepared-director-startup-progress/1");RequireNoAuthority(progress);
        Flag(progress,"diagnostic_only",true);Flag(progress,"incomplete",true);
        Flag(progress,"deadline_cancellation_requested",false);Flag(progress,"caller_cancellation_requested",false);
        var offsets=progress.GetProperty("offsets_ms");PreparedDirectorJson.Exact(offsets,Offsets);
        foreach(var name in AbsentOffsets)Null(offsets,name);
        _=Number(offsets,"deadline_started",0,0);
        var start=Number(offsets,"start_issued",0,elapsed);var child=Number(offsets,"child_started",start,elapsed);
        var identity=Number(offsets,"identity_recorded",child,elapsed);var adopted=Number(offsets,"job_adopted",identity,elapsed);
        var stop=Number(offsets,"stop_requested",adopted,elapsed);var canceled=Number(offsets,"cancellation_observed",stop,elapsed);
        var exited=Number(offsets,"child_exit_confirmed",canceled,elapsed);var stderr=Number(offsets,"stderr_joined",exited,elapsed);
        _=Number(offsets,"cleanup_finished",stderr,elapsed);
        foreach(var groupName in ProgressGroups)
        {
            var group=progress.GetProperty(groupName);PreparedDirectorJson.Exact(group,"pre_g","post_g");
            var pre=group.GetProperty("pre_g");var post=group.GetProperty("post_g");
            PreparedDirectorJson.Exact(pre,"count","max_ms","total_ms");PreparedDirectorJson.Exact(post,"count","max_ms","total_ms");
            var count=Number(pre,"count",1,65536);var max=Number(pre,"max_ms",0,elapsed);
            _=Number(pre,"total_ms",max,checked(count*max));
            _=Number(post,"count",0,0);Null(post,"max_ms");_=Number(post,"total_ms",0,0);
        }
    }

    private static void RequireVerification(JsonElement verified,JsonElement outer,JsonElement progress,string receiptSha,string progressSha,int bytes,long elapsed)
    {
        PreparedDirectorJson.Exact(verified,VerificationFields);RequireNoAuthority(verified);Flag(verified,"diagnostic_only",true);
        Require(Text(verified,"schema")=="picotoopet.prepared-director-outer-startup-progress-verification/1"
            &&Text(verified,"state")=="VERIFIED_DIAGNOSTIC_ONLY"
            &&Text(verified,"measurement_note")=="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION"
            &&Hash(verified,"outer_receipt_sha256")==receiptSha&&Hash(verified,"progress_sha256")==progressSha
            &&Number(verified,"progress_bytes",1,ProgressLimit)==bytes);
        foreach(var field in IdentityFields)Require(Text(verified,field)==Text(outer,field));
        var facts=verified.GetProperty("facts");RequireProgress(facts,elapsed);
        Require(JsonNode.DeepEquals(JsonNode.Parse(facts.GetRawText()),JsonNode.Parse(progress.GetRawText())));
    }

    private static void RequireNoObservations(string runRoot)
    {
        foreach(var leaf in UnexpectedObservations)Require(!PreparedDirectorRuntimeCandidatePins.PathExists(Path.Combine(runRoot,leaf)));
    }
    private static async Task<JsonDocument> ReadPinnedAsync(RuntimeFileScope scope,string path,LocalEditorialDirectoryChain? root,
        string expected,int limit,CancellationToken ct)
        =>Parse(await ReadRawAsync(scope,path,root,expected,limit,ct).ConfigureAwait(false),limit);
    private static async Task<byte[]> ReadRawAsync(RuntimeFileScope scope,string path,LocalEditorialDirectoryChain? root,
        string expected,int limit,CancellationToken ct)
    {
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(expected));var pin=scope.Pin(path,root,1,limit);Require(pin.Identity.FinalPath==path);
        var raw=await pin.ReadBytesAsync(limit,ct).ConfigureAwait(false);Require(PreparedDirectorJson.Digest(raw)==expected);return raw;
    }
    private static JsonDocument Parse(byte[] raw,int limit)
    {
        var doc=PreparedDirectorJson.Parse(raw,limit);
        try{FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);return doc;}catch{doc.Dispose();throw;}
    }
    private static void RequireNoAuthority(JsonElement root)
    {
        Flag(root,"candidate_only",true);Flag(root,"runtime_readiness_verified",false);Flag(root,"enrollment_allowed",false);Flag(root,"render_or_post_allowed",false);
    }
    private static string Text(JsonElement root,string field)=>PreparedDirectorJson.Text(root,field);
    private static string Hash(JsonElement root,string field)
    {var sha=PreparedDirectorJson.Hash(root,field);Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha));return sha;}
    private static long Number(JsonElement root,string field,long min,long max)
    {
        var value=root.GetProperty(field);Require(value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out _)&&value.GetInt64()>=min&&value.GetInt64()<=max);
        return value.GetInt64();
    }
    private static void Flag(JsonElement root,string field,bool expected)=>Require(root.GetProperty(field).ValueKind==(expected?JsonValueKind.True:JsonValueKind.False));
    private static void Null(JsonElement root,string field)=>Require(root.GetProperty(field).ValueKind==JsonValueKind.Null);
    private static bool DistinctTree(string first,string second)=>!first.Equals(second,StringComparison.OrdinalIgnoreCase)
        &&!first.StartsWith(second+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
        &&!second.StartsWith(first+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
}
