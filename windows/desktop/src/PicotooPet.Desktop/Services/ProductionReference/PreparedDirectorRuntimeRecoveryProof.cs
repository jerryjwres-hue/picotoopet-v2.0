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
    internal static async Task<int> RunAsync(string receiptPath,string receiptSha,string parentSha,string markerSha,CancellationToken ct)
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
            var evidence=PreparedDirectorRuntimeRecoveryProof.Parse(outer,receiptSha,parent,parentSha,diagnostic,markerSha);
            await image.RequireCurrentAsync(ct).ConfigureAwait(false);
            var journal=new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            journal.ReconcilePreparedDirectorCandidateRuntime(evidence,()=>
            {
                ct.ThrowIfCancellationRequested();scope.Recheck(ct);
                WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent(evidence.ParentPid,evidence.ChildPid);
                PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle(evidence.ParentPid,evidence.ChildPid);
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
