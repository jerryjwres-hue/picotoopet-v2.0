using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Logging;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Core.Security;
using PicotooPet.Desktop.Core.State;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class KeyframeResearchHttpEntryTests
{
    internal static async Task RunAsync(string mode)
    {
        var root = Environment.GetEnvironmentVariable("KEYFRAME_CI_ROOT")!;
        if (Environment.GetEnvironmentVariable("CI") != "true" || Environment.GetEnvironmentVariable("KEYFRAME_EPHEMERAL_CI") != "1"
            || !Path.IsPathFullyQualified(root) || !Path.GetFileName(root).StartsWith("keyframe-ci-", StringComparison.Ordinal))
            throw new InvalidOperationException("EPHEMERAL_CI_REQUIRED");
        // 01. Disposable second process holds the real shared GPU file.
        //     A short pre-claim conflict must not consume an attempt or POST.
        if (mode == "hold-gpu")
        {
            var contentionJournal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            using var gpu = contentionJournal.AcquireGpu();
            File.WriteAllText(Path.Combine(root, "contention-ready"), "held");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(Path.Combine(root, "contention-start")))
                await Task.Delay(20, deadline.Token);
            await Task.Delay(TimeSpan.FromSeconds(4), deadline.Token);
            return;
        }
        var executor = ProductionExecutionService.NormalizeExecutorId("windows-production-" + Environment.MachineName);
        if (mode is "seed" or "seed-revoke")
        {
            var identity = mode == "seed" ? WorkerLocalPairing.Initialize(executor)
                : ProtectedWorkerSigningKey.Open(WorkerLocalPairing.KeyRoot, executor, WorkerLocalPairing.Require(executor).Fingerprint).Identity;
            if (mode == "seed") WorkerLocalPairing.Bind(executor, identity.Fingerprint);
            File.WriteAllBytes(Path.Combine(root, "identity-public.json"), JsonSerializer.SerializeToUtf8Bytes(new {
                key_id = identity.KeyId, executor_id = executor, public_key_hex = identity.PublicKeyHex, fingerprint = identity.Fingerprint }));
            MakePackage(root, Environment.GetEnvironmentVariable("KEYFRAME_CI_PROMPT_NEWLINES") != "LF");
            var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ComfyUI");
            Directory.CreateDirectory(config);
            File.WriteAllBytes(Path.Combine(config, "config.json"), JsonSerializer.SerializeToUtf8Bytes(new { basePath = Path.Combine(root, "comfy") }));
            return;
        }
        var token = Environment.GetEnvironmentVariable("KEYFRAME_CI_BEARER")!;
        var tokenStore = new CredentialManagerTokenStore("PicotooPet.CI.Keyframe/" + Guid.NewGuid().ToString("N"));
        tokenStore.Save(token);
        await using var session = new ControlCenterSession(tokenStore, new DesktopSettingsStore(Path.Combine(root, "settings.json")),
            new SafeFileLogger(Path.Combine(root, "session.log")), new ConnectionStateStore(), new CapabilityStateStore(), new TaskStateStore());
        typeof(ControlCenterSession).GetField("_macBaseUrl", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, "http://127.0.0.1:18771/");
        try
        {
            var package = Path.Combine(root, "synthetic.zip");
            var sha = FrozenKeyframeResearchPackage.Hash(File.ReadAllBytes(package));
            await Denied(() => session.ImportKeyframeResearchPackageAsync(package, new string('a', 64), CancellationToken.None));
            var receipt = await session.ImportKeyframeResearchPackageAsync(package, sha, CancellationToken.None);
            Check(receipt.GetProperty("approval_status").GetString() == "Pending", "import cannot auto approve");
            await Denied(() => session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
            Check(!File.Exists(Path.Combine(root, "simulated-post-count.txt")), "pending cannot render");
            using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:18771/") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/approvals/" + receipt.GetProperty("approval_id").GetString() + "/decision");
            request.Headers.Add("Idempotency-Key", "cpu-fixture-explicit-owner");
            request.Content = JsonContent.Create(new { decision = "approve", request_digest = receipt.GetProperty("request_digest").GetString(), reason = "Synthetic CPU-only test; no GPU" });
            using var approved = await http.SendAsync(request);
            Check(approved.IsSuccessStatusCode, "real approval center endpoint");
            if (mode == "run-revoke")
            {
                File.WriteAllText(Path.Combine(root, "revoke-on-queue.json"), receipt.GetRawText());
                await Denied(() => session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
                Check(File.Exists(Path.Combine(root, "revocation-triggered.txt")), "revocation must occur during queue check");
                Check(!File.Exists(Path.Combine(root, "simulated-post-count.txt")), "revoked-during-queue must never submit");
                return;
            }
            File.WriteAllText(Path.Combine(root, "occupied"), "other GPU task");
            await Denied(() => session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
            File.Delete(Path.Combine(root, "occupied"));
            Check(!File.Exists(Path.Combine(root, "simulated-post-count.txt")), "occupied queue cannot POST");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            // 04. A lasting lock must time out, and cancellation must release
            //     the waiter without claiming, signing or submitting anything.
            using (var held = journal.AcquireGpu())
            {
                using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                var wasCancelled = false;
                try { using var unexpected = await journal.AcquireGpuForResearchAsync(cancelled.Token); }
                catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { wasCancelled = true; }
                Check(wasCancelled, "pre-claim lock wait is cancellable");
                var timedOut = false;
                try { await session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None); }
                catch (ProductionWorkerException error) when (error.Code == "KEYFRAME_PRECLAIM_GPU_WAIT_TIMEOUT")
                {
                    timedOut = error.LockName == "gpu.lock" && error.IsFileLockContention;
                }
                Check(timedOut, "persistent lock must have a typed pre-claim timeout");
            }
            var untouched = await session.ReadImportedKeyframeResearchAsync(CancellationToken.None);
            Check(untouched.GetProperty("tasks").EnumerateArray().All(t =>
                t.GetProperty("status").GetString() == "Pending" && t.GetProperty("attempt_count").GetInt32() == 0),
                "contention must not consume any task attempt");
            Check(journal.Pending().Count == 0 && !File.Exists(Path.Combine(root, "simulated-post-count.txt")),
                "contention leaves no reservation or POST");
            var permit = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "three-shot-acceptance.json");
            var armed = permit + ".armed";
            File.WriteAllText(permit, "{\"mode\":\"allow_ltx_batch\",\"unrelated_batch\":true}");
            File.WriteAllText(armed, "HOLD");
            var before = File.ReadAllBytes(permit); var beforeArmed = File.ReadAllBytes(armed);
            // 02. Reproduce a competing process before the public research entry.
            //     Unlike the indefinitely held negative above, this lock is temporary.
            using var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--keyframe-http-entry", "hold-gpu" },
            }) ?? throw new InvalidOperationException("KEYFRAME_CONTENTION_HOLDER_START_FAILED");
            using var holderDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                while (!File.Exists(Path.Combine(root, "contention-ready")))
                {
                    Check(!holder.HasExited, "second process must hold the shared GPU lock");
                    await Task.Delay(20, holderDeadline.Token);
                }
                File.WriteAllText(Path.Combine(root, "contention-start"), "execute");
                var result = await session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None);
                Check(result.GetProperty("tasks").EnumerateArray().All(t => t.GetProperty("status").GetString() == "Succeeded"), "four real Core completions");
                await holder.WaitForExitAsync(holderDeadline.Token);
                Check(holder.ExitCode == 0, "temporary lock holder exited cleanly");
                Console.WriteLine("KEYFRAME_CROSS_PROCESS_CONTENTION=PASS");
            }
            finally
            {
                // 03. Only the disposable CI test process; never the installed Worker.
                if (!holder.HasExited)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    await holder.WaitForExitAsync(cleanup.Token);
                }
            }
            Check(File.ReadAllBytes(permit).SequenceEqual(before) && File.ReadAllBytes(armed).SequenceEqual(beforeArmed), "LTX permit/HOLD unchanged");
            var outputs = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research", "keyframes", sha);
            foreach (var task in FrozenKeyframeResearchPackage.TaskIds)
            {
                var png = Path.Combine(outputs, task + ".png");
                using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(outputs, task + ".json")));
                Check(record.RootElement.GetProperty("task_id").GetString() == task
                    && record.RootElement.GetProperty("png_sha256").GetString() == FrozenKeyframeResearchPackage.Hash(File.ReadAllBytes(png)), "original PNG identity/hash/task mapping");
            }
            await session.ImportKeyframeResearchPackageAsync(package, sha, CancellationToken.None);
            await session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None);
            Check(File.ReadAllText(Path.Combine(root, "simulated-post-count.txt")) == "4", "reimport never resets attempts");
            using var raw = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(ProductionSubmissionJournal.DefaultRoot,
                "research", "packages", sha, "workflows", "A_27183.json")));
            var history = JsonNode.Parse(await http.GetStringAsync("http://127.0.0.1:8188/history/cpu-only-1"))!.AsObject();
            var badGraph = JsonNode.Parse(raw.RootElement.GetRawText())!.AsObject();
            badGraph["4"]!["inputs"]!["prompt"] = "WRONG_TASK";
            void MustReject(Action action)
            {
                var rejected = false;
                try { action(); } catch (InvalidDataException) { rejected = true; } catch (IOException) { rejected = true; }
                Check(rejected, "PNG identity/escape/duplicate must fail closed");
            }
            string Collect(JsonObject body, JsonElement graph) => KeyframeResearchPngCollector.Collect(body,
                "cpu-only-1", graph, Path.Combine(root, "comfy", "output"), Path.Combine(root, "isolated-negative"),
                sha, receipt.GetProperty("job_id").GetString()!, "A_27183", "a".PadLeft(64, 'a'));
            MustReject(() => Collect(history, JsonSerializer.SerializeToElement(badGraph)));
            var escaped = history.DeepClone().AsObject();
            escaped["cpu-only-1"]!["outputs"]!["27"]!["images"]![0]!["subfolder"] = "../../production";
            MustReject(() => Collect(escaped, raw.RootElement));
            Check(!Directory.Exists(Path.Combine(root, "isolated-negative")), "rejected PNG cannot publish output");
            Console.WriteLine("KEYFRAME_PUBLIC_SESSION_ENTRY=PASS;REAL_CORE_SIGNER_APPROVAL=PASS;ORIGINAL_PNG_COLLECTION=4;REAL_GPU_POST=0");
        }
        finally { tokenStore.Delete(); }
    }

    internal static void MakePackage(string root, bool crlf = true)
    {
        var input = Path.Combine(root, "comfy", "input"); Directory.CreateDirectory(input);
        Directory.CreateDirectory(Path.Combine(root, "comfy", "output"));
        var models = Path.Combine(root, "comfy", "models", "diffusion_models"); Directory.CreateDirectory(models);
        File.WriteAllText(Path.Combine(models, "qwen.safetensors"), "CPU-MODEL");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        using var zip = ZipFile.Open(Path.Combine(root, "synthetic.zip"), ZipArchiveMode.Create);
        void Add(string name, byte[] bytes) { using var stream = zip.CreateEntry(name).Open(); stream.Write(bytes); }
        void Text(string name, string value) => Add(name, Encoding.UTF8.GetBytes(value));
        string Hash(string value) => FrozenKeyframeResearchPackage.Hash(Encoding.UTF8.GetBytes(value));
        Add("assets/C8B.png", png);
        string Prompt(string arm) => "POS-" + arm + "\n  retain spaces\nretain\ttab\nUTF8 café\nfinal line ";
        string FilePrompt(string text) => crlf ? text.Replace("\n", "\r\n", StringComparison.Ordinal) : text;
        Text("prompts/negative.txt", FilePrompt("NEG\nretain negative "));
        Text("prompts/A.txt", FilePrompt(Prompt("A"))); Text("prompts/B.txt", FilePrompt(Prompt("B")));
        Text("MODEL_IDENTITIES.json", JsonSerializer.Serialize(new[] { new { path = "qwen.safetensors", sha256 = Hash("CPU-MODEL") } }));
        Text("APPROVAL_REQUEST.json", "{\"content_approval\":\"synthetic fixture only\"}");
        foreach (var id in FrozenKeyframeResearchPackage.TaskIds)
        {
            var positive = Prompt(id[..1]);
            var seed = int.Parse(id.Split('_')[1], System.Globalization.CultureInfo.InvariantCulture);
            var graph = JsonSerializer.Serialize(new Dictionary<string, object> {
                ["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = "qwen.safetensors" } },
                ["4"] = new { class_type = "TextEncodeQwenImageEditPlus", inputs = new { prompt = positive } },
                ["5"] = new { class_type = "TextEncodeQwenImageEditPlus", inputs = new { prompt = "NEG\nretain negative " } },
                ["100"] = new { class_type = "LoadImage", inputs = new { image = "C8B.png" } },
                ["25"] = new { class_type = "KSampler", inputs = new { seed, steps = 4, cfg = 1.0, denoise = 1.0, sampler_name = "euler", scheduler = "simple" } },
                ["27"] = new { class_type = "SaveImage", inputs = new { filename_prefix = "PicotooPet_Research/CPU/" + id } },
            });
            Text("workflows/" + id + ".json", graph);
            Text("tasks/" + id + ".json", JsonSerializer.Serialize(new {
                task_id = id, seed, workflow_sha256 = Hash(graph), positive_prompt_file = "prompts/" + id[0] + ".txt",
                positive_prompt_sha256 = Hash(positive), negative_prompt_sha256 = Hash("NEG\nretain negative "), asset_path = "assets/C8B.png",
                asset_sha256 = FrozenKeyframeResearchPackage.Hash(png), controls = new { negative_prompt_file = "prompts/negative.txt" } }));
        }
    }
    private static void Check(bool value, string message) => RecoveryTests.Assert(value, message);
    private static async Task Denied(Func<Task<JsonElement>> action)
    {
        try { await action(); } catch (Exception error) when (error is not OutOfMemoryException) { return; }
        throw new InvalidOperationException("Expected closed research path");
    }
}
