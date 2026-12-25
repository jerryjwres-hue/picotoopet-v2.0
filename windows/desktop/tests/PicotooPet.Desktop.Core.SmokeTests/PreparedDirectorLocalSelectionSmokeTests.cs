using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Real held, ordinary local metadata/structural role files and existing policy lifecycle.
/// No actual media decode, model/runtime, signing key, Core transport, or execution.</summary>
internal static class PreparedDirectorLocalSelectionSmokeTests
{
    private const long Now=1798156845000L,Expires=Now+3600000L;
    private const string Approval="10000000-0000-4000-8000-000000000001";
    private const string Capability="10000000-0000-4000-8000-000000000002";
    private static readonly Guid IssuedShot=Guid.Parse("20000000-0000-4000-8000-00000000000b");
    private static MethodInfo? _open,_bind,_recheck;
    private static PropertyInfo? _revision;
    private sealed record Fixture(string Root,string PlanPath,string RecipePath,string GuidePath,string ManifestPath,
        string GatePath,string ActivationPath,JsonObject Manifest,JsonObject Grant,byte[] Plan,byte[] Recipe,byte[] Guide);

    internal static async Task RunAsync()
    {
        _open=typeof(P0ThreeShotAcceptanceGate).GetMethod("OpenPreparedDirectorSelectionAtPathAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_open is not null,"PREPARED_DIRECTOR_LOCAL_SELECTION_RED: scoped selection lease absent");
        var type=typeof(P0ThreeShotAcceptanceGate).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorPinnedLocalSelection");
        _bind=type?.GetMethod("BindGraphAsync",BindingFlags.NonPublic|BindingFlags.Instance);
        _recheck=type?.GetMethod("RecheckAsync",BindingFlags.NonPublic|BindingFlags.Instance);
        _revision=type?.GetProperty("Revision",BindingFlags.NonPublic|BindingFlags.Instance);
        SmokeAssert.True(type is not null && _bind is not null && _recheck is not null && _revision is not null,
            "PREPARED_DIRECTOR_LOCAL_SELECTION_RED: measured project pins absent");
        var temp=Path.GetFullPath(Path.GetTempPath());
        var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-pinned-selection-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp)&&!Directory.Exists(root),"isolated test root");
        Directory.CreateDirectory(root);
        try
        {
            await CheckHeldPolicyAsync(Create(root,"policy")).ConfigureAwait(false);
            await CheckPinnedSelectionAsync(Create(root,"selected")).ConfigureAwait(false);
            await CheckInvalidSelectionsAsync(root).ConfigureAwait(false);
        }
        finally
        {
            if(Directory.Exists(root)&&Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                &&Path.GetFileName(root).StartsWith("PicotooPet-R9-pinned-selection-synthetic-",StringComparison.Ordinal)
                &&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }

    private static byte[] Raw(JsonNode node)=>CanonicalJson.Serialize(node);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Pin(string value)=>ProductionSubmissionJournal.Hash("synthetic-pinned-selection-"+value);
    private static JsonObject Clone(JsonObject node)=>node.DeepClone().AsObject();
    private static JsonObject Revision(Fixture f)=>f.Manifest["revision"]!.AsObject();
    private static JsonObject RecipePin(Fixture f)=>Revision(f)["shots"]![0]!["recipe"]!.AsObject();
    private static JsonObject RecipeLocal(Fixture f)=>f.Manifest["recipes"]![0]!.AsObject();
    private static Fixture Create(string baseRoot,string name)
    {
        var test=Path.Combine(baseRoot,name);var root=Path.Combine(test,"project");
        var handoff=Path.Combine(test,"private-worker");
        Directory.CreateDirectory(root);Directory.CreateDirectory(handoff);
        var planPath=Path.Combine(root,"authored.json");var recipePath=Path.Combine(root,"shot.json");var guidePath=Path.Combine(root,"guide.png");
        var fixture=PreparedDirectorNativeSmokeTests.MakeBinding("first",49,changeOriginal:obj=>obj["guide"]=guidePath);
        var revision=fixture.Project;var row=revision["shots"]![0]!.AsObject();
        row["start_frame"]=0;row["end_frame"]=47;revision["planned_frames"]=47;
        var plan=Raw(new JsonObject{["title"]="Synthetic selected plan",["episode"]=1,["fps"]=24,["total_frames"]=47,
            ["cuts"]=new JsonArray(new JsonObject{["id"]=row["shot_id"]!.DeepClone(),["timeline_in"]=0,["timeline_out"]=47,
                ["frames"]=47,["purpose"]="Original synthetic metadata only."})});
        revision["plan_sha256"]=Hash(plan);revision["plan_bytes"]=plan.Length;
        var selection=new JsonObject{["schema"]="picotoopet.prepared-director-local-selection/1",
            ["selected_root"]=root,["revision"]=revision,["plan_relative_file"]="authored.json",
            ["recipes"]=new JsonArray(new JsonObject{["shot_id"]=row["shot_id"]!.DeepClone(),["recipe_relative_file"]="shot.json",
                ["materials"]=new JsonArray(new JsonObject{["role"]="guide",["project_relative_file"]="guide.png"})})};
        var raw=Raw(selection);var manifest=Path.Combine(handoff,"selection.json");
        var grant=new JsonObject{["schema_version"]="1.2",["mode"]="scoped_prepared_director",
            ["revision_digest"]=PreparedDirectorProjectRevision.Parse(Raw(revision)).CanonicalDigest,
            ["local_selection_sha256"]=Hash(raw),["approval_id"]=Approval,["approval_scope_sha256"]=Pin("approval"),
            ["capability_id"]=Capability,["build_sha256"]=Pin("build"),["renderer_contract_sha256"]=Pin("static"),
            ["runtime_manifest_sha256"]=Pin("runtime"),["expires_unix_ms"]=Expires};
        var gate=Path.Combine(handoff,"three-shot-acceptance.json");
        var activation=Path.Combine(handoff,"prepared-director-activation-"+Approval+".json");
        File.WriteAllBytes(planPath,plan);File.WriteAllBytes(recipePath,fixture.Original);
        // Only the existing 24-byte structural PNG header fixture, not a photograph or decodable image.
        var guide=fixture.Materials["guide"];File.WriteAllBytes(guidePath,guide);File.WriteAllBytes(manifest,raw);
        File.WriteAllBytes(gate,Raw(grant));File.WriteAllBytes(gate+".armed",[1]);File.WriteAllBytes(activation,Raw(grant));
        return new(root,planPath,recipePath,guidePath,manifest,gate,activation,selection,grant,plan,fixture.Original,guide);
    }

    private static async Task<IDisposable> Open(Fixture fixture,byte[]? expected=null,Func<long>? clock=null,CancellationToken ct=default)
    {
        var task=(Task)_open!.Invoke(null,[fixture.GatePath,fixture.ManifestPath,expected??Raw(fixture.Grant),clock??(()=>Now),ct])!;
        await task.ConfigureAwait(false);
        return (IDisposable)(task.GetType().GetProperty("Result")!.GetValue(task)
            ??throw new InvalidDataException("selection is held"));
    }
    private static Task<PreparedDirectorBoundGraph> Bind(IDisposable lease,string shotId,Guid issued)
        =>(Task<PreparedDirectorBoundGraph>)_bind!.Invoke(lease,[shotId,issued,CancellationToken.None])!;
    private static Task Recheck(IDisposable lease)=>(Task)_recheck!.Invoke(lease,[CancellationToken.None])!;
    private static async Task RejectAsync(Func<Task> action,string reason)
    {
        try{await action().ConfigureAwait(false);}
        catch(Exception e)when(e is InvalidDataException or IOException or UnauthorizedAccessException or ProductionWorkerException or ObjectDisposedException){return;}
        catch(TargetInvocationException e)when(e.InnerException is InvalidDataException or IOException or UnauthorizedAccessException or ProductionWorkerException or ObjectDisposedException){return;}
        throw new InvalidOperationException("Local scoped selection admitted invalid evidence: "+reason);
    }
    private static async Task Deny(Fixture fixture,string reason,byte[]? expected=null,long now=Now)
        =>await RejectAsync(async()=>{using var unexpected=await Open(fixture,expected,()=>now).ConfigureAwait(false);},reason).ConfigureAwait(false);
    private static void RequireWriteDenied(string path,byte[] bytes,string reason)
    {
        try{File.WriteAllBytes(path,bytes);}
        catch(IOException){return;}catch(UnauthorizedAccessException){return;}
        throw new InvalidOperationException("Scoped read lease did not protect "+reason);
    }
    private static void RequireRenameDenied(string path,bool directory,string reason)
    {
        var other=path+"-rename-test";
        try{if(directory)Directory.Move(path,other);else File.Move(path,other);}
        catch(IOException){return;}catch(UnauthorizedAccessException){return;}
        if(directory)Directory.Move(other,path);else File.Move(other,path);
        throw new InvalidOperationException("Scoped read lease did not prevent rename: "+reason);
    }
    private static void DenyResearch(string path)
    {
        try{P0ThreeShotAcceptanceGate.RequireNoScopedWanReservation(path);
            throw new InvalidOperationException("other research accepted recognizable prepared scope");}
        catch(ProductionWorkerException){}
    }
    private static void Rewrite(Fixture f)
    {
        // Simulates a separately supplied, self-consistent selected review metadata revision.
        // This is not an actual operator action or current Core grant.
        File.WriteAllBytes(f.ManifestPath,Raw(f.Manifest));
        f.Grant["local_selection_sha256"]=Hash(Raw(f.Manifest));
        f.Grant["revision_digest"]=PreparedDirectorProjectRevision.Parse(Raw(Revision(f))).CanonicalDigest;
        File.WriteAllBytes(f.GatePath,Raw(f.Grant));File.WriteAllBytes(f.ActivationPath,Raw(f.Grant));
    }

    private static async Task CheckHeldPolicyAsync(Fixture f)
    {
        var raw=Raw(f.Grant);File.Delete(f.GatePath+".armed");
        await Deny(f,"missing existing armed marker must not implicitly enable").ConfigureAwait(false);
        SmokeAssert.True(!File.Exists(f.GatePath+".armed"),"prepared policy read never auto-arms missing marker");
        File.WriteAllBytes(f.GatePath+".armed",[1]);File.WriteAllBytes(f.ActivationPath,[0]);
        await Deny(f,"exact activation tombstone absent/changed").ConfigureAwait(false);
        File.WriteAllBytes(f.ActivationPath,raw);
        var hold=Raw(new JsonObject{["schema_version"]="1.0",["mode"]="hold"});
        File.WriteAllBytes(f.GatePath,hold);await Deny(f,"existing HOLD is not reinterpretation as prepared authority").ConfigureAwait(false);
        SmokeAssert.True(File.ReadAllBytes(f.GatePath).AsSpan().SequenceEqual(hold),"HOLD unchanged");
        File.WriteAllBytes(f.GatePath,raw);await Deny(f,"expiry equality held",now:Expires).ConfigureAwait(false);
        var wrong=Clone(f.Grant);wrong["approval_scope_sha256"]=Pin("foreign-approval");
        await Deny(f,"independently expected scope mismatch",Raw(wrong)).ConfigureAwait(false);
        wrong=Clone(f.Grant);wrong["runtime_manifest_sha256"]=Pin("foreign-runtime");
        await Deny(f,"different measured runtime pin",Raw(wrong)).ConfigureAwait(false);
        var duplicate=System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(raw).Replace(
            "\"mode\":\"scoped_prepared_director\"","\"mode\":\"scoped_prepared_director\",\"mode\":\"scoped_prepared_director\"",StringComparison.Ordinal));
        File.WriteAllBytes(f.GatePath,duplicate);File.WriteAllBytes(f.ActivationPath,duplicate);
        await Deny(f,"duplicate raw protected policy field",duplicate).ConfigureAwait(false);
        File.WriteAllBytes(f.GatePath,raw);File.WriteAllBytes(f.ActivationPath,raw);
        // Real old entry must not treat an explicit prepared permit as old Wan or research permission.
        try{using var old=P0ThreeShotAcceptanceGate.AcquireSubmissionPermitAtPath(IssuedShot.ToString("D"),Pin("legacy"),f.GatePath);
            throw new InvalidOperationException("old submission accepted protected prepared scope");}
        catch(ProductionWorkerException){}
        DenyResearch(f.GatePath);
        var expired=Clone(f.Grant);expired["expires_unix_ms"]=1;
        File.WriteAllBytes(f.GatePath,Raw(expired));File.WriteAllBytes(f.ActivationPath,Raw(expired));DenyResearch(f.GatePath);
        var malformed=Clone(f.Grant);malformed["runtime_manifest_sha256"]="invalid";
        File.WriteAllBytes(f.GatePath,Raw(malformed));File.WriteAllBytes(f.ActivationPath,Raw(malformed));DenyResearch(f.GatePath);
        File.WriteAllBytes(f.GatePath,raw);File.WriteAllBytes(f.ActivationPath,[0]);DenyResearch(f.GatePath);
        File.WriteAllBytes(f.ActivationPath,raw);
        // Valid recognizable JSON with excessive trailing whitespace must never become
        // permissive legacy HOLD or create a marker, even if policy parse is deliberately capped.
        var oversized=raw.Concat(System.Text.Encoding.UTF8.GetBytes(new string(' ',1025))).ToArray();
        File.WriteAllBytes(f.GatePath,oversized);DenyResearch(f.GatePath);
        await Deny(f,"oversized policy with existing armed marker").ConfigureAwait(false);
        File.Delete(f.GatePath+".armed");DenyResearch(f.GatePath);
        await Deny(f,"oversized policy without armed marker").ConfigureAwait(false);
        SmokeAssert.True(!File.Exists(f.GatePath+".armed"),"oversized/ambiguous policy never implicitly arms");
        var partial=System.Text.Encoding.UTF8.GetBytes("{\"mode\":\"scoped_prepared_director\",");
        File.WriteAllBytes(f.GatePath,partial);DenyResearch(f.GatePath);
        SmokeAssert.True(!File.Exists(f.GatePath+".armed"),"recognizable truncated prepared policy never implicitly arms");
        // The entire new schema is reserved even if its mode is omitted or malformed.
        var badMode=Clone(f.Grant);badMode["mode"]="typo";
        File.WriteAllBytes(f.GatePath,Raw(badMode));DenyResearch(f.GatePath);
        SmokeAssert.True(!File.Exists(f.GatePath+".armed"),"new schema with wrong mode never arms");
        badMode.Remove("mode");File.WriteAllBytes(f.GatePath,Raw(badMode));DenyResearch(f.GatePath);
        SmokeAssert.True(!File.Exists(f.GatePath+".armed"),"new schema without mode never arms");
        badMode["mode"]=17;File.WriteAllBytes(f.GatePath,Raw(badMode));DenyResearch(f.GatePath);
        SmokeAssert.True(!File.Exists(f.GatePath+".armed"),"new schema with nonstring mode never arms");
        File.WriteAllBytes(f.GatePath,raw);
        var otherMarker=Path.Combine(Path.GetDirectoryName(f.GatePath)!,"synthetic-link-target.armed");
        File.WriteAllBytes(otherMarker,[1]);File.CreateSymbolicLink(f.GatePath+".armed",otherMarker);
        try{DenyResearch(f.GatePath);await Deny(f,"armed marker is a reparse point").ConfigureAwait(false);}
        finally{File.Delete(f.GatePath+".armed");}
        File.WriteAllBytes(f.GatePath+".armed",[1]);
        using(var busy=new FileStream(f.GatePath,FileMode.Open,FileAccess.Read,FileShare.None))DenyResearch(f.GatePath);
        File.WriteAllBytes(f.GatePath,hold);
        P0ThreeShotAcceptanceGate.RequireNoScopedWanReservation(f.GatePath); // unchanged explicit legacy HOLD semantics.
        File.WriteAllBytes(f.GatePath,raw);
    }

    private static async Task CheckPinnedSelectionAsync(Fixture f)
    {
        var selected=PreparedDirectorProjectRevision.Parse(Raw(Revision(f)));var shot=selected.Shots[0];
        var now=Now;
        using(var lease=await Open(f,clock:()=>now).ConfigureAwait(false))
        {
            var revision=(PreparedDirectorProjectRevision)_revision!.GetValue(lease)!;
            SmokeAssert.Equal(selected.CanonicalDigest,revision.CanonicalDigest,"actual local plan/recipe metadata pinned");
            SmokeAssert.Equal(47,revision.PlannedFrames,"actual authored span differs from 49 raw candidate frames");
            var bound=await Bind(lease,shot.ShotId,IssuedShot).ConfigureAwait(false);
            var direct=PreparedDirectorGraphBinding.Bind(shot.Recipe,f.Recipe,new Dictionary<string,byte[]>(StringComparer.Ordinal){["guide"]=f.Guide},IssuedShot);
            SmokeAssert.Equal(direct.GraphDigest,bound.GraphDigest,"actual one-shot bytes into existing stock graph binder");
            await Recheck(lease).ConfigureAwait(false);
            RequireWriteDenied(f.GatePath,Raw(f.Grant),"existing policy");
            RequireWriteDenied(f.GatePath+".armed",[1],"existing armed marker");
            RequireRenameDenied(f.GatePath+".armed",false,"armed marker");
            RequireRenameDenied(f.Root,true,"selected project root");
            RequireRenameDenied(Path.GetDirectoryName(f.ManifestPath)!,true,"private manifest parent");
            RequireWriteDenied(f.ActivationPath,Raw(f.Grant),"activation receipt");
            RequireWriteDenied(f.ManifestPath,Raw(f.Manifest),"selection manifest");
            RequireWriteDenied(f.PlanPath,f.Plan,"authored plan");RequireWriteDenied(f.RecipePath,f.Recipe,"original recipe");
            RequireWriteDenied(f.GuidePath,f.Guide,"structural role file");
            await RejectAsync(()=>Bind(lease,"foreign-shot",IssuedShot),"unselected shot").ConfigureAwait(false);
            await RejectAsync(()=>Bind(lease,shot.ShotId,Guid.Empty),"nil issued ID").ConfigureAwait(false);
            await Recheck(lease).ConfigureAwait(false);
            now=Expires;await RejectAsync(()=>Recheck(lease),"held gate expires under actual changing test clock").ConfigureAwait(false);
            await RejectAsync(()=>Bind(lease,shot.ShotId,IssuedShot),"expired held selection cannot bind fresh graph").ConfigureAwait(false);
        }
        // On normal disposal all original read-only pins release; no mutation by provider.
        SmokeAssert.True(File.ReadAllBytes(f.PlanPath).AsSpan().SequenceEqual(f.Plan)
            && File.ReadAllBytes(f.RecipePath).AsSpan().SequenceEqual(f.Recipe)
            && File.ReadAllBytes(f.GuidePath).AsSpan().SequenceEqual(f.Guide),"original source bytes unchanged");
        File.WriteAllBytes(f.GuidePath,f.Guide);
    }

    private static async Task CheckInvalidSelectionsAsync(string root)
    {
        var f=Create(root,"manifest-tamper");File.WriteAllBytes(f.ManifestPath,[1]);await Deny(f,"manifest raw digest changed").ConfigureAwait(false);
        f=Create(root,"plan-tamper");File.WriteAllBytes(f.PlanPath,[1]);await Deny(f,"plan hash/length changed").ConfigureAwait(false);
        f=Create(root,"recipe-tamper");File.WriteAllBytes(f.RecipePath,[1]);await Deny(f,"recipe hash/length changed").ConfigureAwait(false);
        f=Create(root,"role-tamper");var changed=(byte[])f.Guide.Clone();changed[^1]^=1;
        File.WriteAllBytes(f.GuidePath,changed);await Deny(f,"material same-length different digest").ConfigureAwait(false);
        f=Create(root,"role-missing");File.Delete(f.GuidePath);await Deny(f,"material missing").ConfigureAwait(false);
        f=Create(root,"path-traversal");RecipeLocal(f)["recipe_relative_file"]="../shot.json";Rewrite(f);await Deny(f,"manifest relative escape").ConfigureAwait(false);
        f=Create(root,"role-forbidden-alias");RecipeLocal(f)["materials"]![0]!["project_relative_file"]="COM¹.png";
        Rewrite(f);await Deny(f,"reserved DOS alias").ConfigureAwait(false);
        f=Create(root,"role-extra");RecipeLocal(f)["materials"]!.AsArray().Add(new JsonObject{["role"]="voice",["project_relative_file"]="voice.wav"});
        Rewrite(f);await Deny(f,"extra role not in reviewed revision").ConfigureAwait(false);
        f=Create(root,"source-outside");var outside=Path.Combine(root,"outside-guide.png");File.WriteAllBytes(outside,f.Guide);
        var original=JsonNode.Parse(f.Recipe)!.AsObject();original["guide"]=outside;var other=Raw(original);
        File.WriteAllBytes(f.RecipePath,other);RecipePin(f)["recipe_sha256"]=Hash(other);RecipePin(f)["recipe_bytes"]=other.Length;Rewrite(f);
        await Deny(f,"original recipe references exact bytes outside selected root").ConfigureAwait(false);
        f=Create(root,"reparse-role");var linked=Path.Combine(f.Root,"linked.png");
        File.CreateSymbolicLink(linked,outside);
        try
        {
            var reparseRecipe=JsonNode.Parse(f.Recipe)!.AsObject();reparseRecipe["guide"]=linked;var linkRecipe=Raw(reparseRecipe);
            File.WriteAllBytes(f.RecipePath,linkRecipe);RecipePin(f)["recipe_sha256"]=Hash(linkRecipe);RecipePin(f)["recipe_bytes"]=linkRecipe.Length;
            RecipeLocal(f)["materials"]![0]!["project_relative_file"]="linked.png";Rewrite(f);
            await Deny(f,"actual reparse leaf targets same pinned digest outside selected root").ConfigureAwait(false);
        }
        finally{File.Delete(linked);}
        f=Create(root,"authored-range");var plan=JsonNode.Parse(f.Plan)!.AsObject();
        plan["total_frames"]=46;plan["cuts"]![0]!["timeline_out"]=46;plan["cuts"]![0]!["frames"]=46;
        var different=Raw(plan);File.WriteAllBytes(f.PlanPath,different);
        Revision(f)["plan_sha256"]=Hash(different);Revision(f)["plan_bytes"]=different.Length;Rewrite(f);
        await Deny(f,"self-consistent plan bytes but authored rows disagree").ConfigureAwait(false);
        f=Create(root,"unsupported-padding");
        var tooLong=JsonNode.Parse(f.Plan)!.AsObject();tooLong["total_frames"]=50;tooLong["cuts"]![0]!["timeline_out"]=50;tooLong["cuts"]![0]!["frames"]=50;
        var longPlan=Raw(tooLong);File.WriteAllBytes(f.PlanPath,longPlan);
        Revision(f)["plan_sha256"]=Hash(longPlan);Revision(f)["plan_bytes"]=longPlan.Length;Revision(f)["planned_frames"]=50;
        Revision(f)["shots"]![0]!["end_frame"]=50;Rewrite(f);
        await Deny(f,"planned span exceeds measured fixed candidate frame budget").ConfigureAwait(false);
        f=Create(root,"expires-during-open");var reads=0;
        await RejectAsync(async()=>{using var unexpected=await Open(f,clock:()=>++reads==1?Now:Expires).ConfigureAwait(false);},
            "actual clock expires before the slow selection open returns").ConfigureAwait(false);
        SmokeAssert.True(reads>=2,"open rechecks current time after held file measurement");
        f=Create(root,"cancellation");using var cancel=new CancellationTokenSource();cancel.Cancel();
        try{using var unexpected=await Open(f,ct:cancel.Token).ConfigureAwait(false);throw new InvalidOperationException("cancelled selected file open");}
        catch(OperationCanceledException){}
        catch(TargetInvocationException e)when(e.InnerException is OperationCanceledException){}
    }
}
