using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// One closed successor of the exact archived installed-profile before-permit
// failure. Old history and recovery are immutable evidence, not a fresh lease.
internal static class PreparedDirectorInstalledRecoveredSuccessorProof
{
    private const int Limit=64<<10;
    private const string PinLeaf="installed-profile-recovered-successor-pin.json";
    private static readonly string[] Fields=["schema","candidate_only","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed",
        "profile_manifest_path","profile_manifest_sha256","original_manifest_sha256","build_sha256","source","github_run_id","fresh_run_root",
        "failed_transition_path","failed_transition_sha256","failed_outer_receipt_path","failed_outer_receipt_sha256","failed_parent_receipt_sha256",
        "failed_diagnostic_sha256","failed_progress_sha256","failed_progress_verification_sha256","archived_marker_sha256","archive_intent_sha256",
        "recovery_outer_receipt_path","recovery_outer_receipt_sha256","recovery_parent_receipt_sha256"];
    private static readonly string[] PinFalse=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] RecoveryTrue=["parent_exited","remaining_census_verified","protected_unchanged","official_payload_unchanged",
        "reviewed_proof_unchanged","fixed_ports_idle","prior_identities_absent","runtime_uncertainty_marker_absent",
        "archive_verified","prior_guard_failed","no_post"];
    private static readonly string[] RecoveryFalse=["forced_stop","prior_clean_stop_verified","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] RecoveryFields=[..RecoveryTrue,..RecoveryFalse,"scope","state","source","github_run_id","build_sha256",
        "manifest_sha256","original_runtime_manifest_sha256","transition_pin_sha256","prior_run_id","prior_outer_receipt_sha256",
        "prior_parent_receipt_sha256","prior_diagnostic_sha256","prior_progress_sha256","prior_progress_verification_sha256",
        "prior_marker_sha256","retained_marker_sha256","own_parent_pid","own_parent_creation_filetime","sample_count","exit_code",
        "unexpected_processes","remaining_child_count","protected_count","archive_marker_sha256","archive_intent_sha256",
        "failure","entry_failure_fixed","elapsed_ms"];

    internal sealed record Context(PreparedDirectorInstalledProfileRecoveryCommand.FailedEvidence Failed,string FreshRoot,
        LocalEditorialDirectoryChain FutureParent,LocalEditorialDirectoryChain ProofRoot,(int Parent,int Child)[] Pairs,
        string PinSha,string BuildSha,string ArchiveIntentSha,string RecoveryOuterSha,(int Pid,long Creation)[] Identities,string Source,string WorkflowRun,
        string RecoverySource,string RecoveryWorkflow,string RecoveryBuild,LocalEditorialDirectoryChain[] HeldDirectories);

    internal static async Task<Context> ReadAsync(RuntimeFileScope scope,string pinPath,string pinSha,string profilePath,
        string profileSha,string originalSha,string buildSha,string freshRoot,string journalRoot,CancellationToken ct)
        =>await ReadCoreAsync(scope,pinPath,pinSha,profilePath,profileSha,originalSha,buildSha,freshRoot,journalRoot,false,ct).ConfigureAwait(false);

    // Retained consumed predecessor evidence only. This cannot reserve or launch an old root.
    internal static Task<Context> ReadForConsumedAbortAsync(RuntimeFileScope scope,string pinPath,string pinSha,string profilePath,
        string profileSha,string originalSha,string buildSha,string ownedRoot,string journalRoot,CancellationToken ct)
        =>ReadCoreAsync(scope,pinPath,pinSha,profilePath,profileSha,originalSha,buildSha,ownedRoot,journalRoot,true,ct);

    private static async Task<Context> ReadCoreAsync(RuntimeFileScope scope,string pinPath,string pinSha,string profilePath,
        string profileSha,string originalSha,string buildSha,string freshRoot,string journalRoot,bool retainedOnly,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();pinPath=Local(pinPath);profilePath=Local(profilePath);freshRoot=Local(freshRoot);journalRoot=Local(journalRoot);
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(pinSha)&&PreparedDirectorRuntimeCandidatePins.IsHash(profileSha)
            &&PreparedDirectorRuntimeCandidatePins.IsHash(originalSha)&&PreparedDirectorRuntimeCandidatePins.IsHash(buildSha)
            &&profileSha!=originalSha&&Path.GetFileName(pinPath)==PinLeaf&&PreparedDirectorRuntimeCandidatePins.PathExists(freshRoot)==retainedOnly);
        var proof=scope.DirectoryFor(Path.GetDirectoryName(pinPath)!);
        var future=scope.DirectoryFor(Path.GetDirectoryName(freshRoot)!);
        Require(proof.Last.FinalPath==Path.GetDirectoryName(pinPath)&&Path.Combine(future.Last.FinalPath,Path.GetFileName(freshRoot))==freshRoot
            &&DistinctTree(proof.Last.FinalPath,freshRoot)&&!future.HasAncestor(proof.Last)&&!proof.HasAncestor(future.Last)
            &&DistinctTree(profilePath,proof.Last.FinalPath)&&DistinctTree(profilePath,freshRoot)&&DistinctTree(journalRoot,proof.Last.FinalPath)
            &&DistinctTree(journalRoot,freshRoot));
        if(retainedOnly)Require(scope.DirectoryFor(freshRoot).Last.FinalPath==freshRoot);
        RequireMembership(proof,ct);
        using var document=await ReadJsonAsync(scope,pinPath,proof,pinSha,ct).ConfigureAwait(false);
        var pin=document.RootElement;PreparedDirectorJson.Exact(pin,Fields);
        Require(Text(pin,"schema")=="picotoopet.prepared-director-installed-profile-recovered-successor/1");
        Flag(pin,"candidate_only",true);
        foreach(var field in PinFalse)Flag(pin,field,false);
        Require(Text(pin,"profile_manifest_path")==profilePath&&Hash(pin,"profile_manifest_sha256")==profileSha
            &&Hash(pin,"original_manifest_sha256")==originalSha&&Hash(pin,"build_sha256")==buildSha&&Text(pin,"fresh_run_root")==freshRoot);
        Source(pin);

        var failedOuter=Local(Text(pin,"failed_outer_receipt_path"));var transition=Local(Text(pin,"failed_transition_path"));
        var recoveryOuter=Local(Text(pin,"recovery_outer_receipt_path"));
        Require(failedOuter==Text(pin,"failed_outer_receipt_path")&&transition==Text(pin,"failed_transition_path")
            &&recoveryOuter==Text(pin,"recovery_outer_receipt_path")&&Path.GetFileName(recoveryOuter)=="outer-recovery-private.json");
        var failed=await PreparedDirectorInstalledProfileRecoveryCommand.ReadFailedEvidenceAsync(scope,failedOuter,Hash(pin,"failed_outer_receipt_sha256"),
            Hash(pin,"failed_parent_receipt_sha256"),Hash(pin,"failed_progress_sha256"),Hash(pin,"failed_progress_verification_sha256"),
            Hash(pin,"archived_marker_sha256"),profilePath,profileSha,transition,Hash(pin,"failed_transition_sha256"),journalRoot,ct).ConfigureAwait(false);
        var evidence=failed.Recovery;var old=failed.Transition;
        Require(evidence.ManifestSha256==profileSha&&failed.OriginalManifestSha==originalSha
            &&evidence.DiagnosticSha256==Hash(pin,"failed_diagnostic_sha256")&&old.JournalRoot==journalRoot);
        var failedWitness=Path.GetDirectoryName(failedOuter)!;
        var deterministicParent=Path.Combine(Path.GetDirectoryName(failedWitness)!,"installed-recovered-successor-"+evidence.RunId);
        Require(future.Last.FinalPath==deterministicParent&&freshRoot==Path.Combine(deterministicParent,"candidate-run"));
        var recoveryRoot=scope.DirectoryFor(Path.GetDirectoryName(recoveryOuter)!);
        Require(recoveryRoot.Last.FinalPath==Path.GetDirectoryName(recoveryOuter));
        var failedDir=scope.DirectoryFor(failedWitness);
        foreach(var held in old.HistoricalDirectories.Append(old.ProofRoot).Append(failedDir).Append(recoveryRoot))
        {
            Require(!future.HasAncestor(held.Last)&&!held.HasAncestor(future.Last)&&DistinctTree(freshRoot,held.Last.FinalPath));
            Require(!proof.HasAncestor(held.Last)&&!held.HasAncestor(proof.Last));
        }
        Require(!recoveryRoot.HasAncestor(failedDir.Last)&&!failedDir.HasAncestor(recoveryRoot.Last)
            &&DistinctTree(profilePath,recoveryRoot.Last.FinalPath)&&DistinctTree(journalRoot,recoveryRoot.Last.FinalPath));
        foreach(var held in old.HistoricalDirectories.Append(old.ProofRoot))
            Require(!recoveryRoot.HasAncestor(held.Last)&&!held.HasAncestor(recoveryRoot.Last));

        var recoverySha=Hash(pin,"recovery_outer_receipt_sha256");var intentSha=Hash(pin,"archive_intent_sha256");
        using var recoveryDoc=await ReadJsonAsync(scope,recoveryOuter,recoveryRoot,recoverySha,ct).ConfigureAwait(false);
        var recovery=recoveryDoc.RootElement;PreparedDirectorJson.Exact(recovery,RecoveryFields);
        Require(Text(recovery,"scope")=="R9_OFFICIAL_EXACT_INSTALLED_PROFILE_RECOVERY"&&Text(recovery,"state")=="ARCHIVED_PENDING_INDEPENDENT_REVIEW");
        foreach(var field in RecoveryTrue)Flag(recovery,field,true);
        foreach(var field in RecoveryFalse)Flag(recovery,field,false);
        Source(recovery);var recoveryBuild=Hash(recovery,"build_sha256");
        Require(Hash(recovery,"manifest_sha256")==profileSha&&Hash(recovery,"original_runtime_manifest_sha256")==originalSha
            &&Hash(recovery,"transition_pin_sha256")==failed.TransitionSha&&Text(recovery,"prior_run_id")==evidence.RunId
            &&Hash(recovery,"prior_outer_receipt_sha256")==evidence.OuterReceiptSha256&&Hash(recovery,"prior_parent_receipt_sha256")==evidence.ParentReceiptSha256
            &&Hash(recovery,"prior_diagnostic_sha256")==evidence.DiagnosticSha256&&Hash(recovery,"prior_progress_sha256")==failed.ProgressSha
            &&Hash(recovery,"prior_progress_verification_sha256")==failed.ProgressVerificationSha
            &&Hash(recovery,"prior_marker_sha256")==evidence.MarkerSha256&&Hash(recovery,"archive_marker_sha256")==evidence.MarkerSha256
            &&Hash(recovery,"archive_intent_sha256")==intentSha);
        Require(recoveryBuild!=evidence.PriorBuildSha256&&buildSha!=recoveryBuild&&buildSha!=evidence.PriorBuildSha256
            &&!old.HistoricalBuilds.Contains(recoveryBuild,StringComparer.Ordinal)&&!old.HistoricalBuilds.Contains(buildSha,StringComparer.Ordinal)
            &&Text(recovery,"source")!=failed.Source&&Text(pin,"source")!=failed.Source&&Text(pin,"source")!=Text(recovery,"source")
            &&!old.HistoricalSources.Contains(Text(recovery,"source"),StringComparer.Ordinal)&&!old.HistoricalSources.Contains(Text(pin,"source"),StringComparer.Ordinal)
            &&Text(recovery,"github_run_id")!=failed.WorkflowRun&&Text(pin,"github_run_id")!=failed.WorkflowRun
            &&Text(pin,"github_run_id")!=Text(recovery,"github_run_id")&&!old.HistoricalWorkflows.Contains(Text(recovery,"github_run_id"),StringComparer.Ordinal)
            &&!old.HistoricalWorkflows.Contains(Text(pin,"github_run_id"),StringComparer.Ordinal));
        Null(recovery,"retained_marker_sha256");Null(recovery,"failure");Null(recovery,"entry_failure_fixed");
        _=Number(recovery,"sample_count",1,100000);_=Number(recovery,"exit_code",0,0);
        _=Number(recovery,"remaining_child_count",0,0);_=Number(recovery,"protected_count",40,40);_=Number(recovery,"elapsed_ms",1,90000);
        var unexpected=recovery.GetProperty("unexpected_processes");Require(unexpected.ValueKind==JsonValueKind.Array&&unexpected.GetArrayLength()==0);
        var recoveryPid=(int)Number(recovery,"own_parent_pid",1,int.MaxValue);var recoveryCreation=Number(recovery,"own_parent_creation_filetime",1,long.MaxValue);
        Require(recoveryPid!=evidence.ParentPid&&recoveryPid!=evidence.ChildPid&&recoveryCreation>=evidence.ChildCreationFiletime
            &&old.Pairs.All(pair=>pair.Parent!=recoveryPid&&pair.Child!=recoveryPid));
        using var parentDoc=await ReadJsonAsync(scope,Path.Combine(recoveryRoot.Last.FinalPath,"own-parent.json"),recoveryRoot,
            Hash(pin,"recovery_parent_receipt_sha256"),ct).ConfigureAwait(false);
        var parent=parentDoc.RootElement;PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        Require(Number(parent,"pid",1,int.MaxValue)==recoveryPid&&Number(parent,"creation_filetime",1,long.MaxValue)==recoveryCreation
            &&Text(parent,"mode")=="--p0-reconcile-prepared-runtime-installed-profile"&&Hash(parent,"exe_sha256")==recoveryBuild);

        // The journal created these exact bytes in the original CAS. We keep
        // the actual archive and durable intent held, without running recovery.
        var journal=scope.DirectoryFor(journalRoot);
        var archivePath=Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+evidence.RunId+".marker.json");
        var intentPath=Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+evidence.RunId+".receipt.json");
        var archive=await ReadRawAsync(scope,archivePath,journal,evidence.MarkerSha256,ct).ConfigureAwait(false);
        var intent=await ReadRawAsync(scope,intentPath,journal,intentSha,ct).ConfigureAwait(false);
        Require(archive.AsSpan().SequenceEqual(ProductionSubmissionJournal.CandidateArchiveMarkerBytes(evidence))
            &&intent.AsSpan().SequenceEqual(ProductionSubmissionJournal.CandidateArchiveIntentBytes(evidence)));
        // Same existing absence APIs: the recovery-only parent and old child
        // form a distinct additional census pair, not a claimed new child.
        (int Parent,int Child)[] pairs=[..old.Pairs,(evidence.ParentPid,evidence.ChildPid),(recoveryPid,evidence.ChildPid)];
        var context=new Context(failed,freshRoot,future,proof,pairs,pinSha,buildSha,intentSha,recoverySha,
            [..old.Identities,(evidence.ParentPid,evidence.ParentCreationFiletime),(evidence.ChildPid,evidence.ChildCreationFiletime),(recoveryPid,recoveryCreation)],
            Text(pin,"source"),Text(pin,"github_run_id"),Text(recovery,"source"),Text(recovery,"github_run_id"),recoveryBuild,
            [..old.HistoricalDirectories,old.ProofRoot,failedDir,recoveryRoot,proof]);
        RequireCurrent(scope,context,ct);return context;
    }

    internal static void RequireCurrent(RuntimeFileScope scope,Context context,CancellationToken ct)
    {
        PreparedDirectorInstalledProfileRecoveryCommand.RequireFailedEvidenceCurrent(scope,context.Failed,ct);
        RequireMembership(context.ProofRoot,ct);context.FutureParent.Recheck();scope.Recheck(ct);
    }

    private static void RequireMembership(LocalEditorialDirectoryChain proof,CancellationToken ct)
    {
        proof.Recheck();ct.ThrowIfCancellationRequested();
        var leaves=Directory.EnumerateFileSystemEntries(proof.Last.FinalPath).Take(2).ToArray();
        Require(leaves.Length==1&&Path.GetFileName(leaves[0])==PinLeaf
            &&(File.GetAttributes(leaves[0])&(FileAttributes.Directory|FileAttributes.ReparsePoint))==0);
        proof.Recheck();ct.ThrowIfCancellationRequested();
    }

    private static async Task<JsonDocument> ReadJsonAsync(RuntimeFileScope scope,string path,LocalEditorialDirectoryChain root,string sha,CancellationToken ct)
    {
        var bytes=await ReadRawAsync(scope,path,root,sha,ct).ConfigureAwait(false);var doc=PreparedDirectorJson.Parse(bytes,Limit);
        try{FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);return doc;}catch{doc.Dispose();throw;}
    }
    private static async Task<byte[]> ReadRawAsync(RuntimeFileScope scope,string path,LocalEditorialDirectoryChain root,string sha,CancellationToken ct)
    {
        var file=scope.Pin(path,root,1,Limit);Require(file.Identity.FinalPath==path);
        var bytes=await file.ReadBytesAsync(Limit,ct).ConfigureAwait(false);Require(PreparedDirectorJson.Digest(bytes)==sha);return bytes;
    }
    private static bool DistinctTree(string a,string b)=>!a.Equals(b,StringComparison.OrdinalIgnoreCase)
        &&!a.StartsWith(b+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&!b.StartsWith(a+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static string Text(JsonElement value,string field)=>PreparedDirectorJson.Text(value,field);
    private static string Hash(JsonElement value,string field){var sha=PreparedDirectorJson.Hash(value,field);Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha));return sha;}
    private static void Flag(JsonElement value,string field,bool expected)=>Require(value.GetProperty(field).ValueKind==(expected?JsonValueKind.True:JsonValueKind.False));
    private static void Null(JsonElement value,string field)=>Require(value.GetProperty(field).ValueKind==JsonValueKind.Null);
    private static long Number(JsonElement value,string field,long minimum,long maximum)
    {
        var item=value.GetProperty(field);var n=0L;Require(item.ValueKind==JsonValueKind.Number&&item.TryGetInt64(out n)&&n>=minimum&&n<=maximum);return n;
    }
    private static void Source(JsonElement value)
    {
        var source=Text(value,"source");var run=Text(value,"github_run_id");
        Require(source.Length==40&&source.Any(static c=>c!='0')&&source.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            &&run.Length is >=1 and <=20&&run[0]!='0'&&run.All(char.IsAsciiDigit));
    }
}
