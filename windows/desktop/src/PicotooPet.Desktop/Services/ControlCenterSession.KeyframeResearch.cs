using System.Text.Json;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Services;

public sealed partial class ControlCenterSession
{
    private FrozenKeyframeResearchPackage? _keyframeResearchPackage;
    private string? _keyframeResearchJob;
    private readonly SemaphoreSlim _keyframeResearchAction = new(1, 1);

    // Explicit ZIP and independently supplied SHA, not a scan or automatic approval.
    // The Task Center C8B action supplies the already frozen SHA constant.
    public async Task<JsonElement> ImportKeyframeResearchPackageAsync(string path, string expectedPackageSha256, CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var cache = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research", "packages");
            var package = await FrozenKeyframeResearchPackage.ImportAsync(path, cache, expectedPackageSha256,
                FrozenKeyframeResearchPackage.C8BExperiment, ct).ConfigureAwait(false);
            var receipt = await RequestKeyframeResearchAuthorizationAsync(package.Request, ct).ConfigureAwait(false);
            _keyframeResearchPackage = package;
            _keyframeResearchJob = receipt.GetProperty("job_id").GetString();
            return receipt;
        }
        finally { _keyframeResearchAction.Release(); }
    }

    public async Task<JsonElement> ReadImportedKeyframeResearchAsync(CancellationToken ct)
    {
        var job = _keyframeResearchJob ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
        using var core = CreateWorkerChallengePreflightClient();
        return await core.GetKeyframeResearchAsync(job, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> RevokeImportedKeyframeResearchAsync(CancellationToken ct)
    {
        var receipt = await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
        using var core = CreateWorkerChallengePreflightClient();
        return await core.RevokeKeyframeResearchAsync(receipt, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> RequestImportedKeyframeReauthorizationAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            // 01. Exclude local execution while checking all prior journal evidence.
            //     No renderer, challenge, claim or POST to Comfy is called here.
            using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
            var receipt = await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
            var job = receipt.GetProperty("job_id").GetString()!;
            if (!receipt.TryGetProperty("reauthorization_eligible", out var eligible)
                || eligible.ValueKind != JsonValueKind.True
                || receipt.GetProperty("package_sha256").GetString() != package.Sha256)
                throw new ProductionWorkerException("KEYFRAME_REAUTHORIZATION_NOT_ELIGIBLE");
            var tasks = receipt.GetProperty("tasks").EnumerateArray().ToArray();
            var frozen = package.Request.GetProperty("tasks").EnumerateArray()
                .Select(t => t.GetProperty("task_id").GetString()).ToArray();
            if (!tasks.Select(t => t.GetProperty("task_id").GetString()).SequenceEqual(frozen)
                || journal.Pending().Count != 0
                || tasks.Any(t => t.GetProperty("status").GetString() != "Pending"
                    || t.GetProperty("attempt_count").GetInt32() != 0
                    || journal.Read(job, t.GetProperty("task_id").GetString()!) is not null))
                throw new ProductionWorkerException("KEYFRAME_PRIOR_ATTEMPT_UNCERTAIN");
            using var core = CreateWorkerChallengePreflightClient();
            // 02. Core rechecks the same scope in its own atomic transaction.
            //     A stale or lost response is not automatically retried.
            return await core.RequestKeyframeReauthorizationAsync(receipt, ct).ConfigureAwait(false);
        }
        finally { _keyframeResearchAction.Release(); }
    }

    // 03. Explicit collection-only recovery requests use the same action
    //     semaphore and actual shared GPU lock as the regular research path.
    public async Task<JsonElement> RequestImportedKeyframeRecoveryAsync(string? legacyHistoryPath, CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var job = _keyframeResearchJob ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
            var marker = KeyframeResearchRecovery.RequireSubmitted(job, journal);
            var researchRoot = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research");
            var directory = KeyframeResearchRecovery.DirectoryFor(researchRoot, package);
            var outputRoot = Path.Combine(ProductionLocalEnvironment.ResolveComfyDataRoot(), "output");
            using var core = CreateWorkerChallengePreflightClient();
            var scope = await core.ReadKeyframeRecoveryScopeAsync(job, ct).ConfigureAwait(false);
            if (scope.GetProperty("job_id").GetString() != job || scope.GetProperty("task_id").GetString() != marker.TaskId)
                throw KeyframeResearchRecovery.Invalid();
            var executor = ProductionExecutionService.NormalizeExecutorId("windows-production-" + Environment.MachineName);
            var pairing = WorkerLocalPairing.Require(executor);
            var key = ProtectedWorkerSigningKey.Open(WorkerLocalPairing.KeyRoot, executor, pairing.Fingerprint);
            var file = KeyframeResearchRecovery.EvidenceFile(directory, marker.TaskId);
            JsonElement evidence;
            if (File.Exists(file))
            {
                evidence = KeyframeResearchRecovery.ReadJson(file);
                if (evidence.GetProperty("worker_key_id").GetString() != key.Identity.KeyId
                    || evidence.GetProperty("production_attempt_id").GetString() != scope.GetProperty("production_attempt_id").GetString()
                    || evidence.GetProperty("admitted_witness_sha256").GetString() != scope.GetProperty("admitted_witness_sha256").GetString())
                    throw KeyframeResearchRecovery.Invalid();
                using var verified = KeyframeResearchRecovery.Measure(evidence, package, marker, outputRoot,
                    researchRoot, null, journal, gpu, true);
                verified.RequireSameEvidence(evidence);
            }
            else evidence = await key.MeasureAndSignKeyframeRecoveryAsync(scope, package, marker, outputRoot,
                researchRoot, legacyHistoryPath, journal, gpu, ct).ConfigureAwait(false);
            var proposal = await core.RequestKeyframeRecoveryAsync(job, evidence, ct).ConfigureAwait(false);
            // The approval identity is durable across process restarts; mutable
            // status is deliberately not part of this local immutable binding.
            using var parents = new WorkerKeyNamespace(directory);
            FrozenKeyframeResearchPackage.WriteNewOrMatch(KeyframeResearchRecovery.ProposalFile(directory, marker.TaskId),
                JsonSerializer.SerializeToUtf8Bytes(new {
                    recovery_approval_id = proposal.GetProperty("recovery_approval_id").GetString(),
                    recovery_request_digest = proposal.GetProperty("recovery_request_digest").GetString()
                }));
            return proposal;
        }
        finally { _keyframeResearchAction.Release(); }
    }

    public async Task<JsonElement> CompleteImportedKeyframeRecoveryAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var job = _keyframeResearchJob ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
            var marker = KeyframeResearchRecovery.RequireSubmitted(job, journal);
            var researchRoot = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research");
            var directory = KeyframeResearchRecovery.DirectoryFor(researchRoot, package);
            var evidence = KeyframeResearchRecovery.ReadJson(KeyframeResearchRecovery.EvidenceFile(directory, marker.TaskId));
            var proposal = KeyframeResearchRecovery.ReadJson(KeyframeResearchRecovery.ProposalFile(directory, marker.TaskId));
            using var measured = KeyframeResearchRecovery.Measure(evidence, package, marker,
                Path.Combine(ProductionLocalEnvironment.ResolveComfyDataRoot(), "output"), researchRoot, null, journal, gpu, true);
            measured.RequireSameEvidence(evidence);
            // Prepare exact candidate bytes before the Core transaction. An
            // existing different file is a hard stop, not an overwrite.
            KeyframeResearchPngCollector.Publish(measured.Png, researchRoot, package.Sha256, job, marker.TaskId,
                marker.PromptId!, marker.GraphDigest, true);
            using var core = CreateWorkerChallengePreflightClient();
            var settled = await core.CompleteKeyframeRecoveryAsync(job, evidence, proposal, ct).ConfigureAwait(false);
            var task = settled.GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("task_id").GetString() == marker.TaskId);
            var provenance = evidence.GetProperty("history_kind").GetString() == "legacy_status_outputs"
                ? "OWNER_ACCEPTED_LEGACY_EVIDENCE" : "OWNER_ACCEPTED_COMPLETE_HISTORY";
            if (settled.GetProperty("job_id").GetString() != job || settled.GetProperty("package_sha256").GetString() != package.Sha256
                || task.GetProperty("status").GetString() != "Succeeded" || task.GetProperty("attempt_count").GetInt32() != 1
                || task.GetProperty("prompt_id").GetString() != marker.PromptId || task.GetProperty("output_sha256").GetString() != measured.Png.Sha256
                || task.GetProperty("recovery_provenance").GetString() != provenance
                || task.GetProperty("recovery_evidence_sha256").GetString() != WorkerWitnessEncoding.KeyframeRecoveryDigest(evidence))
                throw KeyframeResearchRecovery.Invalid();
            // 04. A lost Core response leaves Submitted unchanged. Persist the
            //     exact settled task receipt before acknowledging locally.
            FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(directory, marker.TaskId + ".recovery-settled.json"),
                JsonSerializer.SerializeToUtf8Bytes(task));
            measured.Dispose(); // Release the original journal read pin before its atomic state transition.
            if (journal.Read(job, marker.TaskId) != marker) throw KeyframeResearchRecovery.Invalid();
            journal.Save(marker with { Phase = "Settled" });
            return settled;
        }
        finally { _keyframeResearchAction.Release(); }
    }

    public async Task<JsonElement> RequestImportedKeyframeContinuationAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
            var receipt = await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
            var job = receipt.GetProperty("job_id").GetString()!;
            if (receipt.GetProperty("package_sha256").GetString() != package.Sha256 || journal.Pending().Count != 0)
                throw KeyframeResearchRecovery.Invalid();
            var tasks = receipt.GetProperty("tasks").EnumerateArray().ToArray();
            if (!tasks.Select(t => t.GetProperty("task_id").GetString()).SequenceEqual(
                    package.Request.GetProperty("tasks").EnumerateArray().Select(t => t.GetProperty("task_id").GetString())))
                throw KeyframeResearchRecovery.Invalid();
            foreach (var task in tasks)
            {
                var id = task.GetProperty("task_id").GetString()!;
                var marker = journal.Read(job, id);
                if (task.GetProperty("status").GetString() == "Pending")
                {
                    if (task.GetProperty("attempt_count").GetInt32() != 0 || marker is not null) throw KeyframeResearchRecovery.Invalid();
                }
                else if (task.GetProperty("status").GetString() != "Succeeded" || task.GetProperty("attempt_count").GetInt32() != 1
                    || marker is not { IsKeyframeResearch: true, Phase: "Settled" }) throw KeyframeResearchRecovery.Invalid();
            }
            using var core = CreateWorkerChallengePreflightClient();
            return await core.RequestKeyframeContinuationAsync(receipt, ct).ConfigureAwait(false);
        }
        finally { _keyframeResearchAction.Release(); }
    }

    public async Task<JsonElement> ExecuteImportedKeyframeResearchAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var receipt = await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
            var executor = ProductionExecutionService.NormalizeExecutorId("windows-production-" + Environment.MachineName);
            var pairing = WorkerLocalPairing.Require(executor);
            using var core = CreateWorkerChallengePreflightClient();
            await using var comfy = ComfyProductionClient.Create();
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            await KeyframeResearchExecutor.ExecuteAsync(core, package, receipt, ProductionLocalEnvironment.ResolveComfyDataRoot(),
                Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research"), WorkerLocalPairing.KeyRoot,
                executor, pairing.Fingerprint, journal, comfy, ct).ConfigureAwait(false);
            return await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
        }
        catch (ProductionWorkerException error)
        {
            // 02. Keep exact lock diagnostics in the GUI's own sanitized log;
            //     the separate background Worker log is not this action's result.
            var code = error.Code.Length <= 96 && error.Code.All(ch => ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_')
                ? error.Code : "UNCLASSIFIED";
            _logger.Info($"KEYFRAME_EXECUTION_STOPPED code={code} lock={error.LockName ?? "none"} hresult={error.NativeHResult.GetValueOrDefault():X8}");
            throw;
        }
        catch (Exception error)
        {
            _logger.Info($"KEYFRAME_EXECUTION_STOPPED exception_type={error.GetType().Name}");
            throw;
        }
        finally { _keyframeResearchAction.Release(); }
    }

    // Existing WPF paired session and approval center, not a second host or CLI.
    // This creates ONLY a Pending resource approval. No Worker/GPU starts here.
    public async Task<JsonElement> RequestKeyframeResearchAuthorizationAsync(JsonElement frozenScope, CancellationToken ct)
    {
        using var client = CreateWorkerChallengePreflightClient();
        return await client.RegisterKeyframeResearchAsync(frozenScope, ct).ConfigureAwait(false);
    }
}
