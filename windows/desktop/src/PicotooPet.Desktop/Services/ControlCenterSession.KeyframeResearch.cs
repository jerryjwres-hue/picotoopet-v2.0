using System.Text.Json;
using System.Text.Json.Nodes;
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

    public async Task<JsonElement> ImportWaitingDraftRoundAsync(string requestPath, CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var cache = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research", "packages");
            var package = await FrozenKeyframeResearchPackage.ImportWaitingAsync(requestPath, cache, ct).ConfigureAwait(false);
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

    // 05. Observe only the imported job and its four known journal records.
    //     Do not call Pending(), which may prune old settled records.
    public async Task<JsonElement> ReadImportedKeyframeOperatorStateAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var receipt = await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
            var job = receipt.GetProperty("job_id").GetString()!;
            if (receipt.GetProperty("package_sha256").GetString() != package.Sha256)
                throw KeyframeResearchRecovery.Invalid();
            var tasks = receipt.GetProperty("tasks").EnumerateArray().ToArray();
            var ids = package.Request.GetProperty("tasks").EnumerateArray()
                .Select(t => t.GetProperty("task_id").GetString()!).ToArray();
            if (!tasks.Select(t => t.GetProperty("task_id").GetString()).SequenceEqual(ids))
                throw KeyframeResearchRecovery.Invalid();
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            var markers = ids.Select(id => journal.Read(job, id)).ToArray();
            var unresolved = markers.Where(m => m is not null && m.Phase != "Settled").ToArray();
            var result = JsonNode.Parse(receipt.GetRawText())!.AsObject();
            var request = false; var complete = false;
            var continuation = receipt.TryGetProperty("continuation_candidate", out var candidate)
                && candidate.ValueKind == JsonValueKind.True && unresolved.Length == 0
                && tasks.Select((t,i) => t.GetProperty("status").GetString() == "Pending"
                    ? t.GetProperty("attempt_count").GetInt32() == 0 && markers[i] is null
                    : t.GetProperty("status").GetString() == "Succeeded" && t.GetProperty("attempt_count").GetInt32() == 1
                        && markers[i] is { IsKeyframeResearch: true, Phase: "Settled" }).All(ok => ok);
            if (unresolved.Length == 1 && unresolved[0] is { IsKeyframeResearch: true, Phase: "Submitted", PromptId: not null } marker)
            {
                request = receipt.TryGetProperty("recovery_request_task_id", out var target)
                    && target.ValueKind == JsonValueKind.String && target.GetString() == marker.TaskId;
                var directory = KeyframeResearchRecovery.DirectoryFor(
                    Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research"), package);
                var proposalPath = KeyframeResearchRecovery.ProposalFile(directory, marker.TaskId);
                var evidencePath = KeyframeResearchRecovery.EvidenceFile(directory, marker.TaskId);
                if (receipt.TryGetProperty("recovery_proposals", out var proposals))
                {
                    var matching = proposals.EnumerateArray().Where(p => p.GetProperty("task_id").GetString() == marker.TaskId
                        && p.GetProperty("prompt_id").GetString() == marker.PromptId).ToArray();
                    if (matching.Length > 1) throw KeyframeResearchRecovery.Invalid();
                    if (matching.Length == 1)
                    {
                        var remote = matching[0];
                        var approvalStatus = remote.GetProperty("approval_status").GetString();
                        var expired = remote.GetProperty("expired").GetBoolean();
                        result["recovery_approval_status"] = expired && approvalStatus == "Pending" ? "Expired" : approvalStatus;
                        foreach (var field in new[] { "recovery_approval_id", "history_kind", "png_sha256", "evidence_sha256", "prompt_id" })
                            result[field == "recovery_approval_id" ? field : "recovery_" + field] = remote.GetProperty(field).GetString();
                        if (File.Exists(proposalPath) && File.Exists(evidencePath))
                        {
                            var local = KeyframeResearchRecovery.ReadJson(proposalPath);
                            var evidence = KeyframeResearchRecovery.ReadJson(evidencePath);
                            var digest = WorkerWitnessEncoding.KeyframeRecoveryDigest(evidence);
                            var exact = local.GetProperty("recovery_approval_id").GetString() == remote.GetProperty("recovery_approval_id").GetString()
                                && local.GetProperty("recovery_request_digest").GetString() == remote.GetProperty("recovery_request_digest").GetString()
                                && digest == remote.GetProperty("evidence_sha256").GetString();
                            var task = tasks.Single(t => t.GetProperty("task_id").GetString() == marker.TaskId);
                            var alreadySettled = task.GetProperty("status").GetString() == "Succeeded"
                                && task.TryGetProperty("recovery_evidence_sha256", out var recovered)
                                && recovered.GetString() == digest;
                            complete = exact && approvalStatus == "Approved" && (!expired && request || alreadySettled);
                            if (exact) request = false;
                        }
                        if (expired || approvalStatus is "Rejected" or "Revoked") request = false;
                    }
                }
                result["recovery_task_id"] = marker.TaskId;
            }
            result["recovery_request_available"] = request;
            result["recovery_complete_available"] = complete;
            result["continuation_available"] = continuation;
            result["execution_blocked_by_recovery"] = unresolved.Length != 0 || continuation
                || tasks.Any(t => t.GetProperty("status").GetString() == "Running")
                || (package.IsWaitingDraft && tasks.Any(t => t.GetProperty("status").GetString() != "Pending"
                    || t.GetProperty("attempt_count").GetInt32() != 0));
            return JsonSerializer.SerializeToElement(result);
        }
        finally { _keyframeResearchAction.Release(); }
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
        var stage = "imported_job";
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var job = _keyframeResearchJob ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            stage = "gpu_lock";
            using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
            stage = "submitted_journal";
            var marker = KeyframeResearchRecovery.RequireSubmitted(job, journal);
            var researchRoot = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research");
            var directory = KeyframeResearchRecovery.DirectoryFor(researchRoot, package);
            stage = "output_root";
            var outputRoot = Path.Combine(ProductionLocalEnvironment.ResolveComfyDataRoot(), "output");
            stage = "core_scope";
            using var core = CreateWorkerChallengePreflightClient();
            var scope = await core.ReadKeyframeRecoveryScopeAsync(job, ct).ConfigureAwait(false);
            if (scope.GetProperty("job_id").GetString() != job || scope.GetProperty("task_id").GetString() != marker.TaskId)
                throw KeyframeResearchRecovery.Invalid();
            stage = "paired_key";
            var executor = ProductionExecutionService.NormalizeExecutorId("windows-production-" + Environment.MachineName);
            var pairing = WorkerLocalPairing.Require(executor);
            var key = ProtectedWorkerSigningKey.Open(WorkerLocalPairing.KeyRoot, executor, pairing.Fingerprint);
            var file = KeyframeResearchRecovery.EvidenceFile(directory, marker.TaskId);
            stage = "measure_sign";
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
            stage = "core_request";
            var proposal = await core.RequestKeyframeRecoveryAsync(job, evidence, ct).ConfigureAwait(false);
            // The approval identity is durable across process restarts; mutable
            // status is deliberately not part of this local immutable binding.
            stage = "archive_approval";
            using var parents = new WorkerKeyNamespace(directory);
            FrozenKeyframeResearchPackage.WriteNewOrMatch(KeyframeResearchRecovery.ProposalFile(directory, marker.TaskId),
                JsonSerializer.SerializeToUtf8Bytes(new {
                    recovery_approval_id = proposal.GetProperty("recovery_approval_id").GetString(),
                    recovery_request_digest = proposal.GetProperty("recovery_request_digest").GetString()
                }));
            return proposal;
        }
        catch (Exception error)
        {
            LogKeyframeRecoveryStop("request", stage, error);
            throw;
        }
        finally { _keyframeResearchAction.Release(); }
    }

    public async Task<JsonElement> CompleteImportedKeyframeRecoveryAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        var stage = "imported_job";
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var job = _keyframeResearchJob ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            stage = "gpu_lock";
            using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
            stage = "submitted_journal";
            var marker = KeyframeResearchRecovery.RequireSubmitted(job, journal);
            var researchRoot = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research");
            var directory = KeyframeResearchRecovery.DirectoryFor(researchRoot, package);
            stage = "read_archived_evidence";
            var evidence = KeyframeResearchRecovery.ReadJson(KeyframeResearchRecovery.EvidenceFile(directory, marker.TaskId));
            var proposal = KeyframeResearchRecovery.ReadJson(KeyframeResearchRecovery.ProposalFile(directory, marker.TaskId));
            stage = "remeasure";
            using var measured = KeyframeResearchRecovery.Measure(evidence, package, marker,
                Path.Combine(ProductionLocalEnvironment.ResolveComfyDataRoot(), "output"), researchRoot, null, journal, gpu, true);
            measured.RequireSameEvidence(evidence);
            // Prepare exact candidate bytes before the Core transaction. An
            // existing different file is a hard stop, not an overwrite.
            stage = "publish_candidate";
            KeyframeResearchPngCollector.Publish(measured.Png, researchRoot, package.Sha256, job, marker.TaskId,
                marker.PromptId!, marker.GraphDigest, true);
            stage = "core_complete";
            using var core = CreateWorkerChallengePreflightClient();
            var settled = await core.CompleteKeyframeRecoveryAsync(job, evidence, proposal, ct).ConfigureAwait(false);
            stage = "verify_receipt";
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
            stage = "settle_journal";
            FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(directory, marker.TaskId + ".recovery-settled.json"),
                JsonSerializer.SerializeToUtf8Bytes(task));
            measured.Dispose(); // Release the original journal read pin before its atomic state transition.
            if (journal.Read(job, marker.TaskId) != marker) throw KeyframeResearchRecovery.Invalid();
            journal.Save(marker with { Phase = "Settled" });
            return settled;
        }
        catch (Exception error)
        {
            LogKeyframeRecoveryStop("complete", stage, error);
            throw;
        }
        finally { _keyframeResearchAction.Release(); }
    }

    public async Task<JsonElement> RequestImportedKeyframeContinuationAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        var stage = "imported_job";
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            stage = "gpu_lock";
            using var gpu = await journal.AcquireGpuForResearchAsync(ct).ConfigureAwait(false);
            stage = "scope_and_journal";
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
            stage = "core_continuation";
            using var core = CreateWorkerChallengePreflightClient();
            return await core.RequestKeyframeContinuationAsync(receipt, ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            LogKeyframeRecoveryStop("continuation", stage, error);
            throw;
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
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            if (package.IsWaitingDraft)
            {
                await WaitingDraftExecutor.ExecuteAsync(core, package, receipt, WorkerLocalPairing.KeyRoot,
                    executor, pairing.Fingerprint, journal, ct).ConfigureAwait(false);
                return await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
            }
            await using var comfy = ComfyProductionClient.Create();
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

    // 06. Emit fixed stage names and bounded machine codes only. Never log
    //     arbitrary exception messages, paths, HTTP bodies or authentication.
    private void LogKeyframeRecoveryStop(string operation, string stage, Exception error)
    {
        var code = error is ProductionWorkerException worker ? worker.Code
            : error is InvalidDataException ? error.Message : "";
        // Keep the global secret redactor unchanged. Known public diagnostics
        // use short fixed aliases, not an encoding of arbitrary long strings.
        code = code switch
        {
            "KEYFRAME_PNG_IDENTITY_OR_HISTORY_INVALID" => "KF_PNG_OR_HISTORY_INVALID",
            "KEYFRAME_RECOVERY_LOCAL_EVIDENCE_INVALID" => "KF_RECOVERY_EVIDENCE_INVALID",
            "KEYFRAME_RECOVERY_HISTORY_JSON_INVALID" => "KF_HISTORY_JSON_INVALID",
            "WORKER_WITNESS_INVALID_OR_STALE" => "KF_WITNESS_INVALID",
            "CORE_CHALLENGE_OR_PREFLIGHT_UNEXPECTED_STATUS" => "KF_CORE_UNEXPECTED_STATUS",
            _ => code
        };
        if (code.Length > 39 || !(code.StartsWith("KEYFRAME_", StringComparison.Ordinal)
                || code.StartsWith("KF_", StringComparison.Ordinal)
                || code.StartsWith("CORE_", StringComparison.Ordinal) || code.StartsWith("MEDIA_", StringComparison.Ordinal))
            || !code.All(ch => ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            code = "UNCLASSIFIED";
        _logger.Info($"KEYFRAME_RECOVERY_STOPPED operation={operation} stage={stage} code={code} exception_type={error.GetType().Name} hresult={error.HResult:X8}");
    }

    // Existing WPF paired session and approval center, not a second host or CLI.
    // This creates ONLY a Pending resource approval. No Worker/GPU starts here.
    public async Task<JsonElement> RequestKeyframeResearchAuthorizationAsync(JsonElement frozenScope, CancellationToken ct)
    {
        using var client = CreateWorkerChallengePreflightClient();
        return await client.RegisterKeyframeResearchAsync(frozenScope, ct).ConfigureAwait(false);
    }
}
