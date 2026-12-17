using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Networking;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Core.Security;
using PicotooPet.Desktop.ViewModels;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Stages original settled B PNG bytes, not a rights decision or GPU entry.</summary>
internal static class DelegatedWanReferenceStaging
{
    internal const string Mode = "--p0-stage-delegated-wan-references";
    private const int MaxJsonBytes = 1024 * 1024;
    private const long MaxBundleBytes = 64L * 1024 * 1024;
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal sealed record StagedShot(string ShotId, string InputRelativePath, string Sha256, long Bytes);
    internal sealed record Receipt(string SchemaVersion, string ResearchJobId, string CreativePackageId,
        string CreativePackageDigest, string BundleSha256, StagedShot[] Snapshots);
    private sealed record Candidate(string ShotId, string Path, string Sha256, long Bytes, FileStream Pin);

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length != 4 || args[0] != Mode || !Uuid(args[1]) || !Digest(args[2]) || !Digest(args[3]))
                return Error("DELEGATED_WAN_STAGE_ARGUMENTS_INVALID");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PicotooPetV2", "Desktop", "settings.json");
            var settings = await new DesktopSettingsStore(settingsPath).LoadAsync(ct).ConfigureAwait(false);
            if (!Uri.TryCreate(settings.MacBaseUrl, UriKind.Absolute, out var uri) || !SecureCoreEndpoint.IsAllowed(uri))
                return Error("DELEGATED_WAN_STAGE_CORE_UNAVAILABLE");
            var token = new CredentialManagerTokenStore().Read();
            if (string.IsNullOrWhiteSpace(token)) return Error("DELEGATED_WAN_STAGE_CORE_UNAVAILABLE");
            await using var core = MacCoreProductionClient.CreateDirect(MacCoreClientOptions.CreateDefault(uri, token));
            var settled = await core.GetKeyframeResearchReceiptAsync(args[1], ct).ConfigureAwait(false);
            var dataRoot = ProductionLocalEnvironment.ResolveComfyDataRoot(fixedLocalOnly: true);
            var inputRoot = Path.Combine(dataRoot, "input");
            ProductionLocalEnvironment.AssertNoLinkEscape(dataRoot, inputRoot);
            var researchRoot = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research");
            var result = await StageAsync(args[1], args[2], args[3], settled, researchRoot, inputRoot, ct)
                .ConfigureAwait(false);
            Console.Out.WriteLine(Serialize(result));
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Fixed code only. No local file paths, settings, response bodies or credentials.
            return Error("DELEGATED_WAN_STAGE_UNVERIFIED");
        }
    }

    internal static string Serialize(Receipt receipt) => JsonSerializer.Serialize(receipt, Wire);

    internal static async Task<Receipt> StageAsync(string job, string bundleSha, string planDigest, JsonElement settled,
        string researchRoot, string inputRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        FinalVideoQaMediaProbe.RejectDuplicates(settled);
        var scopeDigest = Text(settled, "scope_digest");
        Require(Uuid(job) && Digest(bundleSha) && Digest(planDigest) && Digest(scopeDigest)
            && Text(settled, "job_id") == job && Text(settled, "package_sha256") == bundleSha
            && Text(settled, "plan_digest") == planDigest && Flag(settled, "waiting_draft", true)
            && Text(settled, "status") == "NeedsHuman" && Text(settled, "approval_status") == "Approved"
            && Text(settled, "candidate_status") == "PENDING_HUMAN_REVIEW"
            && Directory.Exists(inputRoot));
        // A settled research receipt does not give future rendering rights.
        // Its historical execution expiry does not change already measured PNG identities.
        var states = Three(settled, "tasks");
        var bundleDir = Path.Combine(researchRoot, "packages", bundleSha);
        var sources = Path.Combine(researchRoot, "keyframes", bundleSha);
        using var bundleParents = new WorkerKeyNamespace(bundleDir);
        using var sourceParents = new WorkerKeyNamespace(sources);
        using var archive = WorkerKeyNamespace.ReadSharedPinned(Path.Combine(bundleDir, "original.zip"));
        Require(archive.Length is > 0 and <= MaxBundleBytes
            && Convert.ToHexStringLower(await SHA256.HashDataAsync(archive, ct).ConfigureAwait(false)) == bundleSha);
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        Require(zip.Entries.Count is >= 1 and <= 64);
        using var preview = ReadEntry(zip, "WAITING_DRAFT_SCOPE.json");
        var scope = preview.RootElement.GetProperty("scope");
        var source = scope.GetProperty("source");
        var unsignedScope = JsonNode.Parse(scope.GetRawText())!.AsObject();
        unsignedScope.Remove("scope_digest");
        Require(Text(scope, "schema_version") == "waiting.keyframe.draft.scope.v1"
            && Text(scope, "policy") == "dynamic-pet-waiting-v1.0.0" && Text(scope, "scope_digest") == scopeDigest
            && ProductionSubmissionJournal.GraphDigest(unsignedScope) == scopeDigest
            && Number(scope, "width") == 864 && Number(scope, "height") == 1536
            && !source.TryGetProperty("selection", out _));
        var sealedShots = Three(scope, "shots");
        var shots = FrozenKeyframeResearchPackage.SelectWaitingTasks(source, sealedShots);
        Require(shots.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3);
        var creative = Text(source, "creative_package_id");
        var creativeDigest = Text(source, "creative_package_sha256");
        var kit = Text(source, "kit_digest");
        var motion = Text(source, "motion_digest");
        Require(Uuid(creative) && Digest(creativeDigest) && Digest(kit) && Digest(motion));

        using var manifest = ReadFile(Path.Combine(sources, "keyframe-candidates.json"));
        var local = manifest.RootElement;
        Require(Text(local, "schema") == "picotoo.waiting-keyframe-output-candidates.v1"
            && Text(local, "renderer") == "flux2.still.864x1536.v1" && Text(local, "source_output_profile") == "video.vertical.v1"
            && Text(local, "creative_package_id") == creative && Text(local, "creative_package_sha256") == creativeDigest
            && Text(local, "keyframe_kit_digest") == kit && Text(local, "motion_digest") == motion
            && Text(local, "bundle_sha256") == bundleSha && Text(local, "job_id") == job
            && Text(local, "review_status") == "PENDING_HUMAN_REVIEW" && !local.TryGetProperty("selection", out _)
            && Flag(local, "reference_approved", false) && Flag(local, "production_authorized", false)
            && Flag(local, "auto_retry", false));
        var rows = Three(local, "shots");
        var pins = new List<Candidate>(3);
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        var prompts = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // Pin and verify the entire settled round BEFORE creating any managed copy.
            for (var i = 0; i < shots.Length; i++)
            {
                var id = shots[i];
                var sha = Text(states[i], "output_sha256");
                var prompt = Text(states[i], "prompt_id");
                var row = rows[i];
                var candidates = row.GetProperty("candidates");
                Require(candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() == 1);
                var candidate = candidates[0];
                var bytes = Number(candidate, "bytes");
                using var task = ReadEntry(zip, $"tasks/{id}.json");
                var workflow = Text(task.RootElement, "workflow_sha256");
                var filename = id + ".png";
                using var receipt = ReadFile(Path.Combine(sources, id + ".json"));
                var file = receipt.RootElement;
                Require(Number(sealedShots[i], "order") == i + 1
                    && Text(states[i], "task_id") == id && Text(states[i], "status") == "Succeeded"
                    && Number(states[i], "attempt_count") == 1 && Digest(sha) && hashes.Add(sha)
                    && prompt.Length is > 0 and <= 128 && prompts.Add(prompt)
                    && Text(task.RootElement, "task_id") == id && Digest(workflow)
                    && Text(row, "shot_id") == id && Number(row, "order") == i + 1
                    && Text(row, "prompt_id") == prompt && Text(row, "prepared_graph_sha256") == workflow
                    && row.GetProperty("selected_reference").ValueKind == JsonValueKind.Null
                    && Text(candidate, "output_relative_path") == filename && Text(candidate, "sha256") == sha
                    && Text(candidate, "format") == "png" && Text(candidate, "visual_review") == "UNREVIEWED"
                    && Text(candidate, "approval_status") == "PENDING_HUMAN_REVIEW"
                    && Flag(candidate, "embedded_prompt_graph_verified", true)
                    && Number(candidate, "width") == 864 && Number(candidate, "height") == 1536
                    && bytes is >= 24 and <= ReferencePreviewSnapshotStager.MaxBytes
                    && Text(file, "schema_version") == "research.keyframe.png.v1" && Text(file, "job_id") == job
                    && Text(file, "task_id") == id && Text(file, "prompt_id") == prompt && Text(file, "package_sha256") == bundleSha
                    && Text(file, "workflow_sha256") == workflow && Text(file, "png_sha256") == sha
                    && Number(file, "png_bytes") == bytes && Number(file, "width") == 864 && Number(file, "height") == 1536
                    && Text(file, "output_relative_path") == $"research/keyframes/{bundleSha}/{filename}");
                var path = Path.Combine(sources, filename);
                var pin = WorkerKeyNamespace.ReadSharedPinned(path);
                pins.Add(new(id, path, sha, bytes, pin));
                Require(pin.Length == bytes);
                var header = new byte[24];
                await pin.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                Require(header.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                    && header.AsSpan(12, 4).SequenceEqual("IHDR"u8)
                    && BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4)) == 864
                    && BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4)) == 1536);
                pin.Position = 0;
                Require(Convert.ToHexStringLower(await SHA256.HashDataAsync(pin, ct).ConfigureAwait(false)) == sha);
            }
            var policy = new ReferencePreviewFilePolicy(ProductionLocalEnvironment.ResolveUnderRoot,
                ProductionLocalEnvironment.AssertNoLinkEscape, ProductionLocalEnvironment.IsOrdinaryFile,
                ProductionLocalEnvironment.Sha256FileAsync);
            var stager = new ReferencePreviewSnapshotStager(inputRoot, policy, ReferenceBatchPreviewViewModel.ValidateImageAsync);
            var staged = new List<StagedShot>(3);
            foreach (var item in pins)
            {
                var snapshot = await stager.StageAsync(item.Path, item.ShotId, ct).ConfigureAwait(false);
                Require(snapshot.Sha256 == item.Sha256 && snapshot.Bytes == item.Bytes
                    && snapshot.InputRelativePath == $"PicotooPet/references/{item.Sha256}/{item.ShotId}.png");
                _ = await stager.ReadVerifiedAsync(snapshot, ct).ConfigureAwait(false);
                staged.Add(new(item.ShotId, snapshot.InputRelativePath, snapshot.Sha256, snapshot.Bytes));
            }
            return new("delegated_wan_staged.v1", job, creative, creativeDigest, bundleSha, staged.ToArray());
        }
        finally { foreach (var item in pins) item.Pin.Dispose(); }
    }

    private static JsonDocument ReadEntry(ZipArchive zip, string name)
    {
        var entries = zip.Entries.Where(item => item.FullName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        Require(entries.Length == 1 && entries[0].FullName == name);
        using var stream = entries[0].Open();
        return ReadJson(stream, entries[0].Length);
    }

    private static JsonDocument ReadFile(string path)
    {
        using var stream = WorkerKeyNamespace.ReadSharedPinned(path);
        return ReadJson(stream, stream.Length);
    }

    private static JsonDocument ReadJson(Stream stream, long length)
    {
        Require(length is > 0 and <= MaxJsonBytes);
        var bytes = new byte[checked((int)length)];
        stream.ReadExactly(bytes);
        Require(stream.ReadByte() == -1);
        var doc = JsonDocument.Parse(bytes);
        try { FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement); return doc; }
        catch { doc.Dispose(); throw; }
    }

    private static JsonElement[] Three(JsonElement node, string field)
    {
        var value = node.GetProperty(field);
        Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 3);
        return value.EnumerateArray().ToArray();
    }

    private static string Text(JsonElement node, string field) =>
        node.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    private static bool Flag(JsonElement node, string field, bool expected) =>
        node.TryGetProperty(field, out var value) && value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);
    private static long Number(JsonElement node, string field) =>
        node.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number : -1;
    private static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    private static bool Uuid(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;
    private static void Require(bool allowed) { if (!allowed) throw new InvalidDataException("DELEGATED_WAN_STAGE_IDENTITY_UNVERIFIED"); }
    private static int Error(string code) { Console.Error.WriteLine(code); return 2; }
}
