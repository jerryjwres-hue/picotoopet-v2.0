using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services.ProductionReference;
using PicotooPet.Desktop.Core.Networking;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Core.Security;

namespace PicotooPet.Desktop.Services;

/// <summary>One deliberate local operator action; not a Goal or renderer entry.</summary>
internal static class DelegatedWanConfigurationCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            // 01. Stop is local and permission-reducing. An active permit
            //     prevents mutation; no automatic retry or force-close.
            if (args.Length == 1 && args[0] == "--p0-disable-delegated-wan")
            {
                P0ThreeShotAcceptanceGate.DisableDelegatedWanAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
                Console.Out.WriteLine("DELEGATED_WAN_CONFIGURATION=HOLD");
                return 0;
            }
            if (args.Length == 3 && args[0] == "--p0-disable-scoped-wan")
            {
                P0ThreeShotAcceptanceGate.DisableScopedWanAtPath(args[1], args[2], P0ThreeShotAcceptanceGate.DefaultPath);
                Console.Out.WriteLine("SCOPED_WAN_CONFIGURATION=HOLD");
                return 0;
            }
            var scoped = args.Length == 3 && args[0] == "--p0-enable-scoped-wan";
            var recovering = args.Length == 4 && args[0] == "--p0-reconcile-rejected-wan";
            if (!scoped && !recovering && (args.Length != 3 || args[0] != "--p0-enable-delegated-wan"))
                throw new ProductionWorkerException("DELEGATED_WAN_CONFIGURATION_INVALID");

            // 02. Only use the existing paired Core endpoint and device
            //     credential store. No URL, bearer or path arguments.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PicotooPetV2", "Desktop");
            var settings = await new DesktopSettingsStore(Path.Combine(root, "settings.json"))
                .LoadAsync(ct).ConfigureAwait(false);
            if (!Uri.TryCreate(settings.MacBaseUrl, UriKind.Absolute, out var uri)
                || !SecureCoreEndpoint.IsAllowed(uri))
                throw new ProductionWorkerException("DELEGATED_WAN_CORE_UNAVAILABLE");
            var token = new CredentialManagerTokenStore().Read();
            if (string.IsNullOrWhiteSpace(token))
                throw new ProductionWorkerException("DELEGATED_WAN_CORE_UNAVAILABLE");
            await using var client = MacCoreProductionClient.Create(MacCoreClientOptions.CreateDefault(uri, token));

            if (recovering)
            {
                await ReconcileRejectedAsync(client, root, args[1], args[2], args[3], ct).ConfigureAwait(false);
                Console.Out.WriteLine("DELEGATED_WAN_REJECTION_RECONCILED=PREPARED; GPU_POST=0");
                return 0;
            }

            if (scoped)
            {
                await P0ThreeShotAcceptanceGate.EnableScopedWanAtPathAsync(args[1], args[2],
                    P0ThreeShotAcceptanceGate.DefaultPath,
                    new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot),
                    cancellation => client.GetScopedWanAdmissionAsync(args[1], cancellation),
                    ct).ConfigureAwait(false);
                Console.Out.WriteLine("SCOPED_WAN_CONFIGURATION=EXACT_ONE_PRODUCTION; GPU_POST=0");
                return 0;
            }
            // 03. Core must independently confirm the actual standing grant
            //     for the exact already-frozen job. No claim/POST/approval.
            await P0ThreeShotAcceptanceGate.EnableDelegatedWanAtPathAsync(args[1], args[2],
                P0ThreeShotAcceptanceGate.DefaultPath,
                new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot),
                cancellation => client.GetDelegatedWanAdmissionAsync(args[1], cancellation),
                ct).ConfigureAwait(false);
            Console.Out.WriteLine("DELEGATED_WAN_CONFIGURATION=ENABLED");
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // 04. Only closed diagnostics. Never print bearer, response,
            //     source paths, or free-text exceptions to the agent.
            var code = error is ProductionWorkerException worker ? worker.Code : "DELEGATED_WAN_CONFIGURATION_FAILED";
            Console.Error.WriteLine(code);
            return 2;
        }
    }

    // 04. Import a historical rejection only from the trusted local operator
    //     host. This is reconstruction from logs, NOT a captured HTTP receipt.
    //     No Core mutation or GPU action; normal signed claim still follows.
    private static async Task ReconcileRejectedAsync(MacCoreProductionClient client, string desktopRoot,
        string jobId, string digest, string rendererLogPath, CancellationToken ct)
    {
        if (!Guid.TryParseExact(jobId, "D", out var id) || id == Guid.Empty || id.ToString("D") != jobId
            || digest.Length != 64 || !digest.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
        using var gpu = journal.AcquireGpu();
        using var hold = P0ThreeShotAcceptanceGate.RequireRecoveryHoldAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
        var executor = ProductionExecutionService.NormalizeExecutorId($"windows-production-{Environment.MachineName}");
        _ = WorkerLocalPairing.Require(executor);
        var job = await client.GetJobAsync(jobId, ct).ConfigureAwait(false);
        var plan = await client.GetPlanAsync(jobId, ct).ConfigureAwait(false);
        var proof = await client.GetDelegatedWanAdmissionAsync(jobId, ct).ConfigureAwait(false);
        if (job.ProductionJobId != jobId || job.PlanDigest != digest
            || job.Status is not ("Claimed" or "Rendering") || job.LeaseExecutorId != executor
            || job.LeaseExpiresAt is not { } expiry || expiry > DateTimeOffset.UtcNow
            || proof.SchemaVersion != "delegated_wan_admission.v1" || proof.ProductionJobId != jobId
            || proof.PlanDigest != digest || plan.SchemaVersion != "1.1" || plan.ProductionJobId != jobId
            || plan.Tasks.Length != 3 || Convert.ToHexStringLower(SHA256.HashData(
                CanonicalJson.Serialize(JsonSerializer.SerializeToNode(plan)!))) != digest)
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        ProductionExecutionService.ValidateV11FrozenReferenceIdentities(jobId, plan);
        var first = plan.Tasks.OrderBy(t => t.Order).First();
        var pending = journal.Pending();
        if (first.Order != 1 || first.ReferenceAsset is null || pending.Count != 1)
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        var marker = pending[0];
        if (marker != new ProductionSubmission(jobId, first.ProductionTaskId, digest, marker.GraphDigest, "Submitting", null)
            || plan.Tasks.Any(t => t.ProductionTaskId != marker.TaskId && journal.Read(jobId, t.ProductionTaskId) is not null))
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");

        // 05. Verify the exact historical graph and the corrected live input
        //     namespace. Never infer rejection just from empty history.
        var data = ProductionLocalEnvironment.ResolveComfyDataRoot();
        var input = Path.Combine(data, "input");
        var output = ProductionLocalEnvironment.ResolveComfyOutputRoot();
        var snapshot = new ProductionPreflightSnapshot(true, "reconciliation", data, input, output, null, []);
        var relative = ProductionReferenceSnapshotStore.RelativePathFor(first, digest);
        var graph = ProductionExecutionService.BuildPrompt(jobId, first, snapshot, relative);
        if (ProductionSubmissionJournal.GraphDigest(graph) != marker.GraphDigest)
            throw new ProductionWorkerException("MEDIA_SUBMISSION_IDENTITY_CONFLICT");
        var workerLog = ReadEvidence(Path.Combine(desktopRoot, "logs", "media-worker.log"));
        var serverLog = ReadEvidence(rendererLogPath);
        var evidence = RequireHistoricalRejection(marker, relative, journal.LastWriteUtc(marker, gpu), workerLog, serverLog);
        await using var comfy = ComfyProductionClient.Create();
        foreach (var task in plan.Tasks)
        {
            var reference = task.ReferenceAsset ?? throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
            await comfy.VerifyInputAsync(ProductionReferenceSnapshotStore.RelativePathFor(task, digest),
                reference.Sha256, reference.Bytes, ct).ConfigureAwait(false);
        }
        using var reconciler = ComfyPromptReconciler.Create();
        if (await reconciler.FindExactAsync(marker.GraphDigest, ct).ConfigureAwait(false) is not null)
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        var queue = await comfy.GetQueueAsync(ct).ConfigureAwait(false);
        if (queue["queue_running"] is not System.Text.Json.Nodes.JsonArray running || running.Count != 0
            || queue["queue_pending"] is not System.Text.Json.Nodes.JsonArray waiting || waiting.Count != 0)
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        var prefix = ProductionExecutionService.BuildFilenamePrefix(jobId, first).Replace('/', Path.DirectorySeparatorChar);
        var outputPrefix = Path.Combine(output, prefix);
        var directory = Path.GetDirectoryName(outputPrefix)!;
        ProductionLocalEnvironment.AssertNoLinkEscape(output, directory);
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory,
                Path.GetFileName(outputPrefix) + "*").Any())
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        var current = await client.GetDelegatedWanAdmissionAsync(jobId, ct).ConfigureAwait(false);
        if (current != proof) throw new ProductionWorkerException("DELEGATED_WAN_ADMISSION_REQUIRED");
        ct.ThrowIfCancellationRequested();
        journal.RecordRejectedBeforeEnqueue(marker, evidence, "local_operator_log_reconciliation_v1", gpu);
    }

    private static string ReadEvidence(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !ProductionLocalEnvironment.IsOrdinaryFile(path))
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > 32 * 1024 * 1024)
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    internal static string RequireHistoricalRejection(ProductionSubmission marker, string relativePath,
        DateTimeOffset markerWritten, string workerLog, string rendererLog)
    {
        // 06. Match the last exact job observation and its immediate error.
        //     A raw 400 without the same renderer validation block is denied.
        var lines = workerLog.Replace("\r\n", "\n").Split('\n');
        var subject = $"P0_SHOT_METRIC job={marker.JobId} task={marker.TaskId} ";
        var index = Array.FindLastIndex(lines, line => line.Contains(subject, StringComparison.Ordinal));
        if (index < 0 || index + 1 >= lines.Length
            || !lines[index].Contains(subject + "attempts_at_claim=1 known_prompt=False ", StringComparison.Ordinal)
            || !lines[index].EndsWith(" result=TRANSPORT_UNCERTAIN visual_quality=UNVERIFIED", StringComparison.Ordinal)
            || !lines[index + 1].EndsWith(" | HttpRequestException: COMFY_HTTP_ERROR:400", StringComparison.Ordinal)
            || !lines[index + 1].Contains("P0 journal 恢复失败，禁止调度新 GPU 作业", StringComparison.Ordinal)
            || !DateTimeOffset.TryParse(lines[index].Split('\t')[0], out var observed)
            || !DateTimeOffset.TryParse(lines[index + 1].Split('\t')[0], out var rejected)
            || observed < markerWritten.AddSeconds(-2) || observed - markerWritten > TimeSpan.FromMinutes(20)
            || rejected < observed || rejected - observed > TimeSpan.FromSeconds(5))
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        var normalized = rendererLog.Replace('\\', '/');
        var last = normalized.LastIndexOf("got prompt", StringComparison.Ordinal);
        var block = last >= 0 ? normalized[last..] : "";
        if (!block.Contains("Failed to validate prompt", StringComparison.Ordinal)
            || !block.Contains("Invalid image file: " + relativePath, StringComparison.Ordinal)
            || !block.Contains("Output will be ignored", StringComparison.Ordinal)
            || !block.Contains("invalid prompt:", StringComparison.Ordinal)
            || !block.Contains("prompt_outputs_failed_validation", StringComparison.Ordinal)
            || block.Contains("Prompt executed", StringComparison.OrdinalIgnoreCase))
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        return ProductionSubmissionJournal.Hash(string.Join("\n", "picotoopet.wan.legacy-rejection.v1",
            marker.JobId, marker.TaskId, marker.PlanDigest, marker.GraphDigest,
            ProductionSubmissionJournal.Hash(workerLog), ProductionSubmissionJournal.Hash(rendererLog)));
    }
}
