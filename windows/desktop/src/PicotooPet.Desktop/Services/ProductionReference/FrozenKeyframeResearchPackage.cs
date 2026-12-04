using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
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
