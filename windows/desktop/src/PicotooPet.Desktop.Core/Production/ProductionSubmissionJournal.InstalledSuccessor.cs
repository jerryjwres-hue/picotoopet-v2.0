using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Core.Production;

public sealed partial class ProductionSubmissionJournal
{
    private const string CandidateArchivePrefix="prepared-director-runtime-reconciled-";
    private const string InstalledSuccessorPrefix="prepared-director-installed-successor-";
    private const int MaximumArchiveEntries=128,MaximumArchiveBytes=16<<10;

    // Identical historical CAS bytes, shared with the evidence-only successor
    // reader. Neither helper writes, authorizes or changes an old receipt.
    internal static byte[] CandidateArchiveMarkerBytes(PreparedDirectorRuntimeCandidateRecovery evidence)
        =>JsonSerializer.SerializeToUtf8Bytes(new PreparedDirectorRuntimeMarker(RuntimeMarkerSchema,evidence.RunId,
            evidence.ManifestSha256,null,"OwnedWaiting",evidence.ChildPid,evidence.ChildCreationFiletime));

    internal static byte[] CandidateArchiveIntentBytes(PreparedDirectorRuntimeCandidateRecovery evidence)
        =>CanonicalJson.Serialize(new JsonObject{
            ["schema"]="picotoopet.prepared-director-runtime-candidate-reconciliation/1",
            ["state"]="CANDIDATE_HOLD_ARCHIVE_INTENT",["run_id"]=evidence.RunId,
            ["manifest_sha256"]=evidence.ManifestSha256,["prior_build_sha256"]=evidence.PriorBuildSha256,
            ["marker_sha256"]=evidence.MarkerSha256,["outer_receipt_sha256"]=evidence.OuterReceiptSha256,
            ["parent_receipt_sha256"]=evidence.ParentReceiptSha256,["diagnostic_sha256"]=evidence.DiagnosticSha256,
            ["parent_pid"]=evidence.ParentPid,["parent_creation_filetime"]=evidence.ParentCreationFiletime,
            ["child_pid"]=evidence.ChildPid,["child_creation_filetime"]=evidence.ChildCreationFiletime,
            ["prior_guard_failed"]=true,["prior_clean_stop_verified"]=false,["no_post"]=true,
            ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false});

    private static ProductionWorkerException InstalledSuccessorHeld()=>new("MEDIA_PREPARED_DIRECTOR_INSTALLED_SUCCESSOR_HELD");
    private static bool SuccessorSha(string value)=>Sha(value)&&value.Any(static c=>c!='0');
    private static byte[] InstalledSuccessorIntentBytes(string predecessor,string pinSha,string profileSha,string buildSha,
        string freshRoot,string archiveMarkerSha,string archiveIntentSha,string recoveryOuterSha)
        =>CanonicalJson.Serialize(new JsonObject{
            ["schema"]="picotoopet.prepared-director-installed-successor-use/1",["state"]="CANDIDATE_SUCCESSOR_RESERVED_NO_AUTHORITY",
            ["predecessor_run_id"]=predecessor,["successor_pin_sha256"]=pinSha,["profile_manifest_sha256"]=profileSha,
            ["build_sha256"]=buildSha,["fresh_run_root"]=freshRoot,["archived_marker_sha256"]=archiveMarkerSha,
            ["archive_intent_sha256"]=archiveIntentSha,["recovery_outer_receipt_sha256"]=recoveryOuterSha,
            ["candidate_only"]=true,["no_post"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false});

    private static byte[] ReadOrdinaryArchive(string path)
    {
        if((File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)throw InstalledSuccessorHeld();
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length is <=0 or >MaximumArchiveBytes)throw InstalledSuccessorHeld();
        var raw=new byte[(int)stream.Length];stream.ReadExactly(raw);
        if(stream.ReadByte()!=-1)throw InstalledSuccessorHeld();return raw;
    }

    private static PreparedDirectorRuntimeCandidateRecovery ParseArchivePair(string run,byte[] marker,byte[] intent)
    {
        using var doc=JsonDocument.Parse(intent);
        var v=doc.RootElement;
        string Text(string field)
        {
            if(v.ValueKind!=JsonValueKind.Object||!v.TryGetProperty(field,out var f)||f.ValueKind!=JsonValueKind.String)
                throw InstalledSuccessorHeld();
            return f.GetString()!;
        }
        long Number(string field,long max)
        {
            if(v.ValueKind!=JsonValueKind.Object||!v.TryGetProperty(field,out var f)||f.ValueKind!=JsonValueKind.Number
                ||!f.TryGetInt64(out var n)||n<=0||n>max)throw InstalledSuccessorHeld();
            return n;
        }
        string HashField(string field){var sha=Text(field);if(!SuccessorSha(sha))throw InstalledSuccessorHeld();return sha;}
        var evidence=new PreparedDirectorRuntimeCandidateRecovery(Text("run_id"),HashField("manifest_sha256"),HashField("prior_build_sha256"),
            (int)Number("parent_pid",int.MaxValue),Number("parent_creation_filetime",long.MaxValue),
            (int)Number("child_pid",int.MaxValue),Number("child_creation_filetime",long.MaxValue),
            HashField("marker_sha256"),HashField("outer_receipt_sha256"),HashField("parent_receipt_sha256"),HashField("diagnostic_sha256"));
        // Both original documents must be the exact known journal format, not
        // a parse-only classification with duplicate or substituted fields.
        if(evidence.RunId!=run||evidence.ParentPid==evidence.ChildPid||evidence.ParentCreationFiletime>evidence.ChildCreationFiletime
            ||!marker.AsSpan().SequenceEqual(CandidateArchiveMarkerBytes(evidence))
            ||Convert.ToHexStringLower(SHA256.HashData(marker))!=evidence.MarkerSha256
            ||!intent.AsSpan().SequenceEqual(CandidateArchiveIntentBytes(evidence)))throw InstalledSuccessorHeld();
        return evidence;
    }

    // Existing exclusive GPU + short journal lock; bounded exact namespace.
    // Valid archives of other profile digests do not prevent first admission.
    // A lone/malformed archive is ambiguous, never permission to bypass it.
    private void RequireInstalledArchiveLineage(string profileSha,string? predecessor)
    {
        if(!SuccessorSha(profileSha)||predecessor is not null&&!PreparedDirectorJournalPolicy.IsId(predecessor))throw InstalledSuccessorHeld();
        RequireTerminalDispositions(profileSha);
        var pairs=new Dictionary<string,(byte[]? Marker,byte[]? Intent)>(StringComparer.Ordinal);
        var count=0;
        foreach(var path in Directory.EnumerateFileSystemEntries(_root,CandidateArchivePrefix+"*").Take(MaximumArchiveEntries+1))
        {
            if(++count>MaximumArchiveEntries)throw InstalledSuccessorHeld();
            var leaf=Path.GetFileName(path);
            var marker=leaf.EndsWith(".marker.json",StringComparison.Ordinal);
            var suffix=marker?".marker.json":".receipt.json";
            if(!leaf.StartsWith(CandidateArchivePrefix,StringComparison.Ordinal)||!leaf.EndsWith(suffix,StringComparison.Ordinal)
                ||leaf.Length<=CandidateArchivePrefix.Length+suffix.Length)
                throw InstalledSuccessorHeld();
            var run=leaf[CandidateArchivePrefix.Length..^suffix.Length];
            if(!PreparedDirectorJournalPolicy.IsId(run))throw InstalledSuccessorHeld();
            pairs.TryGetValue(run,out var pair);
            var raw=ReadOrdinaryArchive(path);
            if(marker){if(pair.Marker is not null)throw InstalledSuccessorHeld();pair.Marker=raw;}
            else{if(pair.Intent is not null)throw InstalledSuccessorHeld();pair.Intent=raw;}
            pairs[run]=pair;
        }
        var matched=0;
        foreach(var pair in pairs)
        {
            if(pair.Value.Marker is null||pair.Value.Intent is null)throw InstalledSuccessorHeld();
            var evidence=ParseArchivePair(pair.Key,pair.Value.Marker,pair.Value.Intent);
            if(evidence.ManifestSha256!=profileSha)continue;
            if(predecessor is null||evidence.RunId!=predecessor||++matched!=1)throw InstalledSuccessorHeld();
        }
        if(predecessor is not null&&matched!=1)throw InstalledSuccessorHeld();
        if(predecessor is null)RequireNoInstalledSuccessorUse(profileSha);
    }

    // Even if both predecessor archive documents were removed out-of-band, a
    // retained durable one-use receipt still forbids an initial /1 repin.
    private void RequireNoInstalledSuccessorUse(string profileSha)
    {
        RequireInstalledSuccessorUses(profileSha,null,null);RequireAbortContinuationUses(profileSha);
    }
    private void RequireInstalledSuccessorUses(string profileSha,string? expectedRun,string? expectedSha)
    {
        var count=0;var matched=false;
        foreach(var path in Directory.EnumerateFileSystemEntries(_root,InstalledSuccessorPrefix+"*").Take(MaximumArchiveEntries+1))
        {
            const string suffix=".intent.json";
            var leaf=Path.GetFileName(path);
            if(++count>MaximumArchiveEntries||!leaf.StartsWith(InstalledSuccessorPrefix,StringComparison.Ordinal)
                ||!leaf.EndsWith(suffix,StringComparison.Ordinal)||leaf.Length<=InstalledSuccessorPrefix.Length+suffix.Length)
                throw InstalledSuccessorHeld();
            var run=leaf[InstalledSuccessorPrefix.Length..^suffix.Length];
            if(!PreparedDirectorJournalPolicy.IsId(run))throw InstalledSuccessorHeld();
            var raw=ReadOrdinaryArchive(path);using var doc=JsonDocument.Parse(raw);var v=doc.RootElement;
            string Text(string name)
            {
                if(v.ValueKind!=JsonValueKind.Object||!v.TryGetProperty(name,out var field)||field.ValueKind!=JsonValueKind.String)
                    throw InstalledSuccessorHeld();
                return field.GetString()!;
            }
            string HashField(string name){var sha=Text(name);if(!SuccessorSha(sha))throw InstalledSuccessorHeld();return sha;}
            var manifest=HashField("profile_manifest_sha256");var fresh=Text("fresh_run_root");
            if(Text("predecessor_run_id")!=run||!Path.IsPathFullyQualified(fresh)||Path.GetFullPath(fresh)!=fresh
                ||!raw.AsSpan().SequenceEqual(InstalledSuccessorIntentBytes(run,HashField("successor_pin_sha256"),manifest,
                    HashField("build_sha256"),fresh,HashField("archived_marker_sha256"),HashField("archive_intent_sha256"),
                    HashField("recovery_outer_receipt_sha256"))))throw InstalledSuccessorHeld();
            if(manifest!=profileSha)continue;
            if(expectedRun!=run||expectedSha!=Convert.ToHexStringLower(SHA256.HashData(raw))||matched)throw InstalledSuccessorHeld();
            matched=true;
        }
        if((expectedRun is not null)!=matched)throw InstalledSuccessorHeld();
    }

    internal void RequireInstalledArchiveLineage(GpuLease gpu,string profileSha,string? predecessor)
    {
        gpu.RequireOwnedBy(this);EnsureRoot();using var gate=Acquire("journal.lock");
        RequireInstalledArchiveLineage(profileSha,predecessor);
    }

    internal string InstalledSuccessorIntentPath(string predecessor)
    {
        if(!PreparedDirectorJournalPolicy.IsId(predecessor))throw InstalledSuccessorHeld();
        return Path.Combine(_root,InstalledSuccessorPrefix+predecessor+".intent.json");
    }

    internal void RequireInstalledSuccessorAvailable(GpuLease gpu,string profileSha,string predecessor)
    {
        gpu.RequireOwnedBy(this);EnsureRoot();using var gate=Acquire("journal.lock");
        RequireInstalledArchiveLineage(profileSha,predecessor);
        RequireNoInstalledSuccessorUse(profileSha);
        RequireInstalledSuccessorAvailableCore(predecessor);
    }

    private void RequireInstalledSuccessorAvailableCore(string predecessor)
    {
        if(RuntimeMarkerExists()||RecoveryPathExists(Path.Combine(_root,"flux-draft-in-progress.json"))
            ||RecoveryPathExists(InstalledSuccessorIntentPath(predecessor))
            ||Directory.EnumerateFiles(_root,"*.submission.json").Any(file=>ReadFile(file).Phase!="Settled"))
            throw InstalledSuccessorHeld();
    }

    // One durable use of the archived predecessor, BEFORE copying even one
    // mirror file. No reset, deletion or refund of a possibly used intent.
    // Pure proof validation and late external observations remain outside lock.
    internal byte[] ReserveInstalledRecoveredSuccessor(GpuLease gpu,PreparedDirectorRuntimeCandidateRecovery predecessor,
        string pinSha,string buildSha,string freshRoot,string archiveIntentSha,string recoveryOuterSha)
    {
        gpu.RequireOwnedBy(this);EnsureRoot();using var gate=Acquire("journal.lock");
        if(!SuccessorSha(pinSha)||!SuccessorSha(buildSha)||!SuccessorSha(archiveIntentSha)||!SuccessorSha(recoveryOuterSha)
            ||!Path.IsPathFullyQualified(freshRoot)||Path.GetFullPath(freshRoot)!=freshRoot||RecoveryPathExists(freshRoot))
            throw InstalledSuccessorHeld();
        RequireInstalledArchiveLineage(predecessor.ManifestSha256,predecessor.RunId);
        RequireNoInstalledSuccessorUse(predecessor.ManifestSha256);
        RequireInstalledSuccessorAvailableCore(predecessor.RunId);
        var archive=Path.Combine(_root,CandidateArchivePrefix+predecessor.RunId+".marker.json");
        var intent=Path.Combine(_root,CandidateArchivePrefix+predecessor.RunId+".receipt.json");
        var markerRaw=ReadOrdinaryArchive(archive);var intentRaw=ReadOrdinaryArchive(intent);
        if(!markerRaw.AsSpan().SequenceEqual(CandidateArchiveMarkerBytes(predecessor))
            ||Convert.ToHexStringLower(SHA256.HashData(markerRaw))!=predecessor.MarkerSha256
            ||!intentRaw.AsSpan().SequenceEqual(CandidateArchiveIntentBytes(predecessor))
            ||Convert.ToHexStringLower(SHA256.HashData(intentRaw))!=archiveIntentSha)throw InstalledSuccessorHeld();
        var raw=InstalledSuccessorIntentBytes(predecessor.RunId,pinSha,predecessor.ManifestSha256,buildSha,freshRoot,
            predecessor.MarkerSha256,archiveIntentSha,recoveryOuterSha);
        gpu.RequireOwnedBy(this);
        using(var stream=new FileStream(InstalledSuccessorIntentPath(predecessor.RunId),FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
        {stream.Write(raw);stream.Flush(flushToDisk:true);}
        return raw;
    }

    private const string InstalledAbortPrefix="prepared-director-installed-abort-continuation-";
    internal string InstalledAbortContinuationIntentPath(string predecessor)
    {
        if(!PreparedDirectorJournalPolicy.IsId(predecessor))throw InstalledSuccessorHeld();
        return Path.Combine(_root,InstalledAbortPrefix+predecessor+".intent.json");
    }
    private static byte[] InstalledAbortIntentBytes(string predecessor,string useSha,string outerSha,string pinSha,string profileSha,string buildSha,string root)
        =>CanonicalJson.Serialize(new JsonObject{
            ["schema"]="picotoopet.prepared-director-installed-abort-continuation-use/1",["state"]="CANDIDATE_ABORT_CONTINUATION_RESERVED_NO_AUTHORITY",
            ["predecessor_run_id"]=predecessor,["consumed_use_sha256"]=useSha,["aborted_outer_receipt_sha256"]=outerSha,
            ["continuation_pin_sha256"]=pinSha,["profile_manifest_sha256"]=profileSha,["build_sha256"]=buildSha,["fresh_run_root"]=root,
            ["candidate_only"]=true,["no_post"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false});
    // One nonrecursive continuation. A retained valid use from another profile
    // is unrelated; malformed or same-profile unknown uses fail closed.
    private void RequireAbortContinuationUses(string profileSha,string? expectedRun=null,string? expectedSha=null)
    {
        var count=0;var matched=false;
        foreach(var path in Directory.EnumerateFileSystemEntries(_root,InstalledAbortPrefix+"*").Take(MaximumArchiveEntries+1))
        {
            const string suffix=".intent.json";var leaf=Path.GetFileName(path);
            if(++count>MaximumArchiveEntries||!leaf.StartsWith(InstalledAbortPrefix,StringComparison.Ordinal)
                ||!leaf.EndsWith(suffix,StringComparison.Ordinal)||leaf.Length<=InstalledAbortPrefix.Length+suffix.Length)throw InstalledSuccessorHeld();
            var run=leaf[InstalledAbortPrefix.Length..^suffix.Length];if(!PreparedDirectorJournalPolicy.IsId(run))throw InstalledSuccessorHeld();
            var raw=ReadOrdinaryArchive(path);using var doc=JsonDocument.Parse(raw);var v=doc.RootElement;
            string Text(string field)
            {
                if(v.ValueKind!=JsonValueKind.Object||!v.TryGetProperty(field,out var value)||value.ValueKind!=JsonValueKind.String)throw InstalledSuccessorHeld();
                return value.GetString()!;
            }
            string HashField(string field){var hash=Text(field);if(!SuccessorSha(hash))throw InstalledSuccessorHeld();return hash;}
            var manifest=HashField("profile_manifest_sha256");var fresh=Text("fresh_run_root");var previous=HashField("consumed_use_sha256");
            if(Text("predecessor_run_id")!=run||!Path.IsPathFullyQualified(fresh)||Path.GetFullPath(fresh)!=fresh
                ||Path.GetFileName(fresh)!="candidate-run"||Path.GetFileName(Path.GetDirectoryName(fresh))!="installed-abort-continuation-"+previous
                ||!raw.AsSpan().SequenceEqual(InstalledAbortIntentBytes(run,previous,HashField("aborted_outer_receipt_sha256"),
                    HashField("continuation_pin_sha256"),manifest,HashField("build_sha256"),fresh)))throw InstalledSuccessorHeld();
            if(manifest!=profileSha)continue;
            if(expectedRun!=run||expectedSha!=Convert.ToHexStringLower(SHA256.HashData(raw))||matched)throw InstalledSuccessorHeld();
            matched=true;
        }
        if((expectedRun is not null)!=matched)throw InstalledSuccessorHeld();
    }

    internal static byte[] ExpectedInstalledSuccessorUse(string predecessor,string pinSha,string profileSha,string buildSha,string freshRoot,
        string archiveMarkerSha,string archiveIntentSha,string recoveryOuterSha)
        =>InstalledSuccessorIntentBytes(predecessor,pinSha,profileSha,buildSha,freshRoot,archiveMarkerSha,archiveIntentSha,recoveryOuterSha);

    private void RequireInstalledAbortCore(string profileSha,string predecessor,string consumedUseSha,string? reservedSha,PreparedDirectorRuntimeMarker? ownPrestart=null)
    {
        RequireInstalledArchiveLineage(profileSha,predecessor);
        RequireInstalledSuccessorUses(profileSha,predecessor,consumedUseSha);
        RequireAbortContinuationUses(profileSha,reservedSha is null?null:predecessor,reservedSha);
        if(ownPrestart is null)
        {
            if(RuntimeMarkerExists())throw InstalledSuccessorHeld();
        }
        else
        {
            if(reservedSha is null||ownPrestart.ManifestSha256!=profileSha||ownPrestart.RevisionDigest is not null
                ||ownPrestart.Phase is not ("Prepared" or "StartIssued")||ownPrestart.Pid is not null||ownPrestart.CreationFiletime is not null
                ||!RuntimeMarkerExists()||!ReadOrdinaryArchive(RuntimeMarkerPath).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(ownPrestart)))
                throw InstalledSuccessorHeld();
        }
        if(RecoveryPathExists(Path.Combine(_root,"flux-draft-in-progress.json"))
            ||Directory.EnumerateFiles(_root,"*.submission.json").Any(file=>ReadFile(file).Phase!="Settled"))throw InstalledSuccessorHeld();
        if(reservedSha is null&&RecoveryPathExists(InstalledAbortContinuationIntentPath(predecessor)))throw InstalledSuccessorHeld();
    }
    internal void RequireInstalledAbortContinuation(GpuLease gpu,string profileSha,string predecessor,string consumedUseSha,string? reservedSha=null,PreparedDirectorRuntimeIntent? ownIntent=null)
    {
        gpu.RequireOwnedBy(this);EnsureRoot();using var gate=Acquire("journal.lock");
        var ownPrestart=ownIntent?.RequireCandidatePrestartMarker(this,gpu,profileSha);
        RequireInstalledAbortCore(profileSha,predecessor,consumedUseSha,reservedSha,ownPrestart);
    }
    internal byte[] ReserveInstalledAbortContinuation(GpuLease gpu,string predecessor,string consumedUseSha,string outerSha,string pinSha,
        string profileSha,string buildSha,string root)
    {
        gpu.RequireOwnedBy(this);EnsureRoot();using var gate=Acquire("journal.lock");
        if(!SuccessorSha(consumedUseSha)||!SuccessorSha(outerSha)||!SuccessorSha(pinSha)||!SuccessorSha(profileSha)||!SuccessorSha(buildSha)
            ||!Path.IsPathFullyQualified(root)||Path.GetFullPath(root)!=root||Path.GetFileName(root)!="candidate-run"
            ||Path.GetFileName(Path.GetDirectoryName(root))!="installed-abort-continuation-"+consumedUseSha||RecoveryPathExists(root))throw InstalledSuccessorHeld();
        RequireInstalledAbortCore(profileSha,predecessor,consumedUseSha,null);
        var raw=InstalledAbortIntentBytes(predecessor,consumedUseSha,outerSha,pinSha,profileSha,buildSha,root);gpu.RequireOwnedBy(this);
        using(var stream=new FileStream(InstalledAbortContinuationIntentPath(predecessor),FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
        {stream.Write(raw);stream.Flush(flushToDisk:true);}
        return raw;
    }
}
