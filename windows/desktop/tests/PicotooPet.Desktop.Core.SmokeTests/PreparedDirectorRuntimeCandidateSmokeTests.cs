using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Real temporary ordinary file pins, snapshot bytes, fixed startup/mode and shared journal
/// marker. Interpreter/model/probe fixtures are structural bytes only; hosted PE header copies are never executed.
/// No runtime/process/GPU/renderer/keys/production, no actual project media.</summary>
internal static class PreparedDirectorRuntimeCandidateSmokeTests
{
    private const string Mode="--p0-prepared-runtime-candidate";
    private const string CandidateSchema="picotoopet.prepared-director-runtime-manifest/1";
    private const string Run="30000000-0000-4000-8000-000000000099";
    private static readonly string[] Roots=["comfy","models","probes","python","site_packages"];
    private static readonly string[] PythonImages=["python.exe","python3.dll","python313.dll","pythonw.exe","vcruntime140.dll","vcruntime140_1.dll"];
    private static readonly string[] ModelNames=["ltx-2.5-22b-distilled-transformer-bf16.safetensors","gemma4-12b-with-proj-ltx-2.5-bf16.safetensors",
        "ltx-2.5-video-vae-bf16.safetensors","ltx-2.5-audio-vae-bf16.safetensors"];
    private static readonly string[] ModelRoles=["transformer","text_encoder","video_vae","audio_vae"];
    private static readonly string[] ExtraModels=["ltx-2.5-duration-head-bf16.safetensors","ltx-2.5-latent-spatial-upscaler-x2-bf16-1.0.safetensors",
        "ltx-2.5-video-vae-conv-bf16.safetensors"];
    private static readonly string[] ImportOrder=["python/DLLs","python/Lib","python","comfy","site_packages"];
    private static readonly string[] InstalledBootstrapFlags=["-I","-S","-B","-c"];
    private static readonly string[] FixedFlags=["--offline","--disable-all-custom-nodes","--disable-api-nodes","--disable-auto-launch"];
    private static readonly (string Variable,string Directory)[] PrivateCaches=[
        ("CUDA_CACHE_PATH","cuda"),("TORCH_EXTENSIONS_DIR","torch-extensions"),("TORCHINDUCTOR_CACHE_DIR","torch-inductor"),
        ("TRITON_CACHE_DIR","triton"),("MPLCONFIGDIR","mpl")];
    private static MethodInfo? _open,_snapshot,_reopen,_freshRun,_startInfo,_production,_begin,_issued,_classify,_startup;
    private sealed record Fixture(string Root,string Manifest,JsonObject Definition,string Python,string Comfy,string Site,string Models,string Probes);

    internal static async Task RunAsync()
    {
        var assembly=typeof(P0MediaWorkerHost).Assembly;
        var runtime=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePins");
        var snapshot=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeSnapshot");
        _open=runtime?.GetMethod("OpenAsync",BindingFlags.NonPublic|BindingFlags.Static);
        _snapshot=runtime?.GetMethod("PrepareSnapshotAsync",BindingFlags.NonPublic|BindingFlags.Instance);
        _reopen=runtime?.GetMethod("ReopenSnapshotAsync",BindingFlags.NonPublic|BindingFlags.Instance);
        _startInfo=snapshot?.GetMethod("CreateStartInfo",BindingFlags.NonPublic|BindingFlags.Instance);
        _freshRun=snapshot?.GetMethod("CreateFreshRunAsync",BindingFlags.NonPublic|BindingFlags.Instance);
        _production=runtime?.GetMethod("RequireProductionRuntime",BindingFlags.NonPublic|BindingFlags.Instance);
        SmokeAssert.True(_open is not null && _snapshot is not null && _reopen is not null && _freshRun is not null && _startInfo is not null && _production is not null,
            "PREPARED_DIRECTOR_RUNTIME_CANDIDATE_RED: measured runtime snapshot absent");
        _begin=typeof(ProductionSubmissionJournal).GetMethod("BeginPreparedDirectorRuntime",BindingFlags.NonPublic|BindingFlags.Instance);
        _issued=typeof(ProductionSubmissionJournal).Assembly.GetType("PicotooPet.Desktop.Core.Production.PreparedDirectorRuntimeIntent")?
            .GetMethod("MarkStartIssued",BindingFlags.NonPublic|BindingFlags.Instance);
        SmokeAssert.True(_begin is not null && _issued is not null,"PREPARED_DIRECTOR_RUNTIME_CANDIDATE_RED: runtime journal barrier absent");
        var program=assembly.GetType("PicotooPet.Desktop.Program")!;
        _classify=program.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static);
        _startup=program.GetMethod("TryRunPreparedDirectorRuntimeCandidateStartup",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_classify is not null && _startup is not null,"PREPARED_DIRECTOR_RUNTIME_CANDIDATE_RED: actual EXE candidate entry absent");
        var temp=Path.GetFullPath(Path.GetTempPath());var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-runtime-candidate-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp)&&!Directory.Exists(root),"new isolated test root");
        Directory.CreateDirectory(root);
        try
        {
            await CheckPinsAsync(Create(root,"good")).ConfigureAwait(false);
            await CheckReuseAsync(root).ConfigureAwait(false);
            await CheckDeniedAsync(root).ConfigureAwait(false);
            CheckJournal(root);CheckStartup(root);CheckReadinessShapes();
        }
        finally
        {
            if(Directory.Exists(root)&&Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                &&Path.GetFileName(root).StartsWith("PicotooPet-R9-runtime-candidate-synthetic-",StringComparison.Ordinal)
                &&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }


    internal static async Task RunInstalledProfileAsync(bool verifyNativeMapping=false)
    {
        if(verifyNativeMapping)PreparedDirectorInstalledMappedModuleSmokeTests.RequireHosted();
        const string mode="--p0-prepared-runtime-installed-profile-candidate";
        var assembly=typeof(P0MediaWorkerHost).Assembly;
        var type=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorInstalledLaunchProfile");
        var open=type?.GetMethod("OpenAsync",BindingFlags.NonPublic|BindingFlags.Static);
        var prepare=type?.GetMethod("PrepareMirrorAsync",BindingFlags.NonPublic|BindingFlags.Instance);
        var classify=assembly.GetType("PicotooPet.Desktop.Program")?.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(open is not null && prepare is not null && classify is not null,
            "PREPARED_DIRECTOR_INSTALLED_PROFILE_RED: measured installed launch profile absent");
        var temp=Path.GetFullPath(Path.GetTempPath());
        var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-installed-profile-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp)&&!Directory.Exists(root),"new isolated profile fixture");
        Directory.CreateDirectory(root);
        try
        {
            var f=Create(root,"original");
            var manifest=Path.Combine(root,"installed-profile.json");
            var priorManifest=Hash(Raw(f.Definition));
            var definition=new JsonObject{
                ["schema"]="picotoopet.prepared-director-installed-launch-profile/1",
                ["state"]="MEASURED_INSTALLED_LAYOUT_CANDIDATE_ONLY",["candidate_only"]=true,
                ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
                ["runtime_manifest_path"]=f.Manifest,["runtime_manifest_sha256"]=priorManifest,
                ["historical_runner_sha256"]=Pin("historical-runner"),["historical_queue_sha256"]=Pin("historical-queue"),
                ["historical_engine_log_sha256"]=Pin("historical-log"),["historical_terminal_receipt_sha256"]=Pin("historical-terminal"),
                ["launch_profile"]="standalone-gui-closed-selected-layout-v1",
                ["site_policy"]="NO_SITE_USER_OR_PTH",["base_site_policy"]="EMPTY_NO_FALLBACK"};
            var raw=Raw(definition);var digest=Hash(raw);
            async Task<IDisposable> OpenProfile(byte[] bytes,string? expected=null)
            {
                File.WriteAllBytes(manifest,bytes);
                var task=(Task)open!.Invoke(null,[manifest,expected??Hash(bytes),CancellationToken.None])!;
                await task.ConfigureAwait(false);return (IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
            }
            async Task Denied(JsonObject changed,string why)
                =>await RejectAsync(async()=>{using var ignored=await OpenProfile(Raw(changed)).ConfigureAwait(false);},why).ConfigureAwait(false);
            foreach(var field in new[]{"runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"})
            {
                var changed=definition.DeepClone().AsObject();changed[field]=true;await Denied(changed,"profile is never authority").ConfigureAwait(false);
            }
            foreach(var field in new[]{"launch_profile","site_policy","base_site_policy","runtime_manifest_sha256"})
            {
                var changed=definition.DeepClone().AsObject();changed[field]="not-reviewed";await Denied(changed,"exact closed profile policy "+field).ConfigureAwait(false);
            }
            var extra=definition.DeepClone().AsObject();extra["environment"]=new JsonObject{["PATH"]="unreviewed"};
            await Denied(extra,"no caller environment override").ConfigureAwait(false);
            await RejectAsync(async()=>{using var invalid=await OpenProfile(raw,Pin("wrong-profile-digest")).ConfigureAwait(false);},"profile digest exact").ConfigureAwait(false);
            await RejectAsync(async()=>{using var shadowed=await OpenProfile(raw).ConfigureAwait(false);},
                "selected package root cannot shadow a measured stdlib module").ConfigureAwait(false);
            // Preserve the older generic fixture's deliberately shared stem; this
            // narrower profile specifically requires no selected stdlib shadow.
            File.Move(Path.Combine(f.Python,"DLLs","synthetic.pyd"),Path.Combine(f.Python,"DLLs","synthetic_stdlib.pyd"));
            Row(f.Definition["files"]!.AsArray(),"python","DLLs/synthetic.pyd")["relative_path"]="DLLs/synthetic_stdlib.pyd";
            Rewrite(f);
            var baseLeaf="Lib/site-packages/benign_base_only.py";
            Add(f.Definition["roots"]!.AsObject(),f.Definition["files"]!.AsArray(),"python",baseLeaf,"stdlib",[]);
            Rewrite(f);definition["runtime_manifest_sha256"]=Hash(Raw(f.Definition));
            var legacyOpen=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePins")!
                .GetMethod("OpenAsync",BindingFlags.NonPublic|BindingFlags.Static)!;
            var legacyTask=(Task)legacyOpen.Invoke(null,[f.Manifest,Hash(Raw(f.Definition)),CancellationToken.None])!;
            await legacyTask.ConfigureAwait(false);
            using(var legacy=(IDisposable)legacyTask.GetType().GetProperty("Result")!.GetValue(legacyTask)!)
                SmokeAssert.Equal("PreparedDirectorRuntimeCandidatePins",legacy.GetType().Name,"old exact measured manifest still admits valid stdlib base leaf");
            await RejectAsync(async()=>{using var baseFallback=await OpenProfile(Raw(definition)).ConfigureAwait(false);},
                "new empty base site must reject even originally admitted stdlib leaves").ConfigureAwait(false);
            File.Delete(PathOf(f.Definition["roots"]!.AsObject(),"python",baseLeaf));
            _=f.Definition["files"]!.AsArray().Remove(Row(f.Definition["files"]!.AsArray(),"python",baseLeaf));
            Rewrite(f);definition["runtime_manifest_sha256"]=Hash(Raw(f.Definition));raw=Raw(definition);digest=Hash(raw);
            var failedCui=definition.DeepClone().AsObject();failedCui["launch_profile"]="standalone-cui-closed-selected-layout-v1";
            await RejectAsync(async()=>{using var invalid=await OpenProfile(Raw(failedCui)).ConfigureAwait(false);},
                "PREPARED_DIRECTOR_INSTALLED_GUI_PROFILE_RED: failed CUI literal accepted").ConfigureAwait(false);
            async Task<IDisposable> PrepareProfile(IDisposable lease,string folder)
            {
                var freshTask=(Task)prepare!.Invoke(lease,[Path.Combine(root,folder),CancellationToken.None])!;
                await freshTask.ConfigureAwait(false);return (IDisposable)freshTask.GetType().GetProperty("Result")!.GetValue(freshTask)!;
            }
            async Task RejectMeasuredImage(string folder)
            {
                using var lease=await OpenProfile(Raw(definition)).ConfigureAwait(false);
                using var copied=await PrepareProfile(lease,folder).ConfigureAwait(false);
                var requireImage=copied.GetType().GetMethod("RequireExpectedInterpreterImage",BindingFlags.NonPublic|BindingFlags.Instance)!;
                await RejectAsync(()=>{requireImage.Invoke(copied,null);return Task.CompletedTask;},
                    "measured GUI profile must deny non-GUI PE").ConfigureAwait(false);
            }
            await RejectMeasuredImage("invalid-pe-mirror").ConfigureAwait(false);
            // Only copy our own harmless hosted apphost as structural PE bytes.
            // Altering its subsystem field is a header fixture, never a process launch.
            var own=new FileInfo(Environment.ProcessPath??throw new InvalidDataException("hosted fixture image absent"));
            SmokeAssert.True(own.Length is >512 and <8388608,"bounded own hosted PE bytes");
            var ownBytes=File.ReadAllBytes(own.FullName);
            var peOffset=BinaryPrimitives.ReadInt32LittleEndian(ownBytes.AsSpan(0x3c,4));
            SmokeAssert.True(peOffset>=64&&peOffset+94<ownBytes.Length,"actual own PE offset");
            void SetMeasuredPythonw(Subsystem subsystem)
            {
                var bytes=(byte[])ownBytes.Clone();
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(peOffset+24+68,2),(ushort)subsystem);
                using(var pe=new PEReader(new MemoryStream(bytes,false)))
                    SmokeAssert.True(pe.PEHeaders.PEHeader?.Subsystem==subsystem&&pe.PEHeaders.CoffHeader.Machine==Machine.Amd64,
                        "actual structural PE subsystem fixture");
                File.WriteAllBytes(Path.Combine(f.Python,"pythonw.exe"),bytes);
                var row=Row(f.Definition["files"]!.AsArray(),"python","pythonw.exe");row["bytes"]=(long)bytes.Length;row["sha256"]=Hash(bytes);
                Rewrite(f);definition["runtime_manifest_sha256"]=Hash(Raw(f.Definition));
            }
            SetMeasuredPythonw(Subsystem.WindowsCui);await RejectMeasuredImage("cui-pe-mirror").ConfigureAwait(false);
            SetMeasuredPythonw(Subsystem.WindowsGui);
            if(verifyNativeMapping)
            {
                // A real copy of the hosted harness PE is measurement-only; the
                // map fixture uses SEC_IMAGE_NO_EXECUTE and never launches it.
                File.WriteAllBytes(Path.Combine(f.Python,"vcruntime140.dll"),ownBytes);
                var row=Row(f.Definition["files"]!.AsArray(),"python","vcruntime140.dll");
                row["bytes"]=(long)ownBytes.Length;row["sha256"]=Hash(ownBytes);
                Rewrite(f);definition["runtime_manifest_sha256"]=Hash(Raw(f.Definition));
            }
            raw=Raw(definition);digest=Hash(raw);
            using var profile=await OpenProfile(raw).ConfigureAwait(false);
            var fresh=Path.Combine(root,"mirror");
            var task=(Task)prepare!.Invoke(profile,[fresh,CancellationToken.None])!;
            await task.ConfigureAwait(false);
            using var mirror=(IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
            var layout=mirror.GetType();
            var startMethod=layout.GetMethod("CreateStartInfo",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var recheck=layout.GetMethod("Recheck",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var bind=layout.GetMethod("RequireRunBinding",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var image=layout.GetMethod("RequireExpectedInterpreterImage",BindingFlags.NonPublic|BindingFlags.Instance)!;
            image.Invoke(mirror,null); // Actual GUI PE validation, never execute this fixture.
            if(verifyNativeMapping)
                PreparedDirectorInstalledMappedModuleSmokeTests.Check(mirror,Path.Combine(fresh,"standalone-env","vcruntime140.dll"),
                    Path.Combine(f.Python,"vcruntime140.dll"),Hash(ownBytes));
            var start=(ProcessStartInfo)startMethod.Invoke(mirror,null)!;
            var source=Path.Combine(fresh,"ComfyUI");var python=Path.Combine(fresh,"standalone-env");
            var primary=Path.Combine(source,".venv","Lib","site-packages");var secondary=Path.Combine(python,"Lib","site-packages");
            SmokeAssert.Equal(Path.Combine(python,"pythonw.exe"),start.FileName,"exact measured GUI interpreter, never CUI or fallback");
            SmokeAssert.Equal(source,start.WorkingDirectory,"private mirrored Comfy source cwd, never existing installed tree");
            SmokeAssert.True(start.CreateNoWindow&&!start.UseShellExecute&&start.RedirectStandardInput&&start.RedirectStandardOutput&&start.RedirectStandardError,"same closed pipes and no shell");
            SmokeAssert.True(start.ArgumentList.Take(4).SequenceEqual(InstalledBootstrapFlags),"builtin-only before permit flags");
            SmokeAssert.Equal(python,start.ArgumentList[5],"mirror interpreter location");
            SmokeAssert.Equal(source,start.ArgumentList[6],"mirror source location");
            SmokeAssert.Equal(primary,start.ArgumentList[7],"primary venv topology");
            RequireArgument(start,"--previews-directory",Path.Combine(fresh,"previews"));
            SmokeAssert.True(Directory.Exists(secondary)&&!Directory.EnumerateFileSystemEntries(secondary).Any(),"explicit empty secondary, no broad fallback");
            SmokeAssert.True(!start.Environment.ContainsKey("PYTHONPATH")&&!start.Environment.ContainsKey("PYTHONHOME")&&!start.Environment.ContainsKey("CUDA_PATH")
                &&start.Environment["USERPROFILE"]==Path.Combine(fresh,"home"),"no inherited import/profile fallback");
            SmokeAssert.True(!File.Exists(Path.Combine(source,"extra_model_paths.yaml"))&&!File.Exists(Path.Combine(source,".venv","pyvenv.cfg"))
                &&!File.Exists(Path.Combine(primary,"synthetic","unlisted.py"))&&!File.Exists(Path.Combine(primary,"synthetic","unlisted.pyd")),"original config and unadmitted adjacent code excluded");
            foreach(var row in f.Definition["files"]!.AsArray())
            {
                var entry=row!.AsObject();var category=entry["root"]!.GetValue<string>();var relative=entry["relative_path"]!.GetValue<string>();
                if(category is not ("python" or "comfy" or "site_packages"))continue;
                var copied=Path.Combine(category=="python"?python:category=="comfy"?source:primary,relative.Replace('/','\\'));
                SmokeAssert.Equal(entry["sha256"]!.GetValue<string>(),Hash(File.ReadAllBytes(copied)),"exact selected ordinary mirror bytes");
                WriteDenied(copied);
            }
            SmokeAssert.True(!Directory.EnumerateFiles(fresh,"*.safetensors",SearchOption.AllDirectories).Any(),"no model copies");
            var altered=(ProcessStartInfo)startMethod.Invoke(mirror,null)!;altered.ArgumentList.Add("--production");
            await RejectAsync(()=>{bind.Invoke(mirror,[altered,fresh,CancellationToken.None]);return Task.CompletedTask;},"reject argv drift").ConfigureAwait(false);
            altered=(ProcessStartInfo)startMethod.Invoke(mirror,null)!;altered.Environment["PYTHONPATH"]=f.Site;
            await RejectAsync(()=>{bind.Invoke(mirror,[altered,fresh,CancellationToken.None]);return Task.CompletedTask;},"reject environment drift").ConfigureAwait(false);
            altered=(ProcessStartInfo)startMethod.Invoke(mirror,null)!;altered.WorkingDirectory=f.Comfy;
            await RejectAsync(()=>{bind.Invoke(mirror,[altered,fresh,CancellationToken.None]);return Task.CompletedTask;},"reject installed cwd override").ConfigureAwait(false);
            var lateRunLeaf=Path.Combine(fresh,"home","unexpected-profile-file");File.WriteAllText(lateRunLeaf,"invented late mutable file");
            try{
                await RejectAsync(()=>{bind.Invoke(mirror,[start,fresh,CancellationToken.None]);return Task.CompletedTask;},"final descriptor refuses no longer empty run dirs").ConfigureAwait(false);
                SmokeAssert.Equal("invented late mutable file",File.ReadAllText(lateRunLeaf),"unexpected mutable file retained");
            }finally{File.Delete(lateRunLeaf);}
            var added=Path.Combine(secondary,"unexpected.py");File.WriteAllText(added,"invented unlisted");
            try{
                await RejectAsync(()=>{recheck.Invoke(mirror,[CancellationToken.None]);return Task.CompletedTask;},"late added file fails exact membership").ConfigureAwait(false);
                SmokeAssert.Equal("invented unlisted",File.ReadAllText(added),"unknown code never rewritten");
            }finally{File.Delete(added);}
            var args=new[]{mode,manifest,digest,fresh,Path.Combine(root,"approval.json"),Pin("approval")};
            string Classify(string[] value)=>classify!.Invoke(null,[value])!.ToString()!;
            SmokeAssert.Equal("PreparedRuntimeInstalledProfileCandidate",Classify(args),"separate exact pre-App candidate mode");
            SmokeAssert.Equal("Invalid",Classify([..args,"--production"]),"no mixed mode");
            SmokeAssert.Equal("Invalid",Classify(args[..^1]),"must pin reviewed transition digest");
        }
        finally
        {
            if(Directory.Exists(root)&&Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                &&Path.GetFileName(root).StartsWith("PicotooPet-R9-installed-profile-synthetic-",StringComparison.Ordinal)
                &&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }

    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static string Hash(byte[] data)=>Convert.ToHexStringLower(SHA256.HashData(data));
    private static string Pin(string value)=>ProductionSubmissionJournal.Hash("synthetic-candidate-"+value);
    private static string PathOf(JsonObject roots,string root,string relative)=>Path.Combine(roots[root]!.GetValue<string>(),relative.Replace('/','\\'));
    private static JsonArray ArrayOf(IEnumerable<string> values)=>new(values.Select(static value=>(JsonNode?)JsonValue.Create(value)).ToArray());
    private static JsonObject Row(JsonArray rows,string root,string relative)=>rows.Select(static v=>v!.AsObject())
        .Single(v=>v["root"]!.GetValue<string>()==root&&v["relative_path"]!.GetValue<string>()==relative);
    private static void Add(JsonObject roots,JsonArray rows,string root,string relative,string kind,byte[] bytes)
    {
        var file=PathOf(roots,root,relative);Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllBytes(file,bytes);
        rows.Add(new JsonObject{["root"]=root,["relative_path"]=relative,["kind"]=kind,["bytes"]=(long)bytes.Length,["sha256"]=Hash(bytes)});
    }
    internal static string CreateAbortContinuationManifest(string parent)
    {
        var fixture=Create(parent,"abort-actual-original");
        File.Move(Path.Combine(fixture.Python,"DLLs","synthetic.pyd"),Path.Combine(fixture.Python,"DLLs","synthetic_stdlib.pyd"));
        Row(fixture.Definition["files"]!.AsArray(),"python","DLLs/synthetic.pyd")["relative_path"]="DLLs/synthetic_stdlib.pyd";
        Rewrite(fixture);return fixture.Manifest;
    }

    private static Fixture Create(string parent,string name)
    {
        var home=Path.Combine(parent,name);var python=Path.Combine(home,"python");var comfy=Path.Combine(home,"original-comfy");
        var site=Path.Combine(comfy,".venv","Lib","site-packages");var models=Path.Combine(home,"models");var probes=Path.Combine(home,"probes");
        var roots=new JsonObject{["python"]=python,["comfy"]=comfy,["site_packages"]=site,["models"]=models,["probes"]=probes};
        foreach(var item in roots)Directory.CreateDirectory(item.Value!.GetValue<string>());
        var rows=new JsonArray();
        foreach(var image in PythonImages)Add(roots,rows,"python",image,"python_image",[1,2,3,4]); // NOT PE or executable.
        Add(roots,rows,"python","Lib/encodings/__init__.py","stdlib",[]);
        Add(roots,rows,"python","DLLs/synthetic.pyd","stdlib",[3,1,3]);
        Add(roots,rows,"comfy","main.py","source","synthetic non-executable source"u8.ToArray());
        Add(roots,rows,"comfy","hook_breaker_ac10a0.py","source",[]);
        Add(roots,rows,"comfy","openapi.yaml","config","synthetic metadata"u8.ToArray());
        Add(roots,rows,"site_packages","synthetic/__init__.py","package_code",[]);
        Add(roots,rows,"site_packages","synthetic/native.pyd","package_native",[1,7]);
        Add(roots,rows,"site_packages","synthetic/config.json","package_data","{}"u8.ToArray());
        File.WriteAllText(Path.Combine(site,"synthetic","unlisted.py"),"unadmitted adjacent code");
        File.WriteAllBytes(Path.Combine(site,"synthetic","unlisted.pyd"),[9]);
        var aliases=new JsonObject();
        for(var i=0;i<ModelNames.Length;i++)
        {aliases[ModelRoles[i]]=ModelNames[i];Add(roots,rows,"models",ModelNames[i],"model",[(byte)i,55]);}
        foreach(var extra in ExtraModels)File.WriteAllBytes(Path.Combine(models,extra),[99]); // not selected, never pinned/copied.
        Add(roots,rows,"probes","ffprobe.exe","probe",[0,1]);Add(roots,rows,"probes","ffmpeg.exe","probe",[0,2]); // NOT executables.
        // Actual original broad alias config and venv metadata are deliberately outside the measured snapshot.
        File.WriteAllText(Path.Combine(comfy,"extra_model_paths.yaml"),"unadmitted original alias metadata");
        File.WriteAllText(Path.Combine(comfy,".venv","pyvenv.cfg"),"unadmitted historical venv config");
        var snapshotPolicy=new JsonObject{["private_immutable_snapshot_required"]=true,["exclude_adjacent_extra_model_paths_yaml"]=true,
            ["observed_original_yaml_sha256"]=Hash(File.ReadAllBytes(Path.Combine(comfy,"extra_model_paths.yaml"))),
            ["observed_old_venv_cfg_sha256"]=Hash(File.ReadAllBytes(Path.Combine(comfy,".venv","pyvenv.cfg"))),
            ["minimal_private_exact_four_model_aliases_required"]=true,["extra_model_names_not_admitted"]=ArrayOf(ExtraModels)};
        var definition=new JsonObject{["schema"]=CandidateSchema,["producer_profile"]=PreparedDirectorProjectRevision.ProducerProfileId,
            ["candidate_only"]=true,["state"]="INSTALLED_BYTE_IDENTITY_CANDIDATE_ONLY_UNRESOLVED",["runtime_readiness_verified"]=false,
            ["enrollment_allowed"]=false,["render_or_post_allowed"]=false,["roots"]=roots,["files"]=rows,
            ["exact_four_model_aliases"]=aliases,["source_git"]=new JsonObject{["head"]=new string('a',40),["tree"]=new string('b',40),
                ["tracked_selected_count"]=3,["worktree_bytes_measured"]=true,["all_git_worktree_equality_not_claimed"]=true},
            ["source_snapshot_policy"]=snapshotPolicy,["observed_import_policy_candidate"]=new JsonObject{["python_version"]="3.13.12",
                ["isolated_gui_path_resolution_only"]=true,["site_imported"]=false,["selected_imports_verified"]=false,
                ["absent_zip_slot"]="python313.zip",["candidate_order"]=ArrayOf(ImportOrder),["fresh_empty_pycache_prefix_required"]=true},
            ["evidence_receipts"]=new JsonArray(),["verified_distribution_metadata_count"]=1,["record_rows"]=3,
            ["unresolved_declared_conditional_optional_names"]=1,["counts_by_root"]=new JsonObject(),["total_candidate_bytes"]=0,
            ["measurement_counts"]=new JsonObject{["new_count"]=0,["new_bytes"]=0,["reused_count"]=0,["reused_bytes"]=0,
                ["skipped_media"]=0,["skipped_dev"]=0,["skipped_outside"]=0,["skipped_cache"]=0,["direct_pyc"]=0,["skipped_startup"]=0,
                ["skipped_exe"]=0,["missing_selected"]=0,["record_sha_mismatch"]=0,["record_hash_unknown"]=0,["prior_source_sha_mismatch"]=0},
            ["bounded_issue_examples"]=new JsonArray(),["blockers"]=new JsonArray("Synthetic candidate does not prove runtime readiness.")};
        var fixture=new Fixture(home,Path.Combine(home,"candidate.json"),definition,python,comfy,site,models,probes);
        Rewrite(fixture);return fixture;
    }
    private static void Rewrite(Fixture fixture)
    {
        var definition=fixture.Definition;var sorted=definition["files"]!.AsArray().Select(static row=>row!.DeepClone().AsObject())
            .OrderBy(static row=>row["root"]!.GetValue<string>(),StringComparer.Ordinal)
            .ThenBy(static row=>row["relative_path"]!.GetValue<string>(),StringComparer.Ordinal).ToArray();
        definition["files"]=new JsonArray([.. sorted]);
        var count=new JsonObject();long total=0;
        foreach(var root in Roots)
        {
            var rows=sorted.Where(v=>v["root"]!.GetValue<string>()==root).ToArray();var bytes=rows.Sum(static row=>row["bytes"]!.GetValue<long>());
            count[root]=new JsonObject{["count"]=rows.Length,["bytes"]=bytes};total+=bytes;
        }
        definition["counts_by_root"]=count;definition["total_candidate_bytes"]=total;
        definition["measurement_counts"]!["new_count"]=sorted.Length;definition["measurement_counts"]!["new_bytes"]=total;
        File.WriteAllBytes(fixture.Manifest,Raw(definition));
    }

    private static async Task<IDisposable> Open(Fixture f,string? expected=null,CancellationToken ct=default)
    {
        var task=(Task)_open!.Invoke(null,[f.Manifest,expected??Hash(Raw(f.Definition)),ct])!;
        await task.ConfigureAwait(false);return (IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
    private static async Task<IDisposable> Snapshot(IDisposable pins,string root)
    {
        var task=(Task)_snapshot!.Invoke(pins,[root,CancellationToken.None])!;
        await task.ConfigureAwait(false);return (IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
    private static async Task<IDisposable> Reopen(IDisposable pins,string root)
    {
        var task=(Task)_reopen!.Invoke(pins,[root,CancellationToken.None])!;
        await task.ConfigureAwait(false);return (IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
    private static async Task RejectAsync(Func<Task> action,string reason)
    {
        try{await action().ConfigureAwait(false);}
        catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or ProductionWorkerException or ObjectDisposedException){return;}
        catch(TargetInvocationException e)when(e.InnerException is IOException or InvalidDataException or UnauthorizedAccessException or ProductionWorkerException or ObjectDisposedException){return;}
        throw new InvalidOperationException("RUNTIME_CANDIDATE_ACCEPTED_INVALID: "+reason);
    }
    private static async Task Deny(Fixture fixture,string reason,string? expected=null)
        =>await RejectAsync(async()=>{using var ignored=await Open(fixture,expected).ConfigureAwait(false);},reason).ConfigureAwait(false);
    private static void WriteDenied(string path)
    {
        try{File.WriteAllBytes(path,[5]);}catch(IOException){return;}catch(UnauthorizedAccessException){return;}
        throw new InvalidOperationException("runtime source ordinary file was not read-pinned");
    }

    private static async Task CheckPinsAsync(Fixture f)
    {
        var root=Path.Combine(f.Root,"fresh-run");
        using var pins=await Open(f).ConfigureAwait(false);
        await RejectAsync(()=>{_production!.Invoke(pins,null);return Task.CompletedTask;},"candidate never authorizes live signer/render").ConfigureAwait(false);
        using var snapshot=await Snapshot(pins,root).ConfigureAwait(false);
        foreach(var item in f.Definition["files"]!.AsArray())
        {
            var row=item!.AsObject();var category=row["root"]!.GetValue<string>();var relative=row["relative_path"]!.GetValue<string>();
            if(category is not ("python" or "comfy" or "site_packages"))continue;
            var copied=Path.Combine(root,category=="python"?"python":category=="comfy"?"source":"site-packages",relative.Replace('/','\\'));
            SmokeAssert.Equal(row["sha256"]!.GetValue<string>(),Hash(File.ReadAllBytes(copied)),"actual copied manifest bytes "+category);
            WriteDenied(copied);
        }
        SmokeAssert.True(!File.Exists(Path.Combine(root,"source","extra_model_paths.yaml"))
            && !Directory.Exists(Path.Combine(root,"source",".venv")) && !File.Exists(Path.Combine(root,"python","python313.zip")),
            "private source/stdlib snapshot excludes original config, venv and absent zip");
        SmokeAssert.True(!File.Exists(Path.Combine(root,"site-packages","synthetic","unlisted.py"))
            && !File.Exists(Path.Combine(root,"site-packages","synthetic","unlisted.pyd")),"unlisted adjacent source/native code absent from private import path");
        WriteDenied(f.Manifest);WriteDenied(Path.Combine(f.Python,"pythonw.exe"));WriteDenied(Path.Combine(f.Comfy,"main.py"));
        WriteDenied(Path.Combine(f.Site,"synthetic","native.pyd"));WriteDenied(Path.Combine(f.Models,ModelNames[0]));WriteDenied(Path.Combine(f.Probes,"ffprobe.exe"));
        foreach(var name in ExtraModels)SmokeAssert.True(File.ReadAllBytes(Path.Combine(f.Models,name)).AsSpan().SequenceEqual(new byte[]{99}),"excluded existing model unchanged");
        SmokeAssert.True(!Directory.EnumerateFiles(root,"*.safetensors",SearchOption.AllDirectories).Any(),"no model copy or alias links");
        var gui=snapshot.GetType().GetMethod("RequireGuiInterpreterImage",BindingFlags.NonPublic|BindingFlags.Instance)!;
        await RejectAsync(()=>{gui.Invoke(snapshot,null);return Task.CompletedTask;},"fake structural pythonw never qualifies as actual GUI PE").ConfigureAwait(false);
        var start=(ProcessStartInfo)_startInfo!.Invoke(snapshot,null)!;
        SmokeAssert.Equal(Path.Combine(root,"python","pythonw.exe"),start.FileName,"fixed private hash-bound GUI interpreter path");
        SmokeAssert.Equal(Path.Combine(root,"cwd"),start.WorkingDirectory,"private working directory");
        SmokeAssert.True(!start.UseShellExecute && start.CreateNoWindow && start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError,
            "closed owned bootstrap process and explicit pipes");
        SmokeAssert.Equal("-I",start.ArgumentList[0],"isolated interpreter");
        SmokeAssert.Equal("-S",start.ArgumentList[1],"no site or .pth");
        SmokeAssert.Equal("-B",start.ArgumentList[2],"no bytecode writes");
        SmokeAssert.Equal("-c",start.ArgumentList[3],"fixed bootstrap");
        var bootstrap=start.ArgumentList[4];
        SmokeAssert.True(bootstrap.Contains("sys.pycache_prefix",StringComparison.Ordinal)
            && bootstrap.Contains("sys.stdin.buffer.read(1)",StringComparison.Ordinal)
            && bootstrap.Contains("sys.path",StringComparison.Ordinal),"fresh cache and exact path before permit, no runtime executed");
        foreach(var flag in FixedFlags)SmokeAssert.True(start.ArgumentList.Contains(flag),"fixed installed runtime flag "+flag);
        SmokeAssert.True(start.ArgumentList.Contains(Path.Combine(root,"site-packages")) && !start.ArgumentList.Contains(f.Site),"explicit private site-packages snapshot only");
        RequireArgument(start,"--listen","127.0.0.1");RequireArgument(start,"--port","8190");
        RequireArgument(start,"--input-directory",Path.Combine(root,"input"));RequireArgument(start,"--output-directory",Path.Combine(root,"output"));
        RequireArgument(start,"--temp-directory",Path.Combine(root,"temp"));RequireArgument(start,"--user-directory",Path.Combine(root,"user"));
        RequireArgument(start,"--database-url","sqlite:///:memory:");RequireArgument(start,"--preview-method","none");
        SmokeAssert.True(start.ArgumentList.Contains("--base-directory") && start.ArgumentList.Contains("--extra-model-paths-config")
            && !start.ArgumentList.Contains("--enable-agent") && !start.ArgumentList.Contains("--enable-manager"),"closed model mapping and no agent/manager startup");
        var configIndex=start.ArgumentList.IndexOf("--extra-model-paths-config");
        var configPath=start.ArgumentList[configIndex+1];
        SmokeAssert.True(configPath.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"private generated minimal model aliases");
        var yaml=File.ReadAllText(configPath);
        SmokeAssert.True(yaml.Contains(f.Models.Replace('\\','/'),StringComparison.Ordinal)
            && !yaml.Contains("unadmitted original alias",StringComparison.Ordinal),"minimal mapping only exact measured model directory");
        SmokeAssert.True(!start.Environment.ContainsKey("PYTHONPATH") && !start.Environment.ContainsKey("PYTHONHOME")
            && !start.Environment.ContainsKey("HTTP_PROXY") && !start.Environment.ContainsKey("HTTPS_PROXY"),"no inherited paths/proxies");
        SmokeAssert.Equal("1",start.Environment["HF_HUB_OFFLINE"],"offline model environment");
        RequireArgument(start,"--front-end-root",Path.Combine(root,"web"));
        SmokeAssert.True(!Directory.EnumerateFileSystemEntries(Path.Combine(root,"web")).Any(),"fresh empty headless frontend root");
        foreach(var cache in PrivateCaches)
        {
            var directory=Path.Combine(root,"cache",cache.Directory);
            SmokeAssert.Equal(directory,start.Environment[cache.Variable],"private runtime cache "+cache.Variable);
            SmokeAssert.True(Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any(),"fresh empty cache "+cache.Variable);
        }
        SmokeAssert.True(start.Environment["TEMP"]!.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
            && start.Environment["USERPROFILE"]!.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"private temp and user environment");
        // The synthetic fake bytes above are NEVER Process.Start'ed. Static manifest and
        // copied byte verification are not actual runtime, device, or producer availability.
        await RejectAsync(async()=>{using var existing=await Snapshot(pins,root).ConfigureAwait(false);},"cannot overwrite/reuse an existing owned root").ConfigureAwait(false);
        var injected=Path.Combine(root,"cwd","unlisted.dll");File.WriteAllBytes(injected,[1]);
        await RejectAsync(()=>{_startInfo!.Invoke(snapshot,null);return Task.CompletedTask;},"private CWD must still be empty at StartInfo").ConfigureAwait(false);
        SmokeAssert.True(File.Exists(injected),"unexpected private input not silently deleted");
        var insideOriginal=Path.Combine(f.Python,"new-run");
        await RejectAsync(async()=>{using var rejected=await Snapshot(pins,insideOriginal).ConfigureAwait(false);},"new snapshot cannot enter held original root").ConfigureAwait(false);
        SmokeAssert.True(!Directory.Exists(insideOriginal),"original runtime namespace untouched");
    }
    private static void RequireArgument(ProcessStartInfo start,string flag,string value)
    {
        var index=start.ArgumentList.IndexOf(flag);
        SmokeAssert.True(index>=0 && index+1<start.ArgumentList.Count,"required fixed flag "+flag);
        SmokeAssert.Equal(value,start.ArgumentList[index+1],"fixed value of "+flag);
    }
    private static async Task CheckReuseAsync(string root)
    {
        var f=Create(root,"reuse");var snapshotRoot=Path.Combine(f.Root,"fresh-run");
        using(var pins=await Open(f).ConfigureAwait(false))using(var first=await Snapshot(pins,snapshotRoot).ConfigureAwait(false)){}
        var copied=Path.Combine(snapshotRoot,"site-packages","synthetic","native.pyd");var originalCopy=File.ReadAllBytes(copied);
        using(var pins=await Open(f).ConfigureAwait(false))using(var reopened=await Reopen(pins,snapshotRoot).ConfigureAwait(false))
        {
            SmokeAssert.True(File.ReadAllBytes(copied).AsSpan().SequenceEqual(originalCopy),"immutable snapshot reuse after actual pinned reverify");
            WriteDenied(copied);
            await RejectAsync(()=>{_startInfo!.Invoke(reopened,null);return Task.CompletedTask;},"reopened code snapshot cannot reuse previous run media directories").ConfigureAwait(false);
            var nextRoot=Path.Combine(f.Root,"next-owned-run");
            var fresh=await ((Task<ProcessStartInfo>)_freshRun!.Invoke(reopened,[nextRoot,CancellationToken.None])!).ConfigureAwait(false);
            SmokeAssert.Equal(Path.Combine(snapshotRoot,"python","pythonw.exe"),fresh.FileName,"same hash-verified interpreter reused without recopy");
            SmokeAssert.True(fresh.ArgumentList.Contains(Path.Combine(snapshotRoot,"source"))
                && fresh.ArgumentList.Contains(Path.Combine(snapshotRoot,"site-packages")),"same verified private source and package roots");
            RequireArgument(fresh,"--input-directory",Path.Combine(nextRoot,"input"));RequireArgument(fresh,"--output-directory",Path.Combine(nextRoot,"output"));
            var bind=reopened.GetType().GetMethod("RequireRunBinding",BindingFlags.NonPublic|BindingFlags.Instance)!;
            bind.Invoke(reopened,[fresh,nextRoot,CancellationToken.None]);
            var outputIndex=fresh.ArgumentList.IndexOf("--output-directory")+1;
            fresh.ArgumentList[outputIndex]=Path.Combine(snapshotRoot,"output");
            await RejectAsync(()=>{bind.Invoke(reopened,[fresh,nextRoot,CancellationToken.None]);return Task.CompletedTask;},"mutable reused descriptor cannot target old media").ConfigureAwait(false);
            fresh.ArgumentList[outputIndex]=Path.Combine(nextRoot,"output");
            bind.Invoke(reopened,[fresh,nextRoot,CancellationToken.None]);
            var image=fresh.FileName;fresh.FileName=Path.Combine(f.Python,"pythonw.exe");
            await RejectAsync(()=>{bind.Invoke(reopened,[fresh,nextRoot,CancellationToken.None]);return Task.CompletedTask;},"mutable reused descriptor cannot target original interpreter").ConfigureAwait(false);
            fresh.FileName=image;
            var nestedOldRun=Path.Combine(nextRoot,"nested-new-run");
            await RejectAsync(()=> (Task)_freshRun!.Invoke(reopened,[nestedOldRun,CancellationToken.None])!,
                "actual held previous run ancestry cannot contain a new run").ConfigureAwait(false);
            SmokeAssert.True(!Directory.Exists(nestedOldRun),"no new directory inside earlier held run");
            SmokeAssert.True(!fresh.ArgumentList.Contains(Path.Combine(snapshotRoot,"input")) && !fresh.ArgumentList.Contains(Path.Combine(snapshotRoot,"output"))
                && !Directory.EnumerateFileSystemEntries(Path.Combine(nextRoot,"input")).Any()
                && !Directory.EnumerateFileSystemEntries(Path.Combine(nextRoot,"output")).Any(),"fresh per-run empty media directories only");
            await RejectAsync(()=> (Task)_freshRun!.Invoke(reopened,[nextRoot,CancellationToken.None])!,"never reuse existing per-run root").ConfigureAwait(false);
        }
        File.WriteAllBytes(copied,[9,9]);
        using(var pins=await Open(f).ConfigureAwait(false))
            await RejectAsync(async()=>{using var rejected=await Reopen(pins,snapshotRoot).ConfigureAwait(false);},"actual copied runtime file tampered, no silent recopy").ConfigureAwait(false);
        SmokeAssert.True(File.ReadAllBytes(copied).AsSpan().SequenceEqual(new byte[]{9,9}),"tampered snapshot not overwritten");
        f=Create(root,"reuse-extra");snapshotRoot=Path.Combine(f.Root,"fresh-run");
        using(var pins=await Open(f).ConfigureAwait(false))using(var first=await Snapshot(pins,snapshotRoot).ConfigureAwait(false)){}
        var extra=Path.Combine(snapshotRoot,"site-packages","synthetic","unadmitted.py");File.WriteAllText(extra,"unlisted adjacency");
        using(var pins=await Open(f).ConfigureAwait(false))
            await RejectAsync(async()=>{using var rejected=await Reopen(pins,snapshotRoot).ConfigureAwait(false);},"actual code namespace contains unlisted file after prior snapshot").ConfigureAwait(false);
        SmokeAssert.True(File.Exists(extra),"unlisted content not silently deleted");
        f=Create(root,"reuse-parent-pyvenv");snapshotRoot=Path.Combine(f.Root,"fresh-run");
        using(var pins=await Open(f).ConfigureAwait(false))using(var first=await Snapshot(pins,snapshotRoot).ConfigureAwait(false)){}
        var parentConfig=Path.Combine(snapshotRoot,"pyvenv.cfg");File.WriteAllText(parentConfig,"unadmitted parent interpreter config");
        using(var pins=await Open(f).ConfigureAwait(false))
            await RejectAsync(async()=>{using var rejected=await Reopen(pins,snapshotRoot).ConfigureAwait(false);},"parent pyvenv.cfg must remain absent").ConfigureAwait(false);
        SmokeAssert.True(File.Exists(parentConfig),"unadmitted parent config not overwritten or deleted");
    }
    private static async Task CheckDeniedAsync(string root)
    {
        var f=Create(root,"wrong-manifest");await Deny(f,"unapproved manifest raw SHA",Pin("wrong")).ConfigureAwait(false);
        f=Create(root,"wrong-byte");File.WriteAllBytes(Path.Combine(f.Site,"synthetic","native.pyd"),[1,8]);await Deny(f,"same length changed native entry").ConfigureAwait(false);
        f=Create(root,"missing-model");File.Delete(Path.Combine(f.Models,ModelNames[0]));await Deny(f,"missing one exact measured model").ConfigureAwait(false);
        f=Create(root,"claimed-ready");f.Definition["runtime_readiness_verified"]=true;Rewrite(f);await Deny(f,"candidate self-asserted readiness").ConfigureAwait(false);
        f=Create(root,"wrong-model");f.Definition["exact_four_model_aliases"]!["transformer"]=ExtraModels[0];Rewrite(f);await Deny(f,"unadmitted model alias").ConfigureAwait(false);
        f=Create(root,"duplicate-case");var rows=f.Definition["files"]!.AsArray();var copy=Row(rows,"comfy","main.py").DeepClone().AsObject();copy["relative_path"]="MAIN.PY";rows.Add(copy);Rewrite(f);await Deny(f,"case alias duplicate").ConfigureAwait(false);
        f=Create(root,"path-escape");Row(f.Definition["files"]!.AsArray(),"comfy","main.py")["relative_path"]="../main.py";Rewrite(f);await Deny(f,"unsafe relative manifest leaf").ConfigureAwait(false);
        f=Create(root,"broad-yaml");Add(f.Definition["roots"]!.AsObject(),f.Definition["files"]!.AsArray(),"comfy","extra_model_paths.yaml","config","not admitted"u8.ToArray());Rewrite(f);await Deny(f,"actual original broad default YAML cannot enter copied source").ConfigureAwait(false);
        f=Create(root,"pth-file");Add(f.Definition["roots"]!.AsObject(),f.Definition["files"]!.AsArray(),"site_packages","unsafe.pth","package_data","not admitted"u8.ToArray());Rewrite(f);await Deny(f,"startup .pth cannot enter runtime manifest").ConfigureAwait(false);
        f=Create(root,"sourceless-bytecode");Add(f.Definition["roots"]!.AsObject(),f.Definition["files"]!.AsArray(),"site_packages","unsafe.pyc","package_code",[1,2]);Rewrite(f);await Deny(f,"direct sourceless bytecode not admitted").ConfigureAwait(false);
        f=Create(root,"candidate-count");f.Definition["total_candidate_bytes"]=1;File.WriteAllBytes(f.Manifest,Raw(f.Definition));await Deny(f,"candidate byte counts mismatch actual rows").ConfigureAwait(false);
    }

    private static void CheckJournal(string root)
    {
        var path=Path.Combine(root,"runtime-journal");var journal=new ProductionSubmissionJournal(path);
        var marker=Path.Combine(path,"prepared-director-runtime-in-progress.json");
        IDisposable Begin(ProductionSubmissionJournal.GpuLease gpu)=>(IDisposable)_begin!.Invoke(journal,[gpu,Run,Pin("runtime-candidate"),null])!;
        using(var gpu=journal.AcquireGpu())
        {
            using(var intent=Begin(gpu))SmokeAssert.True(File.Exists(marker),"actual runtime marker before any start");
            SmokeAssert.True(!File.Exists(marker),"same in-memory owner clean cancellation before start issued");
        }
        using(var gpu=journal.AcquireGpu())
        {
            using var intent=Begin(gpu);_issued!.Invoke(intent,null);
            SmokeAssert.True(File.Exists(marker),"actual start intent durable before possible process creation");
        }
        SmokeAssert.True(File.Exists(marker),"unknown issued startup marker survives dispose and lease release");
        var reopened=new ProductionSubmissionJournal(path);
        try{using var forbidden=reopened.AcquireGpu();throw new InvalidOperationException("old/new GPU bypassed retained runtime marker");}
        catch(ProductionWorkerException e)when(e.Code=="MEDIA_PREPARED_DIRECTOR_RUNTIME_RECONCILIATION_REQUIRED"){}
        SmokeAssert.True(File.Exists(marker),"no automatic reset/delete of uncertain runtime marker");
        path=Path.Combine(root,"runtime-prior-pending");journal=new ProductionSubmissionJournal(path);marker=Path.Combine(path,"prepared-director-runtime-in-progress.json");
        using(var gpu=journal.AcquireGpu())
        {
            var prior=new ProductionSubmission("legacy-job","legacy-task",Pin("old-plan"),Pin("old-graph"),"Submitting",null);
            journal.Save(prior);
            DenyShape(()=>{using var forbidden=Begin(gpu);},"existing shot uncertainty blocks runtime Begin");
            SmokeAssert.True(!File.Exists(marker) && journal.Read(prior.JobId,prior.TaskId)==prior,"no alteration of prior uncertain work");
        }
        path=Path.Combine(root,"runtime-marker-tamper");journal=new ProductionSubmissionJournal(path);marker=Path.Combine(path,"prepared-director-runtime-in-progress.json");
        using(var gpu=journal.AcquireGpu())
        {
            var intent=Begin(gpu);var tampered="unknown changed marker"u8.ToArray();File.WriteAllBytes(marker,tampered);
            DenyShape(()=>_issued!.Invoke(intent,null),"start-issued transition requires exact original marker");
            try{intent.Dispose();}catch(ProductionWorkerException){}catch(InvalidDataException){}
            SmokeAssert.True(File.ReadAllBytes(marker).AsSpan().SequenceEqual(tampered),"pre-start disposal cannot delete changed marker");
        }
        path=Path.Combine(root,"runtime-gpu-released");journal=new ProductionSubmissionJournal(path);marker=Path.Combine(path,"prepared-director-runtime-in-progress.json");
        var released=journal.AcquireGpu();var noLease=Begin(released);released.Dispose();
        try{_issued!.Invoke(noLease,null);throw new InvalidOperationException("start issued without live GPU lease");}
        catch(TargetInvocationException e)when(e.InnerException is ObjectDisposedException or ProductionWorkerException){}
        try{noLease.Dispose();}catch(ObjectDisposedException){}catch(ProductionWorkerException){}
        SmokeAssert.True(File.Exists(marker),"disposed GPU never permits marker deletion or start-issued");
    }

    private static void CheckStartup(string root)
    {
        var manifest=Path.Combine(root,"candidate.json");var runRoot=Path.Combine(root,"controlled");
        string[] args=[Mode,manifest,Pin("manifest"),runRoot];
        string Classify(string[] values)=>_classify!.Invoke(null,[values])!.ToString()!;
        SmokeAssert.Equal("PreparedRuntimeCandidate",Classify(args),"exact distinct same EXE nonproduction candidate mode");
        foreach(var bad in new string[][] {
            [Mode],[Mode,manifest,"bad",runRoot],[Mode,manifest,new string('0',64),runRoot],[Mode.ToUpperInvariant(),manifest,Pin("manifest"),runRoot],
            [Mode,manifest,Pin("manifest"),runRoot,"--p0-media-worker"],
            ["--local-editorial-review",Mode,manifest,Pin("manifest"),runRoot],
            ["--maintenance-exit",Mode],[Mode,manifest,Pin("manifest"),runRoot,Mode],
            [Mode,"relative.json",Pin("manifest"),runRoot],[Mode,manifest,Pin("manifest"),@"\\server\share\run"],
            [Mode,@"C:\synthetic\COM¹.json",Pin("manifest"),runRoot]})
            SmokeAssert.Equal("Invalid",Classify(bad),"mixed/unknown/malformed candidate route fails before production");
        SmokeAssert.Equal("Production",Classify([]),"normal no args path preserved");
        var calls=0;int Start(string m,string sha,string destination)
        {
            calls++;SmokeAssert.Equal(manifest,m,"explicit manifest");SmokeAssert.Equal(args[2],sha,"approved raw SHA");
            SmokeAssert.Equal(runRoot,destination,"explicit private output root");return 17;
        }
        object?[] invocation=[args,(Func<string,string,string,int>)Start,0];
        SmokeAssert.True((bool)_startup!.Invoke(null,invocation)!,"actual early candidate mode dispatch seam");
        SmokeAssert.Equal(17,(int)invocation[2]!,"candidate mode return code is not production startup");
        invocation=[new string[]{Mode,"bad"},(Func<string,string,string,int>)Start,0];
        SmokeAssert.True(!(bool)_startup!.Invoke(null,invocation)!,"invalid route never calls runtime");
        SmokeAssert.Equal(1,calls,"one exact candidate entry, no synthetic runtime started");
    }
    private static void CheckReadinessShapes()
    {
        var type=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRendererReadiness");
        var stats=type?.GetMethod("MeasureSystemStats",BindingFlags.NonPublic|BindingFlags.Static);
        var node=type?.GetMethod("RequireStockNodeInfo",BindingFlags.NonPublic|BindingFlags.Static);
        var idle=type?.GetMethod("RequireIdleQueue",BindingFlags.NonPublic|BindingFlags.Static);
        var required=type?.GetMethod("RequiredStockNodes",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(stats is not null&&node is not null&&idle is not null&&required is not null,
            "PREPARED_DIRECTOR_RUNTIME_CANDIDATE_RED: bounded owned readiness shape absent");
        var variants=new (string Type,int Frames)[]{("first",49),("first",97),("first",121),("first-last",121),("audio",65)};
        var expected=new HashSet<string>(StringComparer.Ordinal);
        foreach(var variant in variants)
        {
            var (_,graph)=PreparedDirectorNativeSmokeTests.MakeRendererFixture(variant.Type,variant.Frames,Guid.Parse(Run));
            foreach(var entry in graph.CopyGraph())expected.Add(entry.Value!["class_type"]!.GetValue<string>());
        }
        var names=(IReadOnlyList<string>)required!.Invoke(null,null)!;
        SmokeAssert.True(names.Count==expected.Count && expected.SetEquals(names),"required classes derived from actual stock graph variants, not a new arbitrary list");

        var metadata=new JsonObject{["system"]=new JsonObject{["os"]="win32",["ram_total"]=68719476736L,["ram_free"]=34359738368L,
            ["comfyui_version"]="0.45.6",["required_frontend_version"]="synthetic",["installed_templates_version"]="synthetic",
            ["required_templates_version"]="synthetic",["comfy_package_versions"]=new JsonObject(),["python_version"]="3.13.12 (synthetic)",
            ["pytorch_version"]="2.10.0+cu130",["embedded_python"]=false,["deploy_environment"]="local-git",
            ["argv"]=new JsonArray("PRIVATE_SYNTHETIC_PATH_DO_NOT_RETAIN")},
            ["devices"]=new JsonArray(new JsonObject{["name"]="Synthetic CUDA device",["type"]="cuda",["index"]=0,["vram_total"]=17179869184L,
                ["vram_free"]=8589934592L,["torch_vram_total"]=1073741824L,["torch_vram_free"]=536870912L})};
        var normalized=(JsonObject)stats!.Invoke(null,[Raw(metadata)])!;
        SmokeAssert.True(!normalized.ToJsonString().Contains("PRIVATE_SYNTHETIC_PATH",StringComparison.Ordinal)
            && !normalized.ContainsKey("argv"),"bounded normalized readiness never retains private argv");
        var wrong=metadata.DeepClone().AsObject();wrong["devices"]![0]!["type"]="cpu";
        DenyShape(()=>stats.Invoke(null,[Raw(wrong)]),"no actual CUDA capability claimed from CPU metadata");
        wrong=metadata.DeepClone().AsObject();wrong["system"]!["comfyui_version"]="other";
        DenyShape(()=>stats.Invoke(null,[Raw(wrong)]),"unreviewed runtime version");
        wrong=metadata.DeepClone().AsObject();wrong["devices"]![0]!["vram_total"]=0;
        DenyShape(()=>stats.Invoke(null,[Raw(wrong)]),"invalid device memory");
        var empty=new JsonObject{["queue_running"]=new JsonArray(),["queue_pending"]=new JsonArray()};
        idle!.Invoke(null,[Raw(empty)]);
        empty["queue_running"]!.AsArray().Add(1);DenyShape(()=>idle.Invoke(null,[Raw(empty)]),"owned renderer must start idle");

        static JsonArray Combo(params string[] values)=>new(ArrayOf(values));
        static JsonObject Info(string name,JsonObject requiredInputs,string output)=>new(){[name]=new JsonObject{
            ["name"]=name,["input"]=new JsonObject{["required"]=requiredInputs},["output"]=new JsonArray(output)}};
        var unet=Info("UNETLoader",new JsonObject{["unet_name"]=Combo(ModelNames[0],ExtraModels[0]),["weight_dtype"]=Combo("default","fp8_e4m3fn")},"MODEL");
        var clip=Info("CLIPLoader",new JsonObject{["clip_name"]=Combo(ModelNames[1]),["type"]=Combo("ltxv")},"CLIP");
        clip["CLIPLoader"]!["input"]!["optional"]=new JsonObject{["device"]=Combo("default","cpu")};
        var vae=Info("VAELoader",new JsonObject{["vae_name"]=Combo(ModelNames[2],ModelNames[3],"pixel_space",ExtraModels[2])},"VAE");
        node!.Invoke(null,["UNETLoader",Raw(unet)]);node.Invoke(null,["CLIPLoader",Raw(clip)]);node.Invoke(null,["VAELoader",Raw(vae)]);
        unet["UNETLoader"]!["input"]!["required"]!["unet_name"]=Combo(ExtraModels[0]);
        DenyShape(()=>node.Invoke(null,["UNETLoader",Raw(unet)]),"lookalike extra model not evidence of exact selected transformer");
        clip["CLIPLoader"]!["input"]!["required"]!["type"]=Combo("other");
        DenyShape(()=>node.Invoke(null,["CLIPLoader",Raw(clip)]),"exact ltxv option absent");
        vae["VAELoader"]!["input"]!["required"]!["vae_name"]=Combo(ModelNames[2],"pixel_space");
        DenyShape(()=>node.Invoke(null,["VAELoader",Raw(vae)]),"audio VAE missing");
        var outputOnly=new JsonObject{["SaveVideo"]=new JsonObject{["name"]="SaveVideo",["input"]=new JsonObject{["required"]=new JsonObject()},
            ["output"]=new JsonArray(),["api_node"]=false}};
        node.Invoke(null,["SaveVideo",Raw(outputOnly)]); // actual modern output-only V3 shape can be empty.
        outputOnly["SaveVideo"]!["api_node"]=true;DenyShape(()=>node.Invoke(null,["SaveVideo",Raw(outputOnly)]),"API node cannot masquerade as stock readiness");
        DenyShape(()=>node.Invoke(null,["ArbitraryNode",Raw(new JsonObject())]),"arbitrary class is not allowed readiness route");
        // These are strict synthetic response-shape checks, not actual device or runtime evidence.
    }
    private static void DenyShape(Action action,string reason)
    {
        try{action();}catch(InvalidDataException){return;}catch(ProductionWorkerException){return;}
        catch(TargetInvocationException e)when(e.InnerException is InvalidDataException or ProductionWorkerException){return;}
        throw new InvalidOperationException("RUNTIME_READINESS_ACCEPTED_INVALID: "+reason);
    }

}
