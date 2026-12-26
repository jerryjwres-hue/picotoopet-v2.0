using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// A separate, one-shot candidate transition. The completed old /2 history is
// evidence only. It neither admits a fifth old-profile run nor authorizes a
// new profile for any production, recovery or automatic retry.
internal static class PreparedDirectorInstalledRuntimeTransitionProof
{
    private const int Limit=64<<10;
    private const string PinName="installed-profile-transition-pin.json";
    private static readonly string[] Leaves=[PinName,"completed-outer-receipt.json","completed-parent-receipt.json",
        "completed-diagnostic.json","completed-startup-progress.json","completed-startup-progress-verification.json"];
    private static readonly string[] Fields=["schema","candidate_only","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed",
        "profile_manifest_sha256","original_manifest_sha256","build_sha256","source","github_run_id","fresh_run_root",
        "historical_snapshot_root","historical_pin_path","historical_pin_sha256","terminal_outer_receipt_sha256",
        "terminal_parent_receipt_sha256","terminal_diagnostic_sha256","terminal_progress_sha256","terminal_progress_verification_sha256"];
    internal sealed record Context(string FreshRoot,LocalEditorialDirectoryChain FutureParent,string JournalRoot,JsonElement Module,
        (int Parent,int Child)[] Pairs,LocalEditorialDirectoryChain OldProofRoot,string[] OldProofLeaves,LocalEditorialDirectoryChain ProofRoot);

    internal static async Task<Context> ReadAsync(RuntimeFileScope scope,string pinPath,string pinSha,string profileSha,string originalSha,
        string buildSha,string freshRoot,string journalRoot,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();Require(profileSha!=originalSha&&PreparedDirectorRuntimeCandidatePins.IsHash(profileSha)
            &&PreparedDirectorRuntimeCandidatePins.IsHash(originalSha)&&PreparedDirectorRuntimeCandidatePins.IsHash(buildSha)
            &&PreparedDirectorRuntimeCandidatePins.IsHash(pinSha));
        pinPath=Local(pinPath);freshRoot=Local(freshRoot);journalRoot=Local(journalRoot);
        Require(Path.GetFileName(pinPath)==PinName&&!PreparedDirectorRuntimeCandidatePins.PathExists(freshRoot));
        var proof=scope.DirectoryFor(Path.GetDirectoryName(pinPath)!);var parent=scope.DirectoryFor(Path.GetDirectoryName(freshRoot)!);
        Require(proof.Last.FinalPath==Path.GetDirectoryName(pinPath)&&Path.Combine(parent.Last.FinalPath,Path.GetFileName(freshRoot))==freshRoot);
        RequireMembership(proof,ct);
        var file=scope.Pin(pinPath,proof,1,Limit);Require(file.Identity.FinalPath==pinPath);
        var bytes=await file.ReadBytesAsync(Limit,ct).ConfigureAwait(false);Require(PreparedDirectorJson.Digest(bytes)==pinSha);
        using var doc=PreparedDirectorJson.Parse(bytes,Limit);FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);var pin=doc.RootElement;
        PreparedDirectorJson.Exact(pin,Fields);
        Require(Text(pin,"schema")=="picotoopet.prepared-director-installed-profile-transition/1"
            &&pin.GetProperty("candidate_only").ValueKind==JsonValueKind.True
            &&pin.GetProperty("runtime_readiness_verified").ValueKind==JsonValueKind.False
            &&pin.GetProperty("enrollment_allowed").ValueKind==JsonValueKind.False
            &&pin.GetProperty("render_or_post_allowed").ValueKind==JsonValueKind.False);
        Require(Hash(pin,"profile_manifest_sha256")==profileSha&&Hash(pin,"original_manifest_sha256")==originalSha
            &&Hash(pin,"build_sha256")==buildSha&&Text(pin,"fresh_run_root")==freshRoot);
        var oldPath=Local(Text(pin,"historical_pin_path"));var oldSnapshot=Local(Text(pin,"historical_snapshot_root"));
        Require(oldPath==Text(pin,"historical_pin_path")&&oldSnapshot==Text(pin,"historical_snapshot_root"));
        var history=await PreparedDirectorRuntimeDiagnosticHistoryProof.ReadCompletedInstalledHistoryAsync(scope,oldPath,
            Hash(pin,"historical_pin_sha256"),originalSha,oldSnapshot,journalRoot,proof,pin,ct).ConfigureAwait(false);
        foreach(var held in history.HeldDirectories)
        {
            Require(!proof.HasAncestor(held.Last)&&!held.HasAncestor(proof.Last));
            Require(!parent.HasAncestor(held.Last)&&DistinctTree(freshRoot,held.Last.FinalPath));
        }
        Require(!parent.HasAncestor(proof.Last)&&DistinctTree(freshRoot,proof.Last.FinalPath));
        scope.Recheck(ct);RequireMembership(proof,ct);
        return new Context(freshRoot,parent,history.JournalRoot,history.Module,history.Pairs,history.ProofRoot,history.ProofLeaves,proof);
    }

    internal static void RequireMembership(LocalEditorialDirectoryChain proof,CancellationToken ct)
    {
        proof.Recheck();var expected=new HashSet<string>(Leaves,StringComparer.Ordinal);var count=0;
        foreach(var path in Directory.EnumerateFileSystemEntries(proof.Last.FinalPath).Take(Leaves.Length+1))
        {
            ct.ThrowIfCancellationRequested();
            Require(++count<=Leaves.Length&&expected.Remove(Path.GetFileName(path))
                &&(File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))==0);
        }
        Require(expected.Count==0);proof.Recheck();ct.ThrowIfCancellationRequested();
    }
    private static bool DistinctTree(string a,string b)=>!a.Equals(b,StringComparison.OrdinalIgnoreCase)
        &&!a.StartsWith(b+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
        &&!b.StartsWith(a+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static string Text(JsonElement value,string field)=>PreparedDirectorJson.Text(value,field);
    private static string Hash(JsonElement value,string field)
    {var sha=PreparedDirectorJson.Hash(value,field);Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha));return sha;}
}
