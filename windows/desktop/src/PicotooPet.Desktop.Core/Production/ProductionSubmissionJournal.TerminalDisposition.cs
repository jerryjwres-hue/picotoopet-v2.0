using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Core.Production;

public sealed partial class ProductionSubmissionJournal
{
    // Deliberately NOT the candidate-reconciliation namespace consumed by
    // installed successor admission. A complete terminal pair is retirement
    // evidence only, preserving the original unverified closure and both uses.
    private const string TerminalDispositionPrefix="prepared-director-runtime-terminal-disposition-";
    internal string TerminalDispositionJournalRoot=>_root;

    private static ProductionWorkerException TerminalHeld()=>new("MEDIA_PREPARED_DIRECTOR_TERMINAL_DISPOSITION_HELD");
    private static void TerminalRequire(bool condition){if(!condition)throw TerminalHeld();}
    private string TerminalDispositionPath(string run,bool marker)
    {
        TerminalRequire(PreparedDirectorJournalPolicy.IsId(run));
        return Path.Combine(_root,TerminalDispositionPrefix+run+(marker?".marker.json":".receipt.json"));
    }

    // Internal-only transaction. No entry point or approval service is added by
    // this component. The future trusted binder must hold the exact proof
    // bytes/files and independently validate its explicit owner decision,
    // HOLD/protected state, current strict process/path/endpoint census and
    // absence of observations. These callbacks are under the same exclusive
    // GPU lock, outside journal.lock. No GPU lease escapes this method.
    internal void QuarantinePreparedDirectorTerminalDiagnostic(PreparedDirectorTerminalDiagnosticDisposition evidence,
        (string FileName,string Sha256)[] expectedSettled,Action requireCurrent)
    {
        ArgumentNullException.ThrowIfNull(evidence);ArgumentNullException.ThrowIfNull(requireCurrent);
        TerminalRequire(evidence.HasFullProof);ArgumentNullException.ThrowIfNull(expectedSettled);
        var approved=((string FileName,string Sha256)[])expectedSettled.Clone();
        TerminalRequire(TerminalSettledBaselineSha(approved)==evidence.Digest("settled_baseline_sha256"));
        using var gpu=new GpuLease(this,Acquire("gpu.lock"));
        requireCurrent();
        using(var gate=Acquire("journal.lock"))
        {
            RequireInstalledArchiveLineage(evidence.ProfileSha,evidence.PredecessorRunId);
            RequireUnusedTerminalDisposition(evidence);
            _=RequireExactTerminalMarker(evidence,approved);
        }
        requireCurrent();
        using(var gate=Acquire("journal.lock"))
        {
            gpu.RequireOwnedBy(this);
            RequireInstalledArchiveLineage(evidence.ProfileSha,evidence.PredecessorRunId);
            RequireUnusedTerminalDisposition(evidence);
            var original=RequireExactTerminalMarker(evidence,approved);
            var archive=TerminalDispositionPath(evidence.RunId,true);var receipt=TerminalDispositionPath(evidence.RunId,false);
            var bytes=evidence.IntentBytes();
            using(var stream=new FileStream(receipt,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
            {stream.Write(bytes);stream.Flush(flushToDisk:true);}
            gpu.RequireOwnedBy(this);
            // Recompare exact current marker and both immutable uses after the
            // durable intent. An error leaves the marker and orphan intent HOLD.
            TerminalRequire(RequireExactTerminalMarker(evidence,approved).AsSpan().SequenceEqual(original));
            File.Move(RuntimeMarkerPath,archive,overwrite:false);
            TerminalRequire(ReadOrdinaryArchive(archive).AsSpan().SequenceEqual(original)
                &&ReadOrdinaryArchive(receipt).AsSpan().SequenceEqual(bytes));
        }
    }

    private void RequireUnusedTerminalDisposition(PreparedDirectorTerminalDiagnosticDisposition evidence)
    {
        RequireTerminalDispositions(evidence.ProfileSha,evidence.OriginalManifestSha);
        TerminalRequire(!RecoveryPathExists(TerminalDispositionPath(evidence.RunId,true))
            &&!RecoveryPathExists(TerminalDispositionPath(evidence.RunId,false)));
    }
    private byte[] RequireExactTerminalMarker(PreparedDirectorTerminalDiagnosticDisposition evidence,(string FileName,string Sha256)[] approved)
    {
        TerminalRequire(!RecoveryPathExists(Path.Combine(_root,"flux-draft-in-progress.json"))&&RuntimeMarkerExists());
        var predecessor=evidence.PredecessorRunId;
        RequireInstalledSuccessorUses(evidence.ProfileSha,predecessor,evidence.Digest("original_consumed_use_sha256"));
        RequireAbortContinuationUses(evidence.ProfileSha,predecessor,evidence.Digest("continuation_use_sha256"));
        // The two journal use readers above verify exact canonical schemas and
        // bound SHA, not just one filename; link their actual immutable context.
        var oldRaw=ReadOrdinaryArchive(InstalledSuccessorIntentPath(predecessor));
        var newRaw=ReadOrdinaryArchive(InstalledAbortContinuationIntentPath(predecessor));
        TerminalRequire(PreparedDirectorJson.Digest(oldRaw)==evidence.Digest("original_consumed_use_sha256")
            &&PreparedDirectorJson.Digest(newRaw)==evidence.Digest("continuation_use_sha256"));
        using var oldDoc=PreparedDirectorJson.Parse(oldRaw,MaximumArchiveBytes);
        using var newDoc=PreparedDirectorJson.Parse(newRaw,MaximumArchiveBytes);
        var old=oldDoc.RootElement;var next=newDoc.RootElement;
        string Text(JsonElement value,string field)=>PreparedDirectorJson.Text(value,field);
        TerminalRequire(Text(old,"successor_pin_sha256")==evidence.Digest("prior_successor_pin_sha256")
            &&Text(old,"archived_marker_sha256")==evidence.Digest("failed_prior_archive_marker_sha256")
            &&Text(old,"archive_intent_sha256")==evidence.Digest("failed_prior_archive_intent_sha256")
            &&Text(old,"recovery_outer_receipt_sha256")==evidence.Digest("installed_recovery_outer_sha256")
            &&Text(next,"consumed_use_sha256")==evidence.Digest("original_consumed_use_sha256")
            &&Text(next,"aborted_outer_receipt_sha256")==evidence.Digest("original_aborted_outer_sha256")
            &&Text(next,"continuation_pin_sha256")==evidence.Digest("continuation_pin_sha256")
            &&Text(next,"build_sha256")==evidence.Digest("build_sha256")&&Text(next,"fresh_run_root")==evidence.FreshRunRoot);
        var priorMarker=Path.Combine(_root,CandidateArchivePrefix+predecessor+".marker.json");var priorIntent=Path.Combine(_root,CandidateArchivePrefix+predecessor+".receipt.json");
        TerminalRequire(PreparedDirectorJson.Digest(ReadOrdinaryArchive(priorMarker))==evidence.Digest("failed_prior_archive_marker_sha256")
            &&PreparedDirectorJson.Digest(ReadOrdinaryArchive(priorIntent))==evidence.Digest("failed_prior_archive_intent_sha256"));
        var raw=ReadOrdinaryArchive(RuntimeMarkerPath);
        TerminalRequire(raw.AsSpan().SequenceEqual(evidence.MarkerBytes())&&PreparedDirectorJson.Digest(raw)==evidence.MarkerSha);
        // All cooperating ordinary journal saves take this same journal.lock.
        // Check the exact approved set after marker/use reads; the final call
        // occurs immediately before Move, including after durable intent.
        RequireTerminalSettledBaseline(approved);return raw;
    }
    // Early terminal-lineage gate for a future trusted candidate caller,
    // BEFORE copying any mirror/snapshot. Installed callers must check both
    // the descriptor and original manifest digests. This is not readiness,
    // authorization or a substitute for the remaining existing admission gates.
    internal void RequireCandidateRuntimeAdmission(GpuLease gpu,string manifestSha)
    {
        gpu.RequireOwnedBy(this);EnsureRoot();using var gate=Acquire("journal.lock");
        TerminalRequire(SuccessorSha(manifestSha));RequireTerminalDispositions(manifestSha);
    }
    // Canonical immutable owner-reviewed membership commitment. The actual
    // binder derives this from its held 40-file expected current observation;
    // Core compares the exact 28 filenames/byte digests under journal.lock.
    internal static string TerminalSettledBaselineSha((string FileName,string Sha256)[] rows)
    {
        ArgumentNullException.ThrowIfNull(rows);TerminalRequire(rows.Length==28);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var canonical=new JsonArray();
        foreach(var row in rows.OrderBy(static entry=>entry.FileName,StringComparer.Ordinal))
        {
            const string suffix=".submission.json";
            TerminalRequire(row.FileName is not null&&row.FileName.Length==64+suffix.Length&&row.FileName.EndsWith(suffix,StringComparison.Ordinal)
                &&SuccessorSha(row.FileName[..64])&&row.Sha256 is not null&&SuccessorSha(row.Sha256)&&names.Add(row.FileName));
            canonical.Add(new JsonObject{["filename"]=row.FileName,["sha256"]=row.Sha256});
        }
        return PreparedDirectorJson.Digest(CanonicalJson.Serialize(canonical));
    }
    private void RequireTerminalSettledBaseline((string FileName,string Sha256)[] approved)
    {
        var expected=approved.ToDictionary(static row=>row.FileName,static row=>row.Sha256,StringComparer.Ordinal);
        var paths=Directory.EnumerateFileSystemEntries(_root,"*.submission.json").Take(29).ToArray();
        TerminalRequire(paths.Length==approved.Length);
        foreach(var path in paths)
        {
            var leaf=Path.GetFileName(path);TerminalRequire(expected.Remove(leaf,out var sha));
            var submission=ReadFile(path,out var actual);TerminalRequire(submission.Phase=="Settled"&&actual==sha);
        }
        TerminalRequire(expected.Count==0);
        var finalNames=Directory.EnumerateFileSystemEntries(_root,"*.submission.json").Take(29).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        TerminalRequire(finalNames.SetEquals(approved.Select(static row=>row.FileName)));
    }
    // Bounded journal-level census. Ordinary AcquireGpu only checks completeness
    // (under its existing GPU handle); installed candidate lineage additionally
    // rejects the same terminal profile permanently. No orphan, malformed
    // or mismatched pair is interpreted as a completed disposition.
    private void RequireTerminalDispositions(string? deniedProfile,string? deniedOriginal=null)
    {
        var pairs=new Dictionary<string,(byte[]? Marker,byte[]? Receipt)>(StringComparer.Ordinal);var count=0;
        foreach(var path in Directory.EnumerateFileSystemEntries(_root,TerminalDispositionPrefix+"*").Take(MaximumArchiveEntries+1))
        {
            var leaf=Path.GetFileName(path);var marker=leaf.EndsWith(".marker.json",StringComparison.Ordinal);
            var suffix=marker?".marker.json":".receipt.json";
            TerminalRequire(++count<=MaximumArchiveEntries&&leaf.StartsWith(TerminalDispositionPrefix,StringComparison.Ordinal)
                &&leaf.EndsWith(suffix,StringComparison.Ordinal)&&leaf.Length>TerminalDispositionPrefix.Length+suffix.Length);
            var run=leaf[TerminalDispositionPrefix.Length..^suffix.Length];TerminalRequire(PreparedDirectorJournalPolicy.IsId(run));
            pairs.TryGetValue(run,out var pair);var raw=ReadOrdinaryArchive(path);
            if(marker){TerminalRequire(pair.Marker is null);pair.Marker=raw;}
            else{TerminalRequire(pair.Receipt is null);pair.Receipt=raw;}
            pairs[run]=pair;
        }
        var seenProfiles=new HashSet<string>(StringComparer.Ordinal);
        foreach(var pair in pairs)
        {
            TerminalRequire(pair.Value.Marker is not null&&pair.Value.Receipt is not null);
            var proof=PreparedDirectorTerminalDiagnosticDisposition.ParseIntent(pair.Value.Receipt!);
            TerminalRequire(proof.RunId==pair.Key&&pair.Value.Marker!.AsSpan().SequenceEqual(proof.MarkerBytes())
                &&PreparedDirectorJson.Digest(pair.Value.Marker!)==proof.MarkerSha&&seenProfiles.Add(proof.ProfileSha));
            // Out-of-band deletion of earlier archive/use evidence must never
            // erase this terminal lineage. If still present, their raw hashes
            // must agree; unrelated complete dispositions remain unrelated.
            var old=InstalledSuccessorIntentPath(proof.PredecessorRunId);
            var next=InstalledAbortContinuationIntentPath(proof.PredecessorRunId);
            var prior=Path.Combine(_root,CandidateArchivePrefix+proof.PredecessorRunId+".marker.json");
            var priorIntent=Path.Combine(_root,CandidateArchivePrefix+proof.PredecessorRunId+".receipt.json");
            foreach(var item in new[]{(old,"original_consumed_use_sha256"),(next,"continuation_use_sha256"),
                (prior,"failed_prior_archive_marker_sha256"),(priorIntent,"failed_prior_archive_intent_sha256")})
                if(RecoveryPathExists(item.Item1))TerminalRequire(PreparedDirectorJson.Digest(ReadOrdinaryArchive(item.Item1))==proof.Digest(item.Item2));
            TerminalRequire((deniedProfile is null||proof.ProfileSha!=deniedProfile&&proof.OriginalManifestSha!=deniedProfile)
                &&(deniedOriginal is null||proof.ProfileSha!=deniedOriginal&&proof.OriginalManifestSha!=deniedOriginal));
        }
    }
}
