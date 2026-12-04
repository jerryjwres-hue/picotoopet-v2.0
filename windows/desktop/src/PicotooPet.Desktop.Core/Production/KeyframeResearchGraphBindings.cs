using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>Closed Qwen pilot graph checks, not a renderer or authority registry.</summary>
public static class KeyframeResearchGraphBindings
{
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
        string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        if (!models.SetEquals(expected) || samplers != 1 || outputs != 1 || prompts.Count != 2
            || !prompts.Any(p => Hash(p) == task.GetProperty("positive_prompt_sha256").GetString())
            || !prompts.Any(p => Hash(p) == task.GetProperty("negative_prompt_sha256").GetString())) throw Invalid();
    }
    private static ProductionWorkerException Invalid() => new("KEYFRAME_MEASURED_GRAPH_BINDING_INVALID");
}
