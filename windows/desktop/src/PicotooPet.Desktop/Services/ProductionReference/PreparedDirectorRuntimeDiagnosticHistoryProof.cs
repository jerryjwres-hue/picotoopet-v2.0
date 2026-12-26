using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Closed bounded candidate diagnostic history. The original /1 launch proof is
// never relaxed; its already-created run is parsed only as a historical witness.
// Subsequent /2 pins are checked against the exact preceding prefix, not recursed.
internal static class PreparedDirectorRuntimeDiagnosticHistoryProof
{
    private const int Limit=64<<10,ProgressLimit=8192,MaximumLinks=4;
    private const int Held=unchecked((int)0x80131501),Canceled=unchecked((int)0x8013153b);
    private const string Schema="picotoopet.prepared-director-reviewed-host-security-clean-stop-diagnostic-history/2";
    private const string PinName="reviewed-host-security-clean-stop-diagnostic-history-pin.json";
    private static readonly string[] Denials=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] PinFields=[..Denials,"schema","candidate_only","diagnostic_only","manifest_sha256","build_sha256",
        "source","github_run_id","snapshot_root","fresh_run_root","anchor","module","history"];
    private static readonly string[] AnchorFields=["reconciled_outer_receipt_sha256","reconciled_diagnostic_sha256","recovery_receipt_sha256",
        "archived_marker_sha256","archive_intent_sha256"];
    private static readonly string[] ModuleFields=["canonical_path","bytes","sha256","provider_clsid","publisher","signer_leaf_der_sha256","threading_model"];
    private static readonly string[] LinkFields=["kind","source","github_run_id","build_sha256","runtime_run_id","run_root",
        "pin_sha256","outer_receipt_sha256","parent_receipt_sha256","diagnostic_sha256","progress_sha256","progress_verification_sha256"];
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
    private static readonly string[] ProgressFields=[..Denials,"schema","candidate_only","diagnostic_only","incomplete","deadline_cancellation_requested",
        "caller_cancellation_requested","offsets_ms","guard_check","security_require_current"];
    private static readonly string[] OffsetFields=["deadline_started","start_issued","child_started","identity_recorded","job_adopted","waiting_received",
        "permit_checks_started","permit_checks_completed","g_flushed","listener_observed","stop_requested","cancellation_observed",
        "child_exit_confirmed","monitor_joined","stdout_joined","stderr_joined","marker_retired","cleanup_finished"];
    private static readonly string[] VerifyFields=[..Denials,"schema","state","source","github_run_id","build_sha256","manifest_sha256",
        "reviewed_host_security_pin_sha256","outer_receipt_sha256","progress_sha256","progress_bytes","candidate_only","diagnostic_only",
        "measurement_note","facts"];
    private static readonly string[] IdentityFields=["source","github_run_id","build_sha256"];
    private static readonly string[] CounterPhases=["pre_g","post_g"];
    private static readonly string[] AnchorLeaves=["prior-reviewed-host-security-pin.json","clean-stop-outer-receipt.json","clean-stop-parent-receipt.json","clean-stop-diagnostic.json","recovery-receipt.json","reconciled-outer-receipt.json","reconciled-diagnostic.json"];
    private static readonly string[] LinkPurposes=["pin","outer-receipt","parent-receipt","diagnostic","startup-progress","startup-progress-verification"];
    internal sealed record Context(string FreshRoot,LocalEditorialDirectoryChain FutureParent,string JournalRoot,JsonElement Module,(int Parent,int Child)[] Pairs,
        LocalEditorialDirectoryChain ProofRoot,string[] ProofLeaves,long LastChildCreation,string[] RunIds,string[] Builds,string[] Sources,string[] Workflows,
        LocalEditorialDirectoryChain[] HeldDirectories,(int Pid,long Creation)[] Identities);

    internal static Task<Context> ReadAsync(RuntimeFileScope scope,string pinPath,string pinSha,string manifestSha,
        string buildSha,string snapshotRoot,string freshRoot,string journalRoot,CancellationToken ct)
        =>ReadCoreAsync(scope,pinPath,pinSha,manifestSha,buildSha,snapshotRoot,freshRoot,journalRoot,historicalPrefix:false,ct);

    private static async Task<Context> ReadCoreAsync(RuntimeFileScope scope,string pinPath,string pinSha,string manifestSha,
        string buildSha,string snapshotRoot,string freshRoot,string journalRoot,bool historicalPrefix,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        pinPath=Local(pinPath);snapshotRoot=Local(snapshotRoot);freshRoot=Local(freshRoot);journalRoot=Local(journalRoot);
        Require(Path.GetFileName(pinPath)==PinName);
        var proof=scope.DirectoryFor(Path.GetDirectoryName(pinPath)!);
        var snapshot=scope.DirectoryFor(snapshotRoot);var journal=scope.DirectoryFor(journalRoot);
        var future=scope.DirectoryFor(Path.GetDirectoryName(freshRoot)!);
        Require(proof.Last.FinalPath==Path.GetDirectoryName(pinPath)&&snapshot.Last.FinalPath==snapshotRoot
            && Path.Combine(future.Last.FinalPath,Path.GetFileName(freshRoot))==freshRoot
            && (historicalPrefix?scope.DirectoryFor(freshRoot).Last.FinalPath==freshRoot:!PreparedDirectorRuntimeCandidatePins.PathExists(freshRoot)));
        var actual=scope.Pin(pinPath,proof,1,Limit);Require(actual.Identity.FinalPath==pinPath);
        using var pinDocument=Parse(await actual.ReadBytesAsync(Limit,ct).ConfigureAwait(false),pinSha);var pin=pinDocument.RootElement;
        RequirePin(pin);
        Require(Hash(pin,"manifest_sha256")==manifestSha&&Hash(pin,"build_sha256")==buildSha
            && Text(pin,"snapshot_root")==snapshotRoot&&Text(pin,"fresh_run_root")==freshRoot);
        var anchor=pin.GetProperty("anchor");var module=pin.GetProperty("module");
        var history=pin.GetProperty("history");Require(history.ValueKind==JsonValueKind.Array&&history.GetArrayLength() is >=2 and <=MaximumLinks);
        var links=history.EnumerateArray().ToArray();
        if(historicalPrefix)Require(links.Length==MaximumLinks-1);
        string[] leaves=[PinName,..AnchorLeaves,..Enumerable.Range(1,links.Length-1).SelectMany(index=>LinkPurposes.Select(p=>FileName(index,p)))];
        RequireMembership(proof,leaves,ct);
        var buildIds=new HashSet<string>(StringComparer.Ordinal){buildSha};
        var sources=new HashSet<string>(StringComparer.Ordinal){Text(pin,"source")};
        var workflows=new HashSet<string>(StringComparer.Ordinal){Text(pin,"github_run_id")};
        var runs=new HashSet<string>(StringComparer.Ordinal);
        var directories=new List<LocalEditorialDirectoryChain>{proof,snapshot,journal};
        for(var index=0;index<links.Length;index++)
        {
            var row=links[index];PreparedDirectorJson.Exact(row,LinkFields);
            Require(Text(row,"kind")== (index==0?"reviewed_v1":index==1?"successor_v1":"diagnostic_history_v2"));
            Source(row);
            Require(buildIds.Add(Hash(row,"build_sha256"))&&sources.Add(Text(row,"source"))&&workflows.Add(Text(row,"github_run_id")));
            var run=Text(row,"runtime_run_id");Require(PreparedDirectorJournalPolicy.IsId(run)&&runs.Add(run));
            var root=Local(Text(row,"run_root"));Require(root==Text(row,"run_root"));
            var held=scope.DirectoryFor(root);Require(held.Last.FinalPath==root);
            directories.Add(held);
            _=Hash(row,"pin_sha256");_=Hash(row,"outer_receipt_sha256");_=Hash(row,"parent_receipt_sha256");_=Hash(row,"diagnostic_sha256");
            if(index==0)Require(row.GetProperty("progress_sha256").ValueKind==JsonValueKind.Null&&row.GetProperty("progress_verification_sha256").ValueKind==JsonValueKind.Null);
            else{_=Hash(row,"progress_sha256");_=Hash(row,"progress_verification_sha256");}
        }
        // All evidence, original code roots, every actual historical run, journal
        // and the prospective current run have distinct retained canonical ancestry.
        Require(directories.Select(static x=>x.Last.FinalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count()==directories.Count);
        foreach(var first in directories)
        {
            Require(!future.HasAncestor(first.Last)&&DistinctTree(first.Last.FinalPath,freshRoot));
            foreach(var second in directories)
                if(!ReferenceEquals(first,second))
                    Require(!first.HasAncestor(second.Last)&&!second.HasAncestor(first.Last));
        }
        async Task<byte[]> Read(int index,string purpose,int limit=Limit)
            =>await scope.Pin(Path.Combine(proof.Last.FinalPath,FileName(index,purpose)),proof,1,limit).ReadBytesAsync(limit,ct).ConfigureAwait(false);
        var firstRow=links[0];var secondRow=links[1];
        var previousPinRaw=await Read(1,"pin").ConfigureAwait(false);
        using var previousPinDocument=Parse(previousPinRaw,Hash(secondRow,"pin_sha256"));var previousPin=previousPinDocument.RootElement;
        // The historical /1 data parser validates the unchanged real archive/intent
        // and first v1 pin/outer/parent/diagnostic. Its fresh root MUST exist now.
        var prior=await PreparedDirectorRuntimeCleanStopSuccessorProof.ReadHistoricalV1AnchorAsync(scope,
            Path.Combine(proof.Last.FinalPath,FileName(1,"pin")),Hash(secondRow,"pin_sha256"),manifestSha,Hash(secondRow,"build_sha256"),
            snapshotRoot,Text(secondRow,"run_root"),journalRoot,ct).ConfigureAwait(false);
        foreach(var field in AnchorFields)Require(Hash(anchor,field)==Hash(previousPin,field));
        Require(ModuleEqual(module,prior.Module)
            && Text(firstRow,"source")==Text(previousPin,"prior_source")&&Text(firstRow,"github_run_id")==Text(previousPin,"prior_github_run_id")
            && Hash(firstRow,"build_sha256")==Hash(previousPin,"prior_build_sha256")&&Text(firstRow,"runtime_run_id")==Text(previousPin,"prior_runtime_run_id")
            && Text(firstRow,"run_root")==prior.PriorRunRoot&&Hash(firstRow,"pin_sha256")==Hash(previousPin,"prior_reviewed_pin_sha256")
            && Hash(firstRow,"outer_receipt_sha256")==Hash(previousPin,"prior_clean_stop_outer_receipt_sha256")
            && Hash(firstRow,"parent_receipt_sha256")==Hash(previousPin,"prior_clean_stop_parent_receipt_sha256")
            && Hash(firstRow,"diagnostic_sha256")==Hash(previousPin,"prior_clean_stop_diagnostic_sha256"));
        var pids=new HashSet<int>{prior.ArchivedParentPid,prior.ArchivedChildPid,prior.RecoveryPid,prior.CleanParentPid,prior.CleanChildPid};
        Require(pids.Count==5);
        var pairs=new List<(int,int)>{(prior.ArchivedParentPid,prior.ArchivedChildPid),(prior.RecoveryPid,prior.ArchivedChildPid),
            (prior.CleanParentPid,prior.CleanChildPid)};
        var lastCreation=prior.CleanChildCreation;
        var identities=new List<(int Pid,long Creation)>(prior.Identities);
        for(var index=1;index<links.Length;index++)
        {
            ct.ThrowIfCancellationRequested();var row=links[index];var rawPrevious=await Read(index,"pin").ConfigureAwait(false);
            using var oldDocument=Parse(rawPrevious,Hash(row,"pin_sha256"));var old=oldDocument.RootElement;
            if(index>1)
            {
                RequirePin(old);
                Require(Hash(old,"manifest_sha256")==manifestSha&&Hash(old,"build_sha256")==Hash(row,"build_sha256")
                    &&Text(old,"source")==Text(row,"source")&&Text(old,"github_run_id")==Text(row,"github_run_id")
                    &&Text(old,"snapshot_root")==snapshotRoot&&Text(old,"fresh_run_root")==Text(row,"run_root")
                    &&ModuleEqual(module,old.GetProperty("module")));
                foreach(var field in AnchorFields)Require(Hash(old.GetProperty("anchor"),field)==Hash(anchor,field));
                var prefix=old.GetProperty("history");Require(prefix.ValueKind==JsonValueKind.Array&&prefix.GetArrayLength()==index);
                for(var j=0;j<index;j++)
                {
                    PreparedDirectorJson.Exact(prefix[j],LinkFields);
                    foreach(var field in LinkFields)
                        Require(prefix[j].GetProperty(field).GetRawText()==links[j].GetProperty(field).GetRawText());
                }
            }
            var rawOuter=await Read(index,"outer-receipt").ConfigureAwait(false);
            var rawParent=await Read(index,"parent-receipt").ConfigureAwait(false);
            var rawDiagnostic=await Read(index,"diagnostic").ConfigureAwait(false);
            using var outerDocument=Parse(rawOuter,Hash(row,"outer_receipt_sha256"));var outer=outerDocument.RootElement;
            using var parentDocument=Parse(rawParent,Hash(row,"parent_receipt_sha256"));var parent=parentDocument.RootElement;
            using var diagnosticDocument=Parse(rawDiagnostic,Hash(row,"diagnostic_sha256"));var diagnostic=diagnosticDocument.RootElement;
            RequireCleanOuter(outer,row,anchor,manifestSha,index);
            PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
            var parentPid=PreparedDirectorJson.Integer(outer,"own_parent_pid",1,int.MaxValue);
            var childPid=PreparedDirectorJson.Integer(outer,"own_child_pid",1,int.MaxValue);
            var childCreation=Number(outer,"child_creation_filetime",1,long.MaxValue);
            var parentCreation=Number(parent,"creation_filetime",1,long.MaxValue);
            Require(Number(parent,"pid",1,int.MaxValue)==parentPid&&Hash(parent,"exe_sha256")==Hash(row,"build_sha256")
                &&Text(parent,"mode")== (index==1?"--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-successor":
                    "--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-diagnostics")
                &&pids.Add(parentPid)&&pids.Add(childPid)&&parentCreation>=lastCreation&&childCreation>=parentCreation);
            lastCreation=childCreation;pairs.Add((parentPid,childPid));identities.Add((parentPid,parentCreation));identities.Add((childPid,childCreation));
            RequireCleanDiagnostic(outer,diagnostic,row);
            var rawProgress=await Read(index,"startup-progress",ProgressLimit).ConfigureAwait(false);
            var rawVerify=await Read(index,"startup-progress-verification").ConfigureAwait(false);
            using var progressDocument=Parse(rawProgress,Hash(row,"progress_sha256"),ProgressLimit);
            using var verifyDocument=Parse(rawVerify,Hash(row,"progress_verification_sha256"));
            RequireProgress(progressDocument.RootElement);
            RequireProgressVerification(verifyDocument.RootElement,progressDocument.RootElement,rawProgress.Length,row,manifestSha);
        }
        scope.Recheck(ct);RequireMembership(proof,leaves,ct);
        if(historicalPrefix)directories.Add(scope.DirectoryFor(freshRoot));
        return new Context(freshRoot,future,journal.Last.FinalPath,module.Clone(),pairs.ToArray(),proof,leaves,lastCreation,
            runs.ToArray(),buildIds.ToArray(),sources.ToArray(),workflows.ToArray(),directories.ToArray(),identities.ToArray());
    }

    // Only the separate installed-profile transition may view the fully completed
    // prior /2 pin as history. The prospective /2 entry point still requires an
    // absent fresh root; nothing here permits another old-profile launch.
    internal static async Task<Context> ReadCompletedInstalledHistoryAsync(RuntimeFileScope scope,string oldPinPath,string oldPinSha,
        string oldManifestSha,string oldSnapshotRoot,string journalRoot,LocalEditorialDirectoryChain newProof,JsonElement approval,CancellationToken ct)
    {
        oldPinPath=Local(oldPinPath);
        var previousProof=scope.DirectoryFor(Path.GetDirectoryName(oldPinPath)!);
        Require(previousProof.Last.FinalPath==Path.GetDirectoryName(oldPinPath)&&Path.GetFileName(oldPinPath)==PinName);
        var oldFile=scope.Pin(oldPinPath,previousProof,1,Limit);Require(oldFile.Identity.FinalPath==oldPinPath);
        using var oldDocument=Parse(await oldFile.ReadBytesAsync(Limit,ct).ConfigureAwait(false),oldPinSha);var old=oldDocument.RootElement;
        RequirePin(old);var oldBuild=Hash(old,"build_sha256");
        var oldRunRoot=Local(Text(old,"fresh_run_root"));Require(oldRunRoot==Text(old,"fresh_run_root"));
        var prefix=await ReadCoreAsync(scope,oldPinPath,oldPinSha,oldManifestSha,oldBuild,oldSnapshotRoot,oldRunRoot,journalRoot,
            historicalPrefix:true,ct).ConfigureAwait(false);
        Source(approval);
        Require(!prefix.Builds.Contains(Hash(approval,"build_sha256"),StringComparer.Ordinal)
            && !prefix.Sources.Contains(Text(approval,"source"),StringComparer.Ordinal)
            && !prefix.Workflows.Contains(Text(approval,"github_run_id"),StringComparer.Ordinal));
        async Task<byte[]> Read(string leaf,string field,int limit=Limit)
        {
            var path=Path.Combine(newProof.Last.FinalPath,leaf);
            var file=scope.Pin(path,newProof,1,limit);Require(file.Identity.FinalPath==path);
            var bytes=await file.ReadBytesAsync(limit,ct).ConfigureAwait(false);
            Require(PreparedDirectorJson.Digest(bytes)==Hash(approval,field));return bytes;
        }
        var rawOuter=await Read("completed-outer-receipt.json","terminal_outer_receipt_sha256").ConfigureAwait(false);
        using var outerDocument=Parse(rawOuter,Hash(approval,"terminal_outer_receipt_sha256"));var outer=outerDocument.RootElement;
        var runtimeRun=Text(outer,"runtime_run_id");
        Require(PreparedDirectorJournalPolicy.IsId(runtimeRun)&&!prefix.RunIds.Contains(runtimeRun,StringComparer.Ordinal));
        var rowNode=new JsonObject{["kind"]="diagnostic_history_v2",["source"]=Text(old,"source"),["github_run_id"]=Text(old,"github_run_id"),
            ["build_sha256"]=oldBuild,["runtime_run_id"]=runtimeRun,["run_root"]=oldRunRoot,["pin_sha256"]=oldPinSha,
            ["outer_receipt_sha256"]=Hash(approval,"terminal_outer_receipt_sha256"),["parent_receipt_sha256"]=Hash(approval,"terminal_parent_receipt_sha256"),
            ["diagnostic_sha256"]=Hash(approval,"terminal_diagnostic_sha256"),["progress_sha256"]=Hash(approval,"terminal_progress_sha256"),
            ["progress_verification_sha256"]=Hash(approval,"terminal_progress_verification_sha256")};
        using var rowDocument=PreparedDirectorJson.Parse(CanonicalJson.Serialize(rowNode),Limit);var row=rowDocument.RootElement;
        RequireCleanOuter(outer,row,old.GetProperty("anchor"),oldManifestSha,MaximumLinks-1);
        var rawParent=await Read("completed-parent-receipt.json","terminal_parent_receipt_sha256").ConfigureAwait(false);
        using var parentDocument=Parse(rawParent,Hash(row,"parent_receipt_sha256"));var parent=parentDocument.RootElement;
        PreparedDirectorJson.Exact(parent,"pid","creation_filetime","mode","exe_sha256");
        var parentPid=PreparedDirectorJson.Integer(outer,"own_parent_pid",1,int.MaxValue);
        var childPid=PreparedDirectorJson.Integer(outer,"own_child_pid",1,int.MaxValue);
        var childCreation=Number(outer,"child_creation_filetime",1,long.MaxValue);
        var parentCreation=Number(parent,"creation_filetime",1,long.MaxValue);
        Require(Number(parent,"pid",1,int.MaxValue)==parentPid&&Hash(parent,"exe_sha256")==oldBuild
            &&Text(parent,"mode")=="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-diagnostics"
            &&parentPid!=childPid&&!prefix.Pairs.Any(pair=>pair.Parent==parentPid||pair.Child==parentPid||pair.Parent==childPid||pair.Child==childPid)
            &&parentCreation>=prefix.LastChildCreation&&childCreation>=parentCreation);
        using var diagnostic=Parse(await Read("completed-diagnostic.json","terminal_diagnostic_sha256").ConfigureAwait(false),Hash(row,"diagnostic_sha256"));
        RequireCleanDiagnostic(outer,diagnostic.RootElement,row);
        var rawProgress=await Read("completed-startup-progress.json","terminal_progress_sha256",ProgressLimit).ConfigureAwait(false);
        using var progress=Parse(rawProgress,Hash(row,"progress_sha256"),ProgressLimit);
        RequireProgress(progress.RootElement);
        using var verified=Parse(await Read("completed-startup-progress-verification.json","terminal_progress_verification_sha256").ConfigureAwait(false),Hash(row,"progress_verification_sha256"));
        RequireProgressVerification(verified.RootElement,progress.RootElement,rawProgress.Length,row,oldManifestSha);
        scope.Recheck(ct);RequireMembership(prefix.ProofRoot,prefix.ProofLeaves,ct);
        return prefix with{Pairs=[..prefix.Pairs,(parentPid,childPid)],Identities=[..prefix.Identities,(parentPid,parentCreation),(childPid,childCreation)],LastChildCreation=childCreation,RunIds=[..prefix.RunIds,runtimeRun]};
    }

    private static void RequireProgressVerification(JsonElement verified,JsonElement progress,int progressLength,JsonElement row,string manifestSha)
    {
        PreparedDirectorJson.Exact(verified,VerifyFields);
        Require(Text(verified,"schema")=="picotoopet.prepared-director-outer-startup-progress-verification/1"
            &&Text(verified,"state")=="VERIFIED_DIAGNOSTIC_ONLY"
            &&Text(verified,"measurement_note")=="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION"
            &&Hash(verified,"manifest_sha256")==manifestSha&&Hash(verified,"reviewed_host_security_pin_sha256")==Hash(row,"pin_sha256")
            &&Hash(verified,"outer_receipt_sha256")==Hash(row,"outer_receipt_sha256")&&Hash(verified,"progress_sha256")==Hash(row,"progress_sha256")
            &&Number(verified,"progress_bytes",1,ProgressLimit)==progressLength);
        foreach(var field in IdentityFields)
            Require(Text(verified,field)==Text(row,field));
        CandidateFlags(verified);var facts=verified.GetProperty("facts");RequireProgress(facts);
        Require(JsonNode.DeepEquals(JsonNode.Parse(facts.GetRawText()),JsonNode.Parse(progress.GetRawText())));
    }

    private static string FileName(int index,string purpose)=>FormattableString.Invariant($"history-{index:D2}-{purpose}.json");

    // Only this small held proof folder, never a directory scan for historical
    // user work. Unexpected linked evidence or any nonordinary child is HOLD.
    internal static void RequireMembership(LocalEditorialDirectoryChain proof,string[] leaves,CancellationToken ct)
    {
        Require(leaves.Length is >=14 and <=26);proof.Recheck();
        var expected=new HashSet<string>(leaves,StringComparer.Ordinal);Require(expected.Count==leaves.Length);
        var count=0;
        foreach(var path in Directory.EnumerateFileSystemEntries(proof.Last.FinalPath).Take(leaves.Length+1))
        {
            ct.ThrowIfCancellationRequested();
            Require(++count<=leaves.Length&&expected.Remove(Path.GetFileName(path))
                &&(File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))==0);
        }
        Require(expected.Count==0);proof.Recheck();ct.ThrowIfCancellationRequested();
    }

    private static void RequirePin(JsonElement pin)
    {
        PreparedDirectorJson.Exact(pin,PinFields);Require(Text(pin,"schema")==Schema);CandidateFlags(pin);Source(pin);
        _=Hash(pin,"manifest_sha256");_=Hash(pin,"build_sha256");
        var anchor=pin.GetProperty("anchor");PreparedDirectorJson.Exact(anchor,AnchorFields);
        foreach(var field in AnchorFields)_=Hash(anchor,field);
        PreparedDirectorJson.Exact(pin.GetProperty("module"),ModuleFields);
    }
    private static void Source(JsonElement row)
    {
        var source=Text(row,"source");var workflow=Text(row,"github_run_id");
        Require(source.Length==40&&source.Any(static c=>c!='0')&&source.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            &&workflow.Length is >=1 and <=20&&workflow[0]!='0'&&workflow.All(char.IsAsciiDigit));
    }
    private static bool ModuleEqual(JsonElement a,JsonElement b)
    {
        PreparedDirectorJson.Exact(a,ModuleFields);PreparedDirectorJson.Exact(b,ModuleFields);
        return ModuleFields.All(field=>a.GetProperty(field).GetRawText()==b.GetProperty(field).GetRawText());
    }
    private static void RequireCleanOuter(JsonElement outer,JsonElement row,JsonElement anchor,string manifest,int index)
    {
        PreparedDirectorJson.Exact(outer,OuterFields);
        Require(Text(outer,"scope")==(index==1?"R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_CLEAN_STOP_SUCCESSOR":
            "R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_CLEAN_STOP_DIAGNOSTICS")
            &&Text(outer,"state")=="HELD"&&Text(outer,"marker_phase_last")=="OwnedWaiting");
        foreach(var field in OuterFlags)Flag(outer,field,true);
        foreach(var field in Denials)Flag(outer,field,false);
        Flag(outer,"forced_stop",false);
        foreach(var field in IdentityFields)Require(Text(outer,field)==Text(row,field));
        Require(Text(outer,"runtime_run_id")==Text(row,"runtime_run_id")&&Hash(outer,"manifest_sha256")==manifest
            &&Hash(outer,"reviewed_host_security_pin_sha256")==Hash(row,"pin_sha256")
            &&Hash(outer,"prior_recovery_receipt_sha256")==Hash(anchor,"recovery_receipt_sha256")
            &&Hash(outer,"prior_archive_marker_sha256")==Hash(anchor,"archived_marker_sha256")
            &&Hash(outer,"prior_archive_intent_sha256")==Hash(anchor,"archive_intent_sha256"));
        var samples=Number(outer,"sample_count",1,100000);_=Number(outer,"child_samples",1,samples);
        _=Number(outer,"listener_samples",0,0);_=Number(outer,"parent_endpoint_samples",0,0);
        _=Number(outer,"remaining_child_count",0,0);_=Number(outer,"exit_code",3,3);
        _=Number(outer,"elapsed_ms",1,1350000);_=Number(outer,"protected_count",40,40);
        Require(outer.GetProperty("unexpected_processes").ValueKind==JsonValueKind.Array&&outer.GetProperty("unexpected_processes").GetArrayLength()==0
            &&outer.GetProperty("observation_sha256").ValueKind==JsonValueKind.Null&&outer.GetProperty("python_module_observation_sha256").ValueKind==JsonValueKind.Null);
        var failure=outer.GetProperty("failure");PreparedDirectorJson.Exact(failure,"stage","code","hresult");
        Require(Text(failure,"stage")=="actual_candidate_receipt"&&Text(failure,"code")=="R9_CANDIDATE_OBSERVATION_NOT_COMPLETE"
            &&Number(failure,"hresult",Held,Held)==Held);
        var entry=outer.GetProperty("entry_failure_fixed");PreparedDirectorJson.Exact(entry,"stage","hresult_hex");
        Require(Text(entry,"stage")=="owned_runtime"&&Text(entry,"hresult_hex")=="80131501");
    }
    private static void RequireCleanDiagnostic(JsonElement outer,JsonElement diagnostic,JsonElement row)
    {
        PreparedDirectorJson.Exact(diagnostic,DiagnosticFields);Require(Hash(outer,"diagnostic_sha256")==Hash(row,"diagnostic_sha256"));
        Require(Text(diagnostic,"schema")=="picotoopet.prepared-director-runtime-diagnostic/1"&&Text(diagnostic,"stage")=="listener");
        Flag(diagnostic,"candidate_only",true);Flag(diagnostic,"clean_stop_verified",true);Flag(diagnostic,"guard_failed",false);
        Flag(diagnostic,"stdout_truncated",false);Flag(diagnostic,"stderr_truncated",false);Flag(diagnostic,"no_post",true);Flag(diagnostic,"enrollment_allowed",false);
        _=Number(diagnostic,"hresult",Canceled,Canceled);_=Number(diagnostic,"stdout_characters",0,0);_=Number(diagnostic,"stderr_characters",0,1<<20);
        Require(diagnostic.GetProperty("guard_first_failure").ValueKind==JsonValueKind.Null);
        var summary=outer.GetProperty("diagnostic_summary");PreparedDirectorJson.Exact(summary,SummaryFields);
        foreach(var field in SummaryFields)Require(summary.GetProperty(field).GetRawText()==diagnostic.GetProperty(field).GetRawText());
    }
    private static void RequireProgress(JsonElement progress)
    {
        PreparedDirectorJson.Exact(progress,ProgressFields);CandidateFlags(progress);
        Require(Text(progress,"schema")=="picotoopet.prepared-director-startup-progress/1");
        Flag(progress,"incomplete",true);Flag(progress,"deadline_cancellation_requested",true);Flag(progress,"caller_cancellation_requested",false);
        var offsets=progress.GetProperty("offsets_ms");PreparedDirectorJson.Exact(offsets,OffsetFields);
        Require(offsets.GetProperty("listener_observed").ValueKind==JsonValueKind.Null);
        _=Number(offsets,"deadline_started",0,0);_=Number(offsets,"g_flushed",1,239999);
        _=Number(offsets,"stop_requested",240000,1800000);
        var previous=0L;
        foreach(var key in OffsetFields)
        {
            if(key=="listener_observed")continue;
            var elapsed=Number(offsets,key,previous,1800000);previous=elapsed;
        }
        RequireCounterGroup(progress.GetProperty("guard_check"));RequireCounterGroup(progress.GetProperty("security_require_current"));
    }
    private static void RequireCounterGroup(JsonElement group)
    {
        PreparedDirectorJson.Exact(group,CounterPhases);
        foreach(var key in CounterPhases)
        {
            var value=group.GetProperty(key);PreparedDirectorJson.Exact(value,"count","max_ms","total_ms");
            var count=Number(value,"count",0,1000000);var total=Number(value,"total_ms",0,1800000000000L);
            if(count==0)Require(total==0&&value.GetProperty("max_ms").ValueKind==JsonValueKind.Null);
            else
            {
                var max=Number(value,"max_ms",0,1800000);Require(total>=max&&total<=max*count);
            }
            if(key=="post_g")Require(count>0);
        }
    }
    private static bool DistinctTree(string first,string second)
        =>!string.Equals(first,second,StringComparison.OrdinalIgnoreCase)
        &&!first.StartsWith(second+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
        &&!second.StartsWith(first+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static JsonDocument Parse(byte[] raw,string sha,int max=Limit)
    {Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha)&&PreparedDirectorJson.Digest(raw)==sha);return PreparedDirectorJson.Parse(raw,max);}
    private static string Text(JsonElement root,string field)=>PreparedDirectorJson.Text(root,field);
    private static string Hash(JsonElement root,string field)
    {var value=PreparedDirectorJson.Hash(root,field);Require(PreparedDirectorRuntimeCandidatePins.IsHash(value));return value;}
    private static long Number(JsonElement root,string field,long min,long max)
    {
        var value=root.GetProperty(field);
        Require(value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out _)&&value.GetInt64()>=min&&value.GetInt64()<=max);return value.GetInt64();
    }
    private static void Flag(JsonElement root,string field,bool value)=>Require(root.GetProperty(field).ValueKind==(value?JsonValueKind.True:JsonValueKind.False));
    private static void CandidateFlags(JsonElement root)
    {Flag(root,"candidate_only",true);Flag(root,"diagnostic_only",true);foreach(var field in Denials)Flag(root,field,false);}
}
