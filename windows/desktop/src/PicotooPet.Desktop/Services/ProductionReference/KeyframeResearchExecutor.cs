using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>现有同 EXE Worker 的显式研究入口；只执行冻结图，复用共享锁与 Core 授权，不改写 HOLD。</summary>
internal static class KeyframeResearchExecutor
{
    internal static async Task ExecuteAsync(CoreWorkerChallengeClient core, FrozenKeyframeResearchPackage package,
        JsonElement receipt, string dataRoot, string researchRoot, string keyRoot, string executor, string fingerprint,
        ProductionSubmissionJournal journal, ComfyProductionClient comfy, CancellationToken ct)
    {
        // 01. A transient competing poll may finish before admission. The wait
        //     is strictly before any scope, signature, journal reservation or POST.
        using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
        if (journal.Pending().Count != 0) throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        var job = receipt.GetProperty("job_id").GetString()!;
        var plan = receipt.GetProperty("plan_digest").GetString()!;
        var input = Path.Combine(dataRoot, "input");
        var output = Path.Combine(dataRoot, "output");
        if (!Directory.Exists(input) || !Directory.Exists(output)) throw new DirectoryNotFoundException("KEYFRAME_COMFY_DATA_REQUIRED");
        async Task RequireIdle(CancellationToken token)
        {
            var queue = await comfy.GetQueueAsync(token).ConfigureAwait(false);
            if (queue["queue_running"] is not JsonArray { Count: 0 }
                || queue["queue_pending"] is not JsonArray { Count: 0 })
                throw new ProductionWorkerException("KEYFRAME_OTHER_GPU_TASK_UNFINISHED");
        }
        await RequireIdle(ct).ConfigureAwait(false);
        foreach (var frozen in package.Request.GetProperty("tasks").EnumerateArray())
        {
            var task = frozen.GetProperty("task_id").GetString()!;
            var state = receipt.GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("task_id").GetString() == task);
            if (state.GetProperty("status").GetString() == "Succeeded") continue;
            if (state.GetProperty("status").GetString() != "Pending" || state.GetProperty("attempt_count").GetInt32() != 0)
                throw new ProductionWorkerException("KEYFRAME_PRIOR_ATTEMPT_UNCERTAIN");
            var scope = await core.ReadKeyframeScopeAsync(job, task, plan, ct).ConfigureAwait(false);
            if (!JsonNode.DeepEquals(JsonNode.Parse(scope.GetProperty("task").GetRawText()), JsonNode.Parse(frozen.GetRawText())))
                throw new InvalidDataException("KEYFRAME_IMPORTED_SCOPE_CHANGED");
            using var original = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(package.Root, "tasks", task + ".json")));
            var raw = original.RootElement;
            var paths = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["workflow"] = Path.Combine(package.Root, "workflows", task + ".json"),
                ["positive_prompt"] = Path.Combine(package.Root, "prompts", FrozenKeyframeResearchPackage.Basename(raw.GetProperty("positive_prompt_file").GetString()!)),
                ["negative_prompt"] = Path.Combine(package.Root, "prompts", FrozenKeyframeResearchPackage.Basename(raw.GetProperty("controls").GetProperty("negative_prompt_file").GetString()!)),
            };
            using var graph = JsonDocument.Parse(File.ReadAllBytes(paths["workflow"]));
            foreach (var node in graph.RootElement.EnumerateObject().Select(n => n.Value))
            {
                var category = node.GetProperty("class_type").GetString() switch {
                    "UNETLoader" => ("diffusion_models", "unet_name"), "CLIPLoader" => ("text_encoders", "clip_name"),
                    "VAELoader" => ("vae", "vae_name"), "LoraLoaderModelOnly" => ("loras", "lora_name"), _ => ("", "") };
                if (category.Item1 != "")
                {
                    var name = node.GetProperty("inputs").GetProperty(category.Item2).GetString()!;
                    if (name != Path.GetFileName(name)) throw new InvalidDataException("KEYFRAME_MODEL_NAME_INVALID");
                    paths["model:" + name] = Path.Combine(dataRoot, "models", category.Item1, name);
                }
            }
            var asset = frozen.GetProperty("assets")[0];
            var assetBytes = File.ReadAllBytes(Path.Combine(package.Root, "assets", asset.GetProperty("name").GetString()!));
            if (FrozenKeyframeResearchPackage.Hash(assetBytes) != asset.GetProperty("sha256").GetString()
                || assetBytes.Length != asset.GetProperty("bytes").GetInt64()) throw new InvalidDataException("KEYFRAME_ASSET_CHANGED");
            var alias = graph.RootElement.EnumerateObject().Single(n => n.Value.GetProperty("class_type").GetString() == "LoadImage")
                .Value.GetProperty("inputs").GetProperty("image").GetString()!;
            foreach (var relative in new[] { "assets/" + asset.GetProperty("name").GetString(), alias })
            {
                var destination = ProductionLocalEnvironment.ResolveUnderRoot(input, relative, false);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                ProductionLocalEnvironment.AssertNoLinkEscape(input, destination);
                using var parentPin = new WorkerKeyNamespace(Path.GetDirectoryName(destination)!);
                FrozenKeyframeResearchPackage.WriteNewOrMatch(destination, assetBytes);
            }
            using var snapshot = await core.PrepareKeyframeResearchSnapshotAsync(scope, input, journal, gpu, ct).ConfigureAwait(false);
            using var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(frozen, package.Sha256,
                package.ZipPath, paths, input, ct).ConfigureAwait(false);
            Task<string> Submit(JsonElement verified, CancellationToken token) =>
                comfy.SubmitPromptAsync(JsonNode.Parse(verified.GetRawText())!.AsObject(), token);
            async Task<string> Collect(string prompt, CancellationToken token)
            {
                var deadline = DateTimeOffset.UtcNow.AddMinutes(20);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    var history = await comfy.GetHistoryAsync(prompt, token).ConfigureAwait(false);
                    if (history[prompt] is not null)
                    {
                        // 02. Preserve the complete parsed terminal response BEFORE
                        //     PNG collection. Never claim this is raw HTTP wire bytes.
                        if (history[prompt]?["status"]?["completed"]?.GetValue<bool>() == true)
                        {
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(history);
                            if (bytes.Length > 16 * 1024 * 1024)
                                throw new InvalidDataException("KEYFRAME_HISTORY_TOO_LARGE");
                            var dir = Path.Combine(researchRoot, "keyframes", package.Sha256);
                            ProductionLocalEnvironment.AssertNoLinkEscape(researchRoot, dir);
                            Directory.CreateDirectory(dir);
                            ProductionLocalEnvironment.AssertNoLinkEscape(researchRoot, dir);
                            using var parents = new WorkerKeyNamespace(dir);
                            FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(dir, task + ".history.json"), bytes);
                        }
                        return KeyframeResearchPngCollector.Collect(history, prompt, pins.VerifiedWorkflow,
                            output, researchRoot, package.Sha256, job, task, frozen.GetProperty("workflow_sha256").GetString()!,
                            asset.GetProperty("sha256").GetString()!);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                }
                throw new TimeoutException("KEYFRAME_RENDER_OUTCOME_UNCERTAIN");
            }
            await core.ExecuteKeyframeResearchTaskAsync(scope, keyRoot, executor, fingerprint, snapshot, pins,
                journal, gpu, Submit, Collect, ct, RequireIdle).ConfigureAwait(false);
        }
    }
}
