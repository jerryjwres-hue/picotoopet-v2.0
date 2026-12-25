using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Invented history, actual temporary journal/archive/file custody and fake current
// OS observations only. Neither real provider nor renderer is loaded or started.
internal static class PreparedDirectorCleanStopSuccessorSmokeTests
{
    private const string OldMode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security";
    private const string NewMode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-successor";
    private const string Schema="picotoopet.prepared-director-reviewed-host-security-clean-stop-successor/1";
    private const string OldRun="30000000-0000-4000-8000-000000000202";
    private const int OldParent=14001,OldChild=14002;
    private const long OldParentTime=134000000000060000,OldChildTime=134000000000070000;
    private const int Held=unchecked((int)0x80131501),Canceled=unchecked((int)0x8013153b);
    private const string Clsid="30000000-0000-4000-8000-000000000021",Publisher="Invented Synthetic Publisher";
    private const string NtName=@"\Device\HarddiskVolume99\synthetic\security-provider.dll";
    private static readonly byte[] ModuleBytes=[0x4d,0x5a,0x01,0x22,0x33,0x44,0x55,0x66];
    private static readonly string[] HashFields=["manifest_sha256","build_sha256","prior_build_sha256","prior_reviewed_pin_sha256",
        "prior_clean_stop_outer_receipt_sha256","prior_clean_stop_parent_receipt_sha256","prior_clean_stop_diagnostic_sha256",
        "reconciled_outer_receipt_sha256","reconciled_diagnostic_sha256","recovery_receipt_sha256","archived_marker_sha256","archive_intent_sha256"];
    private static readonly string[] DiagnosticOnlyFields=["schema","candidate_only","no_post","enrollment_allowed"];
    private static readonly string[] ModuleIdentityFields=["canonical_path","sha256","provider_clsid","publisher","signer_leaf_der_sha256","threading_model"];
    private static readonly string[] Denials=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] PositiveOuterFlags=["reviewed_pin_and_proof_unchanged","prior_archive_unchanged","snapshot_reuse_requested",
        "verified_child_marker","parent_exited","child_exited","protected_unchanged","official_payload_unchanged","fixed_ports_idle",
        "runtime_uncertainty_marker_absent","no_normal_product_after","authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static MethodInfo? _open,_oldOpen,_classify,_fresh,_observe,_measure,_current,_finalPreStart;
    private static string Pin(string purpose)=>ProductionSubmissionJournal.Hash("invented-clean-stop-successor-"+purpose);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static string Text(JsonObject value,string name)=>value[name]!.GetValue<string>();
    private static JsonObject Copy(JsonObject value)=>value.DeepClone().AsObject();
    private static bool Denial(Exception error)=>error is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or JsonException;
    private static async Task Deny(Func<Task> action,string reason)
    {
        try{await action().ConfigureAwait(false);}
        catch(TargetInvocationException error)when(error.InnerException is not null&&Denial(error.InnerException)){return;}
        catch(Exception error)when(Denial(error)){return;}
        throw new InvalidOperationException("CLEAN_STOP_SUCCESSOR_ACCEPTED_INVALID: "+reason);
    }

    private sealed record FixtureLease(IDisposable Inner,ProductionSubmissionJournal.GpuLease Gpu):IDisposable
    {
        public void Dispose(){Inner.Dispose();Gpu.Dispose();}
    }

    internal static void Run(bool forDiagnosticHistory=false)
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        var lease=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease");
        _open=lease?.GetMethod("OpenSuccessorCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        _oldOpen=lease?.GetMethod("OpenCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        _fresh=lease?.GetMethod("RequireFreshRunRoot",BindingFlags.NonPublic|BindingFlags.Instance);
        _current=lease?.GetMethod("RequireCurrent",BindingFlags.NonPublic|BindingFlags.Instance);
        _finalPreStart=lease?.GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance);
        _observe=lease?.GetMethod("RequireObservedModule",BindingFlags.NonPublic|BindingFlags.Instance);
        _measure=lease?.GetMethod("MeasureObservedModule",BindingFlags.NonPublic|BindingFlags.Instance);
        _classify=desktop.GetType("PicotooPet.Desktop.Program")?.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_open is not null&&_oldOpen is not null&&_fresh is not null&&_observe is not null&&_measure is not null&&_classify is not null&&_current is not null&&_finalPreStart is not null,
            "PREPARED_DIRECTOR_CLEAN_STOP_SUCCESSOR_RED: distinct clean-stop successor lease absent");
        PreparedDirectorRuntimeRecoverySmokeTests.RunReuseRecovery(forCleanStopSuccessor:true,forDiagnosticHistory:forDiagnosticHistory);
    }
    internal static string CreateSyntheticModule(Assembly desktop,string root)
    {
        var directory=Path.Combine(root,"provider");Directory.CreateDirectory(directory);
        var path=Path.Combine(directory,"security-provider.dll");File.WriteAllBytes(path,ModuleBytes);
        var type=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.RuntimeFileScope")!;
        using var scope=(IDisposable)Activator.CreateInstance(type,nonPublic:true)!;
        var pin=type.GetMethod("Pin",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(scope,[path,null,1L,1024L])!;
        var identity=pin.GetType().GetProperty("Identity",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(pin)!;
        return (string)identity.GetType().GetProperty("FinalPath",BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(identity)!;
    }

    internal static async Task CheckAsync(string journalRoot,ProductionSubmissionJournal journal,string module,
        JsonObject recovery,byte[] archive,byte[] intent,byte[] reconciledOuter,byte[] reconciledDiagnostic,string archivePath,string intentPath,bool forDiagnosticHistory=false)
    {
        var root=Path.GetDirectoryName(Path.GetDirectoryName(module)!)!;
        var proofRoot=Path.Combine(root,"proof");Directory.CreateDirectory(proofRoot);
        var snapshot=Path.Combine(root,"snapshot");Directory.CreateDirectory(snapshot);
        var freshParent=Path.Combine(root,"future");Directory.CreateDirectory(freshParent);
        var fresh=Path.Combine(freshParent,"new-run");var oldRoot=Path.Combine(freshParent,"old-run");
        var manifest=Text(recovery,"manifest_sha256");var oldBuild=Text(recovery,"build_sha256");var newBuild=Pin("new-build");
        var recoveryRaw=Raw(recovery);
        var oldContext=new JsonObject{["manifest_sha256"]=manifest,["build_sha256"]=oldBuild,
            ["reconciled_outer_receipt_sha256"]=Hash(reconciledOuter),["recovery_receipt_sha256"]=Hash(recoveryRaw),
            ["archived_marker_sha256"]=Hash(archive),["archive_intent_sha256"]=Hash(intent),["fresh_run_root"]=oldRoot,
            ["observed_module_path"]=module};
        var oldPin=Copy(oldContext);oldPin.Remove("observed_module_path");
        oldPin["schema"]="picotoopet.prepared-director-reviewed-host-security/1";oldPin["candidate_only"]=true;
        foreach(var flag in Denials)oldPin[flag]=false;
        oldPin["module"]=new JsonObject{["canonical_path"]=module,["bytes"]=ModuleBytes.Length,["sha256"]=Hash(ModuleBytes),
            ["provider_clsid"]=Clsid,["publisher"]=Publisher,["signer_leaf_der_sha256"]=Pin("leaf"),["threading_model"]="Both"};
        var parent=new JsonObject{["pid"]=OldParent,["creation_filetime"]=OldParentTime,["mode"]=OldMode,["exe_sha256"]=oldBuild};
        var diagnostic=new JsonObject{["schema"]="picotoopet.prepared-director-runtime-diagnostic/1",["candidate_only"]=true,
            ["stage"]="listener",["clean_stop_verified"]=true,["guard_failed"]=false,["hresult"]=Canceled,
            ["stdout_characters"]=0,["stderr_characters"]=23,["stdout_truncated"]=false,["stderr_truncated"]=false,
            ["no_post"]=true,["enrollment_allowed"]=false,["guard_first_failure"]=null};
        var outer=JsonNode.Parse(reconciledOuter)!.AsObject();
        outer["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_REUSE_WITH_REVIEWED_HOST_SECURITY";
        outer["state"]="HELD";outer["source"]=Text(recovery,"source");outer["github_run_id"]=Text(recovery,"github_run_id");
        outer["build_sha256"]=oldBuild;outer["manifest_sha256"]=manifest;outer["runtime_run_id"]=OldRun;
        outer["own_parent_pid"]=OldParent;outer["own_child_pid"]=OldChild;outer["child_creation_filetime"]=OldChildTime;
        outer["exit_code"]=3;outer["runtime_uncertainty_marker_absent"]=true;outer["reviewed_pin_and_proof_unchanged"]=true;
        outer["reviewed_host_security_pin_sha256"]=Hash(Raw(oldPin));
        outer["prior_recovery_receipt_sha256"]=Hash(recoveryRaw);outer["prior_archive_marker_sha256"]=Hash(archive);
        outer["prior_archive_intent_sha256"]=Hash(intent);
        outer["diagnostic_sha256"]=Hash(Raw(diagnostic));var summary=Copy(diagnostic);
        foreach(var field in DiagnosticOnlyFields)summary.Remove(field);
        outer["diagnostic_summary"]=summary;
        outer["entry_failure_fixed"]=new JsonObject{["stage"]="owned_runtime",["hresult_hex"]="80131501"};
        outer["failure"]=new JsonObject{["stage"]="actual_candidate_receipt",["code"]="R9_CANDIDATE_OBSERVATION_NOT_COMPLETE",["hresult"]=Held};

        JsonObject NewPin(JsonObject old,JsonObject clean,JsonObject cleanParent,JsonObject cleanDiagnostic)=>new(){
            ["schema"]=Schema,["candidate_only"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
            ["manifest_sha256"]=manifest,["build_sha256"]=newBuild,["prior_build_sha256"]=oldBuild,
            ["prior_source"]=Text(recovery,"source"),["prior_github_run_id"]=Text(recovery,"github_run_id"),["prior_runtime_run_id"]=OldRun,
            ["prior_reviewed_pin_sha256"]=Hash(Raw(old)),["prior_clean_stop_outer_receipt_sha256"]=Hash(Raw(clean)),
            ["prior_clean_stop_parent_receipt_sha256"]=Hash(Raw(cleanParent)),["prior_clean_stop_diagnostic_sha256"]=Hash(Raw(cleanDiagnostic)),
            ["reconciled_outer_receipt_sha256"]=Hash(reconciledOuter),["reconciled_diagnostic_sha256"]=Hash(reconciledDiagnostic),
            ["recovery_receipt_sha256"]=Hash(recoveryRaw),["archived_marker_sha256"]=Hash(archive),["archive_intent_sha256"]=Hash(intent),
            ["snapshot_root"]=snapshot,["prior_run_root"]=oldRoot,["fresh_run_root"]=fresh,["module"]=old["module"]!.DeepClone()};
        var valid=NewPin(oldPin,outer,parent,diagnostic);
        var pinPath=Path.Combine(proofRoot,"reviewed-host-security-clean-stop-successor-pin.json");
        var v1Path=Path.Combine(proofRoot,"prior-reviewed-host-security-pin.json");
        var outerPath=Path.Combine(proofRoot,"clean-stop-outer-receipt.json");
        var parentPath=Path.Combine(proofRoot,"clean-stop-parent-receipt.json");
        var diagnosticPath=Path.Combine(proofRoot,"clean-stop-diagnostic.json");
        File.WriteAllBytes(Path.Combine(proofRoot,"recovery-receipt.json"),recoveryRaw);
        File.WriteAllBytes(Path.Combine(proofRoot,"reconciled-outer-receipt.json"),reconciledOuter);
        File.WriteAllBytes(Path.Combine(proofRoot,"reconciled-diagnostic.json"),reconciledDiagnostic);
        var trustCalls=0;var activePid=0;var blockedPortPid=0;var driftAtTrustCall=0;
        var processPairs=new HashSet<(int,int)>();var portPairs=new HashSet<(int,int)>();
        var trust=new JsonObject{["verify_status"]=0,["close_status"]=0,["revocation_checks"]=1,["provider_flags"]=0x1080,
            ["ui_choice"]=2,["selected_leaf_der_sha256"]=Pin("leaf"),["publisher"]=Publisher,["selected_leaf_from_wvt"]=true};
        var registry=new JsonObject{["registry_view"]=64,["provider_clsid"]=Clsid,["machine_provider_present"]=true,
            ["machine_inproc_path"]=module,["effective_inproc_path"]=module,["threading_model"]="Both",
            ["hkcu_clsid_override_present"]=false,["registration_indirection_absent"]=true};
        Func<string,SafeFileHandle,JsonObject> verify=(path,handle)=>{
            SmokeAssert.Equal(module,path,"successor revalidates exact historical module");
            SmokeAssert.True(!handle.IsClosed&&!handle.IsInvalid,"retained ordinary module handle");
            trustCalls++;if(trustCalls==driftAtTrustCall)activePid=OldChild;return Copy(trust);};
        Func<string,JsonObject> readRegistry=clsid=>{
            SmokeAssert.Equal(Clsid,clsid,"same exact reviewed registration");return Copy(registry);};
        Func<SafeFileHandle,string> heldName=handle=>{
            SmokeAssert.True(!handle.IsClosed&&!handle.IsInvalid,"retained module name handle");return NtName;};
        Action<int,int> processes=(p,c)=>{
            processPairs.Add((p,c));if(p==activePid||c==activePid)throw new InvalidDataException("invented active prior identity");};
        Action<int,int> ports=(p,c)=>{
            portPairs.Add((p,c));if(p==blockedPortPid||c==blockedPortPid)throw new InvalidDataException("invented active fixed port");};

        async Task<FixtureLease> Open(JsonObject pin,JsonObject? old=null,JsonObject? clean=null,JsonObject? cleanParent=null,JsonObject? cleanDiag=null,
            string? currentBuild=null,string? currentManifest=null,string? currentFresh=null,string? currentSnapshot=null,string? actualSha=null,
            byte[]? rawPin=null,byte[]? rawOuter=null,string? actualPinPath=null)
        {
            var path=actualPinPath??pinPath;var pinBytes=rawPin??Raw(pin);
            File.WriteAllBytes(path,pinBytes);File.WriteAllBytes(v1Path,Raw(old??oldPin));
            File.WriteAllBytes(outerPath,rawOuter??Raw(clean??outer));File.WriteAllBytes(parentPath,Raw(cleanParent??parent));
            File.WriteAllBytes(diagnosticPath,Raw(cleanDiag??diagnostic));
            var gpu=journal.AcquireGpu();
            try
            {
                var task=(Task)_open!.Invoke(null,[path,actualSha??Hash(pinBytes),currentManifest??manifest,currentBuild??newBuild,
                    currentSnapshot??snapshot,currentFresh??fresh,journalRoot,journal,gpu,verify,readRegistry,heldName,processes,ports,CancellationToken.None])!;
                await task.ConfigureAwait(false);
                return new((IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!,gpu);
            }
            catch{gpu.Dispose();throw;}
        }
        async Task BadPin(JsonObject bad,string reason)=>await Deny(async()=>{using var rejected=await Open(bad).ConfigureAwait(false);},reason).ConfigureAwait(false);
        async Task BadOuter(string field,JsonNode? changed)
        {
            var o=Copy(outer);o[field]=changed;var p=NewPin(oldPin,o,parent,diagnostic);
            await Deny(async()=>{using var rejected=await Open(p,clean:o).ConfigureAwait(false);},"clean outer "+field).ConfigureAwait(false);
        }
        async Task BadDiagnostic(string field,JsonNode? changed)
        {
            var d=Copy(diagnostic);d[field]=changed;var o=Copy(outer);o["diagnostic_sha256"]=Hash(Raw(d));
            if(o["diagnostic_summary"]!.AsObject().ContainsKey(field))o["diagnostic_summary"]![field]=changed?.DeepClone();
            await Deny(async()=>{using var rejected=await Open(NewPin(oldPin,o,parent,d),clean:o,cleanDiag:d).ConfigureAwait(false);},"clean diagnostic "+field).ConfigureAwait(false);
        }

        // Old v1 entry remains same-build only, even with a not-yet-created historical root.
        File.WriteAllBytes(v1Path,Raw(oldPin));var wrongContext=Copy(oldContext);wrongContext["build_sha256"]=newBuild;
        await Deny(async()=>{
            var task=(Task)_oldOpen!.Invoke(null,[v1Path,Hash(Raw(oldPin)),wrongContext,verify,readRegistry,heldName,CancellationToken.None])!;
            await task.ConfigureAwait(false);using var rejected=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
        },"v1 rejects cross-build").ConfigureAwait(false);
        SmokeAssert.Equal(0,trustCalls,"v1 build mismatch rejected before trust");
        Directory.CreateDirectory(oldRoot);
        var oldSentinel=Path.Combine(oldRoot,"retained.txt");File.WriteAllText(oldSentinel,"original history");
        string Classify(string[] args)=>_classify!.Invoke(null,[args])!.ToString()!;
        var manifestPath=Path.Combine(root,"manifest.json");
        string[] command=[NewMode,manifestPath,manifest,snapshot,fresh,pinPath,Hash(Raw(valid))];
        SmokeAssert.Equal("PreparedRuntimeCandidateCleanStopSuccessor",Classify(command),"distinct exact successor route");
        SmokeAssert.Equal("PreparedRuntimeCandidateReuseWithReviewedHostSecurity",Classify([OldMode,..command[1..]]),"old exact route retained");
        SmokeAssert.Equal("Invalid",Classify(command[..^1]),"no implicit successor pin SHA");
        SmokeAssert.Equal("Invalid",Classify([..command,"--production"]),"no mixed successor mode");
        SmokeAssert.Equal("Invalid",Classify([NewMode.ToUpperInvariant(),..command[1..]]),"canonical exact successor flag");
        SmokeAssert.Equal("Invalid",Classify([..command[..4],snapshot,..command[5..]]),"no run root aliases snapshot");

        var malformed=Copy(valid);malformed["candidate_only"]=false;await BadPin(malformed,"candidate-only scope").ConfigureAwait(false);
        malformed=Copy(valid);malformed["schema"]="picotoopet.prepared-director-reviewed-host-security/1";await BadPin(malformed,"not v1 schema").ConfigureAwait(false);
        malformed=Copy(valid);malformed["extra"]=true;await BadPin(malformed,"closed successor pin").ConfigureAwait(false);
        malformed=Copy(valid);malformed.Remove("prior_clean_stop_parent_receipt_sha256");await BadPin(malformed,"missing historical binding").ConfigureAwait(false);
        await Deny(async()=>{using var rejected=await Open(valid,actualSha:Pin("wrong-pin")).ConfigureAwait(false);},"externally expected raw successor pin SHA").ConfigureAwait(false);
        static byte[] Duplicate(JsonObject value,string field,string rawValue)
        {
            var text=System.Text.Encoding.UTF8.GetString(Raw(value));
            var token="\u0022"+field+"\u0022:"+rawValue;
            var copy=text.Replace(token,token+","+token,StringComparison.Ordinal);
            SmokeAssert.True(copy!=text,"actual duplicate fixture");
            return System.Text.Encoding.UTF8.GetBytes(copy);
        }
        var duplicatePin=Duplicate(valid,"candidate_only","true");
        await Deny(async()=>{using var rejected=await Open(valid,rawPin:duplicatePin).ConfigureAwait(false);},"raw duplicate successor pin").ConfigureAwait(false);
        var duplicateOuter=Duplicate(outer,"state","\u0022HELD\u0022");var duplicateOuterPin=Copy(valid);
        duplicateOuterPin["prior_clean_stop_outer_receipt_sha256"]=Hash(duplicateOuter);
        await Deny(async()=>{using var rejected=await Open(duplicateOuterPin,rawOuter:duplicateOuter).ConfigureAwait(false);},"raw duplicate clean-stop outer").ConfigureAwait(false);
        var archiveMutation=archive.ToArray();archiveMutation[0]^=1;
        File.WriteAllBytes(archivePath,archiveMutation);
        try{await BadPin(valid,"actual original archive tamper").ConfigureAwait(false);}
        finally{File.WriteAllBytes(archivePath,archive);}
        var intentMutation=intent.ToArray();intentMutation[0]^=1;
        File.WriteAllBytes(intentPath,intentMutation);
        try{await BadPin(valid,"actual original durable intent tamper").ConfigureAwait(false);}
        finally{File.WriteAllBytes(intentPath,intent);}
        var reconciledPath=Path.Combine(proofRoot,"reconciled-diagnostic.json");
        File.WriteAllBytes(reconciledPath,"invented tamper"u8.ToArray());
        try{await BadPin(valid,"original reconciled diagnostic tamper").ConfigureAwait(false);}
        finally{File.WriteAllBytes(reconciledPath,reconciledDiagnostic);}
        var recoveryPath=Path.Combine(proofRoot,"recovery-receipt.json");
        File.WriteAllBytes(recoveryPath,"invented tamper"u8.ToArray());
        try{await BadPin(valid,"original recovery receipt tamper").ConfigureAwait(false);}
        finally{File.WriteAllBytes(recoveryPath,recoveryRaw);}

        foreach(var field in HashFields){var p=Copy(valid);p[field]=Pin("wrong-"+field);await BadPin(p,"binding "+field).ConfigureAwait(false);}
        foreach(var field in Denials){var p=Copy(valid);p[field]=true;await BadPin(p,"authority "+field).ConfigureAwait(false);}
        foreach(var field in PositiveOuterFlags)await BadOuter(field,false).ConfigureAwait(false);
        foreach(var field in Denials)await BadOuter(field,true).ConfigureAwait(false);
        await BadOuter("exit_code",null).ConfigureAwait(false);await BadOuter("exit_code",0).ConfigureAwait(false);
        await BadOuter("forced_stop",true).ConfigureAwait(false);await BadOuter("listener_samples",1).ConfigureAwait(false);
        await BadOuter("parent_endpoint_samples",1).ConfigureAwait(false);await BadOuter("remaining_child_count",1).ConfigureAwait(false);
        await BadOuter("unexpected_processes",new JsonArray(new JsonObject{["pid"]=700})).ConfigureAwait(false);
        await BadOuter("observation_sha256",Pin("observation")).ConfigureAwait(false);
        await BadOuter("python_module_observation_sha256",Pin("python-observation")).ConfigureAwait(false);
        await BadOuter("state","OBSERVED_PENDING_INDEPENDENT_REVIEW").ConfigureAwait(false);
        await BadOuter("source",new string('d',40)).ConfigureAwait(false);await BadOuter("github_run_id","3333").ConfigureAwait(false);
        await BadOuter("reviewed_host_security_pin_sha256",Pin("another-pin")).ConfigureAwait(false);
        await BadOuter("runtime_run_id",Text(recovery,"prior_run_id")).ConfigureAwait(false);
        await BadOuter("marker_phase_last","Prepared").ConfigureAwait(false);
        await BadOuter("entry_failure_fixed",null).ConfigureAwait(false);await BadOuter("failure",null).ConfigureAwait(false);
        await BadDiagnostic("clean_stop_verified",false).ConfigureAwait(false);await BadDiagnostic("guard_failed",true).ConfigureAwait(false);
        await BadDiagnostic("guard_first_failure",new JsonObject{["stage"]="module_scope"}).ConfigureAwait(false);
        await BadDiagnostic("stdout_truncated",true).ConfigureAwait(false);await BadDiagnostic("stderr_truncated",true).ConfigureAwait(false);
        await BadDiagnostic("stage","owned_runtime").ConfigureAwait(false);await BadDiagnostic("hresult",Held).ConfigureAwait(false);
        var inconsistent=Copy(outer);inconsistent["diagnostic_summary"]!["stderr_characters"]=99;
        await Deny(async()=>{using var rejected=await Open(NewPin(oldPin,inconsistent,parent,diagnostic),clean:inconsistent).ConfigureAwait(false);},"diagnostic summary contradiction").ConfigureAwait(false);
        var badParent=Copy(parent);badParent["exe_sha256"]=newBuild;
        await Deny(async()=>{using var rejected=await Open(NewPin(oldPin,outer,badParent,diagnostic),cleanParent:badParent).ConfigureAwait(false);},"parent exact prior EXE").ConfigureAwait(false);
        badParent=Copy(parent);badParent["creation_filetime"]=OldChildTime+1;
        await Deny(async()=>{using var rejected=await Open(NewPin(oldPin,outer,badParent,diagnostic),cleanParent:badParent).ConfigureAwait(false);},"parent after child").ConfigureAwait(false);
        var pOld=Copy(oldPin);pOld["build_sha256"]=newBuild;var oOld=Copy(outer);oOld["reviewed_host_security_pin_sha256"]=Hash(Raw(pOld));
        await Deny(async()=>{using var rejected=await Open(NewPin(pOld,oOld,parent,diagnostic),old:pOld,clean:oOld).ConfigureAwait(false);},"rehashed old v1 pin cannot select new build").ConfigureAwait(false);

        var changedPin=Copy(valid);changedPin["build_sha256"]=oldBuild;
        await Deny(async()=>{using var rejected=await Open(changedPin,currentBuild:oldBuild).ConfigureAwait(false);},"successor requires distinct actual EXE").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["manifest_sha256"]=Pin("changed-manifest");
        await Deny(async()=>{using var rejected=await Open(changedPin,currentManifest:Pin("changed-manifest")).ConfigureAwait(false);},"successor cannot change reviewed runtime manifest").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["prior_source"]=new string('d',40);await BadPin(changedPin,"prior source").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["prior_github_run_id"]="3333";await BadPin(changedPin,"prior run").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["prior_runtime_run_id"]=Text(recovery,"prior_run_id");await BadPin(changedPin,"prior runtime ID").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["prior_run_root"]=fresh;await BadPin(changedPin,"historical root unchanged").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["snapshot_root"]=oldRoot;await BadPin(changedPin,"snapshot exact").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["fresh_run_root"]=oldRoot;
        await Deny(async()=>{using var rejected=await Open(changedPin,currentFresh:oldRoot).ConfigureAwait(false);},"no old root reuse").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["fresh_run_root"]=Path.Combine(oldRoot,"new");
        await Deny(async()=>{using var rejected=await Open(changedPin,currentFresh:Text(changedPin,"fresh_run_root")).ConfigureAwait(false);},"no old-root descendant").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["fresh_run_root"]=Path.Combine(snapshot,"new");
        await Deny(async()=>{using var rejected=await Open(changedPin,currentFresh:Text(changedPin,"fresh_run_root")).ConfigureAwait(false);},"no snapshot descendant").ConfigureAwait(false);
        foreach(var field in ModuleIdentityFields)
        {var p=Copy(valid);p["module"]![field]="changed";await BadPin(p,"exact old module "+field).ConfigureAwait(false);}
        changedPin=Copy(valid);changedPin["module"]!["bytes"]=ModuleBytes.Length+1;await BadPin(changedPin,"exact old module length").ConfigureAwait(false);
        changedPin=Copy(valid);changedPin["module"]!["second_module"]=true;await BadPin(changedPin,"no additional reviewed module").ConfigureAwait(false);

        File.WriteAllBytes(module,"invented changed provider"u8.ToArray());
        try{await BadPin(valid,"actual current module byte identity changed").ConfigureAwait(false);}
        finally{File.WriteAllBytes(module,ModuleBytes);}
        var alternateDirectory=Path.Combine(root,"alternate-provider");Directory.CreateDirectory(alternateDirectory);
        var alternate=Path.Combine(alternateDirectory,Path.GetFileName(module));File.WriteAllBytes(alternate,ModuleBytes);
        var alternateOld=Copy(oldPin);alternateOld["module"]!["canonical_path"]=alternate;
        var alternateOuter=Copy(outer);alternateOuter["reviewed_host_security_pin_sha256"]=Hash(Raw(alternateOld));
        var priorTrustCalls=trustCalls;
        await Deny(async()=>{
            using var rejected=await Open(NewPin(alternateOld,alternateOuter,parent,diagnostic),old:alternateOld,clean:alternateOuter).ConfigureAwait(false);
        },"self-consistent rehashed old+new module still contradicts exact archived observed path").ConfigureAwait(false);
        SmokeAssert.Equal(priorTrustCalls,trustCalls,"alternate historical observed path refused before current trust");
        var enclosingJournal=Copy(valid);enclosingJournal["fresh_run_root"]=Path.Combine(journalRoot,"new-run");
        await Deny(async()=>{using var rejected=await Open(enclosingJournal,currentFresh:Text(enclosingJournal,"fresh_run_root")).ConfigureAwait(false);},
            "fresh run cannot occupy journal namespace").ConfigureAwait(false);
        var journalProof=Path.Combine(journalRoot,"proof");Directory.CreateDirectory(journalProof);
        foreach(var leaf in Directory.EnumerateFiles(proofRoot))
            File.Copy(leaf,Path.Combine(journalProof,Path.GetFileName(leaf)));
        // All exact evidence copied into a forbidden namespace still cannot grant scope.
        File.WriteAllBytes(Path.Combine(journalProof,"prior-reviewed-host-security-pin.json"),Raw(oldPin));
        File.WriteAllBytes(Path.Combine(journalProof,"clean-stop-outer-receipt.json"),Raw(outer));
        File.WriteAllBytes(Path.Combine(journalProof,"clean-stop-parent-receipt.json"),Raw(parent));
        File.WriteAllBytes(Path.Combine(journalProof,"clean-stop-diagnostic.json"),Raw(diagnostic));
        await Deny(async()=>{using var rejected=await Open(valid,actualPinPath:Path.Combine(journalProof,Path.GetFileName(pinPath))).ConfigureAwait(false);},
            "proof namespace cannot be within journal even with exact held bytes").ConfigureAwait(false);
        var journalHistorical=Path.Combine(journalRoot,"old-run");Directory.CreateDirectory(journalHistorical);
        var oldInJournal=Copy(oldPin);oldInJournal["fresh_run_root"]=journalHistorical;
        var outerInJournal=Copy(outer);outerInJournal["reviewed_host_security_pin_sha256"]=Hash(Raw(oldInJournal));
        var pinInJournal=NewPin(oldInJournal,outerInJournal,parent,diagnostic);pinInJournal["prior_run_root"]=journalHistorical;
        await Deny(async()=>{using var rejected=await Open(pinInJournal,old:oldInJournal,clean:outerInJournal).ConfigureAwait(false);},
            "historical run cannot alias shared journal").ConfigureAwait(false);
        activePid=OldParent;
        await Deny(async()=>{using var rejected=await Open(valid).ConfigureAwait(false);},"prior clean-stop process still present").ConfigureAwait(false);activePid=0;
        blockedPortPid=OldChild;
        await Deny(async()=>{using var rejected=await Open(valid).ConfigureAwait(false);},"prior clean-stop active fixed port").ConfigureAwait(false);blockedPortPid=0;
        trust["verify_status"]=1;
        await BadPin(valid,"current trust cannot drift").ConfigureAwait(false);trust["verify_status"]=0;
        registry["hkcu_clsid_override_present"]=true;
        await BadPin(valid,"current registration cannot drift").ConfigureAwait(false);registry["hkcu_clsid_override_present"]=false;
        var markerPath=Path.Combine(journalRoot,"prepared-director-runtime-in-progress.json");
        File.WriteAllText(markerPath,"invented unknown candidate marker");
        try{await BadPin(valid,"actual live temporary marker blocks lock").ConfigureAwait(false);SmokeAssert.Equal("invented unknown candidate marker",File.ReadAllText(markerPath),"no marker reset");}
        finally{File.Delete(markerPath);}
        var fluxPath=Path.Combine(journalRoot,"flux-draft-in-progress.json");File.WriteAllText(fluxPath,"invented flux marker");
        try{await BadPin(valid,"actual other temporary flux marker blocks lock").ConfigureAwait(false);}
        finally{File.Delete(fluxPath);}
        journal.Save(new ProductionSubmission("synthetic-successor-job","synthetic-successor-task",Pin("pending-plan"),Pin("pending-graph"),"Submitting",null));
        await BadPin(valid,"actual unresolved temporary submission blocks successor").ConfigureAwait(false);
        // Use the existing journal's public save transition; this is an invented temp-only record.
        journal.Save(new ProductionSubmission("synthetic-successor-job","synthetic-successor-task",Pin("pending-plan"),Pin("pending-graph"),"Settled",null));
        using(var lease=await Open(valid).ConfigureAwait(false))
        {
            Directory.CreateDirectory(fresh);activePid=OldChild;
            try
            {
                await Deny(()=>{_fresh!.Invoke(lease.Inner,[CancellationToken.None]);return Task.CompletedTask;},
                    "late prior identity is checked before successor starts").ConfigureAwait(false);
            }
            finally{activePid=0;}
        }
        Directory.Delete(fresh);
        Directory.CreateDirectory(fresh);
        try{await BadPin(valid,"fresh root must be absent").ConfigureAwait(false);}
        finally{Directory.Delete(fresh);}

        // Drift is introduced by the FINAL successful held-file trust check,
        // after the earlier absence observation. Do not issue a start on old facts.
        using(var lease=await Open(valid).ConfigureAwait(false))
        {
            Directory.CreateDirectory(fresh);driftAtTrustCall=trustCalls+2;
            try
            {
                await Deny(()=>{_fresh!.Invoke(lease.Inner,[CancellationToken.None]);return Task.CompletedTask;},
                    "final trust in fresh-root check observes newly active prior identity").ConfigureAwait(false);
                SmokeAssert.Equal(OldChild,activePid,"late fake trust actually changed identity");
            }
            finally{activePid=0;driftAtTrustCall=0;}
        }
        Directory.Delete(fresh);
        using(var lease=await Open(valid).ConfigureAwait(false))
        {
            Directory.CreateDirectory(fresh);_fresh!.Invoke(lease.Inner,[CancellationToken.None]);
            driftAtTrustCall=trustCalls+1;
            try
            {
                _current!.Invoke(lease.Inner,[CancellationToken.None]);
                SmokeAssert.Equal(OldChild,activePid,"final before-start trust actually changed identity");
                await Deny(()=>{_finalPreStart!.Invoke(lease.Inner,[CancellationToken.None]);return Task.CompletedTask;},
                    "fresh current prior absence immediately after last trust before own start").ConfigureAwait(false);
            }
            finally{activePid=0;driftAtTrustCall=0;}
        }
        Directory.Delete(fresh);

        using(var lease=await Open(valid).ConfigureAwait(false))
        {
            Directory.CreateDirectory(fresh);_fresh!.Invoke(lease.Inner,[CancellationToken.None]);
            File.WriteAllText(fluxPath,"late invented flux uncertainty");
            try
            {
                _current!.Invoke(lease.Inner,[CancellationToken.None]);
                await Deny(()=>{_finalPreStart!.Invoke(lease.Inner,[CancellationToken.None]);return Task.CompletedTask;},
                    "late actual flux marker after acquired shared lease blocks start").ConfigureAwait(false);
                SmokeAssert.Equal("late invented flux uncertainty",File.ReadAllText(fluxPath),"no late flux marker cleanup or rewrite");
            }
            finally{File.Delete(fluxPath);}
        }
        Directory.Delete(fresh);

        processPairs.Clear();portPairs.Clear();var beforeCalls=trustCalls;
        using(var lease=await Open(valid).ConfigureAwait(false))
        {
            SmokeAssert.True(trustCalls>beforeCalls,"actual new lease repeats current trust");
            SmokeAssert.True(processPairs.Contains((OldParent,OldChild))&&portPairs.Contains((OldParent,OldChild)),"actual new process/port checks include both clean-stop identities");
            SmokeAssert.True(processPairs.Count>=3&&portPairs.Count>=3,"historical archive and newer clean-stop identities all checked");
            SmokeAssert.True(!Directory.Exists(fresh),"proof open does not create fresh run or start runtime");
            SmokeAssert.True(_measure!.Invoke(lease.Inner,[CancellationToken.None]) is null,"no fabricated provider observation");
            await Deny(()=>{File.WriteAllText(outerPath,"tampered");return Task.CompletedTask;},"actual held historical outer blocks mutation").ConfigureAwait(false);
            await Deny(()=>{File.Move(archivePath,archivePath+"x");return Task.CompletedTask;},"actual held archive blocks rename").ConfigureAwait(false);
            Directory.CreateDirectory(fresh);
            _fresh!.Invoke(lease.Inner,[CancellationToken.None]);
            var map=new JsonObject{["allocation_base"]=0x100000UL,["memory_type"]=0x01000000U,["mapped_nt_path"]=NtName,
                ["query_complete"]=true,["mapped_name_complete"]=true};
            _observe!.Invoke(lease.Inner,[module,0x100000UL,map,CancellationToken.None]);
            var observed=(JsonObject)_measure!.Invoke(lease.Inner,[CancellationToken.None])!;
            SmokeAssert.Equal(Hash(ModuleBytes),Text(observed,"sha256"),"actual stored mapped identity only");
            await Deny(()=>{_observe!.Invoke(lease.Inner,[module+"x",0x100000UL,map,CancellationToken.None]);return Task.CompletedTask;},"unknown additional module remains denied").ConfigureAwait(false);
        }
        if(forDiagnosticHistory)
            await PreparedDirectorDiagnosticHistorySmokeTests.CheckAsync(root,journalRoot,journal,proofRoot,snapshot,fresh,valid,
                oldPin,outer,parent,diagnostic,verify,readRegistry,heldName,processes,ports,archivePath,intentPath).ConfigureAwait(false);
        Directory.Delete(fresh);
        SmokeAssert.True(File.ReadAllBytes(archivePath).AsSpan().SequenceEqual(archive)&&File.ReadAllBytes(intentPath).AsSpan().SequenceEqual(intent),
            "original archive and intent bytes unchanged");
        SmokeAssert.Equal("original history",File.ReadAllText(oldSentinel),"historical run untouched");
        SmokeAssert.True(!File.Exists(markerPath),"no new marker from proof or current validation");
    }
}
