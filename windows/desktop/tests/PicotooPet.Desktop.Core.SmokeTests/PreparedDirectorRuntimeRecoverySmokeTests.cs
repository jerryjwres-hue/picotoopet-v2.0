using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Invented candidate-only failure/receipt facts and actual temp journal bytes.
/// No real marker, process, GPU, runtime, Core, key, media or recovery invocation.</summary>
internal static class PreparedDirectorRuntimeRecoverySmokeTests
{
    private const string RunId="30000000-0000-4000-8000-000000000099";
    private const int Parent=11001,Child=11002;
    private const long ParentCreation=134000000000000000,ChildCreation=134000000000010000;
    private const int HResult=unchecked((int)0x80131501);
    private const string MarkerName="prepared-director-runtime-in-progress.json";
    private const string ArchiveName="prepared-director-runtime-reconciled-"+RunId+".marker.json";
    private const string ReceiptName="prepared-director-runtime-reconciled-"+RunId+".receipt.json";
    private static readonly string[] DeniedTrueFields=["forced_stop","runtime_uncertainty_marker_absent","enrollment_allowed","runtime_readiness_verified","render_or_post_allowed"];
    private static readonly string[] DeniedFalseFields=["verified_child_marker","parent_exited","child_exited","protected_unchanged","official_payload_unchanged",
        "fixed_ports_idle","no_normal_product_after","authorized_scope_no_install_core_key_project_media_or_post","sampling_not_sandbox"];
    private static Type? _guard;
    private static MethodInfo? _record,_first,_parse,_reconcile,_classify,_startup;
    private sealed record Fixture(JsonObject Outer,JsonObject Parent,JsonObject Diagnostic,string MarkerSha);

    internal static void Run()
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        _guard=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeGuardEvidence");
        _record=_guard?.GetMethod("Record",BindingFlags.NonPublic|BindingFlags.Instance);
        _first=_guard?.GetMethod("CopyFirst",BindingFlags.NonPublic|BindingFlags.Instance);
        _parse=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeRecoveryProof")?
            .GetMethod("Parse",BindingFlags.NonPublic|BindingFlags.Static);
        _reconcile=typeof(ProductionSubmissionJournal).GetMethod("ReconcilePreparedDirectorCandidateRuntime",BindingFlags.NonPublic|BindingFlags.Instance);
        SmokeAssert.True(_record is not null && _first is not null && _parse is not null && _reconcile is not null,
            "PREPARED_DIRECTOR_RUNTIME_RECOVERY_RED: first failure or candidate recovery absent");
        var program=desktop.GetType("PicotooPet.Desktop.Program")!;
        _classify=program.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static);
        _startup=program.GetMethod("TryRunPreparedDirectorRuntimeRecoveryStartup",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_classify is not null && _startup is not null,"PREPARED_DIRECTOR_RUNTIME_RECOVERY_RED: exact early recovery route absent");
        CheckGuard();
        var root=Path.Combine(Path.GetFullPath(Path.GetTempPath()),"PicotooPet-R9-runtime-recovery-synthetic-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{CheckProof();CheckJournal(root);CheckStartup(root);CheckReuseStartup(root);}
        finally
        {
            if(Directory.Exists(root) && Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && Path.GetFileName(root).StartsWith("PicotooPet-R9-runtime-recovery-synthetic-",StringComparison.Ordinal)
                && (File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }
    private static string Pin(string label)=>label=="manifest"&&PreparedDirectorInstalledAbortContinuationSmokeTests.Active
        ?PreparedDirectorInstalledAbortContinuationSmokeTests.OriginalManifestDigest:ProductionSubmissionJournal.Hash("invented-recovery-"+label);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Raw(JsonNode node)=>CanonicalJson.Serialize(node);
    private static void Deny(Action action,string reason)
    {
        try{action();}
        catch(Exception error)when(error is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or ObjectDisposedException){return;}
        catch(TargetInvocationException error)when(error.InnerException is InvalidDataException or ProductionWorkerException or IOException or UnauthorizedAccessException or ObjectDisposedException){return;}
        throw new InvalidOperationException("RUNTIME_RECOVERY_ACCEPTED_INVALID: "+reason);
    }

    private static void CheckGuard()
    {
        object New()=>Activator.CreateInstance(_guard!,nonPublic:true)!;
        void Record(object guard,string stage,JsonObject? facts)=>_record!.Invoke(guard,[stage,HResult,facts]);
        JsonObject? First(object guard)=>(JsonObject?)_first!.Invoke(guard,null);
        var g=New();SmokeAssert.True(First(g) is null,"missing actual first failure remains absent");
        var facts=new JsonObject{["job_active"]=1,["job_total"]=2,["job_limit_terminated"]=1};
        Record(g,"job_accounting",facts);facts["job_total"]=99;
        Record(g,"module_scope",new JsonObject{["observed_path"]=@"C:\synthetic\unknown.dll",["module_count"]=3});
        var first=First(g)!;
        SmokeAssert.Equal("job_accounting",first["stage"]!.GetValue<string>(),"first failed substage immutable");
        SmokeAssert.Equal(HResult,first["hresult"]!.GetValue<int>(),"actual numeric HRESULT");
        SmokeAssert.Equal(2,first["facts"]!["job_total"]!.GetValue<int>(),"actual counters copied before caller mutations");
        first["facts"]!["job_total"]=88;
        SmokeAssert.Equal(2,First(g)!["facts"]!["job_total"]!.GetValue<int>(),"private diagnostic copies cannot mutate first evidence");
        g=New();Record(g,"module_scope",new JsonObject{["observed_path"]=@"C:\synthetic\unknown.dll",["module_count"]=3});
        SmokeAssert.Equal(@"C:\synthetic\unknown.dll",First(g)!["facts"]!["observed_path"]!.GetValue<string>(),"bounded actual unknown path only private observation");
        g=New();Record(g,"child_identity",new JsonObject{["observed_pid"]=454,["observed_parent_pid"]=Child,["observed_basename"]="synthetic-child.exe"});
        SmokeAssert.Equal(454,First(g)!["facts"]!["observed_pid"]!.GetValue<int>(),"actual observed child identity not fabricated");
        g=New();Record(g,"endpoint_tcp",new JsonObject{["endpoint_owner"]=Child,["endpoint_local_port"]=8190,["endpoint_remote_port"]=443,
            ["endpoint_state"]=5,["endpoint_local_loopback"]=true,["endpoint_remote_loopback"]=false});
        SmokeAssert.True(First(g)!["facts"]!["endpoint_remote_loopback"]!.GetValue<bool>()==false,"actual bounded endpoint shape not authority");
        Deny(()=>Record(New(),"arbitrary",null),"unknown guard substage");
        Deny(()=>Record(New(),"job_accounting",new JsonObject{["raw_error"]="arbitrary private exception text"}),"raw untrusted exception body");
        Deny(()=>Record(New(),"job_accounting",new JsonObject{["job_total"]=true}),"strict numeric counter");
        Deny(()=>Record(New(),"job_accounting",new JsonObject{["job_active"]=-1}),"negative counter");
        Deny(()=>Record(New(),"module_scope",new JsonObject{["observed_path"]=new string('x',4097)}),"overlong private identity");
        Deny(()=>Record(New(),"module_scope",new JsonObject{["observed_path"]="bad\npath"}),"control characters in private identity");
        Deny(()=>Record(New(),"endpoint_tcp",new JsonObject{["endpoint_remote_port"]=65536}),"invalid port");
    }

    private static Fixture MakeProof(string markerSha)
    {
        var diagnostic=new JsonObject{["schema"]="picotoopet.prepared-director-runtime-diagnostic/1",["candidate_only"]=true,
            ["stage"]="listener",["clean_stop_verified"]=false,["guard_failed"]=true,["hresult"]=HResult,
            ["stdout_characters"]=0,["stderr_characters"]=24,["stdout_truncated"]=false,["stderr_truncated"]=false,
            ["no_post"]=true,["enrollment_allowed"]=false};
        var summary=new JsonObject{["stage"]="listener",["clean_stop_verified"]=false,["guard_failed"]=true,["hresult"]=HResult,
            ["stdout_characters"]=0,["stderr_characters"]=24,["stdout_truncated"]=false,["stderr_truncated"]=false};
        var parent=new JsonObject{["pid"]=Parent,["creation_filetime"]=ParentCreation,["mode"]="--p0-prepared-runtime-candidate",["exe_sha256"]=Pin("build")};
        var outer=new JsonObject{["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_CANDIDATE",["state"]="HELD",
            ["source"]=new string('a',40),["github_run_id"]="1234567",["build_sha256"]=Pin("build"),["manifest_sha256"]=Pin("manifest"),
            ["own_parent_pid"]=Parent,["own_child_pid"]=Child,["child_creation_filetime"]=ChildCreation,["runtime_run_id"]=RunId,
            ["marker_phase_last"]="OwnedWaiting",["sample_count"]=10,["child_samples"]=3,["listener_samples"]=0,["parent_endpoint_samples"]=0,
            ["verified_child_marker"]=true,["parent_exited"]=true,["child_exited"]=true,["unexpected_processes"]=new JsonArray(),
            ["remaining_child_count"]=0,["exit_code"]=3,["forced_stop"]=false,["elapsed_ms"]=5000,["protected_count"]=40,
            ["protected_unchanged"]=true,["official_payload_unchanged"]=true,["fixed_ports_idle"]=true,
            ["runtime_uncertainty_marker_absent"]=false,["no_normal_product_after"]=true,["observation_sha256"]=null,
            ["diagnostic_sha256"]=Hash(Raw(diagnostic)),["python_module_observation_sha256"]=null,["diagnostic_summary"]=summary,
            ["entry_failure_fixed"]=new JsonObject{["stage"]="owned_runtime",["hresult_hex"]="80131501"},
            ["authorized_scope_no_install_core_key_project_media_or_post"]=true,["enrollment_allowed"]=false,["runtime_readiness_verified"]=false,
            ["render_or_post_allowed"]=false,["sampling_not_sandbox"]=true,
            ["failure"]=new JsonObject{["stage"]="actual_candidate_receipt",["code"]="R9_CANDIDATE_OBSERVATION_NOT_COMPLETE",["hresult"]=HResult}};
        return new(outer,parent,diagnostic,markerSha);
    }
    private static object Parse(Fixture f,string? outerSha=null,string? parentSha=null)
    {
        var outer=Raw(f.Outer);var parent=Raw(f.Parent);var diagnostic=Raw(f.Diagnostic);
        return _parse!.Invoke(null,[outer,outerSha??Hash(outer),parent,parentSha??Hash(parent),diagnostic,f.MarkerSha])!;
    }
    private static void CheckProof()
    {
        var valid=MakeProof(Pin("marker"));SmokeAssert.True(Parse(valid) is not null,"exact local candidate-only recovery proof shape");
        Deny(()=>Parse(valid,outerSha:Pin("wrong")),"actual outer bytes SHA mismatch");
        Deny(()=>Parse(valid,parentSha:Pin("wrong")),"actual parent bytes SHA mismatch");
        foreach(var key in DeniedTrueFields){var f=MakeProof(Pin("marker"));f.Outer[key]=true;Deny(()=>Parse(f),"forbidden true "+key);}
        foreach(var key in DeniedFalseFields){var f=MakeProof(Pin("marker"));f.Outer[key]=false;Deny(()=>Parse(f),"missing actual evidence "+key);}
        void Changed(string field,JsonNode? value)
        {
            var f=MakeProof(Pin("marker"));f.Outer[field]=value;Deny(()=>Parse(f),"altered "+field);
        }
        Changed("state","OBSERVED_PENDING_INDEPENDENT_REVIEW");Changed("marker_phase_last","StartIssued");
        Changed("own_parent_pid",Child);Changed("own_child_pid",Parent);Changed("child_creation_filetime",ParentCreation-1);
        Changed("runtime_run_id",RunId+"x");
        Changed("unexpected_processes",new JsonArray(new JsonObject{["pid"]=123}));Changed("remaining_child_count",1);
        Changed("listener_samples",1);Changed("parent_endpoint_samples",1);Changed("child_samples",0);
        Changed("protected_count",39);Changed("exit_code",0);Changed("observation_sha256",Pin("not-held"));
        Changed("python_module_observation_sha256",Pin("not-held"));Changed("sample_count",true);
        Changed("diagnostic_sha256",Pin("wrong"));Changed("marker_phase_last","Prepared");Changed("extra_field","unknown");
        var wrong=MakeProof(Pin("marker"));wrong.Parent["creation_filetime"]=ChildCreation+1;Deny(()=>Parse(wrong),"parent predates child");
        wrong=MakeProof(Pin("marker"));wrong.Parent["exe_sha256"]=Pin("other");Deny(()=>Parse(wrong),"actual prior parent build matches outer");
        wrong=MakeProof(Pin("marker"));wrong.Diagnostic["guard_failed"]=false;wrong.Outer["diagnostic_sha256"]=Hash(Raw(wrong.Diagnostic));Deny(()=>Parse(wrong),"no prior guard failure fabricated");
        wrong=MakeProof(Pin("marker"));wrong.Outer["diagnostic_summary"]!["stderr_characters"]=77;Deny(()=>Parse(wrong),"actual diagnostic summary inconsistent");
        wrong=MakeProof(Pin("marker"));wrong.Diagnostic["hresult"]=0;wrong.Outer["diagnostic_summary"]!["hresult"]=0;
        wrong.Outer["diagnostic_sha256"]=Hash(Raw(wrong.Diagnostic));Deny(()=>Parse(wrong),"zero success HRESULT cannot represent the exact prior failed guard");
        wrong=MakeProof(Pin("marker"));wrong.Outer["failure"]!["code"]="OTHER";Deny(()=>Parse(wrong),"unknown prior failure not recoverable");
        wrong=MakeProof(Pin("marker"));wrong.Outer["entry_failure_fixed"]!["stage"]="private_snapshot";Deny(()=>Parse(wrong),"prestart failure not this owned recovery");
        var badRaw=Raw(valid.Outer);var duplicate=System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(badRaw).Replace("\"state\":\"HELD\"","\"state\":\"HELD\",\"state\":\"HELD\"",StringComparison.Ordinal));
        try{_parse!.Invoke(null,[duplicate,Hash(duplicate),Raw(valid.Parent),Hash(Raw(valid.Parent)),Raw(valid.Diagnostic),valid.MarkerSha]);}
        catch(TargetInvocationException error)when(error.InnerException is System.Text.Json.JsonException){return;}
        throw new InvalidOperationException("RUNTIME_RECOVERY_ACCEPTED_INVALID: duplicate receipt field");
    }

    // New closed reuse failure only. All identities below are invented, and the archive
    // and marker operations use one actual temporary journal, never the live default root.
    internal static void RunReuseRecovery(bool forCleanStopSuccessor=false,bool forDiagnosticHistory=false)
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        var proof=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeRecoveryProof");
        var parseReuse=proof?.GetMethod("ParseReuse",BindingFlags.NonPublic|BindingFlags.Static);
        _parse=proof?.GetMethod("Parse",BindingFlags.NonPublic|BindingFlags.Static);
        _reconcile=typeof(ProductionSubmissionJournal).GetMethod("ReconcilePreparedDirectorCandidateRuntime",BindingFlags.NonPublic|BindingFlags.Instance);
        SmokeAssert.True(parseReuse is not null && _parse is not null && _reconcile is not null,
            "PREPARED_DIRECTOR_REUSE_RECOVERY_RED: exact reuse failure proof absent");
        const string reuseRun="30000000-0000-4000-8000-000000000101";
        const int reuseParent=12001,reuseChild=12002,recoveryParent=11501;
        const long recoveryCreation=134000000000020000,reuseParentCreation=134000000000030000,reuseChildCreation=134000000000040000;
        const int canceled=unchecked((int)0x8013153b);
        var root=Path.Combine(Path.GetFullPath(Path.GetTempPath()),"PicotooPet-R9-reuse-recovery-synthetic-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var journalRoot=forCleanStopSuccessor?Path.Combine(root,"journal"):root;
            var journal=new ProductionSubmissionJournal(journalRoot);var markerPath=Path.Combine(journalRoot,MarkerName);
            var priorModule=@"C:\synthetic\exact-host-module.dll";
            if(forCleanStopSuccessor)
                priorModule=PreparedDirectorCleanStopSuccessorSmokeTests.CreateSyntheticModule(desktop,root);
            if(PreparedDirectorInstalledAbortContinuationSmokeTests.Active)
                PreparedDirectorInstalledAbortContinuationSmokeTests.InitializeManifest(Path.GetDirectoryName(Path.GetDirectoryName(priorModule)!)!);
            void Current()=>SmokeAssert.True(journal.Pending(pruneSettled:false).Count==0,"callback outside journal lock");
            using(var gpu=journal.AcquireGpu())
            using(var intent=journal.BeginPreparedDirectorRuntime(gpu,RunId,Pin("manifest"),null))
            {intent.MarkStartIssued();intent.RecordOwnedProcess(Child,ChildCreation);}
            var marker=File.ReadAllBytes(markerPath);var priorProof=MakeProof(Hash(marker));
            var old=Parse(priorProof);
            _reconcile!.Invoke(journal,[old,(Action)Current]);
            var archivePath=Path.Combine(journalRoot,ArchiveName);var intentPath=Path.Combine(journalRoot,ReceiptName);
            var oldArchive=File.ReadAllBytes(archivePath);var oldIntent=File.ReadAllBytes(intentPath);
            SmokeAssert.True(marker.AsSpan().SequenceEqual(oldArchive),"prior actual archived byte identity");
            var priorRecovery=new JsonObject{
                ["scope"]="R9_OFFICIAL_EXACT_CANDIDATE_RECOVERY",["state"]="ARCHIVED_PENDING_INDEPENDENT_REVIEW",
                ["source"]=new string('b',40),["github_run_id"]="1234568",["build_sha256"]=Pin("reuse-build"),
                ["manifest_sha256"]=Pin("manifest"),["prior_run_id"]=RunId,
                ["prior_outer_receipt_sha256"]=Hash(Raw(priorProof.Outer)),["prior_parent_receipt_sha256"]=Hash(Raw(priorProof.Parent)),
                ["prior_diagnostic_sha256"]=Hash(Raw(priorProof.Diagnostic)),["prior_marker_sha256"]=Hash(oldArchive),
                ["own_parent_pid"]=recoveryParent,["own_parent_creation_filetime"]=recoveryCreation,["sample_count"]=2,
                ["exit_code"]=0,["forced_stop"]=false,["parent_exited"]=true,["unexpected_processes"]=new JsonArray(),
                ["remaining_child_count"]=0,["protected_count"]=40,["protected_unchanged"]=true,["official_payload_unchanged"]=true,
                ["fixed_ports_idle"]=true,["prior_identities_absent"]=true,["runtime_uncertainty_marker_absent"]=true,
                ["archive_marker_sha256"]=Hash(oldArchive),["archive_intent_sha256"]=Hash(oldIntent),["archive_verified"]=true,
                ["prior_guard_failed"]=true,["prior_clean_stop_verified"]=false,["no_post"]=true,
                ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
                ["failure"]=null,["entry_failure_fixed"]=null,["elapsed_ms"]=800};
            var recoveryRaw=Raw(priorRecovery);
            using(var gpu=journal.AcquireGpu())
            using(var intent=journal.BeginPreparedDirectorRuntime(gpu,reuseRun,Pin("manifest"),null))
            {intent.MarkStartIssued();intent.RecordOwnedProcess(reuseChild,reuseChildCreation);}
            var newMarker=File.ReadAllBytes(markerPath);

            Fixture Reuse()
            {
                var f=MakeProof(Hash(newMarker));
                f.Outer["scope"]="R9_OFFICIAL_ISOLATED_CONTROLLED_RUNTIME_REUSE";
                f.Outer["source"]=new string('b',40);f.Outer["github_run_id"]="1234568";f.Outer["build_sha256"]=Pin("reuse-build");
                f.Outer["prior_recovery_receipt_sha256"]=Hash(recoveryRaw);f.Outer["prior_archive_marker_sha256"]=Hash(oldArchive);
                f.Outer["prior_archive_intent_sha256"]=Hash(oldIntent);f.Outer["prior_archive_unchanged"]=true;f.Outer["snapshot_reuse_requested"]=true;
                f.Outer["own_parent_pid"]=reuseParent;f.Outer["own_child_pid"]=reuseChild;f.Outer["child_creation_filetime"]=reuseChildCreation;
                f.Outer["runtime_run_id"]=reuseRun;f.Outer["exit_code"]=null;f.Outer["entry_failure_fixed"]=null;
                f.Outer["failure"]=new JsonObject{["stage"]="watchdog",["code"]="R9_OWN_PARENT_IDENTITY_CHANGED",["hresult"]=HResult};
                f.Parent["pid"]=reuseParent;f.Parent["creation_filetime"]=reuseParentCreation;f.Parent["mode"]="--p0-prepared-runtime-candidate-reuse";
                f.Parent["exe_sha256"]=Pin("reuse-build");
                f.Diagnostic["hresult"]=canceled;f.Outer["diagnostic_summary"]!["hresult"]=canceled;
                f.Diagnostic["guard_first_failure"]=new JsonObject{["schema"]="picotoopet.prepared-director-guard-failure/1",["stage"]="module_scope",["hresult"]=HResult,
                    ["facts"]=new JsonObject{["creation_filetime"]=reuseChildCreation,["process_id"]=reuseChild,["job_active"]=1,["job_total"]=1,
                        ["job_active_limit"]=1,["job_limit_terminated"]=0,["job_limit_flags"]=8200,["module_count"]=6,
                        ["observed_path"]=priorModule}};
                f.Outer["diagnostic_summary"]!["guard_first_failure"]=new JsonObject{["stage"]="module_scope",["hresult"]=HResult,["fact_count"]=9};
                f.Outer["diagnostic_sha256"]=Hash(Raw(f.Diagnostic));
                return f;
            }
            object Read(Fixture f,byte[]? previous=null,byte[]? archive=null,byte[]? intent=null)
            {
                var o=Raw(f.Outer);var p=Raw(f.Parent);
                return parseReuse!.Invoke(null,[o,Hash(o),p,Hash(p),Raw(f.Diagnostic),f.MarkerSha,
                    previous??recoveryRaw,archive??oldArchive,intent??oldIntent])!;
            }
            var valid=Reuse();SmokeAssert.True(Read(valid) is not null,"actual null exit in precisely closed reuse failure proof");
            Deny(()=>Parse(valid),"old #775 parser remains closed");
            Deny(()=>Read(priorProof),"reuse parser cannot accept original candidate scope");
            void Changed(string field,JsonNode? value)
            {var f=Reuse();f.Outer[field]=value;Deny(()=>Read(f),"reuse altered "+field);}
            Changed("exit_code",0);Changed("exit_code",3);Changed("prior_archive_unchanged",false);
            Changed("snapshot_reuse_requested",false);Changed("prior_recovery_receipt_sha256",Pin("wrong-previous"));
            Changed("prior_archive_marker_sha256",Pin("wrong-archive"));Changed("prior_archive_intent_sha256",Pin("wrong-intent"));
            Changed("parent_exited",false);Changed("child_exited",false);Changed("fixed_ports_idle",false);
            Changed("verified_child_marker",false);Changed("forced_stop",true);Changed("listener_samples",1);
            Changed("parent_endpoint_samples",1);Changed("remaining_child_count",1);
            Changed("unexpected_processes",new JsonArray(new JsonObject{["pid"]=321}));
            Changed("runtime_readiness_verified",true);Changed("entry_failure_fixed",new JsonObject{["stage"]="owned_runtime",["hresult_hex"]="80131501"});
            var wrong=Reuse();wrong.Outer["failure"]!["code"]="R9_OTHER";Deny(()=>Read(wrong),"null exit only exact watchdog identity race");
            wrong=Reuse();wrong.Outer["failure"]!["stage"]="actual_candidate_receipt";Deny(()=>Read(wrong),"null exit cannot substitute ordinary failure code");
            wrong=Reuse();wrong.Diagnostic["guard_failed"]=false;wrong.Outer["diagnostic_summary"]!["guard_failed"]=false;
            wrong.Outer["diagnostic_sha256"]=Hash(Raw(wrong.Diagnostic));Deny(()=>Read(wrong),"actual prior strict guard failed");
            wrong=Reuse();wrong.Diagnostic["guard_first_failure"]!["facts"]!["process_id"]=reuseParent;
            wrong.Outer["diagnostic_sha256"]=Hash(Raw(wrong.Diagnostic));Deny(()=>Read(wrong),"first-failure child identity exact");
            wrong=Reuse();wrong.Diagnostic["guard_first_failure"]!["facts"]!["job_limit_terminated"]=1;
            wrong.Outer["diagnostic_sha256"]=Hash(Raw(wrong.Diagnostic));Deny(()=>Read(wrong),"contradictory observed strict job");
            wrong=Reuse();wrong.Outer["diagnostic_summary"]!["guard_first_failure"]!["fact_count"]=8;
            Deny(()=>Read(wrong),"actual bounded first-failure summary");
            wrong=Reuse();wrong.Diagnostic["guard_first_failure"]!["facts"]!["raw_error"]="unadmitted field";
            wrong.Outer["diagnostic_summary"]!["guard_first_failure"]!["fact_count"]=10;
            wrong.Outer["diagnostic_sha256"]=Hash(Raw(wrong.Diagnostic));Deny(()=>Read(wrong),"closed measured failure facts");
            wrong=Reuse();wrong.Outer["failure"]!["hresult"]=0;Deny(()=>Read(wrong),"no fabricated successful watchdog code");
            wrong=Reuse();wrong.Parent["creation_filetime"]=reuseChildCreation+1;Deny(()=>Read(wrong),"parent cannot postdate child");
            wrong=Reuse();var changedPrevious=priorRecovery.DeepClone().AsObject();changedPrevious["state"]="HELD";
            var rawPrevious=Raw(changedPrevious);wrong.Outer["prior_recovery_receipt_sha256"]=Hash(rawPrevious);
            Deny(()=>Read(wrong,previous:rawPrevious),"previous archive claimed but no verified old recovery");
            wrong=Reuse();var changedIntent=JsonNode.Parse(oldIntent)!.AsObject();changedIntent["prior_clean_stop_verified"]=true;
            var rawIntent=Raw(changedIntent);changedPrevious=priorRecovery.DeepClone().AsObject();changedPrevious["archive_intent_sha256"]=Hash(rawIntent);
            rawPrevious=Raw(changedPrevious);wrong.Outer["prior_recovery_receipt_sha256"]=Hash(rawPrevious);wrong.Outer["prior_archive_intent_sha256"]=Hash(rawIntent);
            Deny(()=>Read(wrong,previous:rawPrevious,intent:rawIntent),"self-consistent forged previous clean-stop claim");
            SmokeAssert.True(File.ReadAllBytes(markerPath).AsSpan().SequenceEqual(newMarker),"pure negative reuse checks do not alter marker");
            var verified=Read(valid);_reconcile!.Invoke(journal,[verified,(Action)Current]);
            var newArchive=Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+reuseRun+".marker.json");
            SmokeAssert.True(!File.Exists(markerPath)&&File.ReadAllBytes(newArchive).AsSpan().SequenceEqual(newMarker),"exact new candidate marker archive only");
            SmokeAssert.True(File.ReadAllBytes(archivePath).AsSpan().SequenceEqual(oldArchive)&&File.ReadAllBytes(intentPath).AsSpan().SequenceEqual(oldIntent),
                "prior actual archive and durable intent unchanged");

            // A subsequent candidate pin can select only the one path actually recorded
            // in the earlier diagnostic. Both outer and archived intent bind its bytes.
            var recoveryArchive=proof!.GetMethod("RequireArchivedRecovery",BindingFlags.NonPublic|BindingFlags.Static)!;
            var observedPath=proof.GetMethod("RequireReconciledReuseOuter",BindingFlags.NonPublic|BindingFlags.Static)!;
            var secondArchive=File.ReadAllBytes(newArchive);
            var secondIntent=File.ReadAllBytes(Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+reuseRun+".receipt.json"));
            var secondRecovery=priorRecovery.DeepClone().AsObject();
            secondRecovery["source"]=new string('c',40);secondRecovery["github_run_id"]="1234569";secondRecovery["build_sha256"]=Pin("later-build");
            secondRecovery["prior_run_id"]=reuseRun;secondRecovery["prior_marker_sha256"]=Hash(secondArchive);
            secondRecovery["archive_marker_sha256"]=Hash(secondArchive);secondRecovery["archive_intent_sha256"]=Hash(secondIntent);
            secondRecovery["prior_outer_receipt_sha256"]=Hash(Raw(valid.Outer));secondRecovery["prior_parent_receipt_sha256"]=Hash(Raw(valid.Parent));
            secondRecovery["prior_diagnostic_sha256"]=Hash(Raw(valid.Diagnostic));
            secondRecovery["own_parent_pid"]=13001;secondRecovery["own_parent_creation_filetime"]=reuseChildCreation+10000;
            object ReadArchive(JsonObject receipt,byte[] archivedIntent)
            {
                var raw=Raw(receipt);
                return recoveryArchive.Invoke(null,[raw,Hash(raw),secondArchive,archivedIntent])!;
            }
            var reconciled=ReadArchive(secondRecovery,secondIntent);
            var actual=(string)observedPath.Invoke(null,[Raw(valid.Outer),Raw(valid.Diagnostic),reconciled])!;
            SmokeAssert.Equal(priorModule,actual,"only exact prior first-failure observed path");
            var forgedDiagnostic=valid.Diagnostic.DeepClone().AsObject();
            forgedDiagnostic["guard_first_failure"]!["facts"]!["observed_path"]=@"C:\synthetic\other-host-module.dll";
            Deny(()=>observedPath.Invoke(null,[Raw(valid.Outer),Raw(forgedDiagnostic),reconciled]),"actual diagnostic bytes pinned by prior failure");
            var forgedIntent=JsonNode.Parse(secondIntent)!.AsObject();forgedIntent["diagnostic_sha256"]=Hash(Raw(forgedDiagnostic));
            var changedSecond=secondRecovery.DeepClone().AsObject();changedSecond["prior_diagnostic_sha256"]=Hash(Raw(forgedDiagnostic));
            var rawForgedIntent=Raw(forgedIntent);changedSecond["archive_intent_sha256"]=Hash(rawForgedIntent);
            var disagreement=ReadArchive(changedSecond,rawForgedIntent);
            Deny(()=>observedPath.Invoke(null,[Raw(valid.Outer),Raw(valid.Diagnostic),disagreement]),
                "self-consistent archive intent and recovery cannot disagree with prior outer diagnostic digest");
            if(forCleanStopSuccessor)
                PreparedDirectorCleanStopSuccessorSmokeTests.CheckAsync(journalRoot,journal,priorModule,secondRecovery,secondArchive,secondIntent,
                    Raw(valid.Outer),Raw(valid.Diagnostic),newArchive,Path.Combine(journalRoot,"prepared-director-runtime-reconciled-"+reuseRun+".receipt.json"),forDiagnosticHistory)
                    .GetAwaiter().GetResult();
        }
        finally
        {
            if(Directory.Exists(root)&&Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && Path.GetFileName(root).StartsWith("PicotooPet-R9-reuse-recovery-synthetic-",StringComparison.Ordinal)
                && (File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }

    private static void CheckJournal(string root)
    {
        (ProductionSubmissionJournal Journal,string Path,byte[] Raw) Create(string name,string? revision=null,int child=Child)
        {
            var path=Path.Combine(root,name);var journal=new ProductionSubmissionJournal(path);
            using(var gpu=journal.AcquireGpu())
            using(var intent=journal.BeginPreparedDirectorRuntime(gpu,RunId,Pin("manifest"),revision))
            {intent.MarkStartIssued();intent.RecordOwnedProcess(child,ChildCreation);}
            var marker=Path.Combine(path,MarkerName);return (journal,path,File.ReadAllBytes(marker));
        }
        void Recover(ProductionSubmissionJournal j,object proof,Action current)=>_reconcile!.Invoke(j,[proof,current]);
        void StillHeld((ProductionSubmissionJournal Journal,string Path,byte[] Raw) f)
        {
            SmokeAssert.True(File.ReadAllBytes(Path.Combine(f.Path,MarkerName)).AsSpan().SequenceEqual(f.Raw),"exact prior marker unchanged");
            SmokeAssert.True(!File.Exists(Path.Combine(f.Path,ArchiveName)) && !File.Exists(Path.Combine(f.Path,ReceiptName)),"no unapproved archive/receipt");
            Deny(()=>{using var unused=f.Journal.AcquireGpu();},"global prior marker still blocks GPU");
        }
        var livePath=Path.Combine(root,"active-gpu");var liveJournal=new ProductionSubmissionJournal(livePath);
        using(var liveGpu=liveJournal.AcquireGpu())
        {
            using(var liveIntent=liveJournal.BeginPreparedDirectorRuntime(liveGpu,RunId,Pin("manifest"),null))
            {liveIntent.MarkStartIssued();liveIntent.RecordOwnedProcess(Child,ChildCreation);}
            var liveRaw=File.ReadAllBytes(Path.Combine(livePath,MarkerName));var liveChecks=0;
            Deny(()=>Recover(liveJournal,Parse(MakeProof(Hash(liveRaw))),()=>liveChecks++),"actively owned GPU lease cannot be bypassed");
            SmokeAssert.Equal(0,liveChecks,"recovery never reaches current callback under conflicting actual lease");
            SmokeAssert.True(File.ReadAllBytes(Path.Combine(livePath,MarkerName)).AsSpan().SequenceEqual(liveRaw)
                && !File.Exists(Path.Combine(livePath,ArchiveName)) && !File.Exists(Path.Combine(livePath,ReceiptName)),"actual live lease marker retained");
        }
        var f=Create("wrong-marker");Deny(()=>Recover(f.Journal,Parse(MakeProof(Pin("wrong"))),static()=>{}),"wrong marker raw SHA");StillHeld(f);
        f=Create("not-candidate",Pin("revision"));Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),static()=>{}),"production-bound marker never candidate recovery");StillHeld(f);
        f=Create("wrong-child",child:Child+1);Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),static()=>{}),"actual marker child identity differs");StillHeld(f);
        f=Create("current-denied");var checks=0;Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),()=>{checks++;throw new InvalidDataException("synthetic current denial");}),"current scope denied");
        SmokeAssert.Equal(1,checks,"no final mutation after first current failure");StillHeld(f);
        f=Create("second-check");checks=0;Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),()=>{checks++;if(checks==2)throw new InvalidDataException("synthetic late denial");}),"late current scope denial");
        SmokeAssert.Equal(2,checks,"both current checks precede archive CAS");StillHeld(f);
        f=Create("pending-after-proof");f.Journal.Save(new ProductionSubmission("legacy-job","legacy-task",Pin("old-plan"),Pin("old-graph"),"Submitting",null));
        Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),static()=>{}),"unresolved other submission blocks reconciliation");StillHeld(f);
        f=Create("flux-after-proof");File.WriteAllText(Path.Combine(f.Path,"flux-draft-in-progress.json"),"synthetic prior unknown");
        Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),static()=>{}),"other runtime marker blocks reconciliation");StillHeld(f);
        f=Create("marker-tamper");var replacement="synthetic changed marker"u8.ToArray();checks=0;
        Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),()=>{checks++;if(checks==2)File.WriteAllBytes(Path.Combine(f.Path,MarkerName),replacement);}),"late exact marker CAS mismatch");
        SmokeAssert.True(File.ReadAllBytes(Path.Combine(f.Path,MarkerName)).AsSpan().SequenceEqual(replacement),"changed marker preserved; no delete");
        SmokeAssert.True(!File.Exists(Path.Combine(f.Path,ArchiveName)) && !File.Exists(Path.Combine(f.Path,ReceiptName)),"no archival of unknown marker");
        f=Create("archive-collision");var collision=Path.Combine(f.Path,ArchiveName);File.WriteAllText(collision,"unknown archive");
        Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),static()=>{}),"existing archive not overwritten");
        SmokeAssert.Equal("unknown archive",File.ReadAllText(collision),"unknown archive retained");SmokeAssert.True(File.Exists(Path.Combine(f.Path,MarkerName)),"marker held on archive collision");
        f=Create("receipt-collision");collision=Path.Combine(f.Path,ReceiptName);File.WriteAllText(collision,"unknown receipt");
        Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),static()=>{}),"existing receipt not overwritten");
        SmokeAssert.Equal("unknown receipt",File.ReadAllText(collision),"unknown receipt retained");SmokeAssert.True(File.Exists(Path.Combine(f.Path,MarkerName)),"marker held on receipt collision");
        f=Create("archive-move-blocked");
        using(var blocker=new FileStream(Path.Combine(f.Path,MarkerName),FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            Deny(()=>Recover(f.Journal,Parse(MakeProof(Hash(f.Raw))),static()=>{}),"actual marker rename denied by external read-only handle");
            SmokeAssert.True(File.ReadAllBytes(Path.Combine(f.Path,MarkerName)).AsSpan().SequenceEqual(f.Raw)
                && !File.Exists(Path.Combine(f.Path,ArchiveName)),"actual move failure never erases prior marker");
            if(File.Exists(Path.Combine(f.Path,ReceiptName)))
            {
                var intent=JsonNode.Parse(File.ReadAllBytes(Path.Combine(f.Path,ReceiptName)))!.AsObject();
                SmokeAssert.Equal("CANDIDATE_HOLD_ARCHIVE_INTENT",intent["state"]!.GetValue<string>(),"durable pre-move receipt never asserts completed archive");
            }
        }
        f=Create("valid");var proof=Parse(MakeProof(Hash(f.Raw)));checks=0;Recover(f.Journal,proof,()=>
        {
            SmokeAssert.Equal(0,f.Journal.Pending(pruneSettled:false).Count,"callback actual journal lock acquired outside recovery journal lock");
            checks++;
        });
        SmokeAssert.Equal(2,checks,"actual two current checks");
        SmokeAssert.True(!File.Exists(Path.Combine(f.Path,MarkerName)) && File.ReadAllBytes(Path.Combine(f.Path,ArchiveName)).AsSpan().SequenceEqual(f.Raw),"exact original marker archived not deleted");
        var receipt=JsonNode.Parse(File.ReadAllBytes(Path.Combine(f.Path,ReceiptName)))!.AsObject();
        SmokeAssert.Equal(Hash(f.Raw),receipt["marker_sha256"]!.GetValue<string>(),"durable receipt binds original marker raw SHA");
        SmokeAssert.Equal("CANDIDATE_HOLD_ARCHIVE_INTENT",receipt["state"]!.GetValue<string>(),"receipt durable before move; actual archive separately proves completion");
        SmokeAssert.True(receipt["prior_guard_failed"]!.GetValue<bool>() && !receipt["prior_clean_stop_verified"]!.GetValue<bool>()
            && !receipt["runtime_readiness_verified"]!.GetValue<bool>() && !receipt["enrollment_allowed"]!.GetValue<bool>()
            && !receipt["render_or_post_allowed"]!.GetValue<bool>(),"archival never claims previous clean job or new runtime authority");
        using(var gpu=f.Journal.AcquireGpu()){} // temporary lock only; no actual GPU.
        Deny(()=>Recover(f.Journal,proof,static()=>{}),"no repeat or generic reset");
        SmokeAssert.True(File.ReadAllBytes(Path.Combine(f.Path,ArchiveName)).AsSpan().SequenceEqual(f.Raw),"original archived bytes preserved");
    }

    private static void CheckReuseStartup(string root)
    {
        var snapshot=Path.Combine(root,"verified-snapshot");var fresh=Path.Combine(root,"new-run");var manifest=Path.Combine(root,"candidate.json");
        string[] args=["--p0-prepared-runtime-candidate-reuse",manifest,Pin("manifest"),snapshot,fresh];
        string Classify(string[] values)=>_classify!.Invoke(null,[values])!.ToString()!;
        SmokeAssert.Equal("PreparedRuntimeCandidateReuse",Classify(args),"exact candidate reuse mode only");
        foreach(var bad in new string[][]{
            [args[0]], [args[0],manifest,args[2],snapshot,snapshot], [args[0],manifest,args[2],snapshot,Path.Combine(snapshot,"nested")],
            [args[0],manifest,args[2],snapshot,@"\\server\share\run"], [args[0],manifest,args[2],snapshot,@"C:\synthetic\COM1"], [args[0],manifest,args[2],snapshot,@"C:\synthetic\..\run"], [args[0].ToUpperInvariant(),manifest,args[2],snapshot,fresh],
            [args[0],manifest,args[2],snapshot,fresh,"--p0-media-worker"]})
            SmokeAssert.Equal("Invalid",Classify(bad),"same/mixed/unsafe candidate reuse entry denied");
        var startup=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Program")!
            .GetMethod("TryRunPreparedDirectorRuntimeCandidateReuseStartup",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(startup is not null,"actual early same-EXE candidate reuse seam");
        var calls=0;int Start(string m,string sha,string retained,string newRoot)
        {
            calls++;SmokeAssert.Equal(manifest,m,"exact candidate manifest");SmokeAssert.Equal(args[2],sha,"approved manifest identity");
            SmokeAssert.Equal(snapshot,retained,"existing verified private code snapshot");SmokeAssert.Equal(fresh,newRoot,"distinct new media/cache root");return 31;
        }
        object?[] invocation=[args,(Func<string,string,string,string,int>)Start,0];
        SmokeAssert.True((bool)startup!.Invoke(null,invocation)!,"exact reuse route calls only scoped delegate");
        SmokeAssert.Equal(31,(int)invocation[2]!,"actual reuse route code");
        invocation=[new string[]{args[0],manifest},(Func<string,string,string,string,int>)Start,0];
        SmokeAssert.True(!(bool)startup.Invoke(null,invocation)! && calls==1,"invalid reuse never invokes startup");
    }
    private static void CheckStartup(string root)
    {
        var path=Path.Combine(root,"outer-acceptance-private.json");
        string[] args=["--p0-reconcile-prepared-runtime-candidate",path,Pin("receipt"),Pin("parent"),Pin("marker")];
        string Classify(string[] values)=>_classify!.Invoke(null,[values])!.ToString()!;
        SmokeAssert.Equal("PreparedRuntimeRecovery",Classify(args),"exact explicit candidate-only recovery before ordinary startup");
        foreach(var bad in new string[][]{
            [args[0]], [args[0],path,args[2],args[3],"not-sha"],[args[0].ToUpperInvariant(),path,args[2],args[3],args[4]],
            [args[0],path,args[2],args[3],args[4],"--p0-media-worker"],["--local-editorial-review",args[0],path,args[2],args[3],args[4]],
            [args[0],@"\\server\share\receipt.json",args[2],args[3],args[4]],[args[0],@"C:\synthetic\COM1.json",args[2],args[3],args[4]], [args[0],@"C:\synthetic\..\receipt.json",args[2],args[3],args[4]],[args[0],"relative.json",args[2],args[3],args[4]]})
            SmokeAssert.Equal("Invalid",Classify(bad),"mixed/unsafe recovery entry denied");
        SmokeAssert.Equal("Production",Classify([]),"ordinary startup remains unchanged");
        var calls=0;int Start(string receipt,string sha,string parentSha,string markerSha)
        {
            calls++;SmokeAssert.Equal(path,receipt,"selected outer receipt");SmokeAssert.Equal(args[2],sha,"exact approved receipt SHA");
            SmokeAssert.Equal(args[3],parentSha,"exact prior parent SHA");SmokeAssert.Equal(args[4],markerSha,"exact marker SHA");return 23;
        }
        object?[] invocation=[args,(Func<string,string,string,string,int>)Start,0];
        SmokeAssert.True((bool)_startup!.Invoke(null,invocation)!,"early recovery route called");SmokeAssert.Equal(23,(int)invocation[2]!,"actual explicit return code");
        invocation=[new string[]{args[0],"bad"},(Func<string,string,string,string,int>)Start,0];
        SmokeAssert.True(!(bool)_startup!.Invoke(null,invocation)! && calls==1,"invalid route never invokes recovery");
    }
}
