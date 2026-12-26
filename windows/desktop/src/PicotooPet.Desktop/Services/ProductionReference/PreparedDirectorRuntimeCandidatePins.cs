using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services.QualityObservation;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Private, explicitly selected installed-byte candidate, never enrollment or live authority.</summary>
internal static class PreparedDirectorRuntimeCandidatePaths
{
    internal static bool IsSafeSyntax(string? path)
    {
        if(!MasterVideoPathPolicy.IsSafeLocalFullyQualified(path))return false;
        try
        {
            var value=path!.Replace('/','\\');
            return !string.Equals(value,Path.GetPathRoot(value),StringComparison.OrdinalIgnoreCase)
                && string.Equals(value,Path.GetFullPath(value),StringComparison.OrdinalIgnoreCase)
                && Segments(value[3..].Split('\\'));
        }
        catch(ArgumentException){return false;}
    }
    internal static string Local(string path)
    {
        Require(IsSafeSyntax(path));
        return DeployedVisualObservationRuntime.LocalPath(path.Replace('/','\\'));
    }
    internal static string Relative(string root,string relative)
    {
        Require(relative.Length is >=1 and <=1024 && !relative.Contains('\\') && !Path.IsPathRooted(relative)
            && Segments(relative.Split('/')));
        var full=Local(Path.Combine(root,relative.Replace('/','\\')));
        Require(full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));
        return full;
    }
    private static bool Segments(IEnumerable<string> parts)
    {
        foreach(var part in parts)
        {
            if(part.Length==0 || part is "." or ".." || part[^1] is '.' or ' '
                || part.Any(static c=>c<' '||c is ':' or '<' or '>' or '\u0022' or '|' or '?' or '*'))return false;
            var stem=part.Split('.')[0].TrimEnd(' ');
            if(stem.Equals("CON",StringComparison.OrdinalIgnoreCase)||stem.Equals("PRN",StringComparison.OrdinalIgnoreCase)
                ||stem.Equals("AUX",StringComparison.OrdinalIgnoreCase)||stem.Equals("NUL",StringComparison.OrdinalIgnoreCase)
                ||stem.Equals("CONIN$",StringComparison.OrdinalIgnoreCase)||stem.Equals("CONOUT$",StringComparison.OrdinalIgnoreCase)
                ||stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase)||stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase))
                    && stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3')return false;
        }
        return true;
    }
    internal static void Require(bool condition){if(!condition)throw new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_CANDIDATE_INVALID");}
}

internal sealed class PreparedDirectorRuntimeCandidatePins : IDisposable
{
    private const string CandidateSchema="picotoopet.prepared-director-runtime-manifest/1";
    private const int ManifestLimit=16<<20,MaximumFiles=30000;
    private const long MaximumBytes=100L<<30;
    internal static readonly string[] RootNames=["comfy","models","probes","python","site_packages"];
    private static readonly string[] PythonImages=["python.exe","python3.dll","python313.dll","pythonw.exe","vcruntime140.dll","vcruntime140_1.dll"];
    private static readonly string[] ModelNames=["ltx-2.5-22b-distilled-transformer-bf16.safetensors","gemma4-12b-with-proj-ltx-2.5-bf16.safetensors",
        "ltx-2.5-video-vae-bf16.safetensors","ltx-2.5-audio-vae-bf16.safetensors"];
    private static readonly string[] ModelRoles=["transformer","text_encoder","video_vae","audio_vae"];
    private static readonly string[] ExtraModels=["ltx-2.5-duration-head-bf16.safetensors","ltx-2.5-latent-spatial-upscaler-x2-bf16-1.0.safetensors",
        "ltx-2.5-video-vae-conv-bf16.safetensors"];
    private static readonly string[] RequiredZeroCounts=["missing_selected","record_sha_mismatch","record_hash_unknown","prior_source_sha_mismatch","direct_pyc"];
    private static readonly string[] ProbeNames=["ffprobe.exe","ffmpeg.exe"];
    private static readonly string[] PathOrder=["python/DLLs","python/Lib","python","comfy","site_packages"];
    private static readonly string[] ComfyDirectories=["api_server","app","comfy","comfy_api","comfy_config","comfy_execution","comfy_extras","middleware","utils"];
    private static readonly string[] ComfyRootFiles=["comfyui_version.py","cuda_malloc.py","execution.py","folder_paths.py","hook_breaker_ac10a0.py",
        "latent_preview.py","main.py","node_helpers.py","nodes.py","openapi.yaml","protocol.py","pyproject.toml","requirements.txt","server.py"];
    private static readonly string[] TopFields=["schema","producer_profile","candidate_only","state","runtime_readiness_verified","enrollment_allowed",
        "render_or_post_allowed","roots","files","exact_four_model_aliases","source_git","source_snapshot_policy","observed_import_policy_candidate",
        "evidence_receipts","verified_distribution_metadata_count","record_rows","unresolved_declared_conditional_optional_names","counts_by_root",
        "total_candidate_bytes","measurement_counts","bounded_issue_examples","blockers"];
    private static readonly string[] EntryFields=["root","relative_path","bytes","sha256","kind"];
    private static readonly string[] MeasurementFields=["new_count","new_bytes","reused_count","reused_bytes","skipped_media","skipped_dev",
        "skipped_outside","skipped_cache","direct_pyc","skipped_startup","skipped_exe","missing_selected","record_sha_mismatch","record_hash_unknown","prior_source_sha_mismatch"];

    private readonly RuntimeFileScope _original=new();
    private readonly Dictionary<string,LocalEditorialDirectoryChain> _rootPins=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _roots=new(StringComparer.Ordinal);
    private readonly List<RuntimeEntry> _entries=[];
    private readonly Dictionary<string,RuntimeFilePin> _pins=new(StringComparer.Ordinal);
    private bool _disposed;
    internal string ManifestSha256{get;}
    internal string ModelRoot=>_roots["models"];
    private PreparedDirectorRuntimeCandidatePins(string manifestSha256)=>ManifestSha256=manifestSha256;
    internal static async Task<PreparedDirectorRuntimeCandidatePins> OpenAsync(string manifestPath,string expectedSha256,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();Require(IsHash(expectedSha256));
        var result=new PreparedDirectorRuntimeCandidatePins(expectedSha256);
        try{await result.LoadAsync(manifestPath,ct).ConfigureAwait(false);return result;}
        catch{result.Dispose();throw;}
    }
    internal sealed record DocumentSummary(int MirrorFileCount,long MirrorBytes,string[] OriginalRootPaths,RuntimeEntry[] CopyEntries);
    // Terminal evidence only. Validate the exact manifest document and declared
    // closure with the existing metadata validators; never open any named file.
    internal static async Task<DocumentSummary> ReadDocumentSummaryAsync(RuntimeFileScope scope,string path,string expectedSha,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();Require(IsHash(expectedSha));path=Local(path);
        var manifest=scope.Pin(path,null,1,ManifestLimit);Require(manifest.Identity.FinalPath==path);
        var raw=await manifest.ReadBytesAsync(ManifestLimit,ct).ConfigureAwait(false);Require(PreparedDirectorJson.Digest(raw)==expectedSha);
        using var doc=PreparedDirectorJson.Parse(raw,ManifestLimit);FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);
        var root=doc.RootElement;PreparedDirectorJson.Exact(root,TopFields);
        Require(PreparedDirectorJson.Text(root,"schema")==CandidateSchema
            &&PreparedDirectorJson.Text(root,"producer_profile")==PreparedDirectorProjectRevision.ProducerProfileId
            &&PreparedDirectorJson.Text(root,"state")=="INSTALLED_BYTE_IDENTITY_CANDIDATE_ONLY_UNRESOLVED");
        RequireFlag(root,"candidate_only",true);RequireFlag(root,"runtime_readiness_verified",false);
        RequireFlag(root,"enrollment_allowed",false);RequireFlag(root,"render_or_post_allowed",false);
        using var data=new PreparedDirectorRuntimeCandidatePins(expectedSha);
        var roots=root.GetProperty("roots");PreparedDirectorJson.Exact(roots,RootNames);
        foreach(var name in RootNames)
        {
            var directory=Local(PreparedDirectorJson.Text(roots,name));Require(directory==PreparedDirectorJson.Text(roots,name));
            data._roots.Add(name,directory);
        }
        Require(StringComparer.OrdinalIgnoreCase.Equals(data._roots["site_packages"],Path.Combine(data._roots["comfy"],".venv","Lib","site-packages")));
        foreach(var a in RootNames)foreach(var b in RootNames)
            if(a!=b&&!(a=="comfy"&&b=="site_packages"))Require(!StringComparer.OrdinalIgnoreCase.Equals(data._roots[a],data._roots[b])
                &&!data._roots[b].StartsWith(data._roots[a]+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));
        ValidateCandidatePolicies(root);data.RequireCounts(root);data.RequireInstalledLayoutOrder();scope.Recheck(ct);
        return new(data.MirrorFileCount,data.MirrorBytes,data._roots.Values.ToArray(),data._entries.Where(static entry=>entry.Copy).ToArray());
    }

    private async Task LoadAsync(string path,CancellationToken ct)
    {
        path=Local(path);
        var manifest=_original.Pin(path,null,0,ManifestLimit);
        var raw=await manifest.ReadBytesAsync(ManifestLimit,ct).ConfigureAwait(false);
        Require(PreparedDirectorJson.Digest(raw)==ManifestSha256);
        using var doc=PreparedDirectorJson.Parse(raw,ManifestLimit);
        FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);
        var root=doc.RootElement;PreparedDirectorJson.Exact(root,TopFields);
        Require(PreparedDirectorJson.Text(root,"schema")==CandidateSchema
            && PreparedDirectorJson.Text(root,"producer_profile")==PreparedDirectorProjectRevision.ProducerProfileId
            && PreparedDirectorJson.Text(root,"state")=="INSTALLED_BYTE_IDENTITY_CANDIDATE_ONLY_UNRESOLVED");
        RequireFlag(root,"candidate_only",true);RequireFlag(root,"runtime_readiness_verified",false);
        RequireFlag(root,"enrollment_allowed",false);RequireFlag(root,"render_or_post_allowed",false);
        var roots=root.GetProperty("roots");PreparedDirectorJson.Exact(roots,RootNames);
        foreach(var name in RootNames)
        {
            var directory=Local(PreparedDirectorJson.Text(roots,name));Require(Directory.Exists(directory));
            _roots.Add(name,directory);_rootPins.Add(name,_original.DirectoryFor(directory));
        }
        Require(StringComparer.OrdinalIgnoreCase.Equals(_roots["site_packages"],Path.Combine(_roots["comfy"],".venv","Lib","site-packages")));
        foreach(var a in RootNames)
        foreach(var b in RootNames)
            if(a!=b && !(a=="comfy" && b=="site_packages"))
                Require(!StringComparer.OrdinalIgnoreCase.Equals(_roots[a],_roots[b])
                    && !_roots[b].StartsWith(_roots[a]+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
                    && !_rootPins[b].HasAncestor(_rootPins[a].Last));
        Require(_rootPins["site_packages"].HasAncestor(_rootPins["comfy"].Last));
        ValidateCandidatePolicies(root);
        RequireCounts(root);
        // Only after complete bounded metadata validation open/hash each explicit ordinary leaf.
        var seenFiles=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in _entries)
        {
            ct.ThrowIfCancellationRequested();var full=Relative(_roots[entry.Root],entry.RelativePath);
            var pin=_original.Pin(full,_rootPins[entry.Root],entry.Bytes,entry.Bytes);
            Require(seenFiles.Add(pin.Identity.FinalPath));
            await pin.RequireHashAsync(entry.Sha256,ct).ConfigureAwait(false);
            _pins.Add(entry.Key,pin);
        }
        // The default zip is an absent slot, not a new importable source. The copied
        // interpreter gets a verified fresh directory excluding all startup aliases.
        Require(!PathExists(Path.Combine(_roots["python"],"python313.zip")));
        var modelRoot=_rootPins["models"];modelRoot.Recheck();
        var actualModels=Directory.EnumerateFileSystemEntries(_roots["models"]).Take(ModelNames.Length+ExtraModels.Length+1).Select(static path=>Path.GetFileName(path)).ToArray();
        Require(actualModels.Length==ModelNames.Length+ExtraModels.Length
            && new HashSet<string?>(actualModels,StringComparer.Ordinal).SetEquals(ModelNames.Concat(ExtraModels)));
        modelRoot.Recheck();_original.Recheck(ct);
    }

    private static void ValidateCandidatePolicies(JsonElement root)
    {
        var aliases=root.GetProperty("exact_four_model_aliases");PreparedDirectorJson.Exact(aliases,ModelRoles);
        for(var i=0;i<ModelRoles.Length;i++)Require(PreparedDirectorJson.Text(aliases,ModelRoles[i])==ModelNames[i]);
        var source=root.GetProperty("source_snapshot_policy");
        PreparedDirectorJson.Exact(source,"private_immutable_snapshot_required","exclude_adjacent_extra_model_paths_yaml",
            "observed_original_yaml_sha256","observed_old_venv_cfg_sha256","minimal_private_exact_four_model_aliases_required","extra_model_names_not_admitted");
        RequireFlag(source,"private_immutable_snapshot_required",true);RequireFlag(source,"exclude_adjacent_extra_model_paths_yaml",true);
        RequireFlag(source,"minimal_private_exact_four_model_aliases_required",true);
        Require(IsHash(PreparedDirectorJson.Hash(source,"observed_original_yaml_sha256")) && IsHash(PreparedDirectorJson.Hash(source,"observed_old_venv_cfg_sha256")));
        Require(StringArray(source,"extra_model_names_not_admitted",ExtraModels.Length).SequenceEqual(ExtraModels));
        var import=root.GetProperty("observed_import_policy_candidate");
        PreparedDirectorJson.Exact(import,"python_version","isolated_gui_path_resolution_only","site_imported","selected_imports_verified",
            "absent_zip_slot","candidate_order","fresh_empty_pycache_prefix_required");
        Require(PreparedDirectorJson.Text(import,"python_version")=="3.13.12" && PreparedDirectorJson.Text(import,"absent_zip_slot")=="python313.zip");
        RequireFlag(import,"isolated_gui_path_resolution_only",true);RequireFlag(import,"site_imported",false);
        RequireFlag(import,"selected_imports_verified",false);RequireFlag(import,"fresh_empty_pycache_prefix_required",true);
        Require(StringArray(import,"candidate_order",PathOrder.Length).SequenceEqual(PathOrder));
        var git=root.GetProperty("source_git");PreparedDirectorJson.Exact(git,"head","tree","tracked_selected_count","worktree_bytes_measured","all_git_worktree_equality_not_claimed");
        Require(PreparedDirectorJson.Text(git,"head").Length==40 && PreparedDirectorJson.Text(git,"tree").Length==40);
        RequireFlag(git,"worktree_bytes_measured",true);RequireFlag(git,"all_git_worktree_equality_not_claimed",true);
        Require(root.GetProperty("blockers").ValueKind==JsonValueKind.Array && root.GetProperty("blockers").GetArrayLength()>0
            && root.GetProperty("evidence_receipts").ValueKind==JsonValueKind.Array && root.GetProperty("bounded_issue_examples").ValueKind==JsonValueKind.Array);
        // Observation-only receipt references, git and reported RECORD counts do not open any
        // other path or confer readiness. Current selected file bytes are measured independently.
    }

    private void RequireCounts(JsonElement root)
    {
        var files=root.GetProperty("files");Require(files.ValueKind==JsonValueKind.Array && files.GetArrayLength() is >0 and <=MaximumFiles);
        var keys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);string? last=null;long total=0;
        var counts=RootNames.ToDictionary(static n=>n,static _=>(Count:0,Bytes:0L),StringComparer.Ordinal);
        foreach(var row in files.EnumerateArray())
        {
            PreparedDirectorJson.Exact(row,EntryFields);
            var name=PreparedDirectorJson.Text(row,"root");var relative=PreparedDirectorJson.Text(row,"relative_path");
            var kind=PreparedDirectorJson.Text(row,"kind");Require(_roots.ContainsKey(name));
            _=Relative(_roots[name],relative);RequireAllowed(name,relative,kind);
            var size=Number(row,"bytes",0,MaximumBytes);var sha=PreparedDirectorJson.Hash(row,"sha256");Require(IsHash(sha));
            var entry=new RuntimeEntry(name,relative,size,sha,kind);
            Require(keys.Add(entry.Key) && (last is null || StringComparer.Ordinal.Compare(last,entry.Key)<0));last=entry.Key;
            total=checked(total+size);Require(total<=MaximumBytes);
            var count=counts[name];counts[name]=(checked(count.Count+1),checked(count.Bytes+size));_entries.Add(entry);
        }
        var expectedCounts=root.GetProperty("counts_by_root");PreparedDirectorJson.Exact(expectedCounts,RootNames);
        foreach(var name in RootNames)
        {
            var value=expectedCounts.GetProperty(name);PreparedDirectorJson.Exact(value,"count","bytes");
            Require(Number(value,"count",1,MaximumFiles)==counts[name].Count && Number(value,"bytes",0,MaximumBytes)==counts[name].Bytes);
        }
        Require(Number(root,"total_candidate_bytes",1,MaximumBytes)==total);
        var measurement=root.GetProperty("measurement_counts");PreparedDirectorJson.Exact(measurement,MeasurementFields);
        Require(Number(measurement,"new_count",0,MaximumFiles)+Number(measurement,"reused_count",0,MaximumFiles)==_entries.Count
            && Number(measurement,"new_bytes",0,MaximumBytes)+Number(measurement,"reused_bytes",0,MaximumBytes)==total);
        foreach(var required in RequiredZeroCounts)
            Require(Number(measurement,required,0,0)==0);
        Require(_entries.Where(static e=>e.Kind=="python_image").Select(static e=>e.RelativePath).ToHashSet(StringComparer.Ordinal).SetEquals(PythonImages)
            && _entries.Where(static e=>e.Kind=="model").Select(static e=>e.RelativePath).ToHashSet(StringComparer.Ordinal).SetEquals(ModelNames)
            && _entries.Where(static e=>e.Kind=="probe").Select(static e=>e.RelativePath).ToHashSet(StringComparer.Ordinal).SetEquals(ProbeNames)
            && keys.Contains("comfy/main.py") && keys.Contains("comfy/hook_breaker_ac10a0.py")
            && _entries.All(static e=>e.Bytes>0 || e.Kind is "source" or "stdlib" or "package_code" or "package_data" or "config"));
    }

    private static void RequireAllowed(string root,string path,string kind)
    {
        var pieces=path.Split('/');var leaf=pieces[^1];var extension=Path.GetExtension(leaf).ToLowerInvariant();
        Require(!pieces.Contains("__pycache__",StringComparer.OrdinalIgnoreCase) && extension is not (".pth" or ".pyc")
            && !leaf.Equals("pyvenv.cfg",StringComparison.OrdinalIgnoreCase) && !leaf.Equals("extra_model_paths.yaml",StringComparison.OrdinalIgnoreCase)
            && !leaf.EndsWith("._pth",StringComparison.OrdinalIgnoreCase));
        var allowed=root switch
        {
            "python"=>kind=="python_image" && pieces.Length==1 && PythonImages.Contains(path,StringComparer.Ordinal)
                || kind=="stdlib" && pieces.Length>1 && pieces[0] is "DLLs" or "Lib",
            "comfy"=>(pieces.Length==1?ComfyRootFiles.Contains(path,StringComparer.Ordinal):ComfyDirectories.Contains(pieces[0],StringComparer.Ordinal))
                && (kind=="source" && extension==".py" || kind=="config" && extension is ".json" or ".txt" or ".model" or ".toml" or ".yaml"),
            "site_packages"=>kind=="package_code" && extension==".py" || kind=="package_native" && extension is ".pyd" or ".dll"
                || kind=="package_data" && extension is ".json" or "" or ".txt" or ".bin" or ".yaml" or ".ini" or ".cfg" or ".xml",
            "models"=>kind=="model" && pieces.Length==1 && ModelNames.Contains(path,StringComparer.Ordinal),
            "probes"=>kind=="probe" && pieces.Length==1 && path is "ffmpeg.exe" or "ffprobe.exe",
            _=>false,
        };
        Require(allowed);
    }
    internal void RequireProductionRuntime(){ObjectDisposedException.ThrowIf(_disposed,this);throw new ProductionWorkerException("PREPARED_DIRECTOR_RUNTIME_CANDIDATE_ONLY");}
    internal void Recheck(CancellationToken ct){ObjectDisposedException.ThrowIf(_disposed,this);_original.Recheck(ct);}
    internal void RequireInstalledLayoutOrder()
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        static string Stem(string path)=>path.Split('/')[0].Split('.')[0];
        var standard=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"sys","builtins","site","encodings","importlib","os"};
        foreach(var entry in _entries.Where(static entry=>entry.Root=="python"))
        {
            // The new profile deliberately admits no base-site fallback, even if
            // the older measured manifest lawfully classified such a leaf as stdlib.
            Require(!entry.RelativePath.Equals("Lib/site-packages",StringComparison.OrdinalIgnoreCase)
                &&!entry.RelativePath.StartsWith("Lib/site-packages/",StringComparison.OrdinalIgnoreCase));
            if(entry.RelativePath.StartsWith("Lib/",StringComparison.Ordinal))standard.Add(Stem(entry.RelativePath[4..]));
            else if(entry.RelativePath.StartsWith("DLLs/",StringComparison.Ordinal))standard.Add(Stem(entry.RelativePath[5..]));
        }
        foreach(var entry in _entries.Where(static entry=>entry.Root is "comfy" or "site_packages"))
            Require(!standard.Contains(Stem(entry.RelativePath)));
    }


    internal string[] OriginalRootPaths=>_rootPins.Values.Select(static pin=>pin.Last.FinalPath).ToArray();
    internal int MirrorFileCount=>_entries.Count(static entry=>entry.Copy);
    internal long MirrorBytes=>_entries.Where(static entry=>entry.Copy).Sum(static entry=>entry.Bytes);
    internal Task<PreparedDirectorInstalledPartialPrefix> OpenRetainedInstalledPrefixAsync(RuntimeFileScope scope,string path,JsonElement receipt,CancellationToken ct)
    {
        Recheck(ct);RequireInstalledLayoutOrder();
        return PreparedDirectorInstalledPartialPrefix.OpenAsync(scope,path,_entries.Where(static entry=>entry.Copy).ToArray(),
            _rootPins.Values.Select(static value=>value.Last).ToArray(),receipt,ct);
    }

    internal async Task<PreparedDirectorRuntimeSnapshot> PrepareInstalledMirrorAsync(string root,string profileSha,CancellationToken ct)
    {
        Recheck(ct);RequireInstalledLayoutOrder();Require(IsHash(profileSha)&&profileSha!=ManifestSha256);RequireDistinctRoot(root);
        var snapshot=new PreparedDirectorRuntimeSnapshot(profileSha,ModelRoot,_entries.Where(static entry=>entry.Copy).ToArray(),
            _rootPins.Values.Select(static pin=>pin.Last).ToArray(),fresh:true,diagnostic:false,installedLayout:true);
        try{await snapshot.CreateAsync(root,_pins,ct).ConfigureAwait(false);Recheck(ct);return snapshot;}
        catch{snapshot.Dispose();throw;}
    }

    internal async Task<PreparedDirectorRuntimeSnapshot> PrepareSnapshotAsync(string runRoot,CancellationToken ct)
    {
        Recheck(ct);RequireDistinctRoot(runRoot);
        var snapshot=new PreparedDirectorRuntimeSnapshot(ManifestSha256,ModelRoot,_entries.Where(static e=>e.Copy).ToArray(),_rootPins.Values.Select(static pin=>pin.Last).ToArray(),fresh:true);
        try
        {
            await snapshot.CreateAsync(runRoot,_pins,ct).ConfigureAwait(false);Recheck(ct);return snapshot;
        }
        catch{snapshot.Dispose();throw;}
    }
    internal async Task<PreparedDirectorRuntimeSnapshot> ReopenSnapshotAsync(string runRoot,CancellationToken ct)
    {
        Recheck(ct);RequireDistinctRoot(runRoot);
        var snapshot=new PreparedDirectorRuntimeSnapshot(ManifestSha256,ModelRoot,_entries.Where(static e=>e.Copy).ToArray(),_rootPins.Values.Select(static pin=>pin.Last).ToArray(),fresh:false);
        try{await snapshot.ReopenAsync(runRoot,ct).ConfigureAwait(false);Recheck(ct);return snapshot;}
        catch{snapshot.Dispose();throw;}
    }
    internal async Task<PreparedDirectorRuntimeSnapshot> ReopenDiagnosticSnapshotAsync(string runRoot,CancellationToken ct)
    {
        Recheck(ct);RequireDistinctRoot(runRoot);
        var snapshot=new PreparedDirectorRuntimeSnapshot(ManifestSha256,ModelRoot,_entries.Where(static e=>e.Copy).ToArray(),_rootPins.Values.Select(static pin=>pin.Last).ToArray(),fresh:false,diagnostic:true);
        try{await snapshot.ReopenAsync(runRoot,ct).ConfigureAwait(false);Recheck(ct);return snapshot;}
        catch{snapshot.Dispose();throw;}
    }
    private void RequireDistinctRoot(string path)
    {
        path=Local(path);
        var parent=_original.DirectoryFor(Path.GetDirectoryName(path)!);
        foreach(var pin in _rootPins.Values)Require(!parent.HasAncestor(pin.Last));
        if(PathExists(path))
        {
            var existing=_original.DirectoryFor(path);
            foreach(var pin in _rootPins.Values)Require(!existing.HasAncestor(pin.Last) && !pin.HasAncestor(existing.Last));
        }
        foreach(var root in _roots.Values)
            Require(!string.Equals(root,path,StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
                && !root.StartsWith(path+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));
    }
    internal void RequirePrivateModelPins(CancellationToken ct)=>Recheck(ct);
    public void Dispose(){if(_disposed)return;_disposed=true;_original.Dispose();}

    internal static bool IsHash(string? value)=>value is {Length:64} && value.Any(static c=>c!='0') && value.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool PathExists(string path)
    {
        try{_=File.GetAttributes(path);return true;}catch(FileNotFoundException){return false;}catch(DirectoryNotFoundException){return false;}
    }
    private static long Number(JsonElement root,string field,long min,long max)
    {
        var v=root.GetProperty(field);Require(v.ValueKind==JsonValueKind.Number && v.TryGetInt64(out _) && v.GetInt64()>=min && v.GetInt64()<=max);return v.GetInt64();
    }
    private static void RequireFlag(JsonElement root,string key,bool expected)=>Require(root.GetProperty(key).ValueKind==(expected?JsonValueKind.True:JsonValueKind.False));
    private static string[] StringArray(JsonElement root,string field,int length)
    {
        var array=root.GetProperty(field);Require(array.ValueKind==JsonValueKind.Array && array.GetArrayLength()==length);
        return array.EnumerateArray().Select(v=>v.ValueKind==JsonValueKind.String?v.GetString()!:throw new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_CANDIDATE_INVALID")).ToArray();
    }
    internal static void Require(bool condition)=>PreparedDirectorRuntimeCandidatePaths.Require(condition);
    internal static string Local(string path)=>PreparedDirectorRuntimeCandidatePaths.Local(path);
    internal static string Relative(string root,string path)=>PreparedDirectorRuntimeCandidatePaths.Relative(root,path);
    internal sealed record RuntimeEntry(string Root,string RelativePath,long Bytes,string Sha256,string Kind)
    {
        internal string Key=>Root+"/"+RelativePath;
        internal bool Copy=>Root is "python" or "comfy" or "site_packages";
        internal string DestinationRoot=>Root switch{"python"=>"python","comfy"=>"source","site_packages"=>"site-packages",_=>throw new InvalidDataException()};
    }
}

// A single read-only file handle plus shared actual directory-chain pins. File identities and
// byte hashes are measured from this handle, not an arbitrary reopened path or RECORD promise.
internal sealed class RuntimeFileScope:IDisposable
{
    private readonly Dictionary<string,LocalEditorialDirectoryChain> _directories=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,RuntimeFilePin> _files=new(StringComparer.OrdinalIgnoreCase);
    internal LocalEditorialDirectoryChain DirectoryFor(string path)
    {
        if(_directories.TryGetValue(path,out var pin)){pin.Recheck();return pin;}
        var chain=new LocalEditorialDirectoryChain(path);
        try{_directories.Add(path,chain);return chain;}catch{chain.Dispose();throw;}
    }
    internal RuntimeFilePin Pin(string path,LocalEditorialDirectoryChain? root,long minimum,long maximum)
    {
        var parent=DirectoryFor(Path.GetDirectoryName(path)!);
        if(root is not null)PreparedDirectorRuntimeCandidatePins.Require(parent.HasAncestor(root.Last));
        if(_files.TryGetValue(path,out var existing))
        {
            existing.Recheck();PreparedDirectorRuntimeCandidatePins.Require(existing.Length>=minimum && existing.Length<=maximum);return existing;
        }
        var stream=WorkerKeyNamespace.ReadSharedPinned(path);
        try
        {
            var identity=LocalEditorialIdentity.Read(stream.SafeFileHandle,directory:false);
            PreparedDirectorRuntimeCandidatePins.Require(StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(identity.FinalPath),Path.GetFileName(path))
                && string.Equals(Path.GetDirectoryName(identity.FinalPath),parent.Last.FinalPath,StringComparison.Ordinal)
                && (root is null || identity.FinalPath.StartsWith(root.Last.FinalPath+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                && identity.Length>=minimum && identity.Length<=maximum && stream.Length==identity.Length);
            var pin=new RuntimeFilePin(stream,identity,parent);_files.Add(path,pin);return pin;
        }
        catch{stream.Dispose();throw;}
    }
    internal void Recheck(CancellationToken ct)
    {
        foreach(var chain in _directories.Values){ct.ThrowIfCancellationRequested();chain.Recheck();}
        foreach(var file in _files.Values){ct.ThrowIfCancellationRequested();file.Recheck();}
    }
    public void Dispose()
    {
        foreach(var file in _files.Values.Reverse())file.Dispose();_files.Clear();
        foreach(var chain in _directories.Values.Reverse())chain.Dispose();_directories.Clear();
    }
}
internal sealed class RuntimeFilePin(FileStream stream,LocalEditorialIdentity identity,LocalEditorialDirectoryChain parent):IDisposable
{
    internal LocalEditorialIdentity Identity=>identity;
    internal SafeFileHandle Handle=>stream.SafeFileHandle;
    internal long Length=>identity.Length;
    internal void Recheck()
    {
        parent.Recheck();PreparedDirectorRuntimeCandidatePins.Require(identity==LocalEditorialIdentity.Read(stream.SafeFileHandle,directory:false)
            && stream.Length==identity.Length);
    }
    internal void RequireGuiExecutable()
    {
        Recheck();stream.Position=0;
        try
        {
            using var image=new PEReader(stream,PEStreamOptions.LeaveOpen);
            var headers=image.PEHeaders;var header=headers.PEHeader;
            PreparedDirectorRuntimeCandidatePins.Require(header is not null && header.Subsystem==Subsystem.WindowsGui
                && header.AddressOfEntryPoint>0 && headers.CoffHeader.Machine==Machine.Amd64
                && (headers.CoffHeader.Characteristics&Characteristics.Dll)==0);
        }
        catch(BadImageFormatException error){throw new InvalidDataException("PREPARED_DIRECTOR_GUI_IMAGE_UNVERIFIED",error);}
        Recheck();
    }
    internal async Task RequireHashAsync(string expected,CancellationToken ct)
    {
        Recheck();stream.Position=0;
        var sha=Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,ct).ConfigureAwait(false));
        Recheck();PreparedDirectorRuntimeCandidatePins.Require(sha==expected);
    }
    internal async Task<byte[]> ReadBytesAsync(int maximum,CancellationToken ct)
    {
        Recheck();PreparedDirectorRuntimeCandidatePins.Require(Length>0 && Length<=maximum);
        stream.Position=0;var bytes=new byte[checked((int)Length)];await stream.ReadExactlyAsync(bytes,ct).ConfigureAwait(false);
        PreparedDirectorRuntimeCandidatePins.Require(stream.ReadByte()==-1);Recheck();return bytes;
    }
    internal async Task CopyNewAsync(string destination,CancellationToken ct)
    {
        Recheck();stream.Position=0;
        using(var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,64<<10,FileOptions.WriteThrough))
        {await stream.CopyToAsync(output,64<<10,ct).ConfigureAwait(false);output.Flush(flushToDisk:true);}
        Recheck();ct.ThrowIfCancellationRequested();
    }
    public void Dispose()=>stream.Dispose();
}
