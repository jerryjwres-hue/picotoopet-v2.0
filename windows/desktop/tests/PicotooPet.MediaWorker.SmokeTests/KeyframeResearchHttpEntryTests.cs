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
        if (Environment.GetEnvironmentVariable("CI") != "true" || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("KEYFRAME_EPHEMERAL_CI") != "1"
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
            if (mode is "run-recovery-complete" or "run-recovery-legacy" or "run-recovery-legacy-bom"
                or "run-recovery-complete-runtime" or "run-recovery-legacy-bom-runtime")
            {
                // 16. Runtime cache markers must be tested in both full history
                //     and old BOM status/outputs recovery, without real user data.
                if (mode.EndsWith("-runtime", StringComparison.Ordinal))
                    File.WriteAllText(Path.Combine(root, "runtime-cache-marker"), "yes");
                await ExerciseRecoveryAsync(root, mode.Contains("-legacy", StringComparison.Ordinal),
                    mode.Contains("-bom", StringComparison.Ordinal), session, http, tokenStore, package, sha, receipt);
                return;
            }
            if (mode == "run-revoke")
            {
                File.WriteAllText(Path.Combine(root, "revoke-on-queue.json"), receipt.GetRawText());
                await Denied(() => session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
                Check(File.Exists(Path.Combine(root, "revocation-triggered.txt")), "revocation must occur during queue check");
                Check(!File.Exists(Path.Combine(root, "simulated-post-count.txt")), "revoked-during-queue must never submit");
                return;
            }
            // 05. Exercise the public renewal path, with the actual old grant
            //     approved first. The fixture clock leaves its bytes untouched.
            await Denied(() => session.RequestImportedKeyframeReauthorizationAsync(CancellationToken.None));
            var oldReceipt = await session.ReadImportedKeyframeResearchAsync(CancellationToken.None);
            File.WriteAllText(Path.Combine(root, "original-approval.json"), oldReceipt.GetRawText());
            File.WriteAllText(Path.Combine(root, "advance-approval-clock"), "advance");
            var expired = await session.ReadImportedKeyframeResearchAsync(CancellationToken.None);
            Check(expired.GetProperty("approval_expired").GetBoolean()
                && expired.GetProperty("reauthorization_eligible").GetBoolean(), "expired original grant is unused");
            var renewed = await session.RequestImportedKeyframeReauthorizationAsync(CancellationToken.None);
            Check(renewed.GetProperty("approval_status").GetString() == "Pending"
                && renewed.GetProperty("job_id").GetString() == receipt.GetProperty("job_id").GetString()
                && renewed.GetProperty("approval_id").GetString() != receipt.GetProperty("approval_id").GetString(),
                "new Pending approval on same job, not an automatic grant");
            await Denied(() => session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
            await Denied(() => session.RequestImportedKeyframeReauthorizationAsync(CancellationToken.None));
            Check(!File.Exists(Path.Combine(root, "simulated-post-count.txt")), "new Pending approval cannot render");
            using (var renewedRequest = new HttpRequestMessage(HttpMethod.Post,
                "api/v1/approvals/" + renewed.GetProperty("approval_id").GetString() + "/decision"))
            {
                renewedRequest.Headers.Add("Idempotency-Key", "cpu-fixture-renewed-owner");
                renewedRequest.Content = JsonContent.Create(new { decision = "approve",
                    request_digest = renewed.GetProperty("request_digest").GetString(),
                    reason = "Explicit CPU fixture reapproval of unchanged scope" });
                using var renewedDecision = await http.SendAsync(renewedRequest);
                Check(renewedDecision.IsSuccessStatusCode, "existing Approval Center approves only the fresh grant");
            }
            receipt = renewed;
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
            File.WriteAllText(permit, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}");
            File.WriteAllText(armed, "HOLD");
            var before = File.ReadAllBytes(permit); var beforeArmed = File.ReadAllBytes(armed);
            // 06. Start the actual native same-EXE background host, not a mock
            //     worker. The disposable CI profile has no production pairing.
            var desktopRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PicotooPetV2", "Desktop");
            var settingsPath = Path.Combine(desktopRoot, "settings.json");
            var nativeToken = new CredentialManagerTokenStore();
            Check(nativeToken.Read() is null && !File.Exists(settingsPath), "disposable CI profile required");
            var nativeExe = Path.GetFullPath(Path.Combine("windows", "desktop", "src", "PicotooPet.Desktop",
                "bin", "Release", "net10.0-windows10.0.19041.0", "Picotoo Pet AI.exe"));
            Check(File.Exists(nativeExe), "real shipping application build required");
            var nativeLog = Path.Combine(desktopRoot, "logs", "media-worker.log");
            int PollCount() => File.Exists(Path.Combine(root, "native-worker-polls"))
                ? File.ReadAllLines(Path.Combine(root, "native-worker-polls")).Length : 0;
            System.Diagnostics.Process? nativeWorker = null;
            try
            {
                nativeToken.Save(token);
                await new DesktopSettingsStore(settingsPath).SaveAsync(new DesktopSettings("http://127.0.0.1:18771/"), CancellationToken.None);
                nativeWorker = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(nativeExe)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    ArgumentList = { "--p0-media-worker" },
                }) ?? throw new InvalidOperationException("KEYFRAME_NATIVE_WORKER_START_FAILED");
                using (var ready = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                    while (PollCount() < 2)
                    {
                        Check(!nativeWorker.HasExited, "actual Worker must stay online");
                        await Task.Delay(100, ready.Token);
                    }
                File.WriteAllText(Path.Combine(root, "native-worker-active"), "yes");
            // 02. Reproduce a competing process before the public research entry.
            //     Unlike the indefinitely held negative above, this lock is temporary.
            using var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--keyframe-http-entry", "hold-gpu" },
            }) ?? throw new InvalidOperationException("KEYFRAME_CONTENTION_HOLDER_START_FAILED");
            using var holderDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                while (!File.Exists(Path.Combine(root, "contention-ready")))
                {
                    Check(!holder.HasExited, "second process must hold the shared GPU lock");
                    await Task.Delay(20, holderDeadline.Token);
                }
                File.WriteAllText(Path.Combine(root, "contention-start"), "execute");
                // 07. Click the actual WPF Task Center button on a native STA.
                await ExecuteThroughWpfAsync(session);
                var result = await session.ReadImportedKeyframeResearchAsync(CancellationToken.None);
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
                Check(!nativeWorker.HasExited, "background Worker survived the research execution");
                var priorPolls = PollCount();
                using (var resumed = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                    while (PollCount() <= priorPolls)
                    {
                        Check(!nativeWorker.HasExited, "background Worker must resume without restart");
                        await Task.Delay(100, resumed.Token);
                    }
            }
            finally
            {
                // 08. Only cooperative Exit of this disposable CI child.
                //     No production process, lock or user configuration is removed.
                try
                {
                    if (nativeWorker is not null && !nativeWorker.HasExited)
                    {
                        P0MediaWorkerHost.RequestExplicitStop();
                        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                        await nativeWorker.WaitForExitAsync(stopped.Token);
                    }
                    if (nativeWorker is not null)
                        Check(nativeWorker.ExitCode == 0, "native Worker cooperative Exit");
                }
                finally
                {
                    nativeWorker?.Dispose();
                    nativeToken.Delete();
                    if (File.Exists(settingsPath)) File.Delete(settingsPath);
                }
            }
            Check(File.Exists(nativeLog) && File.ReadAllText(nativeLog).Contains("P0_LOCAL_LOCK_BLOCKED lock=gpu.lock", StringComparison.Ordinal),
                "native background poll must actually encounter the held GPU lock");
            File.WriteAllText(Path.Combine(root, "native-worker-verified"), "poll blocked safely, resumed, exited");
            Console.WriteLine("KEYFRAME_NATIVE_WPF_WORKER_CONCURRENT=PASS");
            Check(File.ReadAllBytes(permit).SequenceEqual(before) && File.ReadAllBytes(armed).SequenceEqual(beforeArmed), "LTX permit/HOLD unchanged");
            var outputs = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research", "keyframes", sha);
            foreach (var task in FrozenKeyframeResearchPackage.TaskIds)
            {
                // 09. Preserve the complete renderer response on disk before
                //     collection; a later renderer restart must not erase it.
                var historyPath = Path.Combine(outputs, task + ".history.json");
                Check(File.Exists(historyPath), "complete Comfy history must be retained");
                using var archived = JsonDocument.Parse(File.ReadAllBytes(historyPath));
                var recordedRun = archived.RootElement.EnumerateObject().Single().Value;
                Check(recordedRun.GetProperty("prompt")[2].ValueKind == JsonValueKind.Object
                    && recordedRun.GetProperty("status").GetProperty("completed").GetBoolean(),
                    "retained history includes real graph and terminal status");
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
                sha, receipt.GetProperty("job_id").GetString()!, "A_27183", "a".PadLeft(64, 'a'),
                 FrozenKeyframeResearchPackage.Hash(File.ReadAllBytes(Path.Combine(root, "comfy", "input", "C8B.png"))));
            MustReject(() => Collect(history, JsonSerializer.SerializeToElement(badGraph)));
            var escaped = history.DeepClone().AsObject();
            escaped["cpu-only-1"]!["outputs"]!["27"]!["images"]![0]!["subfolder"] = "../../production";
            MustReject(() => Collect(escaped, raw.RootElement));
            Check(!Directory.Exists(Path.Combine(root, "isolated-negative")), "rejected PNG cannot publish output");
            Console.WriteLine("KEYFRAME_PUBLIC_SESSION_ENTRY=PASS;REAL_CORE_SIGNER_APPROVAL=PASS;ORIGINAL_PNG_COLLECTION=4;REAL_GPU_POST=0");
        }
        finally { tokenStore.Delete(); }
    }

    // 10. Actual signed Core attempt, original PNG and interrupted collection.
    //     Reflection keeps this RED test compiling before the public entries exist.
    private static async Task ExerciseRecoveryAsync(string root, bool legacy, bool legacyBom, ControlCenterSession session,
        HttpClient http, CredentialManagerTokenStore tokenStore, string package, string sha, JsonElement initial)
    {
        if (legacy) File.WriteAllText(Path.Combine(root, "legacy-fixture"), "yes");
        File.WriteAllText(Path.Combine(root, "block-first-finish"), "yes");
        var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
        await Denied(() => session.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
        Check(File.Exists(Path.Combine(root, "initial-finish-blocked")),
            "original PNG with renderer cache annotation must pass strict collection before finish is interrupted");
        Check(File.ReadAllText(Path.Combine(root, "simulated-post-count.txt")) == "1", "one original CPU PNG only");
        var marker = journal.Pending().Single();
        Check(marker.IsKeyframeResearch && marker.Phase == "Submitted" && marker.TaskId == "A_27183",
            "durable original Submitted marker");
        var resultRoot = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research", "keyframes", sha);
        var history = Path.Combine(resultRoot, "A_27183.history.json");
        Check(File.Exists(history), "original terminal history must be durable before failure");
        string? legacyPath = null;
        byte[]? legacyOriginalBytes = null;
        if (legacy)
        {
            var source = JsonNode.Parse(File.ReadAllBytes(history))![marker.PromptId!]!.AsObject();
            // Disposable fixture ONLY: reproduce the historical partial export.
            legacyPath = Path.Combine(root, "legacy-status-outputs.json");
            // 14. Windows PowerShell exports UTF-8 with an EF BB BF BOM.
            //     Preserve raw evidence bytes; only the parser may skip a BOM.
            File.WriteAllText(legacyPath, new JsonObject { ["status"] = source["status"]!.DeepClone(),
                ["outputs"] = source["outputs"]!.DeepClone() }.ToJsonString(
                    new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(legacyBom));
            legacyOriginalBytes = File.ReadAllBytes(legacyPath);
            Check(legacyOriginalBytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) == legacyBom,
                "fixture must reproduce the requested Windows export encoding");
            File.Delete(history);
        }
        File.WriteAllText(Path.Combine(root, "forget-first-history"), "yes");
        File.WriteAllText(Path.Combine(root, "advance-approval-clock"), "advance");
        var originalPath = Path.Combine(root, "comfy", "output", "PicotooPet_Research", "CPU", "A_27183_00001_.png");
        var originalBytes = File.ReadAllBytes(originalPath);
        Check(originalBytes.SequenceEqual(File.ReadAllBytes(Path.Combine(resultRoot, "A_27183.png"))),
            "original image must remain byte identical");
        // 17. In the runtime legacy fixture reproduce the actual pre-collection
        //     incident: no published candidate or ordinary receipt exists yet.
        //     Remove only synthetic fixture copies, never the original output.
        if (legacy && File.Exists(Path.Combine(root, "runtime-cache-marker")))
        {
            File.Delete(Path.Combine(resultRoot, "A_27183.png"));
            File.Delete(Path.Combine(resultRoot, "A_27183.json"));
        }

        Task<JsonElement> Invoke(ControlCenterSession target, string name, params object?[] args)
        {
            var method = typeof(ControlCenterSession).GetMethod(name);
            Check(method is not null, "missing public recovery Session entry: " + name);
            return (Task<JsonElement>)method!.Invoke(target, args)!;
        }
        // New Session models application restart; only persisted state survives.
        await using var reopened = new ControlCenterSession(tokenStore,
            new DesktopSettingsStore(Path.Combine(root, "settings.json")),
            new SafeFileLogger(Path.Combine(root, "reopened-session.log")), new ConnectionStateStore(),
            new CapabilityStateStore(), new TaskStateStore());
        typeof(ControlCenterSession).GetField("_macBaseUrl", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(reopened, "http://127.0.0.1:18771/");
        var imported = await reopened.ImportKeyframeResearchPackageAsync(package, sha, CancellationToken.None);
        Check(imported.GetProperty("job_id").GetString() == initial.GetProperty("job_id").GetString(), "same original job");
        Task<JsonElement> Propose() => Invoke(reopened, "RequestImportedKeyframeRecoveryAsync", legacyPath, CancellationToken.None);
        Task<JsonElement> Complete(ControlCenterSession target) => Invoke(target, "CompleteImportedKeyframeRecoveryAsync", CancellationToken.None);
        await Denied(() => reopened.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
        // Corrupt only a disposable synthetic PNG, then restore exact bytes.
        File.WriteAllBytes(originalPath, [1, 2, 3]);
        try { await Denied(Propose); }
        finally { File.WriteAllBytes(originalPath, originalBytes); }
        // 11. Use the native page's actual collection request, not a direct
        //     Session call, for the successful proposal path.
        await RecoveryThroughWpfAsync(reopened, "ResearchRequestRecovery", legacyPath, "recovery_approval_status", "Pending");
        if (legacy)
        {
            var saved = File.ReadAllBytes(Path.Combine(resultRoot, "A_27183.recovery-history.json"));
            var signed = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(resultRoot, "A_27183.recovery-evidence.json")));
            Check(legacyOriginalBytes is not null && saved.SequenceEqual(legacyOriginalBytes)
                && File.ReadAllBytes(legacyPath!).SequenceEqual(legacyOriginalBytes),
                "archive and original must retain every byte, including any BOM");
            Check(signed.GetProperty("history_sha256").GetString() == FrozenKeyframeResearchPackage.Hash(saved),
                "approval binds raw original history bytes, not parsed or normalized JSON");
        }
        // 15. The preceding tampered-PNG denial must be diagnosable without
        //     printing a path, token, raw Core response or evidence body.
        var diagnosticPath = Path.Combine(root, "reopened-session.log");
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            // The asynchronous logger keeps its writer open. A shared reader
            // must allow the writer's access as well as its own read.
            while (true)
            {
                if (File.Exists(diagnosticPath))
                {
                    using var stream = new FileStream(diagnosticPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    if (reader.ReadToEnd().Contains("KEYFRAME_RECOVERY_STOPPED operation=request stage=measure_sign code=KF_PNG_OR_HISTORY_INVALID",
                        StringComparison.Ordinal)) break;
                }
                await Task.Delay(50, deadline.Token);
            }
        }
        var proposal = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(resultRoot, "A_27183.recovery-approval.json")));
        Check(proposal.GetProperty("recovery_approval_id").GetString() is { Length: > 0 },
            "native proposal persists exact approval identity");
        await Denied(() => Complete(reopened));
        Check(File.ReadAllText(Path.Combine(root, "simulated-post-count.txt")) == "1", "proposal cannot render");
        async Task Approve(JsonElement grant, string idField, string digestField, string idempotency)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "api/v1/approvals/" + grant.GetProperty(idField).GetString() + "/decision");
            request.Headers.Add("Idempotency-Key", idempotency);
            request.Content = JsonContent.Create(new { decision = "approve", request_digest = grant.GetProperty(digestField).GetString(),
                reason = "Explicit disposable CPU-only result recovery review" });
            using var response = await http.SendAsync(request);
            Check(response.IsSuccessStatusCode, "existing Approval Center explicit decision");
        }
        await Approve(proposal, "recovery_approval_id", "recovery_request_digest", "cpu-recovery-owner");
        await Denied(() => Complete(reopened));
        Check(File.Exists(Path.Combine(root, "completion-response-lost")), "simulate lost Core success response");
        Check(journal.Pending().Single() == marker, "lost response cannot settle local uncertainty");
        // A second session reloads the durable proposal; no claim or render.
        await using var restarted = new ControlCenterSession(tokenStore,
            new DesktopSettingsStore(Path.Combine(root, "settings.json")),
            new SafeFileLogger(Path.Combine(root, "restarted-session.log")), new ConnectionStateStore(),
            new CapabilityStateStore(), new TaskStateStore());
        typeof(ControlCenterSession).GetField("_macBaseUrl", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(restarted, "http://127.0.0.1:18771/");
        await restarted.ImportKeyframeResearchPackageAsync(package, sha, CancellationToken.None);
        await RecoveryThroughWpfAsync(restarted, "ResearchCompleteRecovery", null, "status", "NeedsHuman");
        var settled = await restarted.ReadImportedKeyframeResearchAsync(CancellationToken.None);
        var first = settled.GetProperty("tasks")[0];
        Check(first.GetProperty("status").GetString() == "Succeeded" && first.GetProperty("attempt_count").GetInt32() == 1,
            "settle the original attempt only");
        Check(first.GetProperty("recovery_provenance").GetString() ==
            (legacy ? "OWNER_ACCEPTED_LEGACY_EVIDENCE" : "OWNER_ACCEPTED_COMPLETE_HISTORY"), "explicit recovery provenance");
        Check(journal.Pending().Count == 0 && journal.Read(marker.JobId, marker.TaskId)?.Phase == "Settled",
            "local journal settles only after exact Core confirmation");
        Check(File.ReadAllText(Path.Combine(root, "simulated-post-count.txt")) == "1", "zero recovery submissions");
        await RecoveryThroughWpfAsync(restarted, "ResearchContinue", null, "approval_status", "Pending");
        var remaining = await restarted.ReadImportedKeyframeResearchAsync(CancellationToken.None);
        Check(remaining.GetProperty("approval_status").GetString() == "Pending", "separate owner grant");
        await Denied(() => restarted.ExecuteImportedKeyframeResearchAsync(CancellationToken.None));
        await Approve(remaining, "approval_id", "request_digest", "cpu-continuation-owner");
        var completed = await restarted.ExecuteImportedKeyframeResearchAsync(CancellationToken.None);
        Check(completed.GetProperty("tasks").EnumerateArray().All(t =>
            t.GetProperty("status").GetString() == "Succeeded" && t.GetProperty("attempt_count").GetInt32() == 1),
            "four results, one attempt per task");
        Check(File.ReadAllText(Path.Combine(root, "simulated-post-count.txt")) == "4", "three additional CPU posts only");
        Check(originalBytes.SequenceEqual(File.ReadAllBytes(originalPath)), "original PNG never overwritten");
        if (legacy)
            Check(legacyOriginalBytes is not null && File.ReadAllBytes(legacyPath!).SequenceEqual(legacyOriginalBytes)
                && File.ReadAllBytes(Path.Combine(resultRoot, "A_27183.recovery-history.json")).SequenceEqual(legacyOriginalBytes),
                "restart and completion preserve raw legacy history including BOM");
        Console.WriteLine("KEYFRAME_RECOVERY_PUBLIC_SESSION=PASS;RECOVERY_POSTS=0;REAL_GPU_POST=0");
    }

    // 12. Native WPF recovery actions, with a real Core and real paired signer.
    //     The test fills the same read-only evidence path selected by the file
    //     dialog; it never supplies a fake hash or synthetic approval response.
    private static async Task RecoveryThroughWpfAsync(ControlCenterSession session, string actionName,
        string? legacyPath, string expectedField, string expectedValue)
    {
        var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    var page = new PicotooPet.Desktop.Views.Pages.TaskCenterPage
                    {
                        DataContext = new PicotooPet.Desktop.ViewModels.TaskCenterPageViewModel(session, session.Snapshot),
                    };
                    var refresh = (System.Windows.Controls.Button)page.FindName("ResearchRefresh");
                    var action = (System.Windows.Controls.Button)page.FindName(actionName);
                    var status = (System.Windows.Controls.TextBlock)page.FindName("ResearchStatus");
                    var import = (System.Windows.Controls.Button)page.FindName("ResearchImport");
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    async Task Click(System.Windows.Controls.Button button)
                    {
                        Check(button.IsEnabled, "native recovery control must be available: " + button.Name);
                        button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, button));
                        while (!import.IsEnabled) await Task.Delay(50, deadline.Token);
                    }
                    await Click(refresh);
                    if (legacyPath is not null)
                        ((System.Windows.Controls.TextBox)page.FindName("ResearchLegacyEvidencePath")).Text = legacyPath;
                    Check(!((System.Windows.Controls.Button)page.FindName("ResearchExecute")).IsEnabled,
                        "unresolved/recovered expired state cannot offer ordinary execution");
                    await Click(action);
                    var method = typeof(ControlCenterSession).GetMethod("ReadImportedKeyframeOperatorStateAsync");
                    Check(method is not null, "real read-only operator state entry");
                    var receipt = await (Task<JsonElement>)method!.Invoke(session, [CancellationToken.None])!;
                    Check(receipt.GetProperty(expectedField).GetString() == expectedValue,
                        "native action must update actual Core-backed operator state: " + expectedField);
                    Check(status.Text.Contains(expectedValue, StringComparison.Ordinal), "native receipt displays resulting state");
                    complete.TrySetResult(true);
                }
                catch (Exception error) { complete.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal); }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Check(thread.Join(TimeSpan.FromSeconds(5)), "native recovery dispatcher exited");
    }

    // 09. Native WPF click through the real page, ViewModel and Session.
    //     No replacement UI, injected renderer or private handler shortcut.
    private static async Task ExecuteThroughWpfAsync(ControlCenterSession session)
    {
        var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    var page = new PicotooPet.Desktop.Views.Pages.TaskCenterPage
                    {
                        DataContext = new PicotooPet.Desktop.ViewModels.TaskCenterPageViewModel(session, session.Snapshot),
                    };
                    var execute = (System.Windows.Controls.Button)page.FindName("ResearchExecute");
                    var status = (System.Windows.Controls.TextBlock)page.FindName("ResearchStatus");
                    // 13. Fresh observed receipt, then wait for action completion.
                    //     Execute must remain disabled after all tasks settle.
                    var refresh = (System.Windows.Controls.Button)page.FindName("ResearchRefresh");
                    var import = (System.Windows.Controls.Button)page.FindName("ResearchImport");
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                    refresh.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, refresh));
                    while (!import.IsEnabled) await Task.Delay(50, deadline.Token);
                    Check(execute.IsEnabled, "current approved receipt enables execution");
                    execute.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, execute));
                    Check(!execute.IsEnabled, "actual WPF execute button is disabled while running");
                    while (!import.IsEnabled) await Task.Delay(100, deadline.Token);
                    Check(FrozenKeyframeResearchPackage.TaskIds.All(id => status.Text.Contains(id + "=Succeeded", StringComparison.Ordinal)),
                        "actual WPF receipt must show all four completions");
                    complete.TrySetResult(true);
                }
                catch (Exception error) { complete.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal); }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(100));
        Check(thread.Join(TimeSpan.FromSeconds(5)), "native Task Center dispatcher exited");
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
