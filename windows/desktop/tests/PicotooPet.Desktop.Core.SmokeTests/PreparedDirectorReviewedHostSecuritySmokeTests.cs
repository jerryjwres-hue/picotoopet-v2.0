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

/// <summary>Invented host-protection pin, synthetic measured facts, and ordinary temporary-file custody.
/// No actual provider, registry mutation, renderer, GPU, key, Core or live candidate.</summary>
internal static class PreparedDirectorReviewedHostSecuritySmokeTests
{
    private const string Clsid="30000000-0000-4000-8000-000000000021";
    private const string Publisher="Invented Synthetic Publisher";
    private const string NtPath=@"\Device\HarddiskVolume99\synthetic\security-provider.dll";
    private const ulong BaseAddress=0x100000UL;
    private const uint MemImage=0x01000000U;
    private static readonly string[] ContextKeys=["manifest_sha256","build_sha256","reconciled_outer_receipt_sha256",
        "recovery_receipt_sha256","archived_marker_sha256","archive_intent_sha256"];
    private static readonly string[] DeniedFlags=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"];
    private static readonly byte[] FixtureBytes=[0x4d,0x5a,0x01,0x22,0x33,0x44,0x55,0x66];
    private static MethodInfo? _open,_fresh,_observe,_measure,_verify,_classify;
    private static string Pin(string purpose)=>ProductionSubmissionJournal.Hash("invented-host-security-"+purpose);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Raw(JsonNode node)=>CanonicalJson.Serialize(node);

    internal static async Task RunAsync()
    {
        var desktop=typeof(P0MediaWorkerHost).Assembly;
        var type=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease");
        _open=type?.GetMethod("OpenCoreAsync",BindingFlags.NonPublic|BindingFlags.Static);
        _fresh=type?.GetMethod("RequireFreshRunRoot",BindingFlags.NonPublic|BindingFlags.Instance);
        _observe=type?.GetMethod("RequireObservedModule",BindingFlags.NonPublic|BindingFlags.Instance);
        _measure=type?.GetMethod("MeasureObservedModule",BindingFlags.NonPublic|BindingFlags.Instance);
        _verify=type?.GetMethod("VerifyAuthenticodePinned",BindingFlags.NonPublic|BindingFlags.Static);
        _classify=desktop.GetType("PicotooPet.Desktop.Program")?.GetMethod("ClassifyLaunch",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_open is not null && _fresh is not null && _observe is not null && _measure is not null
            && _verify is not null && _classify is not null,"PREPARED_DIRECTOR_REVIEWED_HOST_SECURITY_RED: scoped lease absent");
        var root=Path.Combine(Path.GetFullPath(Path.GetTempPath()),"PicotooPet-R9-host-security-synthetic-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{await CheckPinAsync(desktop,root).ConfigureAwait(false);}
        finally
        {
            if(Directory.Exists(root) && Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && Path.GetFileName(root).StartsWith("PicotooPet-R9-host-security-synthetic-",StringComparison.Ordinal)
                && (File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }

    private static bool IsDenial(Exception error)=>error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ProductionWorkerException;
    private static async Task DenyAsync(Func<Task> operation,string reason)
    {
        try{await operation().ConfigureAwait(false);}
        catch(TargetInvocationException error)when(error.InnerException is not null && IsDenial(error.InnerException)){return;}
        catch(Exception error)when(IsDenial(error)){return;}
        throw new InvalidOperationException("HOST_SECURITY_ACCEPTED_INVALID: "+reason);
    }
    private static void Deny(Action operation,string reason)
    {
        try{operation();}
        catch(TargetInvocationException error)when(error.InnerException is not null && IsDenial(error.InnerException)){return;}
        catch(Exception error)when(IsDenial(error)){return;}
        throw new InvalidOperationException("HOST_SECURITY_ACCEPTED_INVALID: "+reason);
    }

    // Use exactly the existing ordinary-file pin's actual canonical final path, not a guessed
    // spelling of the runner's TEMP directory (which may have an NTFS short alias).
    private static string CanonicalOrdinary(Assembly desktop,string path)
    {
        var type=desktop.GetType("PicotooPet.Desktop.Services.ProductionReference.RuntimeFileScope")!;
        using var scope=(IDisposable)Activator.CreateInstance(type,nonPublic:true)!;
        var pin=type.GetMethod("Pin",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(scope,[path,null,1L,1024L])!;
        var identity=pin.GetType().GetProperty("Identity",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(pin)!;
        return (string)identity.GetType().GetProperty("FinalPath",BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(identity)!;
    }
    private static JsonObject Context(string freshRoot,string independentlyObservedModule)
    {
        var value=new JsonObject{["fresh_run_root"]=freshRoot,["observed_module_path"]=independentlyObservedModule};
        foreach(var field in ContextKeys)value[field]=Pin(field);
        return value;
    }
    private static JsonObject PinDocument(JsonObject context,string module)
    {
        var value=context.DeepClone().AsObject();value.Remove("observed_module_path");
        value["schema"]="picotoopet.prepared-director-reviewed-host-security/1";
        value["candidate_only"]=true;foreach(var field in DeniedFlags)value[field]=false;
        value["module"]=new JsonObject{
            ["canonical_path"]=module,["bytes"]=FixtureBytes.Length,["sha256"]=Hash(FixtureBytes),
            ["provider_clsid"]=Clsid,["publisher"]=Publisher,["signer_leaf_der_sha256"]=Pin("verified-leaf"),
            ["threading_model"]="Both"};
        return value;
    }
    private static JsonObject Trust()=>new(){
        ["verify_status"]=0,["close_status"]=0,["revocation_checks"]=1,["provider_flags"]=0x1080,
        ["ui_choice"]=2,["selected_leaf_der_sha256"]=Pin("verified-leaf"),["publisher"]=Publisher,
        ["selected_leaf_from_wvt"]=true};
    private static JsonObject Registry(string path)=>new(){
        ["registry_view"]=64,["provider_clsid"]=Clsid,["machine_provider_present"]=true,
        ["machine_inproc_path"]=path,["effective_inproc_path"]=path,["threading_model"]="Both",
        ["hkcu_clsid_override_present"]=false,["registration_indirection_absent"]=true};
    private static JsonObject Mapping()=>new(){
        ["allocation_base"]=BaseAddress,["memory_type"]=MemImage,["mapped_nt_path"]=NtPath,
        ["query_complete"]=true,["mapped_name_complete"]=true};

    private static async Task CheckPinAsync(Assembly desktop,string root)
    {
        var moduleDir=Path.Combine(root,"provider");Directory.CreateDirectory(moduleDir);
        var synthetic=Path.Combine(moduleDir,"security-provider.dll");File.WriteAllBytes(synthetic,FixtureBytes);
        var module=CanonicalOrdinary(desktop,synthetic);
        var canonicalRoot=Path.GetDirectoryName(Path.GetDirectoryName(module)!)!;
        var intendedParent=Path.Combine(canonicalRoot,"future");Directory.CreateDirectory(intendedParent);
        var freshRoot=Path.Combine(intendedParent,"new-run");
        var context=Context(freshRoot,module);var valid=PinDocument(context,module);
        var alternateDirectory=Path.Combine(canonicalRoot,"other-provider");Directory.CreateDirectory(alternateDirectory);
        var alternate=Path.Combine(alternateDirectory,Path.GetFileName(module));File.WriteAllBytes(alternate,FixtureBytes);
        alternate=CanonicalOrdinary(desktop,alternate);
        var pinPath=Path.Combine(canonicalRoot,"reviewed-pin.json");

        var trust=Trust();var registry=Registry(module);var heldNtPath=NtPath;
        var trustCalls=0;var registryCalls=0;var heldNameCalls=0;
        Func<string,SafeFileHandle,JsonObject> verify=(path,handle)=>{
            SmokeAssert.Equal(module,path,"trust checks exact actual held path");
            SmokeAssert.True(!handle.IsInvalid&&!handle.IsClosed,"trust receives retained file handle");
            trustCalls++;return trust.DeepClone().AsObject();};
        Func<string,JsonObject> readRegistry=clsid=>{
            SmokeAssert.Equal(Clsid,clsid,"only exact registered provider queried");
            registryCalls++;return registry.DeepClone().AsObject();};
        Func<SafeFileHandle,string> readHeldName=handle=>{
            SmokeAssert.True(!handle.IsInvalid&&!handle.IsClosed,"held NT name receives actual retained file handle");
            heldNameCalls++;return heldNtPath;};

        async Task<IDisposable> Open(JsonObject pin,JsonObject? expected=null,string? sha=null)
        {
            return await OpenRaw(Raw(pin),expected,sha).ConfigureAwait(false);
        }
        async Task<IDisposable> OpenRaw(byte[] raw,JsonObject? expected=null,string? sha=null)
        {
            File.WriteAllBytes(pinPath,raw);
            var task=(Task)_open!.Invoke(null,[pinPath,sha??Hash(raw),expected??context,verify,readRegistry,readHeldName,CancellationToken.None])!;
            await task.ConfigureAwait(false);
            return (IDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
        }
        async Task DeniedPin(JsonObject pin,string why)
        {
            await DenyAsync(async()=>{using var rejected=await Open(pin).ConfigureAwait(false);},why).ConfigureAwait(false);
        }
        void Observe(IDisposable lease,string path,ulong address,JsonObject mapped)
            =>_observe!.Invoke(lease,[path,address,mapped,CancellationToken.None]);
        JsonObject? Measured(IDisposable lease)=>(JsonObject?)_measure!.Invoke(lease,[CancellationToken.None]);

        CheckStartup(canonicalRoot,context,valid);
        var before=trustCalls;
        await DenyAsync(async()=>{using var rejected=await Open(valid,sha:Pin("wrong-pin-sha")).ConfigureAwait(false);},"raw pin digest").ConfigureAwait(false);
        SmokeAssert.Equal(before,trustCalls,"invalid pin never enters trust verification");
        foreach(var field in ContextKeys)
        {
            var bad=valid.DeepClone().AsObject();bad[field]=Pin("other-"+field);
            await DeniedPin(bad,"independently expected "+field).ConfigureAwait(false);
            // Matching expectation and raw pin alone cannot make a zero identity a real pin.
            var zeroContext=context.DeepClone().AsObject();zeroContext[field]=new string('0',64);
            var zeroPin=PinDocument(zeroContext,module);
            await DenyAsync(async()=>{using var rejected=await Open(zeroPin,expected:zeroContext).ConfigureAwait(false);},
                "zero context digest "+field).ConfigureAwait(false);
        }
        var notCandidate=valid.DeepClone().AsObject();notCandidate["candidate_only"]=false;
        await DeniedPin(notCandidate,"explicit candidate-only scope required").ConfigureAwait(false);
        foreach(var field in DeniedFlags)
        {
            var bad=valid.DeepClone().AsObject();bad[field]=true;
            await DeniedPin(bad,"candidate cannot authorize "+field).ConfigureAwait(false);
        }
        var beforeMismatch=trustCalls;
        await DeniedPin(PinDocument(context,alternate),"otherwise valid reviewed pin must identify exact independently observed prior failure path").ConfigureAwait(false);
        SmokeAssert.Equal(beforeMismatch,trustCalls,"unrelated registered-module choice rejected before trust");
        var wrong=valid.DeepClone().AsObject();wrong["fresh_run_root"]=Path.Combine(intendedParent,"other-run");
        await DeniedPin(wrong,"fresh root exact binding").ConfigureAwait(false);
        wrong=valid.DeepClone().AsObject();wrong["module"]!["extra_module"]=true;
        await DeniedPin(wrong,"exactly one closed module").ConfigureAwait(false);
        wrong=valid.DeepClone().AsObject();wrong["module"]!["sha256"]=new string('0',64);
        await DeniedPin(wrong,"zero module digest").ConfigureAwait(false);
        wrong=valid.DeepClone().AsObject();wrong["module"]!["bytes"]=FixtureBytes.Length+1;
        await DeniedPin(wrong,"measured module length").ConfigureAwait(false);
        wrong=valid.DeepClone().AsObject();wrong["module"]!["canonical_path"]=Path.Combine(moduleDir,".","security-provider.dll");
        await DeniedPin(wrong,"dot alias").ConfigureAwait(false);
        wrong=valid.DeepClone().AsObject();wrong["module"]!["canonical_path"]=@"\\synthetic-server\share\security-provider.dll";
        await DeniedPin(wrong,"UNC module").ConfigureAwait(false);
        wrong=valid.DeepClone().AsObject();wrong["module"]!["sha256"]=Pin("same-name-other-bytes");
        await DeniedPin(wrong,"same named module changed bytes").ConfigureAwait(false);
        var duplicate=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Raw(valid)).Replace("\"candidate_only\":true","\"candidate_only\":true,\"candidate_only\":true",StringComparison.Ordinal));
        await DenyAsync(async()=>{using var rejected=await OpenRaw(duplicate).ConfigureAwait(false);},"raw duplicate pin field").ConfigureAwait(false);

        async Task BadTrust(string field,JsonNode value)
        {
            trust=Trust();trust[field]=value;
            await DenyAsync(async()=>{using var rejected=await Open(valid).ConfigureAwait(false);},"trust "+field).ConfigureAwait(false);
            trust=Trust();
        }
        await BadTrust("verify_status",unchecked((int)0x800b0100)).ConfigureAwait(false);
        await BadTrust("close_status",1).ConfigureAwait(false);
        await BadTrust("revocation_checks",0).ConfigureAwait(false);
        await BadTrust("provider_flags",0x80).ConfigureAwait(false);
        await BadTrust("selected_leaf_from_wvt",false).ConfigureAwait(false);
        await BadTrust("selected_leaf_der_sha256",Pin("other-leaf")).ConfigureAwait(false);
        await BadTrust("publisher","Another Signed Publisher").ConfigureAwait(false);
        // Genuine WinVerifyTrust negative, file is invented bytes and never loaded or executed.
        // Do not pass because of an arbitrary file-open, parsing or interop exception: the
        // real low-level helper must return the actual numeric failed API verification.
        using(var stream=new FileStream(module,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            var actual=(JsonObject)_verify!.Invoke(null,[module,stream.SafeFileHandle])!;
            SmokeAssert.True(actual["verify_status"] is JsonValue status && status.TryGetValue<int>(out var verifyStatus) && verifyStatus!=0,
                "actual unsigned file WinVerifyTrust returned nonzero status");
            SmokeAssert.Equal(1,actual["revocation_checks"]!.GetValue<int>(),"actual whole-chain revocation setting");
            SmokeAssert.Equal(0x1080,actual["provider_flags"]!.GetValue<int>(),"actual cache-only chain-ex-root flags");
            SmokeAssert.Equal(2,actual["ui_choice"]!.GetValue<int>(),"actual UI-none flag");
            SmokeAssert.True(actual["close_status"] is JsonValue closed && closed.TryGetValue<int>(out _)
                && !actual["selected_leaf_from_wvt"]!.GetValue<bool>(),"actual CLOSE result and no forged verified signer");
        }

        async Task BadRegistry(string field,JsonNode value)
        {
            registry=Registry(module);registry[field]=value;
            await DenyAsync(async()=>{using var rejected=await Open(valid).ConfigureAwait(false);},"registry "+field).ConfigureAwait(false);
            registry=Registry(module);
        }
        await BadRegistry("registry_view",32).ConfigureAwait(false);
        await BadRegistry("provider_clsid","30000000-0000-4000-8000-000000000022").ConfigureAwait(false);
        await BadRegistry("machine_provider_present",false).ConfigureAwait(false);
        await BadRegistry("effective_inproc_path",module+"x").ConfigureAwait(false);
        await BadRegistry("machine_inproc_path",module+"x").ConfigureAwait(false);
        await BadRegistry("threading_model","Apartment").ConfigureAwait(false);
        await BadRegistry("hkcu_clsid_override_present",true).ConfigureAwait(false);
        await BadRegistry("registration_indirection_absent",false).ConfigureAwait(false);

        // Explicit ordinary-file identity denies symlink and hardlink aliases before trust.
        var link=Path.Combine(moduleDir,"linked-provider.dll");
        File.CreateSymbolicLink(link,module);
        try
        {
            var bad=PinDocument(context,link);await DeniedPin(bad,"reparse alias").ConfigureAwait(false);
        }
        finally{File.Delete(link);}
        SmokeAssert.True(CreateHardLink(link,module,IntPtr.Zero),"actual temporary hardlink fixture");
        try{await DeniedPin(valid,"ordinary host-security leaf cannot have extra hardlink").ConfigureAwait(false);}
        finally{File.Delete(link);}

        using(var lease=await Open(valid).ConfigureAwait(false))
        {
            SmokeAssert.True(!Directory.Exists(freshRoot),"preflight never creates the future root");
            Deny(()=>File.WriteAllBytes(pinPath,[9]),"held explicit reviewed pin blocks writes");
            Deny(()=>File.Move(pinPath,pinPath+"x"),"held explicit reviewed pin blocks rename");
            Deny(()=>File.WriteAllBytes(module,[9]),"held module blocks writes");
            Deny(()=>File.Move(module,module+"x"),"held module blocks rename");
            Deny(()=>Directory.Move(moduleDir,moduleDir+"x"),"held module ancestor blocks rename");
            Deny(()=>Directory.Move(intendedParent,intendedParent+"x"),"held absent-run parent blocks rename");
            SmokeAssert.True(Measured(lease) is null,"not observed means no compatibility evidence");
            Directory.CreateDirectory(freshRoot);
            _fresh!.Invoke(lease,[CancellationToken.None]);
            Deny(()=>Directory.Move(freshRoot,freshRoot+"x"),"actual created run identity held");
            var reads=registryCalls;
            Observe(lease,module,BaseAddress,Mapping());
            SmokeAssert.True(registryCalls>reads,"actual provider registration rechecked on sample");
            var row=Measured(lease)!;
            SmokeAssert.Equal("reviewed_host_security_provider",row["scope"]!.GetValue<string>(),"candidate observation only");
            SmokeAssert.Equal(Hash(FixtureBytes),row["sha256"]!.GetValue<string>(),"exact held measured identity");
            SmokeAssert.Equal(Clsid,row["provider_clsid"]!.GetValue<string>(),"exact registered provider");
            SmokeAssert.Equal(Pin("verified-leaf"),row["signer_leaf_der_sha256"]!.GetValue<string>(),"selected verified signer");
            SmokeAssert.True(trustCalls>0&&heldNameCalls>0,"actual held trust and NT-name boundaries reached");
        }
        Directory.Delete(freshRoot);
        await CheckMappedDenial("memory_type",0x00020000U,"not MEM_IMAGE").ConfigureAwait(false);
        await CheckMappedDenial("allocation_base",BaseAddress+4096,"foreign AllocationBase").ConfigureAwait(false);
        await CheckMappedDenial("mapped_nt_path",NtPath+"x","mapped NT path differs from retained file").ConfigureAwait(false);
        await CheckMappedDenial("query_complete",false,"VirtualQueryEx incomplete").ConfigureAwait(false);
        await CheckMappedDenial("mapped_name_complete",false,"mapped-name truncation").ConfigureAwait(false);

        async Task WithFreshLease(Action<IDisposable> action)
        {
            try
            {
                using var lease=await Open(valid).ConfigureAwait(false);
                Directory.CreateDirectory(freshRoot);_fresh!.Invoke(lease,[CancellationToken.None]);
                Observe(lease,module,BaseAddress,Mapping());action(lease);
            }
            finally{if(Directory.Exists(freshRoot))Directory.Delete(freshRoot);}
        }
        async Task CheckMappedDenial(string field,JsonNode value,string reason)
        {
            await WithFreshLease(lease=>{
                var bad=Mapping();bad[field]=value;Deny(()=>Observe(lease,module,BaseAddress,bad),reason);
            }).ConfigureAwait(false);
        }
        await WithFreshLease(lease=>
            Deny(()=>Observe(lease,alternate,BaseAddress,Mapping()),"same filename and bytes at a second path never inherit this pin")).ConfigureAwait(false);
        await WithFreshLease(lease=>{
            registry["hkcu_clsid_override_present"]=true;
            Deny(()=>Observe(lease,module,BaseAddress,Mapping()),"registry rotation during actual sample");
        }).ConfigureAwait(false);
        registry=Registry(module);
        await WithFreshLease(lease=>{
            registry["hkcu_clsid_override_present"]=true;
            Deny(()=>Measured(lease),"delayed terminal measurement cannot reuse stale registry evidence");
        }).ConfigureAwait(false);
        registry=Registry(module);
        await WithFreshLease(lease=>{
            heldNtPath=NtPath+"x";
            Deny(()=>Observe(lease,module,BaseAddress,Mapping()),"retained file mapped-name rotation");
        }).ConfigureAwait(false);
        heldNtPath=NtPath;
        await WithFreshLease(lease=>{
            heldNtPath=NtPath+"x";
            Deny(()=>Measured(lease),"delayed terminal measurement cannot reuse stale held NT name");
        }).ConfigureAwait(false);
        heldNtPath=NtPath;
        try
        {
            using var lease=await Open(valid).ConfigureAwait(false);
            registry["effective_inproc_path"]=module+"x";Directory.CreateDirectory(freshRoot);
            Deny(()=>_fresh!.Invoke(lease,[CancellationToken.None]),"registry rotates before actual fresh run/start");
        }
        finally{registry=Registry(module);if(Directory.Exists(freshRoot))Directory.Delete(freshRoot);}
        Directory.CreateDirectory(freshRoot);
        try{await DeniedPin(valid,"previous existing fresh-run root denied").ConfigureAwait(false);}
        finally{Directory.Delete(freshRoot);}
    }

    private static void CheckStartup(string root,JsonObject expected,JsonObject pin)
    {
        var manifest=Path.Combine(root,"runtime-manifest.json");var oldRoot=Path.Combine(root,"retained");
        var fresh=expected["fresh_run_root"]!.GetValue<string>();var pinPath=Path.Combine(root,"reviewed-pin.json");
        const string mode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security";
        string[] args=[mode,manifest,Pin("manifest"),oldRoot,fresh,pinPath,Hash(Raw(pin))];
        string Classify(string[] values)=>_classify!.Invoke(null,[values])!.ToString()!;
        SmokeAssert.Equal("PreparedRuntimeCandidateReuseWithReviewedHostSecurity",Classify(args),"one explicit closed candidate-only route");
        SmokeAssert.Equal("Invalid",Classify(args[..^1]),"no implicit pin hash");
        SmokeAssert.Equal("Invalid",Classify([..args,"--production"]),"no mixed mode");
        SmokeAssert.Equal("Invalid",Classify([..args[..^2],@"\\synthetic-server\share\pin.json",args[^1]]),"no UNC pin");
        SmokeAssert.Equal("PreparedRuntimeCandidateReuse",Classify(["--p0-prepared-runtime-candidate-reuse",manifest,Pin("manifest"),oldRoot,fresh]),"old route unchanged");
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName,string existingName,IntPtr reserved);
}
