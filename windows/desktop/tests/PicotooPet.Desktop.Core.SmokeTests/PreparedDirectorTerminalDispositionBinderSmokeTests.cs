using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.OwnerReview;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Hosted-independent data-only TEMP fixture. No processes, endpoints,
// model reads, real journal or owner authority. External/current adapters
// are strict synthetic callbacks, not a mock approval accepted by shipping.
internal static class PreparedDirectorTerminalDispositionBinderSmokeTests
{
    private const string Decision="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY";
    private const string TerminalRun="40000000-0000-4000-8000-000000000001";
    private const int Parent=22001,Child=22002,Unexpected1=22003,Unexpected2=22004;
    private const long Creation=134000000009000000;
    private const string NewSource="8888888888888888888888888888888888888888",NewRun="1234599",NewNumber="999";
    private const string NewRef="validation/synthetic-terminal-disposition";
    private static readonly string[] Authority=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static MethodInfo? _bind,_early;
    private static string H(string s)=>ProductionSubmissionJournal.Hash("synthetic-terminal-binder-"+s);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Raw(JsonNode node)=>CanonicalJson.Serialize(node);
    private static string Digest(string path)=>Hash(File.ReadAllBytes(path));
    private static JsonObject Read(string path)=>JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    private static string Text(JsonObject v,string key)=>v[key]!.GetValue<string>();
    private static void Save(string path,JsonNode value)=>File.WriteAllBytes(path,Raw(value));
    private static void Flags(JsonObject value,string[] keys,bool state){foreach(var key in keys)value[key]=state;}
    private static void CopyFields(JsonObject destination,JsonObject source,string[] keys){foreach(var key in keys)destination[key]=source[key]?.DeepClone();}
    private static bool Denial(Exception e)=>e is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException;
    private static async Task Deny(Func<Task> action,string why)
    {
        try{await action().ConfigureAwait(false);}
        catch(TargetInvocationException e)when(e.InnerException is not null&&Denial(e.InnerException)){return;}
        catch(Exception e)when(Denial(e)){return;}
        throw new InvalidOperationException("TERMINAL_BINDER_ACCEPTED_INVALID: "+why);
    }
    internal static Task RunAsync()=>RunCoreAsync(null,null);

    // New exact hosted-only fixture hook. The real runner-owned GUI apphost
    // is copied into the synthetic package as inert measured data. This is
    // not an actual official package, owner gesture, or production release.
    internal static Task RunHostedAsync(byte[] actualGuiImage,
        Func<TerminalSupervisorScope,Func<Action<string,string,string,string>,Task>,Task> heldSession)
    {
        SmokeAssert.True(PreparedDirectorOwnedRuntimeSmokeTests.IsHostedGuiFixture()&&
            Environment.GetEnvironmentVariable("GITHUB_REF")=="refs/heads/validation/windows-core-terminal-proof-eval-20261226-r2"&&
            actualGuiImage.Length is >0 and <=64*1024*1024&&heldSession is not null,
            "terminal proof hosted synthetic scope only");
        return RunCoreAsync(actualGuiImage,heldSession);
    }

    private static async Task RunCoreAsync(byte[]? actualGuiImage,
        Func<TerminalSupervisorScope,Func<Action<string,string,string,string>,Task>,Task>? heldSession)
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        var binder=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorTerminalDispositionBinder");
        _bind=binder?.GetMethod("ReconcileCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        var command=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand")!;
        _early=command.GetMethod("RequireInstalledCandidateAdmissionAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_bind is not null&&_early is not null,
            "PREPARED_DIRECTOR_TERMINAL_DISPOSITION_BINDER_RED: held terminal binder and early gate absent");
        try{PreparedDirectorInstalledAbortContinuationSmokeTests.RunTerminalFixture((root,journalRoot,journal,profile,pin,oldUse,freshRoot)=>
            CheckAsync(root,journalRoot,journal,profile,pin,oldUse,freshRoot,actualGuiImage,heldSession));}
        finally{_bind=null;_early=null;}
        await Task.CompletedTask.ConfigureAwait(false);
    }
    internal static async Task CheckAsync(string root,string journalRoot,ProductionSubmissionJournal journal,string profilePath,string continuationPinPath,
        string oldUsePath,string freshRoot,byte[]? actualGuiImage=null,
        Func<TerminalSupervisorScope,Func<Action<string,string,string,string>,Task>,Task>? heldSession=null)
    {
        var continuation=Read(continuationPinPath);var oldUse=Read(oldUsePath);var oldUseSha=Digest(oldUsePath);
        // The nested historical fixture may already have a genuine settled
        // receipt; preserve it and fill only the remaining exact TEMP set.
        var existingSettled=Directory.GetFiles(journalRoot,"*.submission.json").Length;
        SmokeAssert.True(existingSettled<=28&&journal.Pending(pruneSettled:false).Count==0,"existing synthetic settled baseline retained");
        for(var i=existingSettled;i<28;i++)
        {
            var row=new ProductionSubmission("synthetic-terminal-binder-settled-"+i,"synthetic-task",H("settled-plan-"+i),H("settled-graph-"+i),"Settled",null);
            File.WriteAllBytes(Path.Combine(journalRoot,ProductionSubmissionJournal.Hash(row.JobId+"\n"+row.TaskId)+".submission.json"),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row));
        }
        var settledPaths=Directory.GetFiles(journalRoot,"*.submission.json").OrderBy(static path=>path,StringComparer.Ordinal).ToArray();
        SmokeAssert.Equal(28,settledPaths.Length,"synthetic exact settled baseline");
        var settledBaseline=new JsonArray();foreach(var path in settledPaths)settledBaseline.Add(new JsonObject{["filename"]=Path.GetFileName(path),["sha256"]=Digest(path)});
        var settledBaselineSha=Hash(Raw(settledBaseline));
        var profileSha=Digest(profilePath);var profile=Read(profilePath);var originalPath=Text(profile,"runtime_manifest_path");var originalSha=Digest(originalPath);
        var previousOuter=Read(Text(continuation,"aborted_outer_receipt_path"));var oldPre=Read(Path.Combine(Path.GetDirectoryName(Text(continuation,"aborted_outer_receipt_path"))!,"precheck.json"));
        var predecessor=Text(oldUse,"predecessor_run_id");var historicalBuild=Text(continuation,"build_sha256");var continuationSha=Digest(continuationPinPath);
        var historyRoot=Path.GetDirectoryName(freshRoot)!;
        using(var gpu=journal.AcquireGpu())
        {
            _=journal.ReserveInstalledAbortContinuation(gpu,predecessor,oldUseSha,Text(continuation,"aborted_outer_receipt_sha256"),
                continuationSha,profileSha,historicalBuild,freshRoot);
            using var marker=journal.BeginPreparedDirectorRuntime(gpu,TerminalRun,profileSha,null);
            marker.MarkStartIssued();marker.RecordOwnedProcess(Child,Creation+1);
        }
        var markerPath=Path.Combine(journalRoot,"prepared-director-runtime-in-progress.json");var markerSha=Digest(markerPath);
        var usePath=journal.InstalledAbortContinuationIntentPath(predecessor);var useSha=Digest(usePath);
        var archive=Path.Combine(journalRoot,"prepared-director-runtime-terminal-disposition-"+TerminalRun+".marker.json");
        var intent=Path.Combine(journalRoot,"prepared-director-runtime-terminal-disposition-"+TerminalRun+".receipt.json");
        Directory.CreateDirectory(freshRoot);Directory.CreateDirectory(Path.Combine(historyRoot,"outer-exe-cache"));Directory.CreateDirectory(Path.Combine(historyRoot,"outer-exe-temp"));
        foreach(var name in new[]{"appdata","base","cache","ComfyUI","cwd","home","input","localappdata","output","previews","standalone-env","temp","user","web"})
            Directory.CreateDirectory(Path.Combine(freshRoot,name));
        File.WriteAllText(Path.Combine(freshRoot,"models-exact.yaml"),"synthetic no load");
        var manifest=Read(originalPath);var entries=manifest["files"]!.AsArray().Select(static value=>value!.AsObject()).Where(value=>Text(value,"root") is "python" or "comfy" or "site_packages").ToArray();
        var mirror=new JsonObject{["schema"]="picotoopet.prepared-runtime-installed-mirror/1",["manifest_sha256"]=profileSha,
            ["files_count"]=entries.Length,["bytes"]=entries.Sum(static value=>value["bytes"]!.GetValue<long>())};
        var mirrorPath=Path.Combine(freshRoot,"prepared-runtime-snapshot.json");Save(mirrorPath,mirror);
        var outer=previousOuter.DeepClone().AsObject();
        foreach(var key in new[]{"predecessor_use_state","predecessor_use_sha256","predecessor_use_verified"})outer.Remove(key);
        outer["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_GUI_INSTALLED_ABORT_CONTINUATION";outer["reviewed_host_security_pin_sha256"]=continuationSha;
        outer["original_consumed_use_sha256"]=oldUseSha;outer["original_aborted_outer_sha256"]=Text(continuation,"aborted_outer_receipt_sha256");
        outer["partial_observation_sha256"]=Text(continuation,"partial_observation_sha256");outer["post_observation_sha256"]=Text(continuation,"post_observation_sha256");
        outer["continuation_use_state"]="VERIFIED_CONSUMED_NO_AUTHORITY";outer["continuation_use_sha256"]=useSha;outer["continuation_use_verified"]=true;
        outer["historical_census_verified"]=true;outer["product_historical_blocker_state"]="ABSENT";outer["product_historical_blocker"]=null;
        outer["historical_blockers"]=new JsonArray(new JsonObject{["classification"]="HISTORICAL_PARENT_ROW",["expected_pid"]=Child,
            ["expected_creation_filetime"]=Creation+1,["observed_pid"]=Unexpected1,["observed_parent_pid"]=Child,["observed_creation_filetime"]=null,
            ["observed_toolhelp_basename"]="pythonw.exe",["image_basename"]=null,["image_path_sha256"]=null,["query_hresult"]=null});
        JsonObject Unexpected(int pid,string name,long time,string? image)=>new(){["pid"]=pid,["parent"]=Child,["name"]=name,
            ["observed_cim_creation_filetime"]=time,["observed_cim_image_path_sha256"]=image,["classification"]="UNEXPECTED_OWN_TREE_ROW"};
        outer["remaining_census_verified"]=false;outer["remaining_child_count"]=null;outer["source"]=Text(continuation,"source");
        outer["github_run_id"]=Text(continuation,"github_run_id");outer["build_sha256"]=historicalBuild;outer["own_parent_pid"]=Parent;
        outer["own_child_pid"]=Child;outer["child_creation_filetime"]=Creation+1;outer["runtime_run_id"]=TerminalRun;outer["marker_phase_last"]="OwnedWaiting";
        outer["child_samples"]=2;outer["verified_child_marker"]=true;outer["protected_unchanged"]=true;outer["runtime_uncertainty_marker_absent"]=false;
        outer["no_normal_product_after"]=false;outer["unexpected_processes"]=new JsonArray(Unexpected(Unexpected1,"pythonw.exe",Creation+2,null),
            Unexpected(Unexpected2,"WerFault.exe",Creation+3,H("reported-image")));
        outer["failure"]=new JsonObject{["stage"]="watchdog",["code"]="R9_UNEXPECTED_GRANDCHILD",["hresult"]=unchecked((int)0x80131501)};
        var outerPath=Path.Combine(historyRoot,"outer-acceptance-private.json");Save(outerPath,outer);
        var parentPath=Path.Combine(historyRoot,"own-parent.json");Save(parentPath,new JsonObject{["pid"]=Parent,["creation_filetime"]=Creation,
            ["mode"]="--p0-prepared-runtime-installed-profile-abort-continuation",["exe_sha256"]=historicalBuild});
        var pre=oldPre.DeepClone().AsObject();pre.Remove("predecessor_use_absent_before_start");pre["scope"]="R9_OFFICIAL_EXACT_GUI_INSTALLED_ABORT_CONTINUATION";
        pre["source"]=Text(continuation,"source");pre["run"]=Text(continuation,"github_run_id");pre["exe_sha256"]=historicalBuild;
        pre["continuation_use_absent_before_start"]=true;pre["candidate_only"]=true;Flags(pre,Authority,false);
        CopyFields(pre,outer,["reviewed_host_security_pin_sha256","original_consumed_use_sha256","original_aborted_outer_sha256","partial_observation_sha256","post_observation_sha256"]);
        var prePath=Path.Combine(historyRoot,"precheck.json");Save(prePath,pre);
        var verifier=new JsonObject{["schema"]="picotoopet.prepared-director-outer-startup-progress-verification/1",["state"]="HELD_PROCESS_CLOSURE_UNVERIFIED",
            ["source"]=Text(continuation,"source"),["github_run_id"]=Text(continuation,"github_run_id"),["build_sha256"]=historicalBuild,
            ["manifest_sha256"]=profileSha,["reviewed_host_security_pin_sha256"]=continuationSha,["outer_receipt_sha256"]=Digest(outerPath),
            ["progress_sha256"]=null,["progress_bytes"]=null,["facts"]=null,["candidate_only"]=true,["diagnostic_only"]=true,
            ["measurement_note"]="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION"};Flags(verifier,Authority,false);
        var verifierPath=Path.Combine(historyRoot,"outer-startup-progress-verification-private.json");Save(verifierPath,verifier);
        // Tiny inert synthetics for new exact official package evidence. Never
        // execute the file or read ZIP contents. External release/CI assertion
        // remains a separate strict callback, not self-authenticated metadata.
        var official=Path.Combine(root,"terminal-official");Directory.CreateDirectory(official);
        var isolated=Path.Combine(official,"isolated-payload-only-"+NewNumber);Directory.CreateDirectory(isolated);
        var image=Path.Combine(isolated,"Picotoo Pet AI.exe");File.WriteAllBytes(image,actualGuiImage??[1,3,5,7]);var build=Digest(image);
        var imageBytes=new FileInfo(image).Length;
        var zipPath=Path.Combine(official,"synthetic.zip");File.WriteAllBytes(zipPath,[2,4]);
        var releasePath=Path.Combine(official,"release-manifest.json");
        var exeRow=new JsonObject{["path"]="Picotoo Pet AI.exe",["sha256"]=build,["size_bytes"]=imageBytes};
        var nativeRow=new JsonObject{["path"]="media-native/PicotooPet.LocalEditorialMedia.v1.dll",["sha256"]=H("native"),["size_bytes"]=183808L};
        var files=new JsonArray(exeRow.DeepClone(),nativeRow.DeepClone());
        for(var i=0;i<13;i++)files.Add(new JsonObject{["path"]="fixture-"+i+".txt",["sha256"]=H("file-"+i),["size_bytes"]=1L});
        var release=new JsonObject{["schema_version"]="2.3.0",["release_type"]="prebuilt",["version"]="2.3.0-ui-preview-"+NewNumber+"-"+NewSource[..12],["product_version"]="2.3.0",
            ["target"]="win-x64",["sdk_version"]="10.0.0",["validation_scope"]="windows-ui-preview",["full_release"]=false,["p0_hold_aware"]=true,
            ["secure_tunnel_package"]=true,["built_at"]="2026-01-01T00:00:00Z",["commit"]=NewSource,["build_commit"]=NewSource,
            ["source_head"]=NewSource,["source_ref"]=NewRef,["github_repository"]="synthetic/repo",["github_run_id"]=NewRun,["github_run_attempt"]="1",
            ["github_workflow_ref"]="synthetic/repo/.github/workflows/windows-ui-preview-release.yml@refs/heads/"+NewRef,["native_ci_verified"]=true,["user_install_allowed"]=true,["signature"]=new JsonObject{["status"]="unsigned-ci",["note"]="synthetic not a signature"},
            ["files"]=files};
        Save(releasePath,release);
        var receiptPath=Path.Combine(official,"independent-r9-windows-artifact-verification.json");
        var receipt=new JsonObject{["verdict"]="VERIFIED_OFFICIAL_R9_EVALUATION_ARTIFACT_NOT_INSTALLED",["number"]=NewNumber,["run"]=NewRun,["source_head"]=NewSource,
            ["source_ref"]=NewRef,["zip"]=zipPath,["zip_sha256"]=Digest(zipPath),["zip_size"]=2L,["manifest"]=releasePath,["manifest_sha256"]=Digest(releasePath),
            ["payload_count"]=15,["immutable_lifecycle_files"]=9,["exe"]=exeRow,["native"]=nativeRow};Save(receiptPath,receipt);
        var protectionPath=Path.Combine(root,"terminal-protected-precheck.json");var oldRows=new JsonArray();
        foreach(var path in settledPaths)oldRows.Add(new JsonObject{["path"]=path,["sha"]=Digest(path)});
        foreach(var name in new[]{"current_version.json","previous_version.json","settings.json","maintenance-exit-policy.v1","three-shot-acceptance.json","three-shot-acceptance.json.armed"})
            oldRows.Add(new JsonObject{["path"]=Path.Combine(root,"synthetic-protected",name),["sha"]=H(name)});
        Save(protectionPath,new JsonObject{["classification"]="synthetic historical precheck",["source"]=NewSource,["git_cpp_blob"]=H("cpp")[..40],
            ["exe_sha"]=H("historical-exe"),["fixture_sha"]=H("fixture"),["exe_signature"]="synthetic",["system_modules"]=new JsonArray(),
            ["original_protected"]=oldRows,["production_gui_worker_count"]=0,["audio_track"]="synthetic",["user_install_allowed"]=false});
        var activeRoot=Path.Combine(root,"synthetic-versions","synthetic-current");var rollbackRoot=Path.Combine(root,"synthetic-versions","synthetic-rollback");
        var protectedFiles=new JsonArray();foreach(var node in oldRows)
        {
            var row=node!.AsObject();var path=Text(row,"path");protectedFiles.Add(new JsonObject{["path"]=path,["bytes"]=File.Exists(path)?new FileInfo(path).Length:1L,["sha256"]=Text(row,"sha")});
        }
        foreach(var versionRoot in new[]{activeRoot,rollbackRoot})foreach(var leaf in new[]{"Picotoo Pet AI.exe","tools/diagnostics/PicotooPet.Desktop.Diagnostics.exe","media-native/PicotooPet.LocalEditorialMedia.v1.dll"})
            protectedFiles.Add(new JsonObject{["path"]=Path.Combine(versionRoot,leaf.Replace('/',Path.DirectorySeparatorChar)),["bytes"]=1L,["sha256"]=H(versionRoot+leaf)});
        var currentPath=Path.Combine(root,"terminal-current-observation.json");
        var current=new JsonObject{["schema"]="picotoopet.private-terminal-disposition-current-observation/1",["state"]="READ_ONLY_CURRENT_OBSERVATION_NO_AUTHORITY",
            ["run_id"]=TerminalRun,["marker_sha256"]=markerSha,["original_consumed_use_sha256"]=oldUseSha,["continuation_use_sha256"]=useSha,
            ["new_build_sha256"]=build,["protected_precheck_sha256"]=Digest(protectionPath),["protected_count"]=40,["journal_count"]=28,["current_version"]="synthetic-current",["rollback_version"]="synthetic-rollback",["current_root"]=activeRoot,["rollback_root"]=rollbackRoot,["protected_files"]=protectedFiles};
        Flags(current,["candidate_only","no_post","protected_unchanged","journal_unchanged","installed_unchanged","rollback_unchanged","explicit_hold","identities_absent","retained_paths_idle","fixed_ports_idle",
            "marker_unchanged","flux_absent","observations_absent"],true);Flags(current,Authority,false);Save(currentPath,current);
        var proofRoot=Path.Combine(root,"terminal-disposition-proof");Directory.CreateDirectory(proofRoot);
        var scopePath=Path.Combine(proofRoot,"terminal-disposition-scope.json");var decisionPath=Path.Combine(proofRoot,"terminal-disposition-owner-decision.json");
        var pinPath=Path.Combine(proofRoot,"terminal-disposition-pin.json");
        var rolePaths=new Dictionary<string,string>(StringComparer.Ordinal){
            ["outer"]=outerPath,["parent"]=parentPath,["precheck"]=prePath,["verifier"]=verifierPath,["mirror"]=mirrorPath,["continuation_pin"]=continuationPinPath,
            ["profile"]=profilePath,["original_manifest"]=originalPath,["official_receipt"]=receiptPath,["official_manifest"]=releasePath,["official_exe"]=image,
            ["current_observation"]=currentPath,["protected_precheck"]=protectionPath};
        JsonObject Scope()
        {
            var map=new JsonObject();
            foreach(var pair in rolePaths)map[pair.Key]=new JsonObject{["path"]=pair.Value,["bytes"]=new FileInfo(pair.Value).Length,["sha256"]=Digest(pair.Value)};
            var scope=new JsonObject{["schema"]="picotoopet.prepared-director-terminal-disposition-scope/1",["action"]=Decision,
                ["new_source_head"]=NewSource,["new_source_ref"]=NewRef,["new_github_run_id"]=NewRun,["new_number"]=NewNumber,["new_artifact_id"]="1000001",
                ["new_outer_artifact_sha256"]=H("outer-artifact"),["new_zip_path"]=zipPath,["new_zip_sha256"]=Digest(zipPath),["new_zip_bytes"]=2L,
                ["new_build_sha256"]=build,["new_executable_path"]=image,["new_executable_bytes"]=imageBytes,["old_run_id"]=TerminalRun,["predecessor_run_id"]=predecessor,
                ["old_source_head"]=Text(continuation,"source"),["old_github_run_id"]=Text(continuation,"github_run_id"),["old_build_sha256"]=historicalBuild,
                ["profile_manifest_sha256"]=profileSha,["original_manifest_sha256"]=originalSha,["marker_sha256"]=markerSha,
                ["original_consumed_use_sha256"]=oldUseSha,["continuation_use_sha256"]=useSha,["fresh_run_root"]=freshRoot,["evidence"]=map,
                ["candidate_only"]=true,["no_post"]=true,["successor_allowed"]=false};Flags(scope,Authority,false);return scope;
        }
        (string ScopeSha,string DecisionSha,string PinSha) Prepare(Action<JsonObject>? changeScope=null,Action<JsonObject>? changeDecision=null,Action<JsonObject>? changePin=null)
        {
            var scope=Scope();changeScope?.Invoke(scope);Save(scopePath,scope);var scopeSha=Digest(scopePath);
            var decision=new JsonObject{["schema"]="picotoopet.prepared-director-terminal-disposition-owner-decision/1",["action"]=Decision,
                ["scope_sha256"]=scopeSha,["approval_request_id"]="synthetic-request",["approval_response_id"]="synthetic-response",
                ["approved_utc"]="2026-01-01T10:00:00Z",["new_build_sha256"]=build,["old_run_id"]=TerminalRun,["marker_sha256"]=markerSha,
                ["original_consumed_use_sha256"]=oldUseSha,["continuation_use_sha256"]=useSha,["candidate_only"]=true,["no_post"]=true,
                ["successor_allowed"]=false};Flags(decision,Authority,false);changeDecision?.Invoke(decision);Save(decisionPath,decision);
            var pin=new JsonObject{["schema"]="picotoopet.prepared-director-terminal-diagnostic-disposition/1",["decision"]=Decision,
                ["run_id"]=TerminalRun,["predecessor_run_id"]=predecessor,["profile_manifest_sha256"]=profileSha,["original_manifest_sha256"]=originalSha,
                ["build_sha256"]=historicalBuild,["source"]=Text(continuation,"source"),["github_run_id"]=Text(continuation,"github_run_id"),["fresh_run_root"]=freshRoot,
                ["marker_sha256"]=markerSha,["original_consumed_use_sha256"]=oldUseSha,["continuation_use_sha256"]=useSha,["owner_decision_sha256"]=Digest(decisionPath),
                ["historical_evidence_sha256"]=scopeSha,["current_observation_sha256"]=Digest(currentPath),["settled_baseline_sha256"]=settledBaselineSha,["outer_receipt_sha256"]=Digest(outerPath),
                ["parent_receipt_sha256"]=Digest(parentPath),["precheck_sha256"]=Digest(prePath),["progress_verification_sha256"]=Digest(verifierPath),
                ["mirror_marker_sha256"]=Digest(mirrorPath),["continuation_pin_sha256"]=continuationSha,
                ["prior_successor_pin_sha256"]=Text(continuation,"consumed_successor_pin_sha256"),["parent_pid"]=Parent,["parent_creation_filetime"]=Creation,
                ["child_pid"]=Child,["child_creation_filetime"]=Creation+1,["candidate_only"]=true,["no_post"]=true,["forced_stop"]=true,
                ["prior_clean_stop_verified"]=false,["prior_closure_verified"]=false,["successor_allowed"]=false};
            CopyFields(pin,outer,["failed_prior_archive_marker_sha256","failed_prior_archive_intent_sha256","installed_recovery_outer_sha256","original_aborted_outer_sha256"]);
            Flags(pin,Authority,false);changePin?.Invoke(pin);Save(pinPath,pin);return(scopeSha,Digest(decisionPath),Digest(pinPath));
        }
        var originalMarker=File.ReadAllBytes(markerPath);var oldBytes=File.ReadAllBytes(oldUsePath);var newBytes=File.ReadAllBytes(usePath);
        void Held(){SmokeAssert.True(originalMarker.AsSpan().SequenceEqual(File.ReadAllBytes(markerPath))&&!File.Exists(archive)&&!File.Exists(intent),"invalid binder holds exact marker");
            SmokeAssert.True(oldBytes.AsSpan().SequenceEqual(File.ReadAllBytes(oldUsePath))&&newBytes.AsSpan().SequenceEqual(File.ReadAllBytes(usePath)),"both uses retained");}
        async Task Bind((string ScopeSha,string DecisionSha,string PinSha) digests,bool approved=true,bool late=false,
            Action<string,string,string,string>? liveOwner=null)
        {
            var ownerCalls=0;var currentCalls=0;
            void Owner(string scope,string decision,string newBuild,string pin)
            {
                SmokeAssert.True(scope==digests.ScopeSha&&decision==digests.DecisionSha&&newBuild==build&&pin==digests.PinSha,"trusted release scope exact");
                ownerCalls++;if(!approved)throw new InvalidDataException("synthetic missing independent decision");
                liveOwner?.Invoke(scope,decision,newBuild,pin);
            }
            void Current(string scope,string currentSha,int[] ids,string[] roots,(string Path,long Bytes,string Sha)[] expectedProtected)
            {
                SmokeAssert.True(scope==digests.ScopeSha&&currentSha==Digest(currentPath)&&ids.Contains(Parent)&&ids.Contains(Child)&&ids.Contains(Unexpected1)&&ids.Contains(Unexpected2)
                    &&roots.Contains(freshRoot,StringComparer.Ordinal)&&expectedProtected.Length==40&&expectedProtected.Any(row=>row.Path==Path.Combine(activeRoot,"Picotoo Pet AI.exe")),"exact bounded current scope with observed extra rows and protected metadata");
                _=journal.Pending(pruneSettled:false);currentCalls++;
                if(late&&currentCalls==2)throw new InvalidDataException("synthetic late current blocker");
            }
            var task=(Task)_bind!.Invoke(null,[proofRoot,digests.ScopeSha,digests.DecisionSha,digests.PinSha,image,build,journalRoot,journal,
                (Action<string,string,string,string>)Owner,(Action<string,string,int[],string[],(string Path,long Bytes,string Sha)[]>)Current,CancellationToken.None])!;
            await task.ConfigureAwait(false);SmokeAssert.True(ownerCalls>=3&&currentCalls==2,"external decision before read and both exact current callbacks");
            if(liveOwner is not null)SmokeAssert.Equal(4,ownerCalls,"same live socket exact four actual binder callbacks");
        }
        var pins=Prepare();await Deny(()=>Bind(pins,approved:false),"no independently verified owner release").ConfigureAwait(false);Held();
        await Deny(()=>Bind(Prepare(changeScope:s=>s["new_source_head"]=new string('7',40))),"receipt/source mismatch").ConfigureAwait(false);Held();
        await Deny(()=>Bind(Prepare(changeDecision:d=>d["old_run_id"]="bad-run")),"decision context mismatch").ConfigureAwait(false);Held();
        await Deny(()=>Bind(Prepare(changePin:p=>p["historical_evidence_sha256"]=H("wrong-scope"))),"Core proof not scoped").ConfigureAwait(false);Held();
        var saved=Raw(receipt);receipt["run"]="123";Save(receiptPath,receipt);
        await Deny(()=>Bind(Prepare()),"rehashed official receipt wrong run").ConfigureAwait(false);File.WriteAllBytes(receiptPath,saved);receipt["run"]=NewRun;Held();
        // An ordinal case alias must not skip exact executable-row digest/size comparison.
        var manifestAlias=release.DeepClone().AsObject();var exeAlias=manifestAlias["files"]!.AsArray()[0]!.AsObject();
        exeAlias["path"]="PICOTOO PET AI.EXE";exeAlias["sha256"]=H("mismatched-case-alias");Save(releasePath,manifestAlias);
        receipt["manifest_sha256"]=Digest(releasePath);Save(receiptPath,receipt);
        await Deny(()=>Bind(Prepare()),"coherently rehashed manifest case-alias hides wrong executable digest").ConfigureAwait(false);
        Save(releasePath,release);receipt["manifest_sha256"]=Digest(releasePath);Save(receiptPath,receipt);Held();
        var drift=protectedFiles[0]!.AsObject();var previousSha=Text(drift,"sha256");drift["sha256"]=H("invented-protected-drift");Save(currentPath,current);
        await Deny(()=>Bind(Prepare()),"rehashed current protection table changes prior submission byte identity").ConfigureAwait(false);
        drift["sha256"]=previousSha;Save(currentPath,current);Held();
        var extra=Path.Combine(freshRoot,"candidate-diagnostic.json");File.WriteAllText(extra,"synthetic unexpected");
        await Deny(()=>Bind(Prepare()),"unexpected retained run observation").ConfigureAwait(false);File.Delete(extra);Held();
        // Explicit terminal data-only: remove one synthetic model leaf. Old
        // admission still must measure all files; terminal binder must not.
        var model=manifest["files"]!.AsArray().Select(static item=>item!.AsObject()).First(item=>Text(item,"root")=="models");
        var modelPath=Path.Combine(Text(manifest["roots"]!.AsObject(),"models"),Text(model,"relative_path"));File.Delete(modelPath);
        await Deny(()=>Bind(Prepare(),late:true),"late exact current callback fails").ConfigureAwait(false);Held();
        var finalPins=Prepare();
        if(heldSession is null)await Bind(finalPins).ConfigureAwait(false);
        else
        {
            SmokeAssert.True(actualGuiImage is not null&&Hash(actualGuiImage)==build,"actual GUI bytes bind only inert synthetic image");
            var ownerScope=new TerminalSupervisorScope("pet:fixture",Decision,TerminalRun,finalPins.ScopeSha,
                finalPins.DecisionSha,finalPins.PinSha,build,markerSha,oldUseSha,useSha,settledBaselineSha);
            // The exact successful TEMP binder and its four own callbacks are
            // driven inside the one held hosted session after authentication,
            // approval, claim and durable consume. Prior invalid fixture cases
            // never request proof, and no production marker is ever opened.
            await heldSession(ownerScope,liveOwner=>Bind(finalPins,liveOwner:liveOwner)).ConfigureAwait(false);
        }
        SmokeAssert.True(!File.Exists(markerPath)&&File.ReadAllBytes(archive).AsSpan().SequenceEqual(originalMarker)&&File.Exists(intent),"only exact TEMP terminal pair archived");
        using var gpuAfter=journal.AcquireGpu();
        using var descriptorScope=(IDisposable)Activator.CreateInstance(typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.RuntimeFileScope")!,nonPublic:true)!;
        await Deny(async()=>{await ((Task)_early!.Invoke(null,[journal,gpuAfter,descriptorScope,profilePath,profileSha,CancellationToken.None])!).ConfigureAwait(false);},
            "installed early descriptor blocked before any missing model open").ConfigureAwait(false);
        var repin=profile.DeepClone().AsObject();repin["historical_runner_sha256"]=H("repinned-descriptor-but-same-original");
        var repinPath=Path.Combine(root,"different-descriptor-same-original.json");Save(repinPath,repin);var repinSha=Digest(repinPath);
        SmokeAssert.True(repinSha!=profileSha,"different exact descriptor digest, same terminal original digest");
        var originalDenied=false;
        try{await ((Task)_early!.Invoke(null,[journal,gpuAfter,descriptorScope,repinPath,repinSha,CancellationToken.None])!).ConfigureAwait(false);}
        catch(ProductionWorkerException e)when(e.Code=="MEDIA_PREPARED_DIRECTOR_TERMINAL_DISPOSITION_HELD"){originalDenied=true;}
        SmokeAssert.True(originalDenied,"second original-manifest gate denies distinct otherwise valid descriptor");
        repin["runtime_manifest_path"]=Path.Combine(root,"no-unrelated-original-file-needed-for-early-gate.json");repin["runtime_manifest_sha256"]=H("unrelated-original");
        var unrelated=Path.Combine(root,"unrelated-descriptor.json");Save(unrelated,repin);
        await ((Task)_early!.Invoke(null,[journal,gpuAfter,descriptorScope,unrelated,Digest(unrelated),CancellationToken.None])!).ConfigureAwait(false);
        SmokeAssert.True(!File.Exists(markerPath),"legacy early gate does not create marker");
    }
}
