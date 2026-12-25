using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PicotooPet.Desktop.Services.QualityObservation;

namespace PicotooPet.Desktop.Services;

// UNVERIFIED DRAFT: local metadata only. This type cannot become a Core production/delivery receipt.
public sealed record LocalEditorialShot(string ShotId, int StartFrame, int EndFrame, string SourceSha256, long SourceBytes);

public sealed record LocalEditorialEvidence(
    string MediaSha256, long MediaBytes, int FrameCount, int FpsNumerator, int FpsDenominator,
    string DeliveryGeometry, string? NativeGeometry, IReadOnlyList<LocalEditorialShot> Shots,
    string ReceiptSha256, string? RelatedReceiptSha256, string? CompatibilityStatus, string Detail)
{
    public string Authority { get; } = "NONE";
    public bool CanQueue { get; }
    public bool CanPublish { get; }
    public string ReviewStatus { get; } = "本地私审快照 · 尚需人工复审 · 不属于正式交付";
    public DateTimeOffset ObservedAtUtc { get; init; }
    public string SnapshotTime => $"快照核验时刻：{ObservedAtUtc:yyyy-MM-dd HH:mm:ss zzz}";
    internal LocalEditorialSelection? Selection { get; init; }
    public string MediaSummary => $"回执声明：{FrameCount} 帧 / {FpsNumerator}/{FpsDenominator} fps · {DeliveryGeometry}" +
        (NativeGeometry is null ? "" : $"（原生 {NativeGeometry}）");
}

/// <summary>
/// Existing local editorial receipts only, no Core session, process runner, media decoder or external transfer.
/// Current byte identity is measured; timeline, timing, audio and compatibility values remain receipt statements.
/// </summary>
public static partial class LocalEditorialReviewReader
{
    private const long MaxMediaBytes = 1L << 30;
    private const long MaxTotalBytes = 2L << 30;
    private const int MaxReceiptBytes = 1024 * 1024;
    private const int MaxFrames = 12000;
    private const int MaxShots = 100;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShotIdPattern();

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+\+B[0-9]+/private-local-candidate-R[0-9]+-status$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyFeedbackVersion();

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

    private static string Text(JsonElement obj, string name) =>
        obj.GetProperty(name).GetString() ?? throw new InvalidDataException("LOCAL_EDITORIAL_FIELD_INVALID");

    private static string Sha(JsonElement obj, string name)
    {
        var text = Text(obj, name);
        Require(VisualReviewObservation.IsSha(text), "LOCAL_EDITORIAL_DIGEST_INVALID");
        return text;
    }

    private static string Geometry(JsonElement obj, string name)
    {
        var s = Text(obj, name).Split('x');
        Require(s.Length == 2, "LOCAL_EDITORIAL_GEOMETRY_INVALID");
        return Geometry(int.Parse(s[0], NumberStyles.None, CultureInfo.InvariantCulture),
            int.Parse(s[1], NumberStyles.None, CultureInfo.InvariantCulture));
    }

    private static string Geometry(int width, int height)
    {
        Require(width is > 0 and <= 4096 && height is > 0 and <= 4096,
            "LOCAL_EDITORIAL_GEOMETRY_INVALID");
        return $"{width}x{height}";
    }

    private static (int Num, int Den) Rate(int n, int d)
    {
        Require(n > 0 && d > 0 && (long)n <= 120L * d, "LOCAL_EDITORIAL_RATE_INVALID");
        return (n, d);
    }

    private static (int Num, int Den) Rate(string text)
    {
        var s = text.Split('/');
        Require(s.Length == 2, "LOCAL_EDITORIAL_RATE_INVALID");
        return Rate(int.Parse(s[0], NumberStyles.None, CultureInfo.InvariantCulture),
            int.Parse(s[1], NumberStyles.None, CultureInfo.InvariantCulture));
    }

    private static int FrameCount(JsonElement obj, string name)
    {
        var n = obj.GetProperty(name).GetInt32();
        Require(n is > 0 and <= MaxFrames, "LOCAL_EDITORIAL_FRAME_COUNT_INVALID");
        return n;
    }

    // Receipt envelope is a legacy local evidence family, not an extensible authority envelope.
    private enum ReceiptKind { Assembly, Preview, NativeRepair, RepairPreview, Compatibility, Feedback }

    private static readonly HashSet<string> FormalFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "authority", "goal_id", "production_job_id", "production_plan_digest", "production_plan_id",
        "production_package_id", "production_package_digest", "owner_approved", "owner_authorized",
        "master_approved", "gpu_post_authorized", "gpu_authorized", "worker_admitted",
        "can_queue", "can_publish", "publication_approved", "publication_authorized",
        "candidate_release_authorized", "publish_approved", "release_authorized", "formal_release",
        "public_operations", "formal_core_changed", "gpu_jobs", "human_accept", "human_accepted",
        "owner_master_authorized", "production_ready", "publish_ready", "publication_state",
        "released", "published", "approval_id", "approval_request_digest", "worker_lease_id",
        "lease_executor_id", "candidate_release_approved",
    };
    private static void RejectFormalFields(JsonElement obj, ReceiptKind kind, bool top)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (FormalFields.Contains(prop.Name))
                {
                    // Only exact documented non-authoritative legacy envelope flags may exist.
                    bool allowed = top && (kind == ReceiptKind.Compatibility && prop.Name == "publish_approved"
                            && prop.Value.ValueKind == JsonValueKind.False ||
                        kind == ReceiptKind.Feedback && (
                            (prop.Name is "candidate_release_authorized" or "formal_core_changed")
                                && prop.Value.ValueKind == JsonValueKind.False ||
                            (prop.Name is "public_operations" or "gpu_jobs")
                                && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var n) && n == 0));
                    Require(allowed, "LOCAL_EDITORIAL_FORMAL_AUTHORITY_FORBIDDEN");
                }
                RejectFormalFields(prop.Value, kind, false);
            }
        }
        else if (obj.ValueKind == JsonValueKind.Array)
            foreach (var item in obj.EnumerateArray()) RejectFormalFields(item, kind, false);
    }

    private static void ValidateEnvelope(JsonElement obj, ReceiptKind kind)
    {
        Require(obj.ValueKind == JsonValueKind.Object, "LOCAL_EDITORIAL_ENVELOPE_INVALID");
        // A version/field not understood by this adapter must be another diagnostic schema, not silently trusted.
        string[] allowed = kind switch
        {
            ReceiptKind.Assembly => ["mode", "file", "sha256", "bytes", "frames", "seconds", "picture_native",
                "fps", "original_audio_sha256", "actual_frames_match_selected_sources", "decoded_frame_sequence_sha256",
                "actual_audio_pcm_matches_original_segments", "decoded_pcm_sha256", "audio_samples_ranges",
                "shot_ledgers", "status"],
            ReceiptKind.Preview => ["file", "sha256", "bytes", "actual_frames", "true_native_source", "preview_size",
                "fps", "English_caption_cues", "source_native_master_sha256", "no_generated_audio", "source_audio", "release"],

            ReceiptKind.NativeRepair => ["native_file", "native_sha256", "frames", "seconds", "fps",
                "native_raster", "old_master_sha256", "all_decoded_picture_matches_selected_sources",
                "original_mix_pcm_all_identical", "decoded_picture_sha256", "pcm_sha256", "ledger",
                "changed_footage", "status"],
            ReceiptKind.RepairPreview => ["file", "sha256", "bytes", "duration", "frames", "fps",
                "native_raster", "delivery_raster", "subtitle_ass_sha256", "caption_cues", "native_sha256",
                "source_audio", "status"],
            ReceiptKind.Compatibility => ["diagnostic_version", "source", "sha256", "size", "status", "stream",
                "time_base", "frame_count", "format_transitions", "pts_interval_counts", "frame_duration_counts",
                "packet_duration_counts", "packet_dts_delta_counts", "reasons", "sample_methods", "publish_approved",
                "select_targets", "default_select", "time_seek"],
            ReceiptKind.Feedback when obj.TryGetProperty("schema_version", out _) => ["schema_version", "real_output_sha256",
                "real_output_bytes", "candidate_release_authorized", "user_face_acceptance", "review_issue_code", "retake_state"],
            ReceiptKind.Feedback => ["version", "base", "base_entry_sha256", "entry", "new_button",
                "candidate_release_authorized", "formal_core_changed", "gpu_jobs", "public_operations",
                "tests_passed", "html_evidence_images_decoded", "real_output_sha256", "real_output_bytes",
                "files_sha256", "user_face_acceptance", "user_review_status", "prior_independent_review_preserved",
                "additional_status_test_passed"],
            _ => throw new InvalidDataException("LOCAL_EDITORIAL_ENVELOPE_INVALID"),
        };
        Require(obj.EnumerateObject().All(p => allowed.Contains(p.Name, StringComparer.Ordinal)),
            "LOCAL_EDITORIAL_RECEIPT_SHAPE_UNSUPPORTED");
        if (kind is ReceiptKind.NativeRepair or ReceiptKind.RepairPreview)
            Require(obj.EnumerateObject().Count() == allowed.Length, "LOCAL_EDITORIAL_RECEIPT_SHAPE_UNSUPPORTED");
        RejectFormalFields(obj, kind, true);
        if (kind == ReceiptKind.Assembly && obj.TryGetProperty("status", out var status))
            Require(status.GetString() == "Private rough cut awaiting final QA; no publication or auto approval",
                "LOCAL_EDITORIAL_STATUS_UNSUPPORTED");
        if (kind == ReceiptKind.Feedback)
        {
            if (obj.TryGetProperty("schema_version", out var v))
                Require(v.GetString() == "picotoo.editorial.local-feedback.v1", "LOCAL_EDITORIAL_FEEDBACK_VERSION_UNSUPPORTED");
            else
                Require(Text(obj, "version").Length <= 100 && LegacyFeedbackVersion().IsMatch(Text(obj, "version")),
                    "LOCAL_EDITORIAL_FEEDBACK_VERSION_UNSUPPORTED");
        }
    }

    private static string SafePath(string path)
    {
        Require(MasterVideoPathPolicy.IsSafeLocalFullyQualified(path), "LOCAL_EDITORIAL_PATH_INVALID");
        // Existing review runtime enforces canonical path on a fixed NTFS drive.
        return DeployedVisualObservationRuntime.LocalPath(path);
    }

    private static string SafeDirectory(string path)
    {
        var p = SafePath(path);
        Require(Directory.Exists(p) && !string.Equals(p, Path.GetPathRoot(p), StringComparison.OrdinalIgnoreCase),
            "LOCAL_EDITORIAL_EXPLICIT_PROJECT_REQUIRED");
        ProductionLocalEnvironment.AssertNoLinkEscape(Path.GetPathRoot(p)!, p);
        return p;
    }

    // A lexical check is only a pre-filter. The actual handle ancestry check below is authoritative
    // for the selected local directory, including case-sensitive NTFS fail-closed behavior.
    private static void InsidePrefilter(string root, string file) =>
        Require(file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "LOCAL_EDITORIAL_PATH_OUTSIDE_SELECTION");

    private sealed class ReadScope : IDisposable
    {
        private readonly Dictionary<string, LocalEditorialDirectoryChain> _directories = new(StringComparer.Ordinal);
        private readonly List<LocalEditorialPinnedFile> _files = [];
        private readonly string? _rootPath;
        private readonly LocalEditorialDirectoryChain? _root;
        private long _total;

        internal ReadScope(LocalEditorialProjectSelection? project = null)
        {
            if (project is not null)
            {
                _rootPath = project.SelectedDirectory;
                _root = project.Chain;
                _root.Recheck();
            }
        }

        private LocalEditorialDirectoryChain DirectoryChain(string path)
        {
            if (_directories.TryGetValue(path, out var old))
            {
                old.Recheck();
                return old;
            }
            var current = new LocalEditorialDirectoryChain(path);
            try { _directories.Add(path, current); return current; }
            catch { current.Dispose(); throw; }
        }

        private LocalEditorialPinnedFile Pin(string raw, IReadOnlyList<string> allowed, long limit)
        {
            var file = SafePath(raw);
            if (_rootPath is not null) InsidePrefilter(_rootPath, file);
            Require(allowed.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase),
                "LOCAL_EDITORIAL_FILE_INVALID");
            var parent = DirectoryChain(Path.GetDirectoryName(file)!);
            if (_root is not null)
                Require(parent.HasAncestor(_root.Last), "LOCAL_EDITORIAL_ROOT_IDENTITY_MISMATCH");
            // Parent chain is already pinned/case-checked before opening a receipt-controlled file.
            var pin = new LocalEditorialPinnedFile(file, parent);
            try
            {
                if (_root is not null)
                    Require(pin.Identity.FinalPath.StartsWith(_root.Last.FinalPath + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal), "LOCAL_EDITORIAL_PATH_OUTSIDE_ACTUAL_ROOT");
                long bytes = pin.Stream.Length;
                Require(bytes == pin.Identity.Length && bytes > 0 && bytes <= limit &&
                    checked(_total + bytes) <= MaxTotalBytes, "LOCAL_EDITORIAL_READ_LIMIT");
                _total += bytes;
                _files.Add(pin);
                return pin;
            }
            catch { pin.Dispose(); throw; }
        }

        internal async Task<(JsonDocument Doc, string Sha)> JsonAsync(string path, ReceiptKind kind,
            CancellationToken ct)
        {
            var (doc, digest) = await ReadPinnedJsonAsync(path, ct).ConfigureAwait(false);
            try
            {
                ValidateEnvelope(doc.RootElement, kind);
                return (doc, digest);
            }
            catch { doc.Dispose(); throw; }
        }

        // Only the new strict authoring-plan parser consumes this reader. The legacy receipt envelope
        // validation above stays mandatory for every existing receipt kind.
        internal Task<(JsonDocument Doc, string Sha)> ProjectPlanJsonAsync(string path, CancellationToken ct) =>
            ReadPinnedJsonAsync(path, ct);

        private async Task<(JsonDocument Doc, string Sha)> ReadPinnedJsonAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var file = Pin(path, [".json"], MaxReceiptBytes);
            var raw = new byte[checked((int)file.Stream.Length)];
            await file.Stream.ReadExactlyAsync(raw, ct).ConfigureAwait(false);
            file.Recheck();
            var offset = raw.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            var doc = JsonDocument.Parse(raw.AsMemory(offset), new JsonDocumentOptions { MaxDepth = 32 });
            try
            {
                FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);
                return (doc, Convert.ToHexStringLower(SHA256.HashData(raw)));
            }
            catch { doc.Dispose(); throw; }
        }

        internal async Task<LocalEditorialSelection> VerifyAsync(string path, IReadOnlyList<string> extensions,
            string expectedSha, long? expectedBytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var file = Pin(path, extensions, MaxMediaBytes);
            Require(expectedBytes is null || expectedBytes == file.Stream.Length, "LOCAL_EDITORIAL_MEDIA_MISMATCH");
            var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file.Stream, ct).ConfigureAwait(false));
            file.Recheck();
            Require(sha == expectedSha, "LOCAL_EDITORIAL_MEDIA_MISMATCH");
            return new LocalEditorialSelection(path, _rootPath, _root?.Last, file.Identity, sha);
        }

        internal async Task<byte[]> CapturePlaybackBytesAsync(LocalEditorialSelection original, long expectedBytes,
            string expectedSha, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var file = Pin(original.SelectedPath, [".mp4"], LocalEditorialPlaybackAdmission.MaxBytes);
            Require(file.Identity == original.FileIdentity && file.Stream.Length == expectedBytes,
                "LOCAL_EDITORIAL_PLAYBACK_SNAPSHOT_CHANGED");
            // Copy exactly once, directly from the existing no-follow pinned handle. The path is never
            // passed to a decoder. A replacement, write, truncation or cancellation cannot yield a result.
            var raw = new byte[checked((int)file.Stream.Length)];
            await file.Stream.ReadExactlyAsync(raw, ct).ConfigureAwait(false);
            file.Recheck();
            ct.ThrowIfCancellationRequested();
            Require(file.Stream.Position == expectedBytes && Convert.ToHexStringLower(SHA256.HashData(raw)) == expectedSha,
                "LOCAL_EDITORIAL_PLAYBACK_SNAPSHOT_CHANGED");
            Recheck(ct);
            return raw;
        }

        internal void Recheck(CancellationToken ct)
        {
            _root?.Recheck();
            foreach (var lease in _directories.Values) { ct.ThrowIfCancellationRequested(); lease.Recheck(); }
            foreach (var lease in _files) { ct.ThrowIfCancellationRequested(); lease.Recheck(); }
        }

        public void Dispose()
        {
            for (var i = _files.Count - 1; i >= 0; i--) _files[i].Dispose();
            foreach (var chain in _directories.Values.Reverse()) chain.Dispose();
        }
    }

    /// <summary>
    /// Exact existing assembly/preview receipt family from one explicitly selected project.
    /// No searches; previous audio/caption readbacks are not fresh playback or listening verification.
    /// </summary>
    // UI obtains this witness immediately after the project-folder selection, before the receipt picker.
    // Hold it until cancellation/readback completes; never use a directory name alone as authority.
    internal static LocalEditorialProjectSelection PinSelectedProject(string projectRoot) =>
        new(SafeDirectory(projectRoot));

    /// <summary>
    /// Only an existing explicitly selected project cut can become a bounded immutable local stream.
    /// A standalone diagnostic or caller-constructed record has no such selected project witness.
    /// Byte identity is freshly measured, container facts are structural, no decoding/review claimed.
    /// </summary>
    internal static async Task<LocalEditorialPlaybackSnapshot> ReadPlaybackSnapshotAsync(LocalEditorialEvidence evidence,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ct.ThrowIfCancellationRequested();
        var original = evidence.Selection ?? throw new InvalidDataException("LOCAL_EDITORIAL_PLAYBACK_PROJECT_REQUIRED");
        var rootPath = original.RootPath ?? throw new InvalidDataException("LOCAL_EDITORIAL_PLAYBACK_PROJECT_REQUIRED");
        var rootIdentity = original.RootIdentity ?? throw new InvalidDataException("LOCAL_EDITORIAL_PLAYBACK_PROJECT_REQUIRED");
        Require(evidence.CompatibilityStatus is null && evidence.Shots is { Count: > 0 } &&
            evidence.RelatedReceiptSha256 is not null && VisualReviewObservation.IsSha(evidence.ReceiptSha256) &&
            VisualReviewObservation.IsSha(evidence.RelatedReceiptSha256),
            "LOCAL_EDITORIAL_PLAYBACK_PROJECT_REQUIRED");
        Require(evidence.MediaBytes is > 0 and <= LocalEditorialPlaybackAdmission.MaxBytes &&
            original.FileIdentity.Length is > 0 and <= LocalEditorialPlaybackAdmission.MaxBytes,
            "LOCAL_EDITORIAL_PLAYBACK_SIZE_LIMIT");
        Require(evidence.MediaBytes == original.FileIdentity.Length && evidence.MediaSha256 == original.VerifiedSha256 &&
            VisualReviewObservation.IsSha(evidence.MediaSha256),
            "LOCAL_EDITORIAL_PLAYBACK_SNAPSHOT_CHANGED");
        using var project = PinSelectedProject(rootPath);
        Require(rootIdentity.SameDirectory(project.Chain.Last), "LOCAL_EDITORIAL_PLAYBACK_SNAPSHOT_CHANGED");
        using var scope = new ReadScope(project);
        var bytes = await scope.CapturePlaybackBytesAsync(original, evidence.MediaBytes,
            evidence.MediaSha256, ct).ConfigureAwait(false);
        var facts = LocalEditorialPlaybackAdmission.Inspect(bytes);
        var fps = Rate(evidence.FpsNumerator, evidence.FpsDenominator);
        // Integer-rational structural timing; never equate a declared rate/dimensions with decoded frames.
        Require(facts.VideoFrames == evidence.FrameCount && Geometry(facts.Width, facts.Height) == evidence.DeliveryGeometry &&
            (decimal)facts.VideoFrames * facts.VideoTimescale * fps.Den == (decimal)facts.VideoDuration * fps.Num,
            "LOCAL_EDITORIAL_PLAYBACK_RECEIPT_MISMATCH");
        scope.Recheck(ct);
        ct.ThrowIfCancellationRequested();
        return new LocalEditorialPlaybackSnapshot(bytes, facts);
    }

    public static async Task<LocalEditorialEvidence> ReadCutAsync(string projectRoot, string assemblyReceipt,
        CancellationToken ct)
    {
        using var project = PinSelectedProject(projectRoot);
        return await ReadPinnedCutAsync(project, assemblyReceipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalEditorialEvidence> ReadPinnedCutAsync(LocalEditorialProjectSelection project,
        string assemblyReceipt, CancellationToken ct)
    {
        using var scope = new ReadScope(project);
        return await ReadCutWithinScopeAsync(project, assemblyReceipt, scope, ct).ConfigureAwait(false);
    }

    private static async Task<LocalEditorialEvidence> ReadCutWithinScopeAsync(LocalEditorialProjectSelection project,
        string assemblyReceipt, ReadScope scope, CancellationToken ct)
    {
        var root = project.SelectedDirectory;
        var path = SafePath(assemblyReceipt);
        InsidePrefilter(root, path);
        var repair = Path.GetFileName(path) == "native-receipt.json";
        Require(repair || Path.GetFileName(path) == "assembly-receipt.json", "LOCAL_EDITORIAL_ASSEMBLY_RECEIPT_REQUIRED");
        var peer = Path.Combine(Path.GetDirectoryName(path)!, "preview-receipt.json");

        var (sourceDoc, receiptSha) = await scope.JsonAsync(path, repair ? ReceiptKind.NativeRepair : ReceiptKind.Assembly, ct).ConfigureAwait(false);
        using var assembly = sourceDoc;
        var (previewDoc, relatedSha) = await scope.JsonAsync(peer, repair ? ReceiptKind.RepairPreview : ReceiptKind.Preview, ct).ConfigureAwait(false);
        using var preview = previewDoc;

        var a = assembly.RootElement;
        var p = preview.RootElement;
        if (repair)
            return await ReadRepairCutAsync(scope, a, p, receiptSha, relatedSha, ct).ConfigureAwait(false);
        var count = FrameCount(a, "frames");
        var native = Geometry(a, "picture_native");
        var delivery = Geometry(p, "preview_size");
        var fps = Rate(a.GetProperty("fps").GetInt32(), 1);
        var nativeSha = Sha(a, "sha256");
        var mediaSha = Sha(p, "sha256");
        Require(Text(a, "mode") == "full" &&
            a.GetProperty("actual_frames_match_selected_sources").GetBoolean() &&
            a.GetProperty("actual_audio_pcm_matches_original_segments").GetBoolean() &&
            FrameCount(p, "actual_frames") == count && p.GetProperty("fps").GetInt32() == fps.Num &&
            Geometry(p, "true_native_source") == native &&
            Sha(p, "source_native_master_sha256") == nativeSha &&
            Text(p, "release") == "private review only, not published",
            "LOCAL_EDITORIAL_RECEIPT_BINDING_MISMATCH");
        // Declared historical facts; no audio playback, no subtitle/PCM reconstruction on this route.
        _ = Sha(a, "decoded_frame_sequence_sha256");
        _ = Sha(a, "original_audio_sha256");
        _ = Sha(a, "decoded_pcm_sha256");
        var captions = p.GetProperty("English_caption_cues").GetInt32();
        Require(captions is >= 0 and <= 512, "LOCAL_EDITORIAL_CAPTION_COUNT_INVALID");
        _ = await scope.VerifyAsync(Text(a, "file"), [".mkv", ".mp4"], nativeSha,
            a.GetProperty("bytes").GetInt64(), ct).ConfigureAwait(false);
        var selected = await scope.VerifyAsync(Text(p, "file"), [".mp4"], mediaSha,
            p.GetProperty("bytes").GetInt64(), ct).ConfigureAwait(false);

        var cuts = await ReadSelectedShotsAsync(scope, a.GetProperty("shot_ledgers"), count, false, ct).ConfigureAwait(false);
        scope.Recheck(ct);
        return new LocalEditorialEvidence(mediaSha, selected.FileIdentity.Length, count, fps.Num, fps.Den, delivery, native,
            cuts.AsReadOnly(), receiptSha, relatedSha, null,
            $"候选、原生母带和 {cuts.Count} 个选段实际字节 SHA 均匹配所选本地回执；范围为回执声明，未重新解码，不证明视频可播放或来源权利。历史音轨/字幕回执：{captions} 条字幕（未复听、未复核字幕画面）。")
            { Selection = selected, ObservedAtUtc = DateTimeOffset.UtcNow };
    }

    // Repair receipts are an exact second historical profile, not field aliases for the old pair.
    // No schema-version inference, paths, digests or approval semantics are taken from opaque history.
    private static string RepairText(JsonElement obj, string name, int limit = 512)
    {
        var value = obj.GetProperty(name);
        Require(value.ValueKind == JsonValueKind.String, "LOCAL_EDITORIAL_REPAIR_FIELD_INVALID");
        var text = Text(obj, name);
        Require(text.Length > 0 && text.Length <= limit, "LOCAL_EDITORIAL_REPAIR_FIELD_INVALID");
        return text;
    }

    private static string RepairSha(JsonElement obj, string name)
    {
        var text = RepairText(obj, name, 64);
        Require(VisualReviewObservation.IsSha(text), "LOCAL_EDITORIAL_DIGEST_INVALID");
        return text;
    }

    private static int RepairInt(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n))
            throw new InvalidDataException("LOCAL_EDITORIAL_REPAIR_FIELD_INVALID");
        return n;
    }

    private static string RepairRaster(JsonElement obj, string name)
    {
        var raster = obj.GetProperty(name);
        Require(raster.ValueKind == JsonValueKind.Array && raster.GetArrayLength() == 2,
            "LOCAL_EDITORIAL_GEOMETRY_INVALID");
        return Geometry(RepairInt(raster[0]), RepairInt(raster[1]));
    }

    private static void RepairDuration(JsonElement obj, string name, int frames, int fps)
    {
        var value = obj.GetProperty(name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var duration) ||
            !double.IsFinite(duration) || duration <= 0 || Math.Abs(duration - (double)frames / fps) > 0.001)
            throw new InvalidDataException("LOCAL_EDITORIAL_REPAIR_DURATION_MISMATCH");
    }

    private static readonly string[] RepairShotFields = ["id", "path", "sha256", "timeline", "frames", "source"];

    private static void RequireRepairShot(JsonElement shot)
    {
        Require(shot.ValueKind == JsonValueKind.Object &&
            shot.EnumerateObject().Count() == RepairShotFields.Length &&
            shot.EnumerateObject().All(p => RepairShotFields.Contains(p.Name, StringComparer.Ordinal)),
            "LOCAL_EDITORIAL_REPAIR_ROW_UNSUPPORTED");
        _ = RepairText(shot, "id", 80);
        _ = RepairText(shot, "path", 32767);
        _ = RepairSha(shot, "sha256");
        _ = RepairInt(shot.GetProperty("frames"));
        var range = shot.GetProperty("timeline");
        Require(range.ValueKind == JsonValueKind.Array && range.GetArrayLength() == 2,
            "LOCAL_EDITORIAL_TIMELINE_INVALID");
        _ = RepairInt(range[0]);
        _ = RepairInt(range[1]);
        // Historical producer details are intentionally opaque, including unavailable or out-of-root paths.
        // The earlier envelope pass rejects duplicate keys and nested reserved authority anywhere.
        // Never open a file named in this nested object or use it to override the selected row.
        Require(shot.GetProperty("source").ValueKind == JsonValueKind.Object,
            "LOCAL_EDITORIAL_REPAIR_ROW_UNSUPPORTED");
    }

    private static async Task<LocalEditorialEvidence> ReadRepairCutAsync(ReadScope scope,
        JsonElement a, JsonElement p, string receiptSha, string relatedSha, CancellationToken ct)
    {
        var count = RepairInt(a.GetProperty("frames"));
        Require(count is > 0 and <= MaxFrames, "LOCAL_EDITORIAL_FRAME_COUNT_INVALID");
        var fps = Rate(RepairInt(a.GetProperty("fps")), 1);
        var native = RepairRaster(a, "native_raster");
        var delivery = RepairRaster(p, "delivery_raster");
        var nativeSha = RepairSha(a, "native_sha256");
        var mediaSha = RepairSha(p, "sha256");
        Require(RepairText(a, "status") == "private actual R2; final independent QA required" &&
            RepairText(p, "status") == "private, final independent QA pending" &&
            a.GetProperty("all_decoded_picture_matches_selected_sources").ValueKind == JsonValueKind.True &&
            a.GetProperty("original_mix_pcm_all_identical").ValueKind == JsonValueKind.True &&
            count == RepairInt(p.GetProperty("frames")) && fps.Num == RepairInt(p.GetProperty("fps")) &&
            RepairRaster(p, "native_raster") == native && RepairSha(p, "native_sha256") == nativeSha,
            "LOCAL_EDITORIAL_REPAIR_RECEIPT_BINDING_MISMATCH");
        RepairDuration(a, "seconds", count, fps.Num);
        RepairDuration(p, "duration", count, fps.Num);
        // These are declarations from historical receipts only; no decoding, audio playback,
        // original master/PCM/subtitle reconstruction or inspection of embedded source paths.
        _ = RepairSha(a, "old_master_sha256");
        _ = RepairSha(a, "decoded_picture_sha256");
        _ = RepairSha(a, "pcm_sha256");
        _ = RepairSha(p, "subtitle_ass_sha256");
        _ = RepairText(a, "changed_footage", 4096);
        _ = RepairText(p, "source_audio");
        var captions = RepairInt(p.GetProperty("caption_cues"));
        Require(captions is >= 0 and <= 512, "LOCAL_EDITORIAL_CAPTION_COUNT_INVALID");
        var size = p.GetProperty("bytes");
        if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var expectedBytes))
            throw new InvalidDataException("LOCAL_EDITORIAL_REPAIR_FIELD_INVALID");
        // This producer declares no native byte length. Measure it using the same pinned regular-file
        // witness, exact SHA and size limits as the other selected files; do not invent a declared size.
        var nativeFile = await scope.VerifyAsync(RepairText(a, "native_file", 32767), [".mkv", ".mp4"],
            nativeSha, expectedBytes: null, ct: ct).ConfigureAwait(false);
        var selected = await scope.VerifyAsync(RepairText(p, "file", 32767), [".mp4"], mediaSha,
            expectedBytes, ct).ConfigureAwait(false);
        var cuts = await ReadSelectedShotsAsync(scope, a.GetProperty("ledger"), count, true, ct).ConfigureAwait(false);
        scope.Recheck(ct);
        return new LocalEditorialEvidence(mediaSha, selected.FileIdentity.Length, count, fps.Num, fps.Den, delivery, native,
            cuts.AsReadOnly(), receiptSha, relatedSha, null,
            $"候选、原生母带与 {cuts.Count} 个顶层选段实际字节 SHA 均匹配所选修订回执；" +
            $"原生母带实测 {nativeFile.FileIdentity.Length} 字节（回执未声明字节数）。" +
            $"范围与 {captions} 条字幕为历史回执声明，未核验历史溯源，未重新解码、复听或复核字幕画面，不证明视频可播放或来源权利。")
            { Selection = selected, ObservedAtUtc = DateTimeOffset.UtcNow };
    }

    private static async Task<List<LocalEditorialShot>> ReadSelectedShotsAsync(ReadScope scope,
        JsonElement raw, int count, bool repair, CancellationToken ct)
    {
        Require(raw.ValueKind == JsonValueKind.Array && raw.GetArrayLength() is > 0 and <= MaxShots,
            "LOCAL_EDITORIAL_TIMELINE_INVALID");
        var cuts = new List<LocalEditorialShot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var last = 0;
        foreach (var shot in raw.EnumerateArray())
        {
            if (repair) RequireRepairShot(shot);
            var id = Text(shot, "id");
            var range = shot.GetProperty("timeline");
            Require(ShotIdPattern().IsMatch(id) && seen.Add(id) && range.GetArrayLength() == 2,
                "LOCAL_EDITORIAL_TIMELINE_INVALID");
            var start = range[0].GetInt32();
            var end = range[1].GetInt32();
            Require(start == last && start < end && end <= count &&
                shot.GetProperty("frames").GetInt32() == end - start,
                "LOCAL_EDITORIAL_TIMELINE_INVALID");
            var sha = Sha(shot, "sha256");
            var source = await scope.VerifyAsync(Text(shot, "path"), [".mp4"], sha,
                expectedBytes: null, ct: ct).ConfigureAwait(false);
            cuts.Add(new LocalEditorialShot(id, start, end, sha, source.FileIdentity.Length));
            last = end;
        }

        Require(last == count, "LOCAL_EDITORIAL_TIMELINE_LENGTH_INVALID");
        return cuts;
    }

    /// <summary>Existing v1-compatible diagnostic receipt for a separately, explicitly selected local file.</summary>
    public static async Task<LocalEditorialEvidence> ReadCompatibilityAsync(string video, string diagnostic,
        CancellationToken ct)
    {
        using var scope = new ReadScope();
        var (document, receiptSha) = await scope.JsonAsync(diagnostic, ReceiptKind.Compatibility, ct).ConfigureAwait(false);
        using var doc = document;
        var r = doc.RootElement;
        var status = Text(r, "status");
        Require(r.GetProperty("diagnostic_version").GetInt32() == 1 &&
            !r.GetProperty("publish_approved").GetBoolean() && (status is "suspect" or "sample_consistent"),
            "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
        // The old embedded "source" path is not opened. Only the explicit media selection may be read.
        var sha = Sha(r, "sha256");
        var selected = await scope.VerifyAsync(video, [".mp4", ".mov", ".mkv"], sha,
            r.GetProperty("size").GetInt64(), ct).ConfigureAwait(false);
        var frames = FrameCount(r, "frame_count");
        var stream = r.GetProperty("stream");
        var fps = Rate(Text(stream, "avg_frame_rate"));
        var geometry = Geometry(stream.GetProperty("width").GetInt32(), stream.GetProperty("height").GetInt32());
        var transitions = r.GetProperty("format_transitions");
        Require(transitions.ValueKind == JsonValueKind.Array && transitions.GetArrayLength() <= frames,
            "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
        var previous = 0;
        foreach (var z in transitions.EnumerateArray())
        {
            var at = z.GetProperty("frame").GetInt32();
            Require(at > previous && at < frames && z.GetProperty("changes").ValueKind == JsonValueKind.Object,
                "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
            previous = at;
        }
        var reasons = r.GetProperty("reasons");
        Require(reasons.ValueKind == JsonValueKind.Array && reasons.GetArrayLength() <= 100,
            "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
        // Producer v1 sample contract: five distributed indices plus the first two change
        // boundaries; seeks at first/middle/last plus first change+1. Derive coverage, never trust a Boolean alone.
        var seekExpected = new HashSet<int> { 0, frames / 2, frames - 1 };
        var selectExpected = new HashSet<int> { 0, frames / 3, frames / 2, (int)((frames - 1) * .85), frames - 1 };
        foreach (var z in transitions.EnumerateArray().Take(2))
        {
            var at = z.GetProperty("frame").GetInt32();
            foreach (var i in new[] { at - 1, at, at + 1 })
                if (i >= 0 && i < frames) selectExpected.Add(i);
        }
        if (transitions.GetArrayLength() > 0)
            seekExpected.Add(Math.Min(frames - 1, transitions[0].GetProperty("frame").GetInt32() + 1));

        bool? select = null;
        bool? seek = null;
        if (r.TryGetProperty("default_select", out var sampled))
        {
            var target = r.GetProperty("select_targets");
            Require(target.ValueKind == JsonValueKind.Array && target.GetArrayLength() is > 0 and <= 64,
                "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
            var indices = new HashSet<int>();
            foreach (var f in target.EnumerateArray())
                Require(f.GetInt32() >= 0 && f.GetInt32() < frames && indices.Add(f.GetInt32()),
                    "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
            var claimed = sampled.GetProperty("all_exact").GetBoolean();
            var expected = sampled.GetProperty("expected_count").GetInt32();
            var observed = sampled.GetProperty("count").GetInt32();
            Require(expected == indices.Count && observed is >= 0 and <= 64 &&
                (!claimed || observed == expected), "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
            // v1 includes one actual per returned sample; incomplete older summary is UNVERIFIED.
            if (target.EnumerateArray().Select(x => x.GetInt32()).SequenceEqual(selectExpected.Order()) &&
                sampled.TryGetProperty("actual", out var samples))
            {
                Require(samples.ValueKind == JsonValueKind.Array && samples.GetArrayLength() == observed,
                    "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
                var all = observed == expected;
                var ordered = target.EnumerateArray().Select(f => f.GetInt32()).ToArray();
                var index = 0;
                foreach (var row in samples.EnumerateArray())
                {
                    Require(row.GetProperty("observed_sample_index").GetInt32() == index,
                        "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
                    var wanted = row.GetProperty("expected_in_order");
                    Require(index < ordered.Length ? wanted.GetInt32() == ordered[index] : wanted.ValueKind == JsonValueKind.Null,
                        "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
                    all &= row.GetProperty("exact_at_expected_position").GetBoolean();
                    index++;
                }
                Require(all == claimed, "LOCAL_EDITORIAL_DIAGNOSTIC_INCONSISTENT");
                select = all;
            }
        }
        if (r.TryGetProperty("time_seek", out var sought))
        {
            Require(sought.ValueKind == JsonValueKind.Array && sought.GetArrayLength() <= 64,
                "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
            var indices = new HashSet<int>();
            bool all = true;
            bool foundFlags = true;
            foreach (var z in sought.EnumerateArray())
            {
                var at = z.GetProperty("target").GetInt32();
                Require(at >= 0 && at < frames && indices.Add(at), "LOCAL_EDITORIAL_DIAGNOSTIC_INVALID");
                var exact = z.GetProperty("exact").GetBoolean();
                if (!z.TryGetProperty("found", out var found)) foundFlags = false;
                else Require(!exact || found.GetBoolean(), "LOCAL_EDITORIAL_DIAGNOSTIC_INCONSISTENT");
                all &= exact;
            }
            if (sought.EnumerateArray().Select(x => x.GetProperty("target").GetInt32()).SequenceEqual(seekExpected.Order())
                && foundFlags) seek = all;
        }
        var coverage = select.HasValue && seek.HasValue;
        var consistent = transitions.GetArrayLength() == 0 && reasons.GetArrayLength() == 0 &&
            select == true && seek == true;
        if (coverage)
            Require((status == "sample_consistent") == consistent, "LOCAL_EDITORIAL_DIAGNOSTIC_INCONSISTENT");
        var shownStatus = coverage ? status : "unverified";
        scope.Recheck(ct);
        string Flag(bool? x) => x is null ? "覆盖未验证" : x.Value ? "所选回执自述抽样一致" : "所选回执自述不一致";
        var first = transitions.GetArrayLength() == 0 ? "回执未报告" : $"回执报告 F{transitions[0].GetProperty("frame").GetInt32()}";
        var detail = $"本地视频 SHA 与所选诊断回执声明一致；参数变化首点：{first}；select：{Flag(select)}；seek：{Flag(seek)}。"
            + (!coverage ? "诊断覆盖未验证，不建议依赖索引。" :
                consistent ? "回执自述抽样一致，未独立复现。" : "回执自述可疑，不建议直接索引。")
            + "未重新解码或验证诊断事实；没有 EDL 或正式质量结论。";
        return new LocalEditorialEvidence(sha, selected.FileIdentity.Length, frames, fps.Num, fps.Den, geometry, null, [],
            receiptSha, null, shownStatus, detail)
            { Selection = selected, ObservedAtUtc = DateTimeOffset.UtcNow };
    }

    /// <summary>Explicit historical local note only. Never treats a receipt as authenticated owner approval.</summary>
    public static async Task<string> ReadFaceFeedbackAsync(string note, LocalEditorialEvidence snapshot,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var original = snapshot.Selection ?? throw new InvalidDataException("LOCAL_EDITORIAL_SNAPSHOT_REQUIRED");
        // Do not attach a note to an old cached digest. Re-open the same explicitly selected file/root
        // and compare actual handle identity, bytes, hash and prior snapshot identity before publication of the note.
        using var project = original.RootPath is null ? null : PinSelectedProject(original.RootPath);
        using var mediaScope = new ReadScope(project);
        var current = await mediaScope.VerifyAsync(original.SelectedPath, [".mp4", ".mov", ".mkv"],
            snapshot.MediaSha256, snapshot.MediaBytes, ct).ConfigureAwait(false);
        var priorRoot = original.RootIdentity;
        var presentRoot = current.RootIdentity;
        Require(current.FileIdentity == original.FileIdentity &&
            (priorRoot is null ? presentRoot is null :
                presentRoot is not null && priorRoot.SameDirectory(presentRoot)),
            "LOCAL_EDITORIAL_SNAPSHOT_CHANGED");
        using var noteScope = new ReadScope();
        var (document, receiptSha) = await noteScope.JsonAsync(note, ReceiptKind.Feedback, ct).ConfigureAwait(false);
        using var doc = document;
        var r = doc.RootElement;
        Require(Sha(r, "real_output_sha256") == snapshot.MediaSha256 &&
            r.GetProperty("real_output_bytes").GetInt64() == snapshot.MediaBytes &&
            !r.GetProperty("candidate_release_authorized").GetBoolean(),
            "LOCAL_EDITORIAL_FEEDBACK_MISMATCH");
        // Absence/false of approval flags is NOT a reported facial defect. Only render a fixed,
        // receipt-explicit local issue; do not repeat raw untrusted free text or infer a retake stage.
        bool face = false;
        bool pendingR2 = false;
        if (r.TryGetProperty("schema_version", out _))
        {
            if (r.TryGetProperty("review_issue_code", out var code))
            {
                Require(code.GetString() is "FACE_DEFECT_REPORTED" or "NOT_RECORDED", "LOCAL_EDITORIAL_FEEDBACK_CODE_UNSUPPORTED");
                face = code.GetString() == "FACE_DEFECT_REPORTED";
            }
            if (r.TryGetProperty("retake_state", out var state))
            {
                Require(state.GetString() is "R2_PENDING" or "NOT_RECORDED", "LOCAL_EDITORIAL_FEEDBACK_STATE_UNSUPPORTED");
                pendingR2 = state.GetString() == "R2_PENDING";
            }
        }
        else if (r.TryGetProperty("user_review_status", out var text))
        {
            // Only an exact canonical legacy statement qualifies. Free prose (including negation) is unrecognized.
            var statement = text.GetString() ?? "";
            Require(statement.Length <= 512, "LOCAL_EDITORIAL_FEEDBACK_LIMIT");
            face = string.Equals(statement, "人物脸部验收未通过，待R2修复", StringComparison.Ordinal);
            pendingR2 = face;
        }
        Require(!pendingR2 || face, "LOCAL_EDITORIAL_FEEDBACK_INCONSISTENT");
        if (face)
            Require(r.TryGetProperty("user_face_acceptance", out var accepted) &&
                accepted.ValueKind == JsonValueKind.False, "LOCAL_EDITORIAL_FEEDBACK_INCONSISTENT");
        noteScope.Recheck(ct);
        mediaScope.Recheck(ct);
        var detail = face ? ("所选本地复审回执明确报告人物脸部未通过" + (pendingR2 ? "，待R2修复" : "") + "。")
            : "所选本地回执未记录可识别的具体验收结论。";
        return detail + "非正式审批；已重核快照所指原文件。注记回执 SHA：" + receiptSha;
    }
}
