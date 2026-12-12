using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;

namespace PicotooPet.Desktop.Services.ProductionReference;

internal static class KeyframeResearchPngCollector
{
    internal static string Collect(JsonObject history, string promptId, JsonElement graph,
        string outputRoot, string researchRoot, string packageSha, string job, string task, string workflowSha,
        string frozenAssetSha)
    {
        var measured = Measure(history[promptId]?.AsObject() ?? throw Invalid(), promptId, graph, outputRoot, false, frozenAssetSha);
        return Publish(measured, researchRoot, packageSha, job, task, promptId, workflowSha, false);
    }

    // 02. The old incident lacks the full history graph. Only the explicit
    //     recovery entry may use a status/outputs export plus PNG embedded graph.
    internal sealed record Measurement(byte[] Bytes, string Sha256, int Width, int Height, string EmbeddedPromptDigest);
    internal static Measurement Measure(JsonObject run, string promptId, JsonElement graph, string outputRoot, bool legacy,
        string frozenAssetSha) => MeasureCore(run, promptId, graph, outputRoot, legacy,
            observed => MatchesFrozenGraph(observed, graph, frozenAssetSha));

    internal static Measurement MeasureWaiting(JsonObject run, string promptId, JsonElement graph, string outputRoot,
        IReadOnlyDictionary<string, string> aliases)
    {
        var measured = MeasureCore(run, promptId, graph, outputRoot, false,
            observed => MatchesWaitingGraph(observed, graph, aliases));
        if (measured.Width != 864 || measured.Height != 1536) throw Invalid("KF_WAITING_GEOMETRY_MISMATCH");
        return measured;
    }

    private static Measurement MeasureCore(JsonObject run, string promptId, JsonElement graph, string outputRoot, bool legacy,
        Func<JsonNode?, bool> matches)
    {
        if (run["status"]?["completed"]?.GetValue<bool>() != true
            || run["status"]?["status_str"]?.GetValue<string>() != "success"
            || (legacy ? run.ContainsKey("prompt")
                : run["prompt"]?[1]?.GetValue<string>() != promptId)) throw Invalid("KF_HISTORY_IDENTITY_INVALID");
        if (!legacy && !matches(run["prompt"]?[2]))
            throw Invalid("KF_HISTORY_GRAPH_MISMATCH");
        var save = graph.EnumerateObject().Single(n => n.Value.GetProperty("class_type").GetString() == "SaveImage");
        var prefix = save.Value.GetProperty("inputs").GetProperty("filename_prefix").GetString()!;
        var expectedParent = prefix[..prefix.LastIndexOf('/')];
        if (!prefix.StartsWith("PicotooPet_Research/", StringComparison.Ordinal)
            || prefix.Split('/').Any(p => p is "" or "." or "..")) throw Invalid();
        var images = run["outputs"]?[save.Name]?["images"]?.AsArray() ?? throw Invalid();
        if (images.Count != 1) throw Invalid();
        var image = images[0]!;
        var name = image["filename"]?.GetValue<string>() ?? throw Invalid();
        if (image["type"]?.GetValue<string>() != "output"
            || !MatchesOutputParent(image["subfolder"]?.GetValue<string>(), expectedParent)
            || name != Path.GetFileName(name) || name.Contains('\\', StringComparison.Ordinal)
            || !name.StartsWith(prefix[(prefix.LastIndexOf('/') + 1)..] + "_", StringComparison.Ordinal)
            || !name.EndsWith(".png", StringComparison.Ordinal)) throw Invalid();
        var source = ProductionLocalEnvironment.ResolveUnderRoot(outputRoot, expectedParent + "/" + name, true);
        ProductionLocalEnvironment.AssertNoLinkEscape(outputRoot, source);
        using var sourceParents = new WorkerKeyNamespace(Path.GetDirectoryName(source)!);
        using var file = WorkerKeyNamespace.ReadSharedPinned(source);
        if (file.Length is < 57 or > 64 * 1024 * 1024) throw Invalid();
        var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes);
        var metadata = ReadPrompt(bytes);
        var embedded = JsonNode.Parse(metadata);
        if (!matches(embedded))
            throw Invalid("KF_PNG_GRAPH_MISMATCH");
        using var decoded = new MemoryStream(bytes, false);
        var decoder = new PngBitmapDecoder(decoded, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count != 1 || decoder.Frames[0].PixelWidth is < 1 or > 8192
            || decoder.Frames[0].PixelHeight is < 1 or > 8192) throw Invalid();
        return new(bytes, FrozenKeyframeResearchPackage.Hash(bytes),
            decoder.Frames[0].PixelWidth, decoder.Frames[0].PixelHeight,
            // Bind the actual embedded graph, including the verified runtime
            // annotation. The comparison copy is never the signed evidence.
            PicotooPet.Desktop.Core.Production.ProductionSubmissionJournal.GraphDigest(embedded!.AsObject()));
    }

    internal static string Publish(Measurement measured, string researchRoot, string packageSha,
        string job, string task, string promptId, string workflowSha, bool recovery)
    {
        var bytes = measured.Bytes;
        var hash = measured.Sha256;
        var dir = Path.Combine(researchRoot, "keyframes", packageSha);
        Directory.CreateDirectory(dir);
        ProductionLocalEnvironment.AssertNoLinkEscape(researchRoot, dir);
        using var destinationParents = new WorkerKeyNamespace(dir);
        // Create-only: even an identical prior result means an earlier uncertain run.
        if (recovery) FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(dir, task + ".png"), bytes);
        else
        {
            using var destination = new FileStream(Path.Combine(dir, task + ".png"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
            destination.Write(bytes); destination.Flush(true);
        }
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new { schema_version = "research.keyframe.png.v1",
            job_id = job, task_id = task, prompt_id = promptId, package_sha256 = packageSha,
            workflow_sha256 = workflowSha, png_sha256 = hash, png_bytes = bytes.Length,
            width = measured.Width, height = measured.Height,
            output_relative_path = $"research/keyframes/{packageSha}/{task}.png",
            identity_status = "FROZEN_WORKFLOW_AND_TASK_MATCHED_VISUAL_REVIEW_REQUIRED" });
        // Keep the ordinary receipt byte format for matching a partially
        // published result; recovery provenance is in a separate signed record.
        FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(dir, task + ".json"), receipt);
        return hash;
    }

    // 01. ComfyUI uses the native Windows separator in history; only normalize
    //     that separator. Exact frozen-parent equality and all file pins remain.
    internal static bool MatchesOutputParent(string? actual, string expected) =>
        actual?.Replace('\\', '/') == expected;

    // 03. Comfy's execution cache may append exactly one is_changed field
    //     to the sole frozen LoadImage node. Its one-element string array
    //     must equal the asset digest already bound by the frozen task.
    //     No generic normalization, input mutation or other field removal.
    internal static bool MatchesFrozenGraph(JsonNode? observed, JsonElement frozen, string frozenAssetSha)
    {
        if (frozenAssetSha.Length != 64 || frozenAssetSha.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            || frozenAssetSha.All(c => c == '0')) return false;
        var expected = JsonNode.Parse(frozen.GetRawText()) as JsonObject;
        if (expected is null || observed is not JsonObject actual) return false;
        var loads = expected.Where(p => p.Value is JsonObject node
            && node["class_type"] is JsonValue category && category.TryGetValue<string>(out var name)
            && name == "LoadImage").ToArray();
        if (loads.Length != 1 || loads[0].Value is not JsonObject expectedLoad) return false;
        if (JsonNode.DeepEquals(actual, expected)) return true;
        var id = loads[0].Key;
        if (expectedLoad.ContainsKey("is_changed") || actual[id] is not JsonObject actualLoad
            || actualLoad["is_changed"] is not JsonArray { Count: 1 } marker
            || marker[0] is not JsonValue digest || !digest.TryGetValue<string>(out var value)
            || value != frozenAssetSha) return false;
        var comparison = actual.DeepClone().AsObject();
        comparison[id]!.AsObject().Remove("is_changed");
        return JsonNode.DeepEquals(comparison, expected);
    }

    internal static bool MatchesWaitingGraph(JsonNode? observed, JsonElement frozen,
        IReadOnlyDictionary<string, string> aliases)
    {
        if (aliases.Count is not (2 or 3) || aliases.Values.Any(hash => hash.Length != 64
            || hash.Any(c => !char.IsAsciiHexDigitLower(c)) || hash.All(c => c == '0'))) return false;
        var expected = JsonNode.Parse(frozen.GetRawText()) as JsonObject;
        if (expected is null || observed is not JsonObject actual) return false;
        var loads = expected.Where(p => p.Value?["class_type"]?.GetValue<string>() == "LoadImage").ToArray();
        if (loads.Length != aliases.Count) return false;
        var comparison = actual.DeepClone().AsObject();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var load in loads)
        {
            var name = load.Value?["inputs"]?["image"]?.GetValue<string>();
            if (name is null || !seen.Add(name) || !aliases.TryGetValue(name, out var hash)
                || load.Value!.AsObject().ContainsKey("is_changed") || comparison[load.Key] is not JsonObject node) return false;
            if (!node.ContainsKey("is_changed")) continue;
            if (node["is_changed"] is not JsonArray { Count: 1 } marker
                || marker[0] is not JsonValue value || !value.TryGetValue<string>(out var actualHash)
                || actualHash != hash) return false;
            node.Remove("is_changed");
        }
        return JsonNode.DeepEquals(comparison, expected);
    }

    private static string ReadPrompt(byte[] bytes)
    {
        if (!bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw Invalid();
        string? prompt = null;
        var offset = 8;
        while (offset <= bytes.Length - 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            if (length > 8 * 1024 * 1024 || length > bytes.Length - offset - 12) throw Invalid();
            var size = (int)length;
            var type = Encoding.ASCII.GetString(bytes, offset + 4, 4);
            if (type == "tEXt" && bytes.AsSpan(offset + 8, size).StartsWith("prompt\0"u8))
            {
                if (prompt is not null) throw Invalid();
                prompt = new UTF8Encoding(false, true).GetString(bytes, offset + 15, size - 7);
            }
            offset += size + 12;
            if (type == "IEND")
            {
                if (offset != bytes.Length) throw Invalid();
                return prompt ?? throw Invalid();
            }
        }
        throw Invalid();
    }
    private static InvalidDataException Invalid(string code = "KF_PNG_OR_HISTORY_INVALID") => new(code);
}
