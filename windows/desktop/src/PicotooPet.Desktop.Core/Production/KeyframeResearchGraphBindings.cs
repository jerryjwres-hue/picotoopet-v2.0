using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>Closed Qwen pilot graph checks, not a renderer or authority registry.</summary>
public static class KeyframeResearchGraphBindings
{
    private static readonly string[] WaitingRoles = ["character", "scene", "style"];
    public static void Validate(JsonElement graph, JsonElement task, string inputRoot,
        IReadOnlyDictionary<string, string> measuredPaths)
    {
        var allowed = new HashSet<string>(["UNETLoader", "CLIPLoader", "VAELoader", "LoraLoaderModelOnly",
            "ModelSamplingAuraFlow", "CFGNorm", "LoadImage", "ImageScaleToTotalPixels", "TextEncodeQwenImageEditPlus",
            "FluxKontextMultiReferenceLatentMethod", "VAEEncode", "KSampler", "VAEDecode", "SaveImage"], StringComparer.Ordinal);
        var categories = new Dictionary<string, (string Category, string Field)>(StringComparer.Ordinal)
        {
            ["UNETLoader"] = ("diffusion_models", "unet_name"), ["CLIPLoader"] = ("text_encoders", "clip_name"),
            ["VAELoader"] = ("vae", "vae_name"), ["LoraLoaderModelOnly"] = ("loras", "lora_name"),
        };
        var models = new HashSet<string>(StringComparer.Ordinal);
        var prompts = new List<string>();
        var samplers = 0; var outputs = 0;
        var modelRoot = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(inputRoot))!, "models");
        foreach (var property in graph.EnumerateObject())
        {
            var node = property.Value; var type = node.GetProperty("class_type").GetString()!;
            var inputs = node.GetProperty("inputs");
            if (!allowed.Contains(type)) throw Invalid();
            if (categories.TryGetValue(type, out var load))
            {
                var name = inputs.GetProperty(load.Field).GetString()!;
                if (name != Path.GetFileName(name) || !task.GetProperty("model_sha256").TryGetProperty(name, out _)
                    || !measuredPaths.TryGetValue("model:" + name, out var measured)
                    || !string.Equals(Path.GetFullPath(measured), Path.GetFullPath(Path.Combine(modelRoot, load.Category, name)),
                        StringComparison.OrdinalIgnoreCase)) throw Invalid();
                models.Add(name);
            }
            if (type == "TextEncodeQwenImageEditPlus") prompts.Add(inputs.GetProperty("prompt").GetString()!);
            if (type == "KSampler")
            {
                samplers++;
                if (inputs.GetProperty("seed").GetInt64() != task.GetProperty("seed").GetInt64()
                    || inputs.GetProperty("steps").GetInt32() != 4 || inputs.GetProperty("cfg").GetDouble() != 1.0
                    || inputs.GetProperty("denoise").GetDouble() != 1.0 || inputs.GetProperty("sampler_name").GetString() != "euler"
                    || inputs.GetProperty("scheduler").GetString() != "simple") throw Invalid();
            }
            if (type == "SaveImage")
            {
                outputs++;
                var prefix = inputs.GetProperty("filename_prefix").GetString()!;
                if (!prefix.StartsWith("PicotooPet_Research/", StringComparison.Ordinal) || prefix.Contains(':', StringComparison.Ordinal)
                    || prefix.Contains('\\', StringComparison.Ordinal) || prefix.Split('/').Any(p => p is "" or "." or "..")) throw Invalid();
            }
        }
        var expected = task.GetProperty("model_sha256").EnumerateObject().Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        string Hash(string value) => KeyframeResearchPromptHash.Measure(value).TextSha256;
        if (!models.SetEquals(expected) || samplers != 1 || outputs != 1 || prompts.Count != 2
            || !prompts.Any(p => Hash(p) == task.GetProperty("positive_prompt_sha256").GetString())
            || !prompts.Any(p => Hash(p) == task.GetProperty("negative_prompt_sha256").GetString())) throw Invalid();
    }
    // 01. B uses the exact verified FLUX.2 Klein graph, not a generalized
    //     arbitrary-node allowlist. Keep the old C8B Qwen validator unchanged.
    public static string WaitingAlias(string scopeDigest, string assetName)
    {
        if (scopeDigest.Length != 64 || scopeDigest.Any(c => !char.IsAsciiHexDigitLower(c))
            || !WaitingRoles.Contains(Path.GetFileNameWithoutExtension(assetName))
            || Path.GetFileName(assetName) != assetName
            || Path.GetExtension(assetName) is not (".png" or ".jpg" or ".webp")) throw Invalid();
        return $"PicotooPet/research/waiting/{scopeDigest}/{assetName}";
    }

    public static void ValidateWaiting(JsonElement graph, JsonElement task, string scopeDigest,
        string inputRoot, IReadOnlyDictionary<string, string> measuredPaths)
    {
        var assets = task.GetProperty("assets").EnumerateArray().ToArray();
        var names = assets.Select(a => a.GetProperty("name").GetString()!).ToArray();
        if (names.Length is not (2 or 3) || !names.Select(Path.GetFileNameWithoutExtension)
            .SequenceEqual(WaitingRoles.Take(names.Length))) throw Invalid();
        var shot = task.GetProperty("task_id").GetString()!;
        if (shot.Length is < 1 or > 80 || shot is "." or ".."
            || shot.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.')) throw Invalid();
        var seed = task.GetProperty("seed").GetInt64();
        var prompt = graph.GetProperty("4").GetProperty("inputs").GetProperty("text").GetString()!;
        if (KeyframeResearchPromptHash.Measure(prompt).TextSha256 != task.GetProperty("positive_prompt_sha256").GetString()
            || KeyframeResearchPromptHash.Measure("").TextSha256 != task.GetProperty("negative_prompt_sha256").GetString())
            throw Invalid();
        var modelRoot = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(inputRoot))!, "models");
        var selectors = new[] {
            ("diffusion_models", "flux-2-klein-4b-fp8.safetensors"),
            ("text_encoders", "qwen_3_4b.safetensors"), ("vae", "flux2-vae.safetensors"),
        };
        if (!task.GetProperty("model_sha256").EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal)
            .SetEquals(selectors.Select(x => x.Item2))) throw Invalid();
        foreach (var (category, name) in selectors)
            if (!measuredPaths.TryGetValue("model:" + name, out var path)
                || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(Path.Combine(modelRoot, category, name)),
                    StringComparison.OrdinalIgnoreCase)) throw Invalid();

        // 02. Exact independently reconstructed topology of the pinned builder.
        //     Positive and zero-negative conditioning each receive the exact image latents.
        var expected = new Dictionary<string, object>(StringComparer.Ordinal);
        void Add(string id, string type, object inputs) => expected.Add(id, new { class_type = type, inputs });
        static object[] Link(string id) => [id, 0];
        Add("1", "UNETLoader", new { unet_name = selectors[0].Item2, weight_dtype = "default" });
        Add("2", "CLIPLoader", new { clip_name = selectors[1].Item2, type = "flux2", device = "default" });
        Add("3", "VAELoader", new { vae_name = selectors[2].Item2 });
        Add("4", "CLIPTextEncode", new { clip = Link("2"), text = prompt });
        Add("5", "ConditioningZeroOut", new { conditioning = Link("4") });
        string pos = "4", neg = "5";
        for (var i = 0; i < names.Length; i++)
        {
            var b = 100 + 10 * i;
            string Id(int offset) => (b + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Add(Id(0), "LoadImage", new { image = WaitingAlias(scopeDigest, names[i]) });
            Add(Id(1), "ImageScaleToTotalPixels", new { image = Link(Id(0)), upscale_method = "nearest-exact", megapixels = 1.0, resolution_steps = 1 });
            Add(Id(2), "VAEEncode", new { pixels = Link(Id(1)), vae = Link("3") });
            Add(Id(3), "ReferenceLatent", new { conditioning = Link(pos), latent = Link(Id(2)) });
            Add(Id(4), "ReferenceLatent", new { conditioning = Link(neg), latent = Link(Id(2)) });
            pos = Id(3); neg = Id(4);
        }
        Add("20", "EmptyFlux2LatentImage", new { width = 864, height = 1536, batch_size = 1 });
        Add("21", "Flux2Scheduler", new { steps = 4, width = 864, height = 1536 });
        Add("22", "KSamplerSelect", new { sampler_name = "euler" });
        Add("23", "RandomNoise", new { noise_seed = seed });
        Add("24", "CFGGuider", new { model = Link("1"), positive = Link(pos), negative = Link(neg), cfg = 1.0 });
        Add("25", "SamplerCustomAdvanced", new { noise = Link("23"), guider = Link("24"), sampler = Link("22"),
            sigmas = Link("21"), latent_image = Link("20") });
        Add("26", "VAEDecode", new { samples = Link("25"), vae = Link("3") });
        Add("27", "SaveImage", new { images = Link("26"), filename_prefix = $"PicotooPet_Research/waiting/{scopeDigest}/{shot}" });
        if (!JsonNode.DeepEquals(JsonNode.Parse(graph.GetRawText()), JsonSerializer.SerializeToNode(expected))) throw Invalid();
    }

    private static ProductionWorkerException Invalid() => new("KEYFRAME_MEASURED_GRAPH_BINDING_INVALID");
}
