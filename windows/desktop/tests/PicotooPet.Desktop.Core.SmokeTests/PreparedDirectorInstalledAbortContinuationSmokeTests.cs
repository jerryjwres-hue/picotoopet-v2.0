using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Bounded synthetic closed predecessor and real TEMP ordinary prefix. No actual
// renderer, provider, private project, live journal, process start or GPU work.
internal static class PreparedDirectorInstalledAbortContinuationSmokeTests
{
    private const string Mode="--p0-prepared-runtime-installed-profile-abort-continuation";
    private const string OldMode="--p0-prepared-runtime-installed-profile-recovered-successor";
    private const string PinLeaf="installed-profile-abort-continuation-pin.json";
    private const string PrefixSchema="picotoopet.private-installed-mirror-prefix-observation/1";
    private const string PostSchema="picotoopet.private-installed-abort-post-observation/1";
    private const string UsePrefix="prepared-director-installed-abort-continuation-";
    private const int AbortedParent=18201,OldParent=18001,OldChild=18002,RecoveryParent=18101;
    private const long AbortedCreation=134000000003000000L;
    private const long PreviousCreation=134000000001000000L;
    private const int Watchdog=unchecked((int)0x80131501);
    private static readonly string[] CopyRootNames=["comfy","python","site_packages"];
    private static readonly string[] Authority=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly string[] PinDigests=["profile_manifest_sha256","original_manifest_sha256","consumed_successor_pin_sha256",
        "consumed_use_sha256","aborted_outer_receipt_sha256","aborted_parent_receipt_sha256","aborted_precheck_sha256",
        "aborted_progress_verification_sha256","partial_observation_sha256","post_observation_sha256"];
    private static readonly string[] OuterZero=["own_child_pid","child_creation_filetime","child_samples","listener_samples","parent_endpoint_samples","remaining_child_count"];
    private static readonly string[] OuterAbsent=["observation_sha256","diagnostic_sha256","python_module_observation_sha256","diagnostic_summary","entry_failure_fixed"];
    private static readonly string[] OuterTrue=["reviewed_pin_and_proof_unchanged","predecessor_use_verified","remaining_census_verified","prior_archive_unchanged",
        "parent_exited","child_exited","forced_stop","official_payload_unchanged","fixed_ports_idle","runtime_uncertainty_marker_absent",
        "no_normal_product_after","authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static readonly string[] PostTrue=["candidate_only","no_post","protected_unchanged","journal_unchanged","installed_unchanged","rollback_unchanged",
        "hold_unchanged","prior_evidence_unchanged","prior_identities_absent","retained_paths_idle","fixed_ports_idle","runtime_marker_absent","flux_marker_absent","observations_absent"];
    private static readonly string[] UnexpectedLeaves=["prepared-runtime-snapshot.json","candidate-diagnostic.json","candidate-startup-progress-private.json",
        "candidate-observation.json","python-module-observation.json","python-module-observation.tmp","models-exact.yaml"];
    private static readonly string[] UnexpectedDirectories=["input","output","previews"];
    private static MethodInfo? _open,_classifyIdentity,_measureIdentity;
    private static string? _original;
#pragma warning disable SYSLIB1054
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName,string existingName,IntPtr reserved);
#pragma warning restore SYSLIB1054
    private static Func<string,string,ProductionSubmissionJournal,string,string,string,string,Task>? _terminalFixture;
    internal static bool Active=>_open is not null||_terminalFixture is not null;
    internal static void RunTerminalFixture(Func<string,string,ProductionSubmissionJournal,string,string,string,string,Task> run)
    {
        _terminalFixture=run;
        try{PreparedDirectorInstalledRecoveredSuccessorSmokeTests.Run();}
        finally{_terminalFixture=null;_original=null;}
    }
    internal static string OriginalManifestPath=>_original??throw new InvalidOperationException("synthetic manifest absent");
    internal static string OriginalManifestDigest=>HashFile(OriginalManifestPath);
    internal static void InitializeManifest(string root)=>_original=PreparedDirectorRuntimeCandidateSmokeTests.CreateAbortContinuationManifest(root);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string HashFile(string path)=>Hash(File.ReadAllBytes(path));
    private static byte[] Raw(JsonNode json)=>CanonicalJson.Serialize(json);
    private static string Digest(string value)=>ProductionSubmissionJournal.Hash("synthetic-installed-abort-"+value);
    private static JsonObject Copy(JsonObject json)=>json.DeepClone().AsObject();
    private static JsonObject Read(string path)=>JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    private static string Text(JsonObject json,string key)=>json[key]!.GetValue<string>();
    private static void Write(string path,JsonNode json)=>File.WriteAllBytes(path,Raw(json));
    private static bool IsDenial(Exception error)=>error is InvalidDataException or ProductionWorkerException or IOException
        or UnauthorizedAccessException or JsonException or ObjectDisposedException;
    private static async Task Deny(Func<Task> action,string why)
    {
        try{await action().ConfigureAwait(false);}
        catch(TargetInvocationException error)when(error.InnerException is not null&&IsDenial(error.InnerException)){return;}
        catch(Exception error)when(IsDenial(error)){return;}
        throw new InvalidOperationException("INSTALLED_ABORT_CONTINUATION_ACCEPTED_INVALID: "+why);
    }
    internal static void Run()
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        _open=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease")?
            .GetMethod("OpenInstalledAbortContinuationCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        var identity=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorHistoricalProcessCensus");
        _classifyIdentity=identity?.GetMethod("ClassifyHistoricalRow",BindingFlags.NonPublic|BindingFlags.Static);
        _measureIdentity=identity?.GetMethod("MeasureStableIdentity",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_open is not null&&_classifyIdentity is not null&&_measureIdentity is not null,
            "PREPARED_DIRECTOR_INSTALLED_ABORT_CONTINUATION_RED: exact historical identity and abort continuation absent");
        try{CheckIdentity();PreparedDirectorInstalledRecoveredSuccessorSmokeTests.Run();}
        finally{_open=null;_classifyIdentity=null;_measureIdentity=null;_original=null;}
    }
    private static void CheckIdentity()
    {
        var retained=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"synthetic-retained-r9"));
        string[] forbidden=[retained];
        var unrelated=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"synthetic-unrelated","benign.exe"));
        JsonObject Evidence(long time=PreviousCreation+1)=>new(){["pid"]=OldParent,["creation_filetime"]=time,
            ["canonical_image_path"]=unrelated,["ordinary"]=true,["single_link"]=true,["no_reparse"]=true,["stable"]=true};
        JsonObject Classify(JsonObject? facts,int observed=OldParent,int parent=0,bool endpoint=false)
            =>(JsonObject)_classifyIdentity!.Invoke(null,[OldParent,PreviousCreation,observed,parent,facts,forbidden,endpoint])!;
        static bool Allowed(JsonObject result)=>result["allowed"]!.GetValue<bool>();
        var valid=Classify(Evidence());
        SmokeAssert.True(Allowed(valid)&&Text(valid,"classification")=="LATER_UNRELATED_INCARNATION","only strictly newer stable unrelated direct PID permitted");
        foreach(var time in new[]{PreviousCreation,PreviousCreation-1})
            SmokeAssert.True(!Allowed(Classify(Evidence(time))),"old or time-regressed identity held");
        SmokeAssert.True(!Allowed(Classify(null)),"unopenable direct row held");
        SmokeAssert.True(!Allowed(Classify(Evidence(),OldParent+1,OldParent)),"all historical PPID rows held");
        SmokeAssert.True(!Allowed(Classify(Evidence(),endpoint:true)),"historical numeric endpoint remains held");
        foreach(var flag in new[]{"ordinary","single_link","no_reparse","stable"})
        {
            var changed=Evidence();changed[flag]=false;SmokeAssert.True(!Allowed(Classify(changed)),"ambiguous actual identity held: "+flag);
        }
        var wrong=Evidence();wrong["pid"]=OldParent+1;SmokeAssert.True(!Allowed(Classify(wrong)),"different observed process ID held");
        foreach(var path in new[]{Path.Combine(retained,"same.exe"),Path.Combine(retained.ToUpperInvariant(),"another.exe"),@"\\server\share\a.exe",
            @"C:\synthetic\..\a.exe",@"C:\SYNTH~1\a.exe",@"C:\synthetic\pythonw.exe",@"C:\synthetic\PicotooPet.exe",@"C:\synthetic\Picotoo Pet AI.exe",@"C:\synthetic\PicotooLocalPet.exe",@"C:\synthetic\ComfyUI-helper.exe",@"C:\synthetic\comfy.exe"})
        {wrong=Evidence();wrong["canonical_image_path"]=path;SmokeAssert.True(!Allowed(Classify(wrong)),"retained/aliased/renderer image held");}
        var held=Classify(Evidence(PreviousCreation));var serialized=Encoding.UTF8.GetString(Raw(held));
        SmokeAssert.True(!Allowed(held)&&held["expected_pid"]!.GetValue<int>()==OldParent
            &&held["expected_creation_filetime"]!.GetValue<long>()==PreviousCreation&&held["observed_pid"]!.GetValue<int>()==OldParent
            &&held["observed_creation_filetime"]!.GetValue<long>()==PreviousCreation
            &&!serialized.Contains(unrelated,StringComparison.Ordinal)&&!serialized.Contains("command_line",StringComparison.Ordinal)
            &&Text(held,"image_path_sha256")==Hash(Encoding.UTF8.GetBytes(unrelated)),"bounded exact offending row without raw path");
        var network=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeNetworkOwnership")!;
        var tcp=network.GetMethod("IsAbortContinuationTcpIdle",BindingFlags.NonPublic|BindingFlags.Static)!;
        var udp=network.GetMethod("IsAbortContinuationUdpIdle",BindingFlags.NonPublic|BindingFlags.Static)!;
        bool Tcp(uint owner,int local,int remote,uint state)=>(bool)tcp.Invoke(null,[OldParent,OldChild,owner,local,remote,state])!;
        bool Udp(uint owner,int local)=>(bool)udp.Invoke(null,[OldParent,OldChild,owner,local])!;
        foreach(var port in new[]{8188,8190})
        {
            SmokeAssert.True(!Tcp(999,1234,port,5)&&!Tcp(999,port,1234,5)&&!Udp(999,port),"either fixed TCP endpoint and UDP local held regardless of address family");
            SmokeAssert.True(Tcp(999,1234,port,11),"closed TIME_WAIT not an active endpoint");
        }
        SmokeAssert.True(!Tcp(OldParent,2345,443,5)&&!Tcp(OldChild,2345,443,5)&&!Udp(OldParent,1234)&&!Udp(OldChild,1234),
            "historical numeric owners remain conservative even on unrelated ports");
        SmokeAssert.True(Tcp(999,2345,443,5)&&Udp(999,1234),"unrelated nonfixed endpoint not a blanket system hold");
        // Actual harmless current hosted process handle only; no child launch or
        // artificial PID reuse. Compare FILETIME from independent managed view.
        PreparedDirectorInstalledMappedModuleSmokeTests.RequireHosted();
        using var self=Process.GetCurrentProcess();
        var actual=(JsonObject)_measureIdentity!.Invoke(null,[self.Id])!;
        SmokeAssert.Equal(self.Id,actual["pid"]!.GetValue<int>(),"actual retained PID query");
        SmokeAssert.Equal(self.StartTime.ToUniversalTime().ToFileTimeUtc(),actual["creation_filetime"]!.GetValue<long>(),"actual retained FILETIME");
        SmokeAssert.True(actual["stable"]!.GetValue<bool>()&&actual["ordinary"]!.GetValue<bool>()&&actual["single_link"]!.GetValue<bool>()
            &&actual["no_reparse"]!.GetValue<bool>()&&Path.GetFileName(Text(actual,"canonical_image_path"))==Path.GetFileName(Environment.ProcessPath),
            "actual canonical held image queried without launching another process");
    }
    private sealed record Entry(string Relative,string Source,long Bytes,string Sha);
    private static Entry[] Entries()
    {
        var doc=Read(OriginalManifestPath);var roots=doc["roots"]!.AsObject();
        return doc["files"]!.AsArray().Select(static row=>row!.AsObject()).Where(row=>CopyRootNames.Contains(Text(row,"root"),StringComparer.Ordinal))
            .Select(row=>{
                var category=Text(row,"root");var relative=Text(row,"relative_path");
                var prefix=category switch{"comfy"=>"ComfyUI","python"=>"standalone-env","site_packages"=>"ComfyUI/.venv/Lib/site-packages",_=>throw new InvalidDataException()};
                return new Entry(prefix+"/"+relative,Path.Combine(Text(roots,category),relative.Replace('/','\\')),
                    row["bytes"]!.GetValue<long>(),Text(row,"sha256"));
            }).ToArray();
    }
    private static string At(string root,string relative)=>Path.Combine(root,relative.Replace('/','\\'));
    private static HashSet<string> Directories(string root,Entry[] entries)
    {
        var set=new HashSet<string>(StringComparer.Ordinal){At(root,"ComfyUI"),At(root,"standalone-env"),At(root,"standalone-env/Lib"),At(root,"standalone-env/Lib/site-packages")};
        foreach(var entry in entries)
            for(var directory=Path.GetDirectoryName(At(root,entry.Relative))!;directory!=root;directory=Path.GetDirectoryName(directory)!)set.Add(directory);
        return set;
    }
    private static JsonObject MakePrefix(string partialRoot,Entry[] entries,int count,string source,string outerSha,string useSha)
    {
        var dirs=Directories(partialRoot,entries);var fileFacts=new StringBuilder();var dirFacts=new StringBuilder();
        var assembly=typeof(P0MediaWorkerHost).Assembly;
        var scopeType=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.RuntimeFileScope")!;
        using var scope=(IDisposable)Activator.CreateInstance(scopeType,nonPublic:true)!;
        var pin=scopeType.GetMethod("Pin",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var directory=scopeType.GetMethod("DirectoryFor",BindingFlags.NonPublic|BindingFlags.Instance)!;
        static object Value(object value,string key)=>value.GetType().GetProperty(key,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(value)!;
        static string Identity(object value)=>FormattableString.Invariant($"{Value(value,"Volume")}:{Value(value,"High")}:{Value(value,"Low")}");
        object Dir(string path)=>Value(directory.Invoke(scope,[path])!,"Last");
        long bytes=0;
        foreach(var d in dirs.OrderBy(static value=>value,StringComparer.Ordinal))
            dirFacts.Append(d[(partialRoot.Length+1)..].Replace('\\','/')).Append('|').Append(Identity(Dir(d))).Append('\n');
        for(var index=0;index<count;index++)
        {
            var entry=entries[index];var path=At(partialRoot,entry.Relative);var file=pin.Invoke(scope,[path,null,entry.Bytes,entry.Bytes])!;
            var measured=Value(file,"Identity");bytes+=entry.Bytes;
            SmokeAssert.Equal(entry.Sha,HashFile(path),"actual synthetic prefix leaf exact");
            fileFacts.Append(FormattableString.Invariant($"{index}|{entry.Relative}|{entry.Bytes}|{entry.Sha}|{Identity(measured)}|{Value(measured,"Created")}|{Value(measured,"Written")}")).Append('\n');
        }
        var ancestorCount=0;for(DirectoryInfo? parent=new(partialRoot);parent is not null;parent=parent.Parent)ancestorCount++;
        return new JsonObject{
            ["schema"]=PrefixSchema,["state"]="READ_ONLY_PARTIAL_PREFIX_VERIFIED_NO_AUTHORITY",
            ["observed_utc_start"]="2026-01-01T00:00:00.0000000Z",["observed_utc_end"]="2026-01-01T00:00:01.0000000Z",
            ["source"]=source,["manifest_sha256"]=OriginalManifestDigest,["outer_acceptance_sha256"]=outerSha,["consumed_use_sha256"]=useSha,
            ["copy_sequence_selected_count"]=entries.Length,["copy_sequence_selected_bytes"]=entries.Sum(static item=>item.Bytes),
            ["partial"]=new JsonObject{["root_final_path"]=partialRoot,["root_file_id"]=Identity(Dir(partialRoot)),["files_count"]=count,["dirs_count"]=dirs.Count,
                ["bytes"]=bytes,["expected_prefix_bytes"]=bytes,["full_leaves"]=count,["last_leaf_index"]=count-1,["last_leaf"]=entries[count-1].Relative,
                ["last_leaf_actual_bytes"]=entries[count-1].Bytes,["last_leaf_expected_bytes"]=entries[count-1].Bytes,["last_leaf_sha256"]=entries[count-1].Sha,
                ["next_selected_leaf"]=entries[count].Relative,["ordered_file_facts_sha256"]=Hash(Encoding.UTF8.GetBytes(fileFacts.ToString())),
                ["held_dir_facts_sha256"]=Hash(Encoding.UTF8.GetBytes(dirFacts.ToString())),["held_ancestor_count"]=ancestorCount,["complete_marker_absent"]=true,
                ["unexpected_paths_absent"]=true,["all_no_reparse_ordinary"]=true,["all_membership_rechecked"]=true},
            ["candidate_only"]=true,["no_post"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,
            ["render_or_post_allowed"]=false,["partial_reuse_allowed"]=false};
    }
    internal static async Task CheckAsync(string root,string journalRoot,ProductionSubmissionJournal journal,string profilePath,string successorPinPath,
        string usePath,string abortedRoot,Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,Func<SafeFileHandle,string> heldName,
        Func<Task> denyOldInitial,Func<Task> denyOldRecovered,Func<Task> allowOtherProfile,string archivePath,string archiveIntentPath)
    {
        var oldPin=Read(successorPinPath);var use=Read(usePath);var originalUse=File.ReadAllBytes(usePath);var useSha=Hash(originalUse);
        var oldPinSha=HashFile(successorPinPath);var profileSha=HashFile(profilePath);var originalSha=OriginalManifestDigest;
        var build=Digest("new-build");var oldBuild=Text(oldPin,"build_sha256");var predecessor=Text(use,"predecessor_run_id");
        var priorTransition=Read(Text(oldPin,"failed_transition_path"));var historic=Read(Text(priorTransition,"historical_pin_path"));
        var anchor=historic["anchor"]!.AsObject();var links=historic["history"]!.AsArray();
        var witness=Path.GetDirectoryName(abortedRoot)!;
        // Actual prior outer wrapper created THESE two private self-contained
        // process infrastructure dirs before launch. No runtime output is inside.
        Directory.CreateDirectory(Path.Combine(witness,"outer-exe-temp"));
        var cache=Path.Combine(witness,"outer-exe-cache","synthetic-bundle");Directory.CreateDirectory(cache);
        File.WriteAllBytes(Path.Combine(cache,"synthetic-native.dll"),[1,2,3]);
        var outerPath=Path.Combine(witness,"outer-acceptance-private.json");var parentPath=Path.Combine(witness,"own-parent.json");
        var precheckPath=Path.Combine(witness,"precheck.json");var verifierPath=Path.Combine(witness,"outer-startup-progress-verification-private.json");
        var freshParent=Path.Combine(Path.GetDirectoryName(witness)!,"installed-abort-continuation-"+useSha);var fresh=Path.Combine(freshParent,"candidate-run");
        Directory.CreateDirectory(freshParent);
        var continuationUse=Path.Combine(journalRoot,UsePrefix+predecessor+".intent.json");
        var proof=Path.Combine(root,"abort-continuation-new-proof");Directory.CreateDirectory(proof);var pinPath=Path.Combine(proof,PinLeaf);
        var evidence=Path.Combine(root,"abort-observations");Directory.CreateDirectory(evidence);
        var prefixPath=Path.Combine(evidence,"prefix-observation.json");var postPath=Path.Combine(evidence,"post-observation.json");
        var parent=new JsonObject{["pid"]=AbortedParent,["creation_filetime"]=AbortedCreation,["mode"]=OldMode,["exe_sha256"]=oldBuild};
        var outer=new JsonObject{
            ["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_GUI_INSTALLED_RECOVERED_SUCCESSOR",["state"]="HELD",
            ["reviewed_host_security_pin_sha256"]=oldPinSha,["reviewed_pin_and_proof_unchanged"]=true,
            ["failed_transition_pin_sha256"]=Text(oldPin,"failed_transition_sha256"),["failed_prior_run_id"]=predecessor,
            ["failed_prior_outer_receipt_sha256"]=Text(oldPin,"failed_outer_receipt_sha256"),["failed_prior_archive_marker_sha256"]=Text(oldPin,"archived_marker_sha256"),
            ["failed_prior_archive_intent_sha256"]=Text(oldPin,"archive_intent_sha256"),["installed_recovery_outer_sha256"]=Text(oldPin,"recovery_outer_receipt_sha256"),
            ["predecessor_use_state"]="VERIFIED_CONSUMED_NO_AUTHORITY",["predecessor_use_sha256"]=useSha,["predecessor_use_verified"]=true,
            ["remaining_census_verified"]=true,["prior_recovery_receipt_sha256"]=Text(anchor,"recovery_receipt_sha256"),
            ["prior_archive_marker_sha256"]=Text(anchor,"archived_marker_sha256"),["prior_archive_intent_sha256"]=Text(anchor,"archive_intent_sha256"),
            ["prior_archive_unchanged"]=true,["snapshot_reuse_requested"]=false,["source"]=Text(oldPin,"source"),["github_run_id"]=Text(oldPin,"github_run_id"),
            ["build_sha256"]=oldBuild,["manifest_sha256"]=profileSha,["original_runtime_manifest_sha256"]=originalSha,
            ["launch_profile"]="standalone-gui-closed-selected-layout-v1",["historical_cui_equivalence_claimed"]=false,
            ["historical_pin_sha256"]=Text(priorTransition,"historical_pin_sha256"),["terminal_outer_receipt_sha256"]=Text(priorTransition,"terminal_outer_receipt_sha256"),
            ["site_policy"]="NO_SITE_USER_OR_PTH",["base_site_policy"]="EMPTY_NO_FALLBACK",["own_parent_pid"]=AbortedParent,["own_child_pid"]=0,
            ["child_creation_filetime"]=0,["runtime_run_id"]="",["marker_phase_last"]="",["sample_count"]=13,["child_samples"]=0,["listener_samples"]=0,
            ["parent_endpoint_samples"]=0,["verified_child_marker"]=false,["parent_exited"]=true,["child_exited"]=true,["unexpected_processes"]=new JsonArray(),
            ["remaining_child_count"]=0,["exit_code"]=-1,["forced_stop"]=true,["elapsed_ms"]=3000,["protected_count"]=40,["protected_unchanged"]=false,
            ["official_payload_unchanged"]=true,["fixed_ports_idle"]=true,["runtime_uncertainty_marker_absent"]=true,["no_normal_product_after"]=true,
            ["observation_sha256"]=null,["diagnostic_sha256"]=null,["python_module_observation_sha256"]=null,["diagnostic_summary"]=null,["entry_failure_fixed"]=null,
            ["authorized_scope_no_install_core_key_project_media_or_post"]=true,["enrollment_allowed"]=false,["runtime_readiness_verified"]=false,
            ["render_or_post_allowed"]=false,["sampling_not_sandbox"]=true,
            ["failure"]=new JsonObject{["stage"]="watchdog",["code"]="R9_PRIOR_PROCESS_REAPPEARED",["hresult"]=Watchdog}};
        JsonObject Verification(JsonObject value)=>new(){["schema"]="picotoopet.prepared-director-outer-startup-progress-verification/1",
            ["state"]="ABSENT",["source"]=Text(value,"source"),["github_run_id"]=Text(value,"github_run_id"),["build_sha256"]=oldBuild,
            ["manifest_sha256"]=profileSha,["reviewed_host_security_pin_sha256"]=oldPinSha,["outer_receipt_sha256"]=Hash(Raw(value)),
            ["progress_sha256"]=null,["progress_bytes"]=null,["candidate_only"]=true,["diagnostic_only"]=true,["runtime_readiness_verified"]=false,
            ["enrollment_allowed"]=false,["render_or_post_allowed"]=false,["measurement_note"]="CUMULATIVE_SAMPLES_CAN_OVERLAP_NOT_WALL_TIME_DECOMPOSITION",["facts"]=null};
        var precheck=new JsonObject{
            ["scope"]="R9_OFFICIAL_EXACT_GUI_INSTALLED_RECOVERED_SUCCESSOR",["source"]=Text(oldPin,"source"),["run"]=Text(oldPin,"github_run_id"),
            ["exe_sha256"]=oldBuild,["official_verification_receipt_sha256"]=Digest("old-official-receipt"),["runtime_candidate_manifest_sha256"]=originalSha,
            ["installed_launch_profile_sha256"]=profileSha,["completed_history_pin_sha256"]=Text(priorTransition,"historical_pin_sha256"),
            ["completed_history_outer_sha256"]=Text(priorTransition,"terminal_outer_receipt_sha256"),["completed_history_progress_sha256"]=Text(priorTransition,"terminal_progress_sha256"),
            ["current"]="synthetic-current",["rollback"]="synthetic-rollback",["protected_count"]=40,["journal_count"]=28,["fixed_ports_idle"]=true,
            ["prior_runtime_marker_sha256"]=Text(anchor,"archived_marker_sha256"),["prior_clean_stop_outer_receipt_sha256"]=Text(links[0]!.AsObject(),"outer_receipt_sha256"),
            ["prior_clean_stop_parent_receipt_sha256"]=Text(links[0]!.AsObject(),"parent_receipt_sha256"),["prior_clean_stop_diagnostic_sha256"]=Text(links[0]!.AsObject(),"diagnostic_sha256"),
            ["recent_clean_stop_outer_receipt_sha256"]=Text(links[1]!.AsObject(),"outer_receipt_sha256"),["recent_startup_progress_sha256"]=Text(links[1]!.AsObject(),"progress_sha256"),
            ["latest_clean_stop_outer_receipt_sha256"]=Text(links[2]!.AsObject(),"outer_receipt_sha256"),["latest_startup_progress_sha256"]=Text(links[2]!.AsObject(),"progress_sha256"),
            ["latest_bootstrap_progress_sha256"]=Digest("prior-private-bootstrap-progress"),["recovery_receipt_sha256"]=Text(anchor,"recovery_receipt_sha256"),
            ["reviewed_host_security_pin_sha256"]=oldPinSha,["failed_transition_pin_sha256"]=Text(oldPin,"failed_transition_sha256"),
            ["failed_prior_run_id"]=predecessor,["failed_prior_outer_receipt_sha256"]=Text(oldPin,"failed_outer_receipt_sha256"),
            ["failed_prior_archive_marker_sha256"]=Text(oldPin,"archived_marker_sha256"),["failed_prior_archive_intent_sha256"]=Text(oldPin,"archive_intent_sha256"),
            ["installed_recovery_outer_sha256"]=Text(oldPin,"recovery_outer_receipt_sha256"),["predecessor_use_absent_before_start"]=true,["no_install"]=true,["no_post"]=true};
        // Actual closed installed prefix: all planned directories exist before first copy.
        var plan=Entries();const int count=4;Directory.CreateDirectory(abortedRoot);
        foreach(var directory in Directories(abortedRoot,plan).OrderBy(static path=>path.Length))Directory.CreateDirectory(directory);
        foreach(var entry in plan.Take(count))File.Copy(entry.Source,At(abortedRoot,entry.Relative));
        SmokeAssert.True(plan.Length>count&&plan[count-1].Bytes>0,"last complete leaf and next absent");
        var prefix=MakePrefix(abortedRoot,plan,count,Text(oldPin,"source"),Hash(Raw(outer)),useSha);
        JsonObject Post(JsonObject value,JsonObject p)
        {
            var post=new JsonObject{["schema"]=PostSchema,["state"]="READ_ONLY_POST_STATE_VERIFIED_NO_AUTHORITY",
                ["outer_acceptance_sha256"]=Hash(Raw(value)),["consumed_use_sha256"]=Text(p,"consumed_use_sha256"),["partial_observation_sha256"]=Hash(Raw(p)),
                ["protected_count"]=40,["journal_count"]=28,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false};
            foreach(var field in PostTrue)post[field]=true;return post;
        }
        void Evidence(JsonObject o,JsonObject p,JsonObject? pre=null,JsonObject? pv=null,JsonObject? timing=null,JsonObject? post=null)
        {
            Write(outerPath,o);Write(parentPath,p);Write(precheckPath,pre??precheck);Write(verifierPath,timing??Verification(o));
            var partial=pv??Copy(prefix);partial["outer_acceptance_sha256"]=Hash(Raw(o));Write(prefixPath,partial);Write(postPath,post??Post(o,partial));
        }
        Evidence(outer,parent);
        JsonObject NewPin(string? alternate=null)=>new(){
            ["schema"]="picotoopet.prepared-director-installed-profile-abort-continuation/1",["candidate_only"]=true,
            ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,["profile_manifest_path"]=profilePath,
            ["profile_manifest_sha256"]=profileSha,["original_manifest_sha256"]=originalSha,["build_sha256"]=build,
            ["source"]=new string('5',40),["github_run_id"]="1234583",["fresh_run_root"]=alternate??fresh,
            ["consumed_successor_pin_path"]=successorPinPath,["consumed_successor_pin_sha256"]=oldPinSha,["consumed_use_sha256"]=HashFile(usePath),
            ["aborted_outer_receipt_path"]=outerPath,["aborted_outer_receipt_sha256"]=HashFile(outerPath),["aborted_parent_receipt_sha256"]=HashFile(parentPath),
            ["aborted_precheck_sha256"]=HashFile(precheckPath),["aborted_progress_verification_sha256"]=HashFile(verifierPath),
            ["partial_observation_path"]=prefixPath,["partial_observation_sha256"]=HashFile(prefixPath),["post_observation_path"]=postPath,
            ["post_observation_sha256"]=HashFile(postPath)};
        if(_terminalFixture is not null)
        {
            Write(pinPath,NewPin());
            await _terminalFixture(root,journalRoot,journal,profilePath,pinPath,usePath,fresh).ConfigureAwait(false);
            return;
        }
        var desktop=typeof(P0MediaWorkerHost).Assembly;var profileType=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorInstalledLaunchProfile")!;
        var profileOpen=profileType.GetMethod("OpenAsync",BindingFlags.NonPublic|BindingFlags.Static)!;
        var profileTask=(Task)profileOpen.Invoke(null,[profilePath,profileSha,CancellationToken.None])!;await profileTask.ConfigureAwait(false);
        using var measuredProfile=(IDisposable)profileTask.GetType().GetProperty("Result")!.GetValue(profileTask)!;
        var trustCalls=0;var live=0;var busy=0;var observed=new Dictionary<int,long>();
        Func<string,SafeFileHandle,JsonObject> measure=(path,handle)=>{trustCalls++;return verify(path,handle);};
        void Processes((int Pid,long Creation)[] identities,string[] protectedRoots)
        {
            SmokeAssert.True(protectedRoots.Contains(abortedRoot,StringComparer.Ordinal)&&protectedRoots.Contains(fresh,StringComparer.Ordinal),"actual retained and fresh roots in census");
            foreach(var id in identities){observed[id.Pid]=id.Creation;if(id.Pid==live)throw new InvalidDataException("synthetic held exact identity");}
        }
        void Ports(int parentPid,int childPid){if(parentPid==busy||childPid==busy)throw new InvalidDataException("synthetic held historical endpoint");}
        async Task WithLease(JsonObject p,ProductionSubmissionJournal.GpuLease gpu,string? rawDigest=null,string? target=null,Action<IDisposable>? after=null,byte[]? rawPin=null,
            Action<IDisposable,ProductionSubmissionJournal.GpuLease>? afterWithGpu=null)
        {
            var raw=rawPin??Raw(p);File.WriteAllBytes(pinPath,raw);
            var task=(Task)_open!.Invoke(null,[pinPath,rawDigest??Hash(raw),measuredProfile,build,target??fresh,journalRoot,journal,gpu,
                measure,registry,heldName,(Action<(int Pid,long Creation)[],string[]>)Processes,(Action<int,int>)Ports,CancellationToken.None])!;
            await task.ConfigureAwait(false);using var lease=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;after?.Invoke(lease);afterWithGpu?.Invoke(lease,gpu);
        }
        async Task Open(JsonObject p,string? rawDigest=null,string? target=null,Action<IDisposable>? after=null,byte[]? rawPin=null,
            Action<IDisposable,ProductionSubmissionJournal.GpuLease>? afterWithGpu=null)
        {using var gpu=journal.AcquireGpu();await WithLease(p,gpu,rawDigest,target,after,rawPin,afterWithGpu).ConfigureAwait(false);}
        async Task Bad(JsonObject p,string why,string? rawDigest=null,string? target=null,byte[]? rawPin=null)
        {var before=trustCalls;await Deny(()=>Open(p,rawDigest,target,rawPin:rawPin),why).ConfigureAwait(false);SmokeAssert.Equal(before,trustCalls,"invalid evidence before trust");}
        async Task ChangeOuter(string field,JsonNode? value)
        {var wrong=Copy(outer);wrong[field]=value;Evidence(wrong,parent);try{await Bad(NewPin(),"rehashed abort outer "+field).ConfigureAwait(false);}finally{Evidence(outer,parent);}}
        async Task ChangePartial(string field,JsonNode? value)
        {var wrong=Copy(prefix);wrong["partial"]![field]=value;Evidence(outer,parent,pv:wrong);try{await Bad(NewPin(),"rehashed partial "+field).ConfigureAwait(false);}finally{Evidence(outer,parent);}}
        var baseline=NewPin();var classify=desktop.GetType("PicotooPet.Desktop.Program")!.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static)!;
        string Classify(string[] args)=>classify.Invoke(null,[args])!.ToString()!;
        string[] command=[Mode,profilePath,profileSha,fresh,pinPath,Hash(Raw(baseline))];
        SmokeAssert.Equal("PreparedRuntimeInstalledProfileAbortContinuation",Classify(command),"distinct candidate-only bounded continuation");
        SmokeAssert.Equal("Invalid",Classify(command[..^1]),"pin required");
        SmokeAssert.Equal("Invalid",Classify([..command,OldMode]),"no mixed old/new route");
        var alias=(string[])command.Clone();alias[0]=Mode.ToUpperInvariant();SmokeAssert.Equal("Invalid",Classify(alias),"exact route case");
        SmokeAssert.Equal("PreparedRuntimeInstalledProfileRecoveredSuccessor",Classify([OldMode,profilePath,profileSha,fresh,successorPinPath,oldPinSha]),"old route classifier unchanged");
        foreach(var field in PinDigests){var p=Copy(baseline);p[field]=Digest("wrong"+field);await Bad(p,"exact pin "+field).ConfigureAwait(false);}
        foreach(var field in Authority){var p=Copy(baseline);p[field]=true;await Bad(p,"pin authority "+field).ConfigureAwait(false);}
        var invalid=Copy(baseline);invalid["candidate_only"]=false;await Bad(invalid,"candidate only").ConfigureAwait(false);
        invalid=Copy(baseline);invalid["recursive_attempt"]=true;await Bad(invalid,"no recursive chain").ConfigureAwait(false);
        invalid=Copy(baseline);invalid["consumed_successor_pin_path"]=pinPath;await Bad(invalid,"self-alias predecessor pin").ConfigureAwait(false);
        await Bad(NewPin(abortedRoot),"no partial reuse",target:abortedRoot).ConfigureAwait(false);
        await Bad(NewPin(Path.Combine(root,"alternate")),"deterministic sibling only",target:Path.Combine(root,"alternate")).ConfigureAwait(false);
        await Bad(baseline,"bad raw digest",rawDigest:Digest("bad-raw")).ConfigureAwait(false);
        var duplicate=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Raw(baseline)).Replace("\"candidate_only\":true","\"candidate_only\":true,\"candidate_only\":true",StringComparison.Ordinal));
        await Bad(baseline,"duplicate raw pin",rawPin:duplicate).ConfigureAwait(false);
        foreach(var field in OuterTrue)await ChangeOuter(field,false).ConfigureAwait(false);
        foreach(var field in OuterZero)await ChangeOuter(field,1).ConfigureAwait(false);
        foreach(var field in OuterAbsent)await ChangeOuter(field,Digest("forged-observation")).ConfigureAwait(false);
        foreach(var field in Authority)await ChangeOuter(field,true).ConfigureAwait(false);
        await ChangeOuter("exit_code",3).ConfigureAwait(false);await ChangeOuter("runtime_run_id",predecessor).ConfigureAwait(false);
        await ChangeOuter("marker_phase_last","OwnedWaiting").ConfigureAwait(false);await ChangeOuter("verified_child_marker",true).ConfigureAwait(false);
        await ChangeOuter("unexpected_processes",new JsonArray(new JsonObject{["pid"]=OldChild})).ConfigureAwait(false);
        await ChangeOuter("protected_unchanged",true).ConfigureAwait(false); // don't rewrite actual HELD combined flag
        await ChangeOuter("failure",new JsonObject{["stage"]="watchdog",["code"]="OTHER_FAILURE",["hresult"]=Watchdog}).ConfigureAwait(false);
        var wrongParent=Copy(parent);wrongParent["creation_filetime"]=PreviousCreation;
        Evidence(outer,wrongParent);try{await Bad(NewPin(),"parent time must follow predecessors").ConfigureAwait(false);}finally{Evidence(outer,parent);}
        var wrongPre=Copy(precheck);wrongPre["predecessor_use_absent_before_start"]=false;
        Evidence(outer,parent,pre:wrongPre);try{await Bad(NewPin(),"actual precheck use absent then durable consumption").ConfigureAwait(false);}finally{Evidence(outer,parent);}
        var wrongVerifier=Verification(outer);wrongVerifier["state"]="VERIFIED_DIAGNOSTIC_ONLY";
        Evidence(outer,parent,timing:wrongVerifier);try{await Bad(NewPin(),"absence verifier not fabricated progress").ConfigureAwait(false);}finally{Evidence(outer,parent);}
        foreach(var field in PostTrue)
        {var wrong=Post(outer,prefix);wrong[field]=false;Evidence(outer,parent,post:wrong);try{await Bad(NewPin(),"independent post "+field).ConfigureAwait(false);}finally{Evidence(outer,parent);}}
        await ChangePartial("files_count",count+1).ConfigureAwait(false);
        await ChangePartial("last_leaf_index",0).ConfigureAwait(false);
        await ChangePartial("last_leaf_actual_bytes",plan[count-1].Bytes-1).ConfigureAwait(false);
        await ChangePartial("ordered_file_facts_sha256",Digest("wrong-file-facts")).ConfigureAwait(false);
        await ChangePartial("held_dir_facts_sha256",Digest("wrong-dir-facts")).ConfigureAwait(false);
        await ChangePartial("root_file_id","1:2:3").ConfigureAwait(false);
        await ChangePartial("root_final_path",fresh).ConfigureAwait(false);
        await ChangePartial("complete_marker_absent",false).ConfigureAwait(false);
        // Coherently rehash invented wrong historical consumption through all new evidence.
        var wrongUse=Copy(use);wrongUse["fresh_run_root"]=fresh;Write(usePath,wrongUse);
        var wrongUseOuter=Copy(outer);wrongUseOuter["predecessor_use_sha256"]=HashFile(usePath);
        var wrongUsePrefix=Copy(prefix);wrongUsePrefix["consumed_use_sha256"]=HashFile(usePath);
        Evidence(wrongUseOuter,parent,pv:wrongUsePrefix);
        try{await Bad(NewPin(),"coherently rehashed consumed use must bind original deterministic partial root").ConfigureAwait(false);}
        finally{File.WriteAllBytes(usePath,originalUse);Evidence(outer,parent);}
        var first=At(abortedRoot,plan[1].Relative);var last=At(abortedRoot,plan[count-1].Relative);var next=At(abortedRoot,plan[count].Relative);
        var full=File.ReadAllBytes(last);var firstRaw=File.ReadAllBytes(first);
        void RefreshPrefix(){prefix=MakePrefix(abortedRoot,plan,count,Text(oldPin,"source"),Hash(Raw(outer)),useSha);Evidence(outer,parent);}
        async Task LeafMutation(Action change,Action restore,string why)
        {change();try{await Bad(NewPin(),why).ConfigureAwait(false);}finally{restore();RefreshPrefix();}}
        await LeafMutation(()=>File.WriteAllBytes(last,new byte[full.Length]),()=>File.WriteAllBytes(last,full),"same-length prefix tamper").ConfigureAwait(false);
        await LeafMutation(()=>File.WriteAllBytes(last,full[..^1]),()=>File.WriteAllBytes(last,full),"short final leaf not admitted").ConfigureAwait(false);
        await LeafMutation(()=>File.Delete(first),()=>File.WriteAllBytes(first,firstRaw),"missing nonfinal prefix leaf").ConfigureAwait(false);
        await LeafMutation(()=>File.Copy(plan[count].Source,next),()=>File.Delete(next),"unexpected next leaf").ConfigureAwait(false);
        foreach(var leaf in UnexpectedLeaves)
        {var path=Path.Combine(abortedRoot,leaf);await LeafMutation(()=>File.WriteAllText(path,"invented"),()=>File.Delete(path),"runtime/completion evidence present").ConfigureAwait(false);}
        foreach(var name in UnexpectedDirectories)
        {var path=Path.Combine(abortedRoot,name);Directory.CreateDirectory(path);try{await Bad(NewPin(),"runtime/media directory present").ConfigureAwait(false);}finally{Directory.Delete(path);}}
        var unexpectedOuter=Path.Combine(witness,"unexpected-runtime.txt");File.WriteAllText(unexpectedOuter,"invented");
        try{await Bad(NewPin(),"unlisted outer runtime artifact").ConfigureAwait(false);}finally{File.Delete(unexpectedOuter);}
        var tempLeaf=Path.Combine(witness,"outer-exe-temp","invented-runtime.log");File.WriteAllText(tempLeaf,"invented");
        try{await Bad(NewPin(),"outer EXE temp must remain empty").ConfigureAwait(false);}finally{File.Delete(tempLeaf);}
        var outside=Path.Combine(root,"other-same-bytes.bin");File.WriteAllBytes(outside,full);
        await LeafMutation(()=>{File.Delete(last);File.CreateSymbolicLink(last,outside);},()=>{File.Delete(last);File.WriteAllBytes(last,full);},"same-byte reparse alias").ConfigureAwait(false);
        await LeafMutation(()=>{File.Delete(last);SmokeAssert.True(CreateHardLink(last,outside,IntPtr.Zero),"actual temporary hardlink");},()=>{File.Delete(last);File.WriteAllBytes(last,full);},"same-byte multiple-link alias").ConfigureAwait(false);
        var emptyBase=At(abortedRoot,"standalone-env/Lib/site-packages");
        Directory.Delete(emptyBase);
        try{await Bad(NewPin(),"missing precreated expected directory").ConfigureAwait(false);}
        finally{Directory.CreateDirectory(emptyBase);RefreshPrefix();}
        var movedRoot=abortedRoot+".fixture-moved";Directory.Move(abortedRoot,movedRoot);Directory.CreateSymbolicLink(abortedRoot,movedRoot);
        try{await Bad(NewPin(),"same-tree root reparse alias").ConfigureAwait(false);}
        finally{Directory.Delete(abortedRoot);Directory.Move(movedRoot,abortedRoot);RefreshPrefix();}
        var caseAlias=Path.Combine(Path.GetDirectoryName(last)!,Path.GetFileName(last).ToUpperInvariant());
        var rename=last+".rename";
        await LeafMutation(()=>{File.Move(last,rename);File.Move(rename,caseAlias);},()=>{File.Move(caseAlias,rename);File.Move(rename,last);},"ordinal case change").ConfigureAwait(false);
        var marker=Path.Combine(journalRoot,"prepared-director-runtime-in-progress.json");var flux=Path.Combine(journalRoot,"flux-draft-in-progress.json");
        foreach(var path in new[]{marker,flux})
        {File.WriteAllText(path,"invented current marker");try{await Bad(NewPin(),"current marker or flux held").ConfigureAwait(false);}finally{File.Delete(path);}}
        var previous=Directory.GetFiles(journalRoot,"*.submission.json").ToHashSet(StringComparer.Ordinal);
        journal.Save(new ProductionSubmission("synthetic-abort-pending","synthetic-task",Digest("pending-plan"),Digest("pending-graph"),"Submitting",null));
        var pending=Directory.GetFiles(journalRoot,"*.submission.json").Single(path=>!previous.Contains(path));
        try{await Bad(NewPin(),"pending existing journal").ConfigureAwait(false);}finally{File.Delete(pending);}
        using(var blockedGpu=new FileStream(Path.Combine(journalRoot,"gpu.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            await Bad(NewPin(),"real temp GPU lock conflict").ConfigureAwait(false);
        foreach(var pid in new[]{OldParent,OldChild,RecoveryParent,AbortedParent})
        {
            live=pid;try{await Bad(NewPin(),"live old identity").ConfigureAwait(false);}finally{live=0;}
            busy=pid;try{await Bad(NewPin(),"historic endpoint busy").ConfigureAwait(false);}finally{busy=0;}
        }
        SmokeAssert.True(!File.Exists(continuationUse)&&!Directory.Exists(fresh),"read-only holds create no use/root");
        // New consumption namespace is bounded and canonical, including orphan
        // receipts from a different run. Valid unrelated profiles are unaffected.
        const string otherRun="30000000-0000-4000-8000-000000000253";
        var otherConsumer=Path.Combine(journalRoot,UsePrefix+otherRun+".intent.json");
        JsonObject Consumer(string profile)=>new(){["schema"]="picotoopet.prepared-director-installed-abort-continuation-use/1",
            ["state"]="CANDIDATE_ABORT_CONTINUATION_RESERVED_NO_AUTHORITY",["predecessor_run_id"]=otherRun,["consumed_use_sha256"]=Digest("other-consumed"),
            ["aborted_outer_receipt_sha256"]=Digest("other-outer"),["continuation_pin_sha256"]=Digest("other-pin"),["profile_manifest_sha256"]=profile,
            ["build_sha256"]=Digest("other-build"),["fresh_run_root"]=Path.Combine(root,"installed-abort-continuation-"+Digest("other-consumed"),"candidate-run"),
            ["candidate_only"]=true,["no_post"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false};
        File.WriteAllText(otherConsumer,"invented malformed");
        try{await Bad(NewPin(),"malformed new consumer cannot be ignored").ConfigureAwait(false);Write(otherConsumer,Consumer(profileSha));
            await Bad(NewPin(),"same profile other-run retained continuation consumer").ConfigureAwait(false);
            Write(otherConsumer,Consumer(Digest("other-independent-profile")));await Open(NewPin()).ConfigureAwait(false);}
        finally{File.Delete(otherConsumer);}
        // A late failed observation permanently poisons THAT lease. A new
        // read-only fixture lease is used for each independent test attempt.
        foreach(var late in new[]{"process","port","flux","pending","consumer"})
        {
            await Open(NewPin(),after:lease=>{
                var reserve=lease.GetType().GetMethod("ReserveAbortContinuation",BindingFlags.NonPublic|BindingFlags.Instance)!;
                string? pendingLeaf=null;
                if(late=="process")live=AbortedParent;
                else if(late=="port")busy=AbortedParent;
                else if(late=="flux")File.WriteAllText(flux,"invented late flux");
                else if(late=="consumer")Write(otherConsumer,Consumer(profileSha));
                else
                {
                    var before=Directory.GetFiles(journalRoot,"*.submission.json").ToHashSet(StringComparer.Ordinal);
                    journal.Save(new ProductionSubmission("synthetic-abort-late-pending","synthetic-task",Digest("late-plan"),Digest("late-graph"),"Submitting",null));
                    pendingLeaf=Directory.GetFiles(journalRoot,"*.submission.json").Single(path=>!before.Contains(path));
                }
                try{Deny(()=>{reserve.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late reserve guard: "+late).GetAwaiter().GetResult();}
                finally{live=busy=0;if(late=="flux")File.Delete(flux);if(late=="consumer")File.Delete(otherConsumer);if(pendingLeaf is not null)File.Delete(pendingLeaf);}
                SmokeAssert.True(!File.Exists(continuationUse),"late reserve denial leaves no new intent");
            }).ConfigureAwait(false);
        }
        await Open(NewPin(),after:lease=>{
            var current=lease.GetType().GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
            live=AbortedParent;try{Deny(()=>{current.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"late exact identity after earlier pass").GetAwaiter().GetResult();}finally{live=0;}
        }).ConfigureAwait(false);
        await Open(NewPin(),afterWithGpu:(lease,gpu)=>{
            SmokeAssert.Equal(AbortedCreation,observed[AbortedParent],"actual aborted parent FILETIME bound");
            SmokeAssert.Equal(PreviousCreation,observed[OldParent],"actual earlier installed parent FILETIME bound");
            SmokeAssert.True(observed.ContainsKey(OldChild)&&observed.ContainsKey(RecoveryParent)&&observed.ContainsKey(17002),"all earlier typed identities retained");
            var current=lease.GetType().GetMethod("RequireSuccessorPreStartCurrent",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var reserve=lease.GetType().GetMethod("ReserveAbortContinuation",BindingFlags.NonPublic|BindingFlags.Instance)!;
            Deny(()=>{File.WriteAllBytes(last,[9]);return Task.CompletedTask;},"retained prefix held against write").GetAwaiter().GetResult();
            reserve.Invoke(lease,[CancellationToken.None]);
            SmokeAssert.True(File.Exists(continuationUse)&&!Directory.Exists(fresh),"durable one-use reservation before new mirror");
            current.Invoke(lease,[CancellationToken.None]); // same lease, own reservation is valid
            var raw=File.ReadAllBytes(continuationUse);var reservedSha=Hash(raw);
            Deny(()=>{File.WriteAllBytes(continuationUse,[9]);return Task.CompletedTask;},"own continuation durable file held").GetAwaiter().GetResult();
            // The exact reserved owner can pass only its own Prepared and StartIssued
            // marker at the actual lifecycle calls. No child/process is started here.
            using(var unrelated=journal.BeginPreparedDirectorRuntime(gpu,"30000000-0000-4000-8000-000000000254",profileSha,null))
            {
                var foreignBytes=File.ReadAllBytes(marker);
                Deny(()=>{journal.RequireInstalledAbortContinuation(gpu,profileSha,predecessor,useSha,reservedSha);return Task.CompletedTask;},
                    "foreign Prepared marker after reserve cannot be assumed own").GetAwaiter().GetResult();
                SmokeAssert.True(foreignBytes.AsSpan().SequenceEqual(File.ReadAllBytes(marker)),"foreign marker never edited");
            }
            using(var owned=journal.BeginPreparedDirectorRuntime(gpu,"30000000-0000-4000-8000-000000000255",profileSha,null))
            {
                var bind=lease.GetType().GetMethod("BindAbortContinuationIntent",BindingFlags.NonPublic|BindingFlags.Instance)!;
                bind.Invoke(lease,[owned,CancellationToken.None]);current.Invoke(lease,[CancellationToken.None]);
                SmokeAssert.Equal("Prepared",Text(Read(marker),"Phase"),"exact own Prepared accepted");
                var preparedRaw=File.ReadAllBytes(marker);
                (string Field,JsonNode Value)[] mutations=[("RunId",JsonValue.Create("30000000-0000-4000-8000-000000000256")!),
                    ("ManifestSha256",JsonValue.Create(Digest("wrong-marker-profile"))!),("RevisionDigest",JsonValue.Create(Digest("wrong-revision"))!),
                    ("Pid",JsonValue.Create(19001)!),("CreationFiletime",JsonValue.Create(AbortedCreation+100)!),("Phase",JsonValue.Create("StartIssued")!)];
                foreach(var mutation in mutations)
                {
                    var forged=Read(marker);forged[mutation.Field]=mutation.Value;Write(marker,forged);
                    try{Deny(()=>{journal.RequireInstalledAbortContinuation(gpu,profileSha,predecessor,useSha,reservedSha,owned);return Task.CompletedTask;},
                        "mismatched raw marker field is not same owner: "+mutation.Field).GetAwaiter().GetResult();}
                    finally{File.WriteAllBytes(marker,preparedRaw);}
                }
                owned.MarkStartIssued();current.Invoke(lease,[CancellationToken.None]);
                SmokeAssert.Equal("StartIssued",Text(Read(marker),"Phase"),"exact own StartIssued accepted");
                // Actual journal CAS with invented fixture identity, not a process or verified runtime claim.
                owned.RecordOwnedProcess(19001,AbortedCreation+100);
                Deny(()=>{journal.RequireInstalledAbortContinuation(gpu,profileSha,predecessor,useSha,reservedSha,owned);return Task.CompletedTask;},
                    "OwnedWaiting never accepted by prestart exception").GetAwaiter().GetResult();
                owned.CompleteAfterVerifiedStop();
                SmokeAssert.True(!File.Exists(marker),"synthetic same-owner journal cleanup only");
            }
            Deny(()=>{reserve.Invoke(lease,[CancellationToken.None]);return Task.CompletedTask;},"cannot reserve twice").GetAwaiter().GetResult();
            SmokeAssert.True(raw.AsSpan().SequenceEqual(File.ReadAllBytes(continuationUse)),"immutable new reservation");
        }).ConfigureAwait(false);
        var reserved=Read(continuationUse);SmokeAssert.Equal(useSha,Text(reserved,"consumed_use_sha256"),"exact original consumption retained");
        SmokeAssert.Equal(HashFile(outerPath),Text(reserved,"aborted_outer_receipt_sha256"),"bound actual failed predecessor outer");
        SmokeAssert.Equal(HashFile(pinPath),Text(reserved,"continuation_pin_sha256"),"bound new approved pin");
        SmokeAssert.Equal(fresh,Text(reserved,"fresh_run_root"),"distinct deterministic target");
        SmokeAssert.Equal(profileSha,Text(reserved,"profile_manifest_sha256"),"same validated profile");
        SmokeAssert.Equal(build,Text(reserved,"build_sha256"),"new actual executable");
        SmokeAssert.True(reserved["candidate_only"]!.GetValue<bool>()&&reserved["no_post"]!.GetValue<bool>()&&Authority.All(field=>!reserved[field]!.GetValue<bool>()),
            "one-use continuation never grants production authority");
        await Bad(NewPin(),"consumed continuation cannot replay even with no target").ConfigureAwait(false);
        await Bad(NewPin(Path.Combine(root,"third-fallback")),"no alternate or third continuation",target:Path.Combine(root,"third-fallback")).ConfigureAwait(false);
        // Retained new consumer alone forbids the original admission even if
        // older archive/use files are removed out-of-band in this TEMP fixture.
        var rawArchive=File.ReadAllBytes(archivePath);var rawArchiveIntent=File.ReadAllBytes(archiveIntentPath);
        File.Delete(archivePath);File.Delete(archiveIntentPath);File.Delete(usePath);
        try{await denyOldInitial().ConfigureAwait(false);}
        finally{File.WriteAllBytes(archivePath,rawArchive);File.WriteAllBytes(archiveIntentPath,rawArchiveIntent);File.WriteAllBytes(usePath,originalUse);}
        // Old recovered entry must encounter the new consumer gate (not fail
        // early on the existing old target). Move ONLY the synthetic fixture.
        File.Delete(usePath);var heldPartial=abortedRoot+".fixture-archived";Directory.Move(abortedRoot,heldPartial);
        try{await denyOldRecovered().ConfigureAwait(false);}
        finally{Directory.Move(heldPartial,abortedRoot);File.WriteAllBytes(usePath,originalUse);}
        await allowOtherProfile().ConfigureAwait(false);
        SmokeAssert.True(originalUse.AsSpan().SequenceEqual(File.ReadAllBytes(usePath))&&HashFile(successorPinPath)==oldPinSha
            &&!File.Exists(marker)&&!File.Exists(flux)&&!Directory.Exists(fresh)&&HashFile(last)==plan[count-1].Sha,"old use/partial retained and no new runtime state");
    }
}
