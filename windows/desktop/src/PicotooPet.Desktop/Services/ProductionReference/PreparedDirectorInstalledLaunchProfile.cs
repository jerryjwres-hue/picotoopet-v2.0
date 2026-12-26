using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// A distinct candidate-only launch descriptor, never a registration or a
// substitute for the observed historical launch. No new files are admitted:
// the original measured runtime pins supply the entire selected code closure.
// This exact GUI interpreter profile intentionally does not reproduce the historical CUI process.
internal sealed class PreparedDirectorInstalledLaunchProfile : IDisposable
{
    private const int Limit=64<<10;
    private static readonly string[] Fields=["schema","state","candidate_only","runtime_readiness_verified",
        "enrollment_allowed","render_or_post_allowed","runtime_manifest_path","runtime_manifest_sha256",
        "historical_runner_sha256","historical_queue_sha256","historical_engine_log_sha256","historical_terminal_receipt_sha256",
        "launch_profile","site_policy","base_site_policy"];
    private readonly RuntimeFileScope _scope;
    internal PreparedDirectorRuntimeCandidatePins RuntimePins{get;}
    internal string ManifestSha256{get;}
    internal string ManifestPath{get;}
    internal string OriginalManifestSha256=>RuntimePins.ManifestSha256;
    private bool _disposed;

    private PreparedDirectorInstalledLaunchProfile(RuntimeFileScope scope,PreparedDirectorRuntimeCandidatePins pins,string sha,string path)
    {_scope=scope;RuntimePins=pins;ManifestSha256=sha;ManifestPath=path;}

    internal static async Task<PreparedDirectorInstalledLaunchProfile> OpenAsync(string path,string sha,CancellationToken ct)
    {
        Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha));path=Local(path);
        var scope=new RuntimeFileScope();PreparedDirectorRuntimeCandidatePins? pins=null;
        try
        {
            var descriptor=await ReadDescriptorAsync(scope,path,sha,ct).ConfigureAwait(false);
            pins=await PreparedDirectorRuntimeCandidatePins.OpenAsync(descriptor.OriginalPath,descriptor.OriginalSha256,ct).ConfigureAwait(false);
            pins.RequireInstalledLayoutOrder();scope.Recheck(ct);pins.Recheck(ct);
            return new PreparedDirectorInstalledLaunchProfile(scope,pins,sha,path);
        }
        catch{pins?.Dispose();scope.Dispose();throw;}
    }

    internal sealed record Descriptor(string ManifestPath,string ManifestSha256,string OriginalPath,string OriginalSha256);
    // Held data-only descriptor: early deny before any runtime/model file is opened.
    internal static async Task<Descriptor> ReadDescriptorAsync(RuntimeFileScope scope,string path,string sha,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha));path=Local(path);
        var pin=scope.Pin(path,null,1,Limit);Require(pin.Identity.FinalPath==path);
        var raw=await pin.ReadBytesAsync(Limit,ct).ConfigureAwait(false);
        Require(PreparedDirectorJson.Digest(raw)==sha);
        using var doc=PreparedDirectorJson.Parse(raw,Limit);FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);
        var value=doc.RootElement;PreparedDirectorJson.Exact(value,Fields);
        Require(PreparedDirectorJson.Text(value,"schema")=="picotoopet.prepared-director-installed-launch-profile/1"
            && PreparedDirectorJson.Text(value,"state")=="MEASURED_INSTALLED_LAYOUT_CANDIDATE_ONLY"
            && PreparedDirectorJson.Text(value,"launch_profile")=="standalone-gui-closed-selected-layout-v1"
            && PreparedDirectorJson.Text(value,"site_policy")=="NO_SITE_USER_OR_PTH"
            && PreparedDirectorJson.Text(value,"base_site_policy")=="EMPTY_NO_FALLBACK");
        Require(value.GetProperty("candidate_only").ValueKind==JsonValueKind.True
            && value.GetProperty("runtime_readiness_verified").ValueKind==JsonValueKind.False
            && value.GetProperty("enrollment_allowed").ValueKind==JsonValueKind.False
            && value.GetProperty("render_or_post_allowed").ValueKind==JsonValueKind.False);
        var original=Local(PreparedDirectorJson.Text(value,"runtime_manifest_path"));
        Require(original==PreparedDirectorJson.Text(value,"runtime_manifest_path")&&original!=path);
        var originalSha=Hash(value,"runtime_manifest_sha256");Require(originalSha!=sha);
        _=Hash(value,"historical_runner_sha256");_=Hash(value,"historical_queue_sha256");
        _=Hash(value,"historical_engine_log_sha256");_=Hash(value,"historical_terminal_receipt_sha256");
        scope.Recheck(ct);return new(path,sha,original,originalSha);
    }

    internal async Task<PreparedDirectorRuntimeSnapshot> PrepareMirrorAsync(string root,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);_scope.Recheck(ct);
        var snapshot=await RuntimePins.PrepareInstalledMirrorAsync(root,ManifestSha256,ct).ConfigureAwait(false);
        try{_scope.Recheck(ct);return snapshot;}catch{snapshot.Dispose();throw;}
    }

    private static string Hash(JsonElement value,string field)
    {var sha=PreparedDirectorJson.Text(value,field);Require(PreparedDirectorRuntimeCandidatePins.IsHash(sha));return sha;}

    public void Dispose(){if(_disposed)return;_disposed=true;RuntimePins.Dispose();_scope.Dispose();}
}
