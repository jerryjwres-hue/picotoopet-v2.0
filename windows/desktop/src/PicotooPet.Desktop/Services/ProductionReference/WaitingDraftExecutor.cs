using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>One explicit signed B round, using the existing shared GPU lock and journal.</summary>
internal static class WaitingDraftExecutor
{
    internal static async Task ExecuteAsync(CoreWorkerChallengeClient core, FrozenKeyframeResearchPackage package,
        JsonElement receipt, string keyRoot, string executor, string fingerprint, ProductionSubmissionJournal journal,
        CancellationToken ct)
    {
        var binding = package.Request.GetProperty("waiting_draft");
        var scopeDigest = binding.GetProperty("scope_digest").GetString()!;
        var selected = binding.GetProperty("source").TryGetProperty("selection", out var selection);
        var expectedCount = selected ? 1 : 3;
        var job = receipt.GetProperty("job_id").GetString()!;
        var plan = receipt.GetProperty("plan_digest").GetString()!;
        var tasks = package.Request.GetProperty("tasks").EnumerateArray().ToArray();
        var states = receipt.GetProperty("tasks").EnumerateArray().ToArray();
        if (!package.IsWaitingDraft || receipt.GetProperty("package_sha256").GetString() != package.Sha256
            || !receipt.GetProperty("execution_supported").GetBoolean()
            || receipt.GetProperty("scope_digest").GetString() != scopeDigest
            || receipt.GetProperty("approval_status").GetString() != "Approved"
            || receipt.GetProperty("approval_expired").GetBoolean()
            || tasks.Length != expectedCount || states.Length != expectedCount
            || (selected && tasks[0].GetProperty("task_id").GetString() != selection.GetProperty("shot_id").GetString())
            || !states.Select(t => t.GetProperty("task_id").GetString()).SequenceEqual(tasks.Select(t => t.GetProperty("task_id").GetString()))
            || states.Any(t => t.GetProperty("status").GetString() != "Pending" || t.GetProperty("attempt_count").GetInt32() != 0))
            throw Invalid("WAITING_DRAFT_ROUND_NOT_FRESH_APPROVED");

        // 01. Existing GPU lock, no partial-run reentry. Pin the exact local
        //     policy and armed marker for the entire round; never alter the gate.
        using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
        if (journal.Pending().Count != 0 || tasks.Any(t => journal.Read(job, t.GetProperty("task_id").GetString()!) is not null))
            throw Invalid("WAITING_DRAFT_PRIOR_ATTEMPT_UNCERTAIN");
        var state = ProductionSubmissionJournal.DefaultRoot;
        var gatePath = Path.Combine(state, "three-shot-acceptance.json");
        using var gateParents = new WorkerKeyNamespace(state);
        using var gate = WorkerKeyNamespace.ReadSharedPinned(gatePath);
        using var armed = WorkerKeyNamespace.ReadSharedPinned(gatePath + ".armed");
        if (gate.Length is <= 0 or > 512) throw Invalid("WAITING_DRAFT_HOLD_REQUIRED");
        using var gateJson = JsonDocument.Parse(gate);
        FinalVideoQaMediaProbe.RejectDuplicates(gateJson.RootElement);
        var mode = gateJson.RootElement.GetProperty("mode").GetString();
        if (gateJson.RootElement.EnumerateObject().Count() != 2
            || gateJson.RootElement.GetProperty("schema_version").GetString() != "1.0"
            || mode is not ("hold" or "delegated_wan")) throw Invalid("WAITING_DRAFT_HOLD_REQUIRED");
        // 02. Legacy HOLD permits only the legacy explicit research workflow.
        //     Standing rounds require the standing mode and live Core delegation.
        void RequireMatchingAuthority(JsonElement live)
        {
            var delegated = live.TryGetProperty("delegated_execution", out var flag)
                && flag.ValueKind == JsonValueKind.True;
            if (delegated != (mode == "delegated_wan"))
                throw Invalid("WAITING_DRAFT_DELEGATED_POLICY_MISMATCH");
        }
        RequirePortsIdle();
        // 02. Reuse machine-local verified renderer installation. No old A
        //     LoRA or legacy jobs JSON. Only the new exact B graphs are sent.
        var config = Path.Combine(state, "flux-draft.json");
        using var configFile = WorkerKeyNamespace.ReadSharedPinned(config);
        if (configFile.Length is <= 0 or > 8192) throw Invalid("WAITING_DRAFT_CONFIG_INVALID");
        using var configJson = JsonDocument.Parse(configFile);
        FinalVideoQaMediaProbe.RejectDuplicates(configJson.RootElement);
        var install = FluxRunnerLocalPaths.Resolve(configJson.RootElement.GetProperty("runner_path").GetString()!);
        var input = Path.Combine(install.ComfyRoot, "input");
        var output = Path.Combine(install.ComfyRoot, "output");
        if (!Directory.Exists(input) || !Directory.Exists(output)) throw Invalid("WAITING_DRAFT_COMFY_INSTALLATION_MISSING");
        using var installParents = new WorkerKeyNamespace(install.ComfyRoot);
        using var pythonParents = new WorkerKeyNamespace(Path.GetDirectoryName(install.Python)!);
        using var python = WorkerKeyNamespace.ReadSharedPinned(install.Python);
        using var main = WorkerKeyNamespace.ReadSharedPinned(Path.Combine(install.ComfyRoot, "main.py"));
        await RequireIdleGpuAsync(ct).ConfigureAwait(false);
        // Verify all selected live scopes and local files before starting any GPU host.
        var researchRoot = Path.Combine(state, "research");
        var destination = Path.Combine(researchRoot, "keyframes", package.Sha256);
        ProductionLocalEnvironment.AssertNoLinkEscape(state, destination);
        Directory.CreateDirectory(destination);
        using var destinationParents = new WorkerKeyNamespace(destination);
        var pathsByShot = new List<Dictionary<string, string>>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var pins = new List<ProtectedWorkerSigningKey.ResearchFilePins>();
        try
        {
            foreach (var task in tasks)
            {
                var shot = task.GetProperty("task_id").GetString()!;
                var live = await core.ReadKeyframeScopeAsync(job, shot, plan, ct).ConfigureAwait(false);
                RequireMatchingAuthority(live);
                if (live.GetProperty("waiting_scope_digest").GetString() != scopeDigest
                    || !JsonNode.DeepEquals(JsonNode.Parse(live.GetProperty("task").GetRawText()), JsonNode.Parse(task.GetRawText())))
                    throw Invalid("WAITING_DRAFT_CORE_SCOPE_CHANGED");
                var paths = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["workflow"] = Path.Combine(package.Root, "workflows", shot + ".json"),
                    ["positive_prompt"] = Path.Combine(package.Root, "prompts", shot + ".positive.txt"),
                    ["negative_prompt"] = Path.Combine(package.Root, "prompts", shot + ".negative.txt"),
                    ["model:flux-2-klein-4b-fp8.safetensors"] = Path.Combine(install.ComfyRoot, "models", "diffusion_models", "flux-2-klein-4b-fp8.safetensors"),
                    ["model:qwen_3_4b.safetensors"] = Path.Combine(install.ComfyRoot, "models", "text_encoders", "qwen_3_4b.safetensors"),
                    ["model:flux2-vae.safetensors"] = Path.Combine(install.ComfyRoot, "models", "vae", "flux2-vae.safetensors"),
                };
                foreach (var asset in task.GetProperty("assets").EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString()!;
                    var sha = asset.GetProperty("sha256").GetString()!;
                    var alias = KeyframeResearchGraphBindings.WaitingAlias(scopeDigest, name);
                    var bytes = File.ReadAllBytes(Path.Combine(package.Root, "assets", name));
                    if (bytes.Length != asset.GetProperty("bytes").GetInt64() || FrozenKeyframeResearchPackage.Hash(bytes) != sha)
                        throw Invalid("WAITING_DRAFT_ASSET_CHANGED");
                    aliases[alias] = sha;
                    foreach (var relative in new[] { "assets/" + name, alias })
                    {
                        var path = ProductionLocalEnvironment.ResolveUnderRoot(input, relative, false);
                        ProductionLocalEnvironment.AssertNoLinkEscape(input, path);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        using var parents = new WorkerKeyNamespace(Path.GetDirectoryName(path)!);
                        FrozenKeyframeResearchPackage.WriteNewOrMatch(path, bytes);
                    }
                }
                pathsByShot.Add(paths);
                // All selected exact graphs, prompt/ZIP/model hashes and aliases
                // pinned across the round. Failure stops before private startup.
                pins.Add(await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(task, package.Sha256,
                    package.ZipPath, paths, input, ct, scopeDigest).ConfigureAwait(false));
            }
            // 03. Durable existing uncertainty sentinel BEFORE private startup.
            var marker = Path.Combine(state, "flux-draft-in-progress.json");
            using (var markerFile = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                markerFile.Write(JsonSerializer.SerializeToUtf8Bytes(new {
                    schema = "picotoo.flux-draft-in-progress.v1", batch_sha256 = package.Sha256,
                    waiting_job_id = job, waiting_scope_digest = scopeDigest,
                }));
                markerFile.Flush(true);
            }
            var start = new ProcessStartInfo(install.Python) {
                WorkingDirectory = install.ComfyRoot, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment["PYTHONPATH"] = Path.Combine(install.ComfyRoot, ".venv", "Lib", "site-packages");
            foreach (var arg in new[] { "main.py", "--listen", "127.0.0.1", "--port", "8190", "--disable-auto-launch", "--disable-api-nodes" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw Invalid("WAITING_DRAFT_COMFY_START_FAILED");
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            await using var comfy = ComfyProductionClient.CreateWaitingDraft();
            async Task RequireIdle(CancellationToken token)
            {
                if (process.HasExited) throw Invalid("WAITING_DRAFT_COMFY_EXITED");
                var queue = await comfy.GetQueueAsync(token).ConfigureAwait(false);
                if (queue["queue_running"] is not JsonArray { Count: 0 }
                    || queue["queue_pending"] is not JsonArray { Count: 0 }) throw Invalid("WAITING_DRAFT_COMFY_BUSY");
            }
            try
            {
                using (var ready = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    ready.CancelAfter(TimeSpan.FromSeconds(120));
                    while (true)
                    {
                        try { await RequireIdle(ready.Token).ConfigureAwait(false); break; }
                        catch (HttpRequestException) when (!ready.IsCancellationRequested)
                        { await Task.Delay(TimeSpan.FromSeconds(1), ready.Token).ConfigureAwait(false); }
                    }
                }
                var nodes = await comfy.GetObjectInfoAsync(ct).ConfigureAwait(false);
                foreach (var graph in pins)
                    if (graph.VerifiedWorkflow.EnumerateObject().Any(n => !nodes.ContainsKey(n.Value.GetProperty("class_type").GetString()!)))
                        throw Invalid("WAITING_DRAFT_REQUIRED_NODE_MISSING");
                for (var index = 0; index < tasks.Length; index++)
                {
                    var task = tasks[index]; var files = pins[index];
                    var shot = task.GetProperty("task_id").GetString()!;
                    var live = await core.ReadKeyframeScopeAsync(job, shot, plan, ct).ConfigureAwait(false);
                    RequireMatchingAuthority(live);
                    var snapshots = new List<DurableReferenceSnapshot>();
                    try
                    {
                        for (var asset = 0; asset < task.GetProperty("assets").GetArrayLength(); asset++)
                            snapshots.Add(await core.PrepareKeyframeResearchSnapshotAsync(live, input, journal, gpu, ct, asset).ConfigureAwait(false));
                        Task<string> Submit(JsonElement verified, CancellationToken token) =>
                            comfy.SubmitPromptAsync(JsonNode.Parse(verified.GetRawText())!.AsObject(), token);
                        async Task<string> Collect(string prompt, CancellationToken token)
                        {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                            deadline.CancelAfter(TimeSpan.FromMinutes(20));
                            while (true)
                            {
                                var history = await comfy.GetHistoryAsync(prompt, deadline.Token).ConfigureAwait(false);
                                if (history[prompt] is JsonObject run)
                                {
                                    FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(destination, shot + ".history.json"),
                                        JsonSerializer.SerializeToUtf8Bytes(history));
                                    var png = KeyframeResearchPngCollector.MeasureWaiting(run, prompt, files.VerifiedWorkflow, output, aliases);
                                    return KeyframeResearchPngCollector.Publish(png, researchRoot, package.Sha256, job, shot, prompt,
                                        task.GetProperty("workflow_sha256").GetString()!, false);
                                }
                                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token).ConfigureAwait(false);
                            }
                        }
                        // Exact existing signer, one nonce/Attempt and one POST.
                        await core.ExecuteKeyframeResearchTaskAsync(live, keyRoot, executor, fingerprint, snapshots, files,
                            journal, gpu, Submit, Collect, ct, RequireIdle).ConfigureAwait(false);
                    }
                    finally { foreach (var snapshot in snapshots) snapshot.Dispose(); }
                }
                await RequireIdle(ct).ConfigureAwait(false);
                var settled = await core.GetKeyframeResearchAsync(job, ct).ConfigureAwait(false);
                PublishManifest(package, settled, destination, job);
            }
            finally
            {
                // 04. Stop only the process we started. Unknown POST or
                //     incomplete round retains the durable sentinel/journal.
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            }
            RequirePortsIdle();
            if (journal.Pending().Count != 0) throw Invalid("WAITING_DRAFT_RECONCILIATION_REQUIRED");
            File.Delete(marker);
        }
        finally { foreach (var pin in pins) pin.Dispose(); }
    }

    private static void PublishManifest(FrozenKeyframeResearchPackage package, JsonElement receipt, string destination, string job)
    {
        var source = package.Request.GetProperty("waiting_draft").GetProperty("source");
        var selected = source.TryGetProperty("selection", out var selection);
        var expectedCount = selected ? 1 : 3;
        var tasks = package.Request.GetProperty("tasks").EnumerateArray().ToArray();
        var states = receipt.GetProperty("tasks").EnumerateArray().ToArray();
        var rows = new List<object>();
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        if (states.Length != expectedCount || tasks.Length != expectedCount
            || (selected && tasks[0].GetProperty("task_id").GetString() != selection.GetProperty("shot_id").GetString())
            || receipt.GetProperty("job_id").GetString() != job
            || receipt.GetProperty("package_sha256").GetString() != package.Sha256) throw Invalid("WAITING_DRAFT_RESULT_SCOPE");
        for (var i = 0; i < tasks.Length; i++)
        {
            var shot = tasks[i].GetProperty("task_id").GetString()!;
            if (states[i].GetProperty("task_id").GetString() != shot || states[i].GetProperty("status").GetString() != "Succeeded"
                || states[i].GetProperty("attempt_count").GetInt32() != 1) throw Invalid("WAITING_DRAFT_RESULT_INCOMPLETE");
            using var pin = WorkerKeyNamespace.ReadSharedPinned(Path.Combine(destination, shot + ".png"));
            using var receiptPin = WorkerKeyNamespace.ReadSharedPinned(Path.Combine(destination, shot + ".json"));
            using var result = JsonDocument.Parse(receiptPin);
            var item = result.RootElement;
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pin));
            if (!hashes.Add(sha) || sha != states[i].GetProperty("output_sha256").GetString()
                || item.GetProperty("job_id").GetString() != job || item.GetProperty("task_id").GetString() != shot
                || item.GetProperty("png_sha256").GetString() != sha || item.GetProperty("png_bytes").GetInt64() != pin.Length
                || item.GetProperty("width").GetInt32() != 864 || item.GetProperty("height").GetInt32() != 1536
                || item.GetProperty("prompt_id").GetString() != states[i].GetProperty("prompt_id").GetString()
                || item.GetProperty("workflow_sha256").GetString() != tasks[i].GetProperty("workflow_sha256").GetString())
                throw Invalid("WAITING_DRAFT_RESULT_SCOPE");
            rows.Add(new { shot_id = shot, order = selected ? selection.GetProperty("order").GetInt32() : i + 1, prompt_id = item.GetProperty("prompt_id").GetString(),
                prepared_graph_sha256 = item.GetProperty("workflow_sha256").GetString(), selected_reference = (string?)null,
                candidates = new[] { new { output_relative_path = shot + ".png", sha256 = sha, bytes = pin.Length,
                    width = 864, height = 1536, format = "png", visual_review = "UNREVIEWED",
                    embedded_prompt_graph_verified = true, approval_status = "PENDING_HUMAN_REVIEW" } } });
        }
        var manifest = JsonSerializer.SerializeToNode(new {
            schema = "picotoo.waiting-keyframe-output-candidates.v1", renderer = "flux2.still.864x1536.v1",
            source_output_profile = "video.vertical.v1", creative_package_id = source.GetProperty("creative_package_id").GetString(),
            creative_package_sha256 = source.GetProperty("creative_package_sha256").GetString(),
            keyframe_kit_digest = source.GetProperty("kit_digest").GetString(),
            motion_digest = source.GetProperty("motion_digest").GetString(), bundle_sha256 = package.Sha256,
            job_id = job, shots = rows, review_status = "PENDING_HUMAN_REVIEW",
            reference_approved = false, production_authorized = false, auto_retry = false,
        })!.AsObject();
        // A selected result is not a complete three-shot set or an approval.
        if (selected)
        {
            manifest["selection"] = JsonNode.Parse(selection.GetRawText());
            manifest["complete_story_candidates"] = false;
        }
        FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(destination, "keyframe-candidates.json"),
            JsonSerializer.SerializeToUtf8Bytes(manifest));
    }

    private static async Task RequireIdleGpuAsync(CancellationToken ct)
    {
        var start = new ProcessStartInfo("nvidia-smi") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("--query-gpu=memory.used");
        start.ArgumentList.Add("--format=csv,noheader,nounits");
        using var process = Process.Start(start) ?? throw Invalid("WAITING_DRAFT_GPU_PROBE_FAILED");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var output = await process.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
        await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        if (process.ExitCode != 0 || !int.TryParse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var used)
            || used < 0 || used > 5000) throw Invalid("WAITING_DRAFT_GPU_BUSY");
    }
    private static void RequirePortsIdle()
    {
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(p => p.Port is 8188 or 8190))
            throw Invalid("WAITING_DRAFT_COMFY_PORT_BUSY");
    }
    private static ProductionWorkerException Invalid(string code) => new(code);
}
