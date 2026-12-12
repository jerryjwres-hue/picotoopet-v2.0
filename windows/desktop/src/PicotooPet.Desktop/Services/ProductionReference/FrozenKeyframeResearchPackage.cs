using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Local immutable input cache only. Core owns approval and execution facts.
internal sealed record FrozenKeyframeResearchPackage(string Root, string Sha256, JsonElement Request)
{
    internal const string C8BExperiment = "C8B_STYLE_AB_20261203T202800";
    internal const string C8BSha256 = "4e16064f4586387208cf59ca36bab29cf858da5dae369f5a0c3363529c01420e";
    internal string ZipPath => Path.Combine(Root, "original.zip");
    internal static readonly string[] TaskIds = ["A_27183", "B_27183", "A_59321", "B_59321"];

    internal static async Task<FrozenKeyframeResearchPackage> ImportAsync(string path, string cacheRoot,
        string expectedSha256, string experimentId, CancellationToken ct)
    {
        if (expectedSha256.Length != 64 || expectedSha256.Any(c => !char.IsAsciiHexDigitLower(c))
            || experimentId.Length is 0 or > 120 || experimentId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
            throw new InvalidDataException("KEYFRAME_PACKAGE_ID_INVALID");
        using var sourceParents = new WorkerKeyNamespace(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var source = WorkerKeyNamespace.ReadSharedPinned(path);
        if (source.Length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("KEYFRAME_ZIP_SIZE_INVALID");
        var bytes = new byte[checked((int)source.Length)];
        await source.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (Hash(bytes) != expectedSha256) throw new InvalidDataException("KEYFRAME_PACKAGE_HASH_MISMATCH");
        using var memory = new MemoryStream(bytes, false);
        using var zip = new ZipArchive(memory, ZipArchiveMode.Read);
        if (zip.Entries.Count is 0 or > 64 || zip.Entries.Sum(e => e.Length) > 64 * 1024 * 1024)
            throw new InvalidDataException("KEYFRAME_ZIP_SIZE_INVALID");
        var entries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (entry.Length > 32 * 1024 * 1024 || name.Contains(':', StringComparison.Ordinal)
                || name.Contains('\\', StringComparison.Ordinal) || name.Split('/').Any(p => p is "" or "." or "..")
                || entries.ContainsKey(name)) throw new InvalidDataException("KEYFRAME_ZIP_PATH_INVALID");
            using var stream = entry.Open();
            var contents = new byte[checked((int)entry.Length)];
            await stream.ReadExactlyAsync(contents, ct).ConfigureAwait(false);
            entries.Add(name, contents);
        }
        byte[] Entry(string name) => entries.TryGetValue(name, out var value) ? value : throw new InvalidDataException("KEYFRAME_ZIP_ENTRY_MISSING");
        using var models = JsonDocument.Parse(Entry("MODEL_IDENTITIES.json"));
        var modelHashes = models.RootElement.EnumerateArray().ToDictionary(m => Basename(m.GetProperty("path").GetString()!),
            m => m.GetProperty("sha256").GetString()!, StringComparer.Ordinal);
        var tasks = new List<object>();
        var promptHashes = new List<object>();
        foreach (var id in TaskIds)
        {
            using var original = JsonDocument.Parse(Entry("tasks/" + id + ".json"));
            var task = original.RootElement;
            var assetName = Basename(task.GetProperty("asset_path").GetString()!);
            var positive = "prompts/" + Basename(task.GetProperty("positive_prompt_file").GetString()!);
            var negative = "prompts/" + Basename(task.GetProperty("controls").GetProperty("negative_prompt_file").GetString()!);
            if (task.GetProperty("task_id").GetString() != id || task.GetProperty("seed").GetInt64() != long.Parse(id.Split('_')[1], System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidDataException("KEYFRAME_TASK_ID_MISMATCH");
            foreach (var (entry, field) in new[] { ("workflows/" + id + ".json", "workflow_sha256"),
                ("assets/" + assetName, "asset_sha256") })
                if (Hash(Entry(entry)) != task.GetProperty(field).GetString()) throw new InvalidDataException("KEYFRAME_INPUT_HASH_MISMATCH");
            using var graph = JsonDocument.Parse(Entry("workflows/" + id + ".json"));
            foreach (var (entry, role) in new[] { (positive, "positive_prompt"), (negative, "negative_prompt") })
            {
                var measured = KeyframeResearchPromptHash.Measure(Entry(entry));
                measured.RequireGraph(graph.RootElement, task.GetProperty(role + "_sha256").GetString()!);
                promptHashes.Add(new { task_id = id, role, path = entry,
                    raw_sha256 = measured.RawSha256, text_sha256 = measured.TextSha256 });
            }
            tasks.Add(new { task_id = id, task_type = "gen.keyframe", seed = task.GetProperty("seed").GetInt64(),
                workflow_sha256 = task.GetProperty("workflow_sha256").GetString(),
                positive_prompt_sha256 = task.GetProperty("positive_prompt_sha256").GetString(),
                negative_prompt_sha256 = task.GetProperty("negative_prompt_sha256").GetString(),
                assets = new[] { new { name = assetName, sha256 = task.GetProperty("asset_sha256").GetString(), bytes = Entry("assets/" + assetName).Length } },
                model_sha256 = modelHashes });
        }
        // Copy original bytes, including historical approval/provenance. Never use
        // absolute paths or execution_authorized flags from the ZIP as authority.
        var root = Path.Combine(cacheRoot, expectedSha256);
        Directory.CreateDirectory(root);
        ProductionLocalEnvironment.AssertNoLinkEscape(cacheRoot, root);
        using var destinationParents = new WorkerKeyNamespace(root);
        WriteNewOrMatch(Path.Combine(root, "original.zip"), bytes);
        foreach (var (name, contents) in entries)
        {
            var destination = ProductionLocalEnvironment.ResolveUnderRoot(root, name, false);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            ProductionLocalEnvironment.AssertNoLinkEscape(root, destination);
            using var parents = new WorkerKeyNamespace(Path.GetDirectoryName(destination)!);
            WriteNewOrMatch(destination, contents);
        }
        WriteNewOrMatch(Path.Combine(root, "PROMPT_HASHES.json"), JsonSerializer.SerializeToUtf8Bytes(new {
            package_sha256 = expectedSha256, normalization = "strict-utf8;CRLF-to-LF-only", prompts = promptHashes }));
        return new(root, expectedSha256, JsonSerializer.SerializeToElement(new {
            experiment_id = experimentId, package_sha256 = expectedSha256, tasks, expires_seconds = 3600 }));
    }

    internal bool IsWaitingDraft => Request.TryGetProperty("waiting_draft", out _);

    // Validate the selection against the full sealed shot list, not a caller
    // supplied task list. The original no-selection path remains three shots.
    internal static string[] SelectWaitingTasks(JsonElement source, JsonElement[] shots)
    {
        var ids = shots.Select(s => s.GetProperty("shot_id").GetString()!).ToArray();
        if (ids.Length != 3 || ids.Distinct(StringComparer.Ordinal).Count() != 3
            || ids.Any(id => id.Length is < 1 or > 80 || id is "." or ".."
                || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.')))
            throw new InvalidDataException("WAITING_DRAFT_SHOTS_CHANGED");
        if (!source.TryGetProperty("selection", out var selection)) return ids;
        if (selection.ValueKind != JsonValueKind.Object || selection.EnumerateObject().Count() != 3)
            throw new InvalidDataException("WAITING_DRAFT_SELECTION_MISMATCH");
        var candidate = selection.GetProperty("candidate_id").GetString();
        var shot = selection.GetProperty("shot_id").GetString();
        var order = selection.GetProperty("order").GetInt32();
        if (candidate is null || candidate.Length != 32 || candidate.Any(c => !char.IsAsciiHexDigitLower(c))
            || order is < 1 or > 3 || ids[order - 1] != shot
            || !shots[order - 1].TryGetProperty("order", out var sealedOrder) || sealedOrder.GetInt32() != order)
            throw new InvalidDataException("WAITING_DRAFT_SELECTION_MISMATCH");
        return [ids[order - 1]];
    }

    internal static async Task<FrozenKeyframeResearchPackage> ImportWaitingAsync(string requestPath,
        string cacheRoot, CancellationToken ct)
    {
        // 01. Select the prepared request, not an arbitrary graph. The immutable
        //     ZIP beside it is rehashed and independently reconstructed.
        using var parents = new WorkerKeyNamespace(Path.GetDirectoryName(Path.GetFullPath(requestPath))!);
        using var source = WorkerKeyNamespace.ReadSharedPinned(requestPath);
        if (source.Length is <= 0 or > 1024 * 1024) throw new InvalidDataException("WAITING_DRAFT_REQUEST_SIZE");
        using var supplied = await JsonDocument.ParseAsync(source, cancellationToken: ct).ConfigureAwait(false);
        var expected = supplied.RootElement.GetProperty("package_sha256").GetString()!;
        if (expected.Length != 64 || expected.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new InvalidDataException("WAITING_DRAFT_HASH_INVALID");
        var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(requestPath))!, "waiting-draft.zip");
        using var bundle = WorkerKeyNamespace.ReadSharedPinned(path);
        if (bundle.Length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("WAITING_DRAFT_BUNDLE_SIZE");
        var bytes = new byte[checked((int)bundle.Length)];
        await bundle.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (Hash(bytes) != expected) throw new InvalidDataException("WAITING_DRAFT_BUNDLE_HASH_CHANGED");
        using var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read);
        if (zip.Entries.Count is < 1 or > 64 || zip.Entries.Sum(e => e.Length) > 64 * 1024 * 1024)
            throw new InvalidDataException("WAITING_DRAFT_BUNDLE_SIZE");
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (entry.Length > 32 * 1024 * 1024 || name.Contains(':', StringComparison.Ordinal)
                || name.Contains('\\', StringComparison.Ordinal) || name.Split('/').Any(p => p is "" or "." or "..")
                || !paths.Add(name)) throw new InvalidDataException("WAITING_DRAFT_BUNDLE_PATH");
            using var stream = entry.Open();
            var content = new byte[checked((int)entry.Length)];
            await stream.ReadExactlyAsync(content, ct).ConfigureAwait(false);
            entries.Add(name, content);
        }
        byte[] Entry(string name) => entries.TryGetValue(name, out var data) ? data : throw new InvalidDataException("WAITING_DRAFT_ENTRY_MISSING");
        using var preview = JsonDocument.Parse(Entry("WAITING_DRAFT_SCOPE.json"));
        var scope = preview.RootElement.GetProperty("scope");
        var digest = scope.GetProperty("scope_digest").GetString()!;
        var scopeCopy = JsonNode.Parse(scope.GetRawText())!.AsObject();
        scopeCopy.Remove("scope_digest");
        if (digest != ProductionSubmissionJournal.GraphDigest(scopeCopy)
            || scope.GetProperty("policy").GetString() != "dynamic-pet-waiting-v1.0.0"
            || scope.GetProperty("width").GetInt32() != 864 || scope.GetProperty("height").GetInt32() != 1536)
            throw new InvalidDataException("WAITING_DRAFT_SCOPE_CHANGED");
        var sourceScope = scope.GetProperty("source");
        // The text lock is not a LoadImage. Its original bytes must match the
        // Core scope and registered SHA before caching an immutable bundle.
        var textStyle = scope.TryGetProperty("style_lock_text", out var lockText);
        if (textStyle)
        {
            var style = scope.GetProperty("assets").EnumerateArray()
                .Single(a => a.GetProperty("role").GetString() == "style");
            var data = Entry("assets/style.txt");
            if (style.GetProperty("media_type").GetString() != "text/plain"
                || data.Length is <= 0 or > 16384
                || data.Length != style.GetProperty("bytes").GetInt64()
                || Hash(data) != style.GetProperty("sha256").GetString()
                || Hash(data) != sourceScope.GetProperty("assets").GetProperty("style").GetProperty("sha256").GetString()
                || !data.AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(lockText.GetString()!)))
                throw new InvalidDataException("WAITING_DRAFT_STYLE_TEXT_CHANGED");
        }
        var shots = scope.GetProperty("shots").EnumerateArray().ToArray();
        var ids = SelectWaitingTasks(sourceScope, shots);
        var tasks = new List<JsonElement>();
        foreach (var id in ids)
        {
            using var taskDoc = JsonDocument.Parse(Entry("tasks/" + id + ".json"));
            var task = taskDoc.RootElement;
            if (task.GetProperty("task_id").GetString() != id
                || task.GetProperty("task_type").GetString() != "gen.keyframe"
                || Hash(Entry("workflows/" + id + ".json")) != task.GetProperty("workflow_sha256").GetString())
                throw new InvalidDataException("WAITING_DRAFT_TASK_CHANGED");
            var assets = task.GetProperty("assets").EnumerateArray().ToArray();
            if (assets.Length != (textStyle ? 2 : 3)) throw new InvalidDataException("WAITING_DRAFT_ASSETS_CHANGED");
            foreach (var asset in assets)
            {
                var name = asset.GetProperty("name").GetString()!;
                _ = KeyframeResearchGraphBindings.WaitingAlias(digest, name);
                var data = Entry("assets/" + name);
                if (data.Length != asset.GetProperty("bytes").GetInt64() || Hash(data) != asset.GetProperty("sha256").GetString())
                    throw new InvalidDataException("WAITING_DRAFT_ASSETS_CHANGED");
            }
            foreach (var role in new[] { "positive", "negative" })
                if (KeyframeResearchPromptHash.Measure(Entry($"prompts/{id}.{role}.txt")).TextSha256
                    != task.GetProperty(role + "_prompt_sha256").GetString())
                    throw new InvalidDataException("WAITING_DRAFT_PROMPT_CHANGED");
            tasks.Add(task.Clone());
        }
        var request = JsonSerializer.SerializeToElement(new {
            experiment_id = sourceScope.TryGetProperty("selection", out _)
                ? "waiting-candidate-" + digest
                : "waiting-" + sourceScope.GetProperty("creative_package_id").GetString(),
            package_sha256 = expected, tasks, expires_seconds = 3600,
            waiting_draft = new { source = sourceScope, scope_digest = digest },
        });
        if (!JsonNode.DeepEquals(JsonNode.Parse(request.GetRawText()), JsonNode.Parse(supplied.RootElement.GetRawText())))
            throw new InvalidDataException("WAITING_DRAFT_REQUEST_CHANGED");
        // 02. Cache create-only bytes. Core independently revalidates all
        //     source IDs, current Owner review, asset hashes, prompts and seeds.
        var root = Path.Combine(cacheRoot, expected);
        ProductionLocalEnvironment.AssertNoLinkEscape(cacheRoot, root);
        Directory.CreateDirectory(root);
        ProductionLocalEnvironment.AssertNoLinkEscape(cacheRoot, root);
        using var cacheParents = new WorkerKeyNamespace(root);
        WriteNewOrMatch(Path.Combine(root, "original.zip"), bytes);
        foreach (var (name, content) in entries)
        {
            var dest = ProductionLocalEnvironment.ResolveUnderRoot(root, name, false);
            ProductionLocalEnvironment.AssertNoLinkEscape(root, dest);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            ProductionLocalEnvironment.AssertNoLinkEscape(root, dest);
            using var pin = new WorkerKeyNamespace(Path.GetDirectoryName(dest)!);
            WriteNewOrMatch(dest, content);
        }
        return new(root, expected, request);
    }

    internal static string Basename(string value) => value.Replace('\\', '/').Split('/').Last();
    internal static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
    internal static void WriteNewOrMatch(string path, byte[] value)
    {
        if (File.Exists(path))
        {
            using var file = WorkerKeyNamespace.ReadSharedPinned(path);
            if (file.Length != value.Length || Convert.ToHexStringLower(SHA256.HashData(file)) != Hash(value))
                throw new InvalidDataException("KEYFRAME_EXISTING_FILE_CHANGED");
            return;
        }
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
        output.Write(value); output.Flush(true);
    }
}
