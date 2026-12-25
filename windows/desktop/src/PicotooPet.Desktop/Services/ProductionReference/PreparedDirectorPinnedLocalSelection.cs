using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services.QualityObservation;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Local explicit policy identity only. Core admission and actual measured runtime remain separate.
/// This phase never creates or arms a policy or accesses a worker key.</summary>
internal sealed class PreparedDirectorScopedPolicy
{
    internal const string Mode="scoped_prepared_director";
    internal const int MaximumBytes=1024;
    private const long MaximumUnixMs=253402300799999L;
    private static readonly string[] Fields=["schema_version","mode","revision_digest","local_selection_sha256",
        "approval_id","approval_scope_sha256","capability_id","build_sha256","renderer_contract_sha256","runtime_manifest_sha256","expires_unix_ms"];
    private static readonly string[] Digests=["revision_digest","local_selection_sha256","approval_scope_sha256",
        "build_sha256","renderer_contract_sha256","runtime_manifest_sha256"];
    private readonly byte[] _canonical;
    internal string RevisionDigest{get;}
    internal string SelectionSha256{get;}
    internal string ApprovalId{get;}
    internal long ExpiresUnixMs{get;}
    private PreparedDirectorScopedPolicy(JsonElement root)
    {
        PreparedDirectorJson.Exact(root,Fields);
        Require(PreparedDirectorJson.Text(root,"schema_version")=="1.2" && PreparedDirectorJson.Text(root,"mode")==Mode);
        foreach(var digest in Digests)Require(PreparedDirectorJson.Hash(root,digest).Any(static c=>c!='0'));
        ApprovalId=PreparedDirectorJson.Text(root,"approval_id");
        Require(PreparedDirectorJournalPolicy.IsId(ApprovalId)
            && PreparedDirectorJournalPolicy.IsId(PreparedDirectorJson.Text(root,"capability_id")));
        var expiry=root.GetProperty("expires_unix_ms");
        Require(expiry.ValueKind==JsonValueKind.Number && expiry.TryGetInt64(out _)
            && expiry.GetInt64() is >0 and <=MaximumUnixMs);
        ExpiresUnixMs=expiry.GetInt64();
        RevisionDigest=PreparedDirectorJson.Text(root,"revision_digest");SelectionSha256=PreparedDirectorJson.Text(root,"local_selection_sha256");
        _canonical=CanonicalJson.Serialize(JsonNode.Parse(root.GetRawText())!);
    }
    internal static bool Recognizes(JsonElement root)=>root.ValueKind==JsonValueKind.Object
        && root.EnumerateObject().Any(static property=>property.Value.ValueKind==JsonValueKind.String
            && (property.NameEquals("mode") && property.Value.GetString()==Mode
                || property.NameEquals("schema_version") && property.Value.GetString()=="1.2"));
    internal static PreparedDirectorScopedPolicy Parse(JsonElement root)=>new(root);
    internal static PreparedDirectorScopedPolicy Parse(byte[] bytes)
    {
        using var doc=PreparedDirectorJson.Parse(bytes,MaximumBytes);
        var result=Parse(doc.RootElement);Require(result.MatchesRaw(bytes));return result;
    }
    internal bool MatchesRaw(byte[] raw)=>raw.AsSpan().SequenceEqual(_canonical);
    internal void RequireCurrent(long now)=>Require(now>0 && now<=MaximumUnixMs && now<ExpiresUnixMs);
    internal static void Require(bool condition)
    {if(!condition)throw new InvalidDataException("PREPARED_DIRECTOR_LOCAL_SELECTION_INVALID");}
}

/// <summary>Owned read-only selected project and its exact existing permit. This is not a runtime lease,
/// Core claim or measured/decoded media. Bind one shot from its held original bytes; no path is
/// opened again by the bound graph. The actual producer must also validate full local media, current
/// paired authority, stable issued mapping, fixed runtime and fresh reservation before any POST.</summary>
internal sealed class PreparedDirectorPinnedLocalSelection : IDisposable
{
    private const int ManifestLimit=256<<10,PlanLimit=1<<20,RecipeLimit=16<<10;
    private static readonly string[] ManifestFields=["schema","selected_root","revision","plan_relative_file","recipes"];
    private static readonly string[] RecipeFields=["shot_id","recipe_relative_file","materials"];
    private static readonly string[] RoleFields=["role","project_relative_file"];
    // Same pinned Windows namespace/leaf primitives as the actual reviewed offline editor.
    private readonly Dictionary<string,LocalEditorialDirectoryChain> _directories=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,LocalEditorialPinnedFile> _files=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,ShotPins> _shots=new(StringComparer.Ordinal);
    private readonly PreparedDirectorScopedPolicy _policy;
    private readonly Func<long> _clock;
    private readonly SemaphoreSlim _binding=new(1,1);
    private LocalEditorialDirectoryChain? _projectRoot;
    private string? _root;
    private PreparedDirectorProjectRevision? _revision;
    private bool _disposed;
    internal PreparedDirectorProjectRevision Revision=>_revision??throw Invalid();
    private PreparedDirectorPinnedLocalSelection(PreparedDirectorScopedPolicy policy,Func<long> clock)
    {_policy=policy;_clock=clock;}

    internal static async Task<PreparedDirectorPinnedLocalSelection> OpenAsync(string policyPath,string manifestPath,
        byte[] exactExpectedGrant,Func<long> utcNowUnixMs,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(utcNowUnixMs);ct.ThrowIfCancellationRequested();
        var policy=PreparedDirectorScopedPolicy.Parse(exactExpectedGrant);policy.RequireCurrent(utcNowUnixMs());
        var lease=new PreparedDirectorPinnedLocalSelection(policy,utcNowUnixMs);
        try
        {
            await lease.LoadAsync(policyPath,manifestPath,ct).ConfigureAwait(false);
            await lease.RecheckAsync(ct).ConfigureAwait(false);
            return lease;
        }
        catch{lease.Dispose();throw;}
    }

    private async Task LoadAsync(string policyPath,string manifestPath,CancellationToken ct)
    {
        var path=SafeAbsolute(policyPath);var manifest=SafeAbsolute(manifestPath);
        // Exact existing policy namespace and explicit private selected manifest sibling.
        Require(Path.GetFileName(path)=="three-shot-acceptance.json"
            && StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(path),Path.GetDirectoryName(manifest))
            && Path.GetExtension(manifest)==".json" && !StringComparer.OrdinalIgnoreCase.Equals(path,manifest));
        var parent=DirectoryFor(Path.GetDirectoryName(path)!);
        var gate=Pin(path,parent,PreparedDirectorScopedPolicy.MaximumBytes);
        var armed=Pin(path+".armed",parent,1);
        var activation=Pin(Path.Combine(Path.GetDirectoryName(path)!,"prepared-director-activation-"+_policy.ApprovalId+".json"),
            parent,PreparedDirectorScopedPolicy.MaximumBytes);
        var gateBytes=await ReadAsync(gate,PreparedDirectorScopedPolicy.MaximumBytes,ct).ConfigureAwait(false);
        Require(_policy.MatchesRaw(gateBytes));
        var armedBytes=await ReadAsync(armed,1,ct).ConfigureAwait(false);Require(armedBytes.Length==1 && armedBytes[0]==1);
        Require(_policy.MatchesRaw(await ReadAsync(activation,PreparedDirectorScopedPolicy.MaximumBytes,ct).ConfigureAwait(false)));
        var manifestPin=Pin(manifest,parent,ManifestLimit);
        var raw=await ReadAsync(manifestPin,ManifestLimit,ct).ConfigureAwait(false);
        Require(PreparedDirectorJson.Digest(raw)==_policy.SelectionSha256);
        using var doc=PreparedDirectorJson.Parse(raw,ManifestLimit);
        var value=doc.RootElement;PreparedDirectorJson.Exact(value,ManifestFields);
        Require(PreparedDirectorJson.Text(value,"schema")=="picotoopet.prepared-director-local-selection/1");
        _revision=PreparedDirectorProjectRevision.Parse(Encoding.UTF8.GetBytes(value.GetProperty("revision").GetRawText()));
        Require(_revision.CanonicalDigest==_policy.RevisionDigest);
        var root=SafeAbsolute(PreparedDirectorJson.Text(value,"selected_root"));
        Require(!StringComparer.OrdinalIgnoreCase.Equals(Path.GetPathRoot(root),root));
        _root=Path.TrimEndingDirectorySeparator(root);
        _projectRoot=DirectoryFor(_root);
        var plan=PinSelected(RelativePath(PreparedDirectorJson.Text(value,"plan_relative_file"),".json"),PlanLimit);
        var planBytes=await ReadAsync(plan,PlanLimit,ct).ConfigureAwait(false);
        Require(planBytes.Length==Revision.PlanBytes && PreparedDirectorJson.Digest(planBytes)==Revision.PlanSha256);
        var worklist=LocalEditorialReviewReader.ParsePinnedPreparedDirectorPlan(planBytes,Revision.PlanSha256,ct);
        Require(worklist.Fps==Revision.Fps && worklist.PlannedFrames==Revision.PlannedFrames
            && worklist.Rows.Count==Revision.Shots.Count);
        var recipes=value.GetProperty("recipes");
        Require(recipes.ValueKind==JsonValueKind.Array && recipes.GetArrayLength()==Revision.Shots.Count);
        var index=0;
        foreach(var recipe in recipes.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var shot=Revision.Shots[index];var row=worklist.Rows[index++];
            Require(row.ShotId==shot.ShotId && row.StartFrame==shot.StartFrame && row.EndFrame==shot.EndFrame
                && row.PlannedFrames<=shot.Recipe.Frames
                && (row.SourceRenderFrames is null || row.SourceRenderFrames==shot.Recipe.Frames));
            PreparedDirectorJson.Exact(recipe,RecipeFields);Require(PreparedDirectorJson.Text(recipe,"shot_id")==shot.ShotId);
            var source=PinSelected(RelativePath(PreparedDirectorJson.Text(recipe,"recipe_relative_file"),".json"),RecipeLimit);
            var sourceBytes=await ReadAsync(source,RecipeLimit,ct).ConfigureAwait(false);
            Require(sourceBytes.Length==shot.Recipe.RecipeBytes && PreparedDirectorJson.Digest(sourceBytes)==shot.Recipe.RecipeSha256);
            using var recipeDoc=PreparedDirectorJson.Parse(sourceBytes,RecipeLimit);
            var original=recipeDoc.RootElement;
            var roles=recipe.GetProperty("materials");
            Require(roles.ValueKind==JsonValueKind.Array && roles.GetArrayLength()==shot.Recipe.Materials.Count);
            var pins=new Dictionary<string,LocalEditorialPinnedFile>(StringComparer.Ordinal);
            var roleBytes=new Dictionary<string,byte[]>(StringComparer.Ordinal);
            var ri=0;
            foreach(var role in roles.EnumerateArray())
            {
                PreparedDirectorJson.Exact(role,RoleFields);
                var material=shot.Recipe.Materials[ri++];var name=PreparedDirectorJson.Text(role,"role");
                Require(name==material.Role);
                var extension=name=="voice"?".wav":".png";
                var relative=RelativePath(PreparedDirectorJson.Text(role,"project_relative_file"),extension);
                var declared=SafeAbsolute(PreparedDirectorJson.Text(original,name));
                // The original recipe's path and the explicitly selected local mapping must both
                // designate the same ordinary file under the actual verified project root.
                Require(StringComparer.OrdinalIgnoreCase.Equals(declared,relative));
                var pinned=PinSelected(relative,material.Bytes);
                var bytes=await ReadAsync(pinned,material.Bytes,ct).ConfigureAwait(false);
                Require(bytes.Length==material.Bytes && PreparedDirectorJson.Digest(bytes)==material.Sha256);
                pins.Add(name,pinned);roleBytes.Add(name,bytes);
            }
            // Reuse the closed recipe/role/fingerprint validator. This placeholder graph is
            // discarded and supplies NO issued shot identity or graph digest to Core.
            _=PreparedDirectorGraphBinding.Bind(shot.Recipe,sourceBytes,roleBytes,Guid.ParseExact("00000000-0000-0000-0000-000000000001","D"));
            _shots.Add(shot.ShotId,new(shot.Recipe,source,pins));
        }
    }

    internal Task RecheckAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);ct.ThrowIfCancellationRequested();_policy.RequireCurrent(_clock());
        foreach(var chain in _directories.Values){ct.ThrowIfCancellationRequested();chain.Recheck();}
        foreach(var file in _files.Values){ct.ThrowIfCancellationRequested();file.Recheck();}
        _policy.RequireCurrent(_clock());ct.ThrowIfCancellationRequested();return Task.CompletedTask;
    }

    internal async Task<PreparedDirectorBoundGraph> BindGraphAsync(string shotId,Guid issuedShotTaskId,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);Require(issuedShotTaskId!=Guid.Empty);
        if(!_shots.TryGetValue(shotId,out var pins))throw Invalid();
        await _binding.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RecheckAsync(ct).ConfigureAwait(false);
            var recipe=await ReadAsync(pins.Recipe,RecipeLimit,ct).ConfigureAwait(false);
            var roles=new Dictionary<string,byte[]>(StringComparer.Ordinal);
            foreach(var material in pins.Expected.Materials)
                roles.Add(material.Role,await ReadAsync(pins.Materials[material.Role],material.Bytes,ct).ConfigureAwait(false));
            var graph=PreparedDirectorGraphBinding.Bind(pins.Expected,recipe,roles,issuedShotTaskId);
            await RecheckAsync(ct).ConfigureAwait(false);return graph;
        }
        finally{_binding.Release();}
    }

    private LocalEditorialDirectoryChain DirectoryFor(string path)
    {
        if(_directories.TryGetValue(path,out var existing)){existing.Recheck();return existing;}
        var chain=new LocalEditorialDirectoryChain(path);
        try{_directories.Add(path,chain);return chain;}
        catch{chain.Dispose();throw;}
    }
    private LocalEditorialPinnedFile Pin(string file,LocalEditorialDirectoryChain parent,int limit)
    {
        if(_files.TryGetValue(file,out var existing))
        {existing.Recheck();Require(existing.Identity.Length>0 && existing.Identity.Length<=limit);return existing;}
        var pin=new LocalEditorialPinnedFile(file,parent);
        try
        {
            Require(pin.Identity.Length>0 && pin.Identity.Length<=limit && pin.Stream.Length==pin.Identity.Length);
            _files.Add(file,pin);return pin;
        }
        catch{pin.Dispose();throw;}
    }
    private LocalEditorialPinnedFile PinSelected(string file,int limit)
    {
        var root=_projectRoot??throw Invalid();
        var parent=DirectoryFor(Path.GetDirectoryName(file)!);
        Require(parent.HasAncestor(root.Last));
        var pin=Pin(file,parent,limit);
        Require(pin.Identity.FinalPath.StartsWith(root.Last.FinalPath+Path.DirectorySeparatorChar,StringComparison.Ordinal));
        return pin;
    }
    private string RelativePath(string value,string extension)
    {
        Require(value.Length is >0 and <=1024 && !Path.IsPathRooted(value) && !value.Contains(':'));
        RequireSegments(value);
        var root=_root??throw Invalid();
        var full=SafeAbsolute(Path.Combine(root,value));
        Require(full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
            && Path.GetExtension(full).Equals(extension,StringComparison.OrdinalIgnoreCase));
        return full;
    }
    private static string SafeAbsolute(string path)
    {
        Require(MasterVideoPathPolicy.IsSafeLocalFullyQualified(path));RequireSegments(path[3..]);
        return DeployedVisualObservationRuntime.LocalPath(path.Replace('/','\\'));
    }
    private static void RequireSegments(string path)
    {
        foreach(var part in path.Split('/','\\'))
        {
            Require(part.Length>0 && part is not "." and not ".." && part[^1] is not '.' and not ' '
                && !part.Any(static c=>c<' ' || c is ':' or '<' or '>' or '\u0022' or '|' or '?' or '*'));
            var stem=part.Split('.')[0].TrimEnd(' ');
            // Win32 also reserves superscript digits for its COM/LPT device names.
            Require(!(stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase))
                && stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3'));
        }
    }
    private static async Task<byte[]> ReadAsync(LocalEditorialPinnedFile pin,int maximum,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();pin.Recheck();
        Require(pin.Stream.Length==pin.Identity.Length && pin.Identity.Length>0 && pin.Identity.Length<=maximum);
        var bytes=new byte[checked((int)pin.Identity.Length)];
        pin.Stream.Position=0;await pin.Stream.ReadExactlyAsync(bytes,ct).ConfigureAwait(false);
        Require(pin.Stream.ReadByte()==-1);pin.Recheck();ct.ThrowIfCancellationRequested();return bytes;
    }
    private static void Require(bool condition)=>PreparedDirectorScopedPolicy.Require(condition);
    private static InvalidDataException Invalid()=>new("PREPARED_DIRECTOR_LOCAL_SELECTION_INVALID");
    public void Dispose()
    {
        if(_disposed)return;_disposed=true;
        foreach(var file in _files.Values.Reverse())file.Dispose();_files.Clear();
        foreach(var chain in _directories.Values.Reverse())chain.Dispose();_directories.Clear();
        _binding.Dispose();
    }
    private sealed record ShotPins(PreparedDirectorRecipe Expected,LocalEditorialPinnedFile Recipe,
        IReadOnlyDictionary<string,LocalEditorialPinnedFile> Materials);
}
