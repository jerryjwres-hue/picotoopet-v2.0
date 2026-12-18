using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

internal sealed partial class CoreWorkerChallengeClient
{
    internal async Task<JsonElement> GetKeyframeResearchAsync(string job, CancellationToken ct)
    {
        using var result = await RequestAsync(HttpMethod.Get, KeyframeRoute(job), null, HttpStatusCode.OK, ct).ConfigureAwait(false);
        return result.RootElement.Clone();
    }

    internal async Task<JsonElement> RevokeKeyframeResearchAsync(JsonElement receipt, CancellationToken ct)
    {
        using var result = await PostAsync(KeyframeRoute(receipt.GetProperty("job_id").GetString()!) + "/revoke",
            new { request_digest = receipt.GetProperty("request_digest").GetString(), reason = "Owner revoked from existing Task Center" },
            HttpStatusCode.OK, ct).ConfigureAwait(false);
        return result.RootElement.Clone();
    }

    // 01. Ask Core for a fresh Pending grant; the Approval Center still owns consent.
    internal async Task<JsonElement> RequestKeyframeReauthorizationAsync(JsonElement receipt, CancellationToken ct)
    {
        using var result = await PostAsync(KeyframeRoute(receipt.GetProperty("job_id").GetString()!) + "/reauthorize",
            new { request_digest = receipt.GetProperty("request_digest").GetString(),
                  plan_digest = receipt.GetProperty("plan_digest").GetString() },
            HttpStatusCode.Created, ct).ConfigureAwait(false);
        return result.RootElement.Clone();
    }

    // 04. These endpoints settle evidence, never obtain a rendering lease.
    internal async Task<JsonElement> ReadKeyframeRecoveryScopeAsync(string job, CancellationToken ct)
    {
        using var result = await RequestAsync(HttpMethod.Get, KeyframeRoute(job) + "/recovery-scope",
            null, HttpStatusCode.OK, ct).ConfigureAwait(false);
        return result.RootElement.Clone();
    }

    internal async Task<JsonElement> RequestKeyframeRecoveryAsync(string job, JsonElement evidence, CancellationToken ct)
    {
        using var result = await PostAsync(KeyframeRoute(job) + "/recovery-request", evidence,
            HttpStatusCode.Created, ct).ConfigureAwait(false);
        return result.RootElement.Clone();
    }

    internal async Task<JsonElement> CompleteKeyframeRecoveryAsync(string job, JsonElement evidence, JsonElement proposal, CancellationToken ct)
    {
        using var result = await PostAsync(KeyframeRoute(job) + "/recovery-complete",
            new { evidence, approval_id = proposal.GetProperty("recovery_approval_id").GetString(),
                request_digest = proposal.GetProperty("recovery_request_digest").GetString() },
            HttpStatusCode.OK, ct).ConfigureAwait(false);
        return result.RootElement.Clone();
    }

    internal async Task<JsonElement> RequestKeyframeContinuationAsync(JsonElement receipt, CancellationToken ct)
    {
        using var result = await PostAsync(KeyframeRoute(receipt.GetProperty("job_id").GetString()!) + "/continue",
            new { request_digest = receipt.GetProperty("request_digest").GetString(),
                plan_digest = receipt.GetProperty("plan_digest").GetString() }, HttpStatusCode.Created, ct).ConfigureAwait(false);
        return result.RootElement.Clone();
    }

    internal async Task<JsonElement> RegisterKeyframeResearchAsync(JsonElement request, CancellationToken ct)
    {
        using var result = await PostAsync("api/v1/production/keyframe-research", request, HttpStatusCode.Created, ct).ConfigureAwait(false);
        return result.RootElement.Clone(); // Pending; existing approval center resolves it.
    }

    internal async Task<JsonElement> ReadKeyframeScopeAsync(string job, string task, string plan, CancellationToken ct)
    {
        using var result = await PostAsync(KeyframeRoute(job) + "/reference-check",
            new { task_id = task, plan_digest = plan }, HttpStatusCode.OK, ct).ConfigureAwait(false);
        var scope = result.RootElement;
        if (scope.GetProperty("job_id").GetString() != job || scope.GetProperty("task_id").GetString() != task
            || scope.GetProperty("plan_digest").GetString() != plan
            || ProductionSubmissionJournal.GraphDigest(JsonNode.Parse(scope.GetProperty("task").GetRawText())!.AsObject())
                != scope.GetProperty("task_digest").GetString()) throw Invalid("KEYFRAME_CORE_SCOPE_MISMATCH");
        return scope.Clone();
    }

    internal ITrustedReferenceApprovalSource KeyframeReferenceApproval(JsonElement scope) =>
        new SessionBoundApproval(new KeyframeApproval(this, scope.Clone()), _requireCurrentSession);

    internal Task<DurableReferenceSnapshot> PrepareKeyframeResearchSnapshotAsync(JsonElement scope,
        string inputRoot, ProductionSubmissionJournal journal, ProductionSubmissionJournal.GpuLease gpu, CancellationToken ct, int assetIndex = 0)
    {
        var store = new ProductionReferenceSnapshotStore(inputRoot, (_, _, _) => throw Invalid("KEYFRAME_VIDEO_ADAPTER_FORBIDDEN"));
        return store.PrepareKeyframeResearchAsync(KeyframeReference(scope, assetIndex), scope.GetProperty("plan_digest").GetString()!,
            scope.GetProperty("task").GetProperty("workflow_sha256").GetString()!, KeyframeReferenceApproval(scope), journal, gpu, ct);
    }

    private sealed class KeyframeApproval(CoreWorkerChallengeClient client, JsonElement scope) : ITrustedReferenceApprovalSource
    {
        public async Task<bool> IsApprovedAsync(TrustedReferenceDescriptor descriptor, CancellationToken ct)
        {
            if (!scope.GetProperty("task").GetProperty("assets").EnumerateArray().Any(asset =>
                descriptor == new TrustedReferenceDescriptor(scope.GetProperty("approval_id").GetString()!,
                    scope.GetProperty("task_id").GetString()!, asset.GetProperty("name").GetString()!,
                    "assets/" + asset.GetProperty("name").GetString(), asset.GetProperty("sha256").GetString()!,
                    asset.GetProperty("bytes").GetInt64()))) return false;
            var live = await client.ReadKeyframeScopeAsync(scope.GetProperty("job_id").GetString()!,
                scope.GetProperty("task_id").GetString()!, scope.GetProperty("plan_digest").GetString()!, ct).ConfigureAwait(false);
            return ProductionSubmissionJournal.GraphDigest(JsonNode.Parse(live.GetRawText())!.AsObject())
                == ProductionSubmissionJournal.GraphDigest(JsonNode.Parse(scope.GetRawText())!.AsObject());
        }
    }

    // Same paired transport, protected signing key, retained input handles and actual
    // GPU lease span signature, claim and submit. No polling/discovery or extra draw.
    internal async Task ExecuteKeyframeResearchTaskAsync(JsonElement scope, string keyRoot, string executor,
        string fingerprint, DurableReferenceSnapshot snapshot, ProtectedWorkerSigningKey.ResearchFilePins files,
        ProductionSubmissionJournal journal, ProductionSubmissionJournal.GpuLease gpu,
        Func<JsonElement, CancellationToken, Task<string>> submit,
        Func<string, CancellationToken, Task<string>> collectOriginalPngSha256, CancellationToken ct,
        Func<CancellationToken, Task>? beforePrepost = null) =>
        await ExecuteKeyframeResearchTaskAsync(scope, keyRoot, executor, fingerprint, [snapshot], files,
            journal, gpu, submit, collectOriginalPngSha256, ct, beforePrepost).ConfigureAwait(false);

    internal async Task ExecuteKeyframeResearchTaskAsync(JsonElement scope, string keyRoot, string executor,
        string fingerprint, IReadOnlyList<DurableReferenceSnapshot> snapshots, ProtectedWorkerSigningKey.ResearchFilePins files,
        ProductionSubmissionJournal journal, ProductionSubmissionJournal.GpuLease gpu,
        Func<JsonElement, CancellationToken, Task<string>> submit,
        Func<string, CancellationToken, Task<string>> collectOriginalPngSha256, CancellationToken ct,
        Func<CancellationToken, Task>? beforePrepost = null)
    {
        gpu.RequireOwnedBy(journal);
        // An exact Wan window is not authority to claim or POST this research task.
        // Shared GPU exclusion also prevents arming Wan halfway through this task.
        P0ThreeShotAcceptanceGate.RequireNoScopedWanReservation();
        files.RequireLive();
        var job = scope.GetProperty("job_id").GetString()!;
        var task = scope.GetProperty("task_id").GetString()!;
        var plan = scope.GetProperty("plan_digest").GetString()!;
        var taskDigest = scope.GetProperty("task_digest").GetString()!;
        var frozen = scope.GetProperty("task");
        if (snapshots.Count != frozen.GetProperty("assets").GetArrayLength() || snapshots.Count is not (1 or 2 or 3))
            throw Invalid("KEYFRAME_REFERENCE_COUNT_MISMATCH");
        var references = Enumerable.Range(0, snapshots.Count).Select(index => KeyframeReference(scope, index)).ToArray();
        var authority = KeyframeReferenceApproval(scope);
        foreach (var reference in references)
            if (!await authority.IsApprovedAsync(new(reference.ApprovalId, task, reference.AssetId,
                reference.InputRelativePath, reference.Sha256, reference.Bytes), ct).ConfigureAwait(false)) throw Invalid("KEYFRAME_APPROVAL_REQUIRED");
        var key = ProtectedWorkerSigningKey.Open(keyRoot, executor, fingerprint);
        using var executable = await MeasureProcessImageAsync(ct).ConfigureAwait(false);
        using var challenge = await PostAsync(KeyframeRoute(job) + "/worker-challenge",
            new { key_id = key.Identity.KeyId, executor_id = executor, plan_digest = plan }, HttpStatusCode.OK, ct).ConfigureAwait(false);
        var challengeScope = challenge.RootElement;
        if (challengeScope.GetProperty("task_digest").GetString() != taskDigest
            || challengeScope.GetProperty("production_task_id").GetString() != references[0].ProductionTaskId)
            throw Invalid("KEYFRAME_CHALLENGE_SCOPE_MISMATCH");
        var witness = await BuildMeasuredWitnessAsync("research.keyframe.worker_witness.v1", job, plan,
            executor, key.Identity.KeyId, challengeScope, references.Zip(snapshots).Select(pair => (pair.First, pair.Second)).ToArray(), executable, ct).ConfigureAwait(false);
        witness["task_id"] = task; witness["task_digest"] = taskDigest;
        witness["package_sha256"] = scope.GetProperty("package_sha256").GetString();
        witness["signature"] = await key.SignKeyframeResearchUnderLockAsync(JsonSerializer.SerializeToElement(witness),
            frozen, files, snapshots, journal, gpu, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        // A lost claim response also leaves durable uncertainty; never sign/retry it.
        var marker = new ProductionSubmission(job, task, plan, frozen.GetProperty("workflow_sha256").GetString()!,
            "Claiming", null, Renderer: ProductionSubmission.KeyframeResearchRenderer);
        journal.Save(marker);
        using var claim = await PostAsync(KeyframeRoute(job) + "/claim", witness, HttpStatusCode.OK, ct).ConfigureAwait(false);
        var body = claim.RootElement;
        if (body.GetProperty("job_id").GetString() != job || body.GetProperty("task_id").GetString() != task
            || body.GetProperty("plan_digest").GetString() != plan || body.GetProperty("task_digest").GetString() != taskDigest)
            throw Invalid("KEYFRAME_CLAIM_SCOPE_MISMATCH");
        var lease = body.GetProperty("lease_token").GetString()!; // Never persisted or logged.
        journal.Save(marker with { Phase = "Claimed" });
        async Task<JsonElement> Recheck(CancellationToken token)
        {
            // Finish potentially slow local readiness IO BEFORE the final live
            // authorization check. Nothing may await /queue after this receipt.
            if (beforePrepost is not null) await beforePrepost(token).ConfigureAwait(false);
            P0ThreeShotAcceptanceGate.RequireNoScopedWanReservation();
            files.RequireLive();
            foreach (var snapshot in snapshots) await snapshot.RecheckForWitnessAsync(token).ConfigureAwait(false);
            using var result = await PostAsync(KeyframeRoute(job) + "/prepost",
                new { task_id = task, executor_id = executor, lease_token = lease }, HttpStatusCode.OK, token).ConfigureAwait(false);
            return result.RootElement.Clone();
        }
        async Task Finish(string prompt, CancellationToken token)
        {
            // 03. The gate has already published Submitted durably; bind the
            //     exact renderer ID to the original live Core attempt before collecting.
            using var submitted = await PostAsync(KeyframeRoute(job) + "/submitted",
                new { task_id = task, executor_id = executor, lease_token = lease, prompt_id = prompt },
                HttpStatusCode.OK, token).ConfigureAwait(false);
            if (submitted.RootElement.GetProperty("job_id").GetString() != job
                || submitted.RootElement.GetProperty("task_id").GetString() != task
                || submitted.RootElement.GetProperty("prompt_id").GetString() != prompt)
                throw Invalid("KEYFRAME_SUBMITTED_SCOPE_MISMATCH");
            var pngSha = await collectOriginalPngSha256(prompt, token).ConfigureAwait(false);
            using var result = await PostAsync(KeyframeRoute(job) + "/finish",
                new { task_id = task, executor_id = executor, lease_token = lease, success = true, output_sha256 = pngSha },
                HttpStatusCode.OK, token).ConfigureAwait(false);
        }
        await KeyframeResearchSubmissionGate.SubmitOnceUnderLockAsync(journal, gpu, job, task, plan, taskDigest,
            marker.GraphDigest, scope.GetProperty("package_sha256").GetString()!, files.RequireLive,
            Recheck, token => submit(files.VerifiedWorkflow, token), Finish, ct).ConfigureAwait(false);
    }

    private static string KeyframeRoute(string job) => "api/v1/production/keyframe-research/" + Uri.EscapeDataString(job);

    private static ProductionReferenceAssetV11Record KeyframeReference(JsonElement scope, int assetIndex = 0)
    {
        var asset = scope.GetProperty("task").GetProperty("assets")[assetIndex];
        var job = scope.GetProperty("job_id").GetString()!;
        return new("reference_asset.v1", asset.GetProperty("name").GetString()!, "", "", "research-experiment:" + job,
            job, scope.GetProperty("production_task_id").GetString()!, scope.GetProperty("task_id").GetString()!,
            scope.GetProperty("package_sha256").GetString()!, "assets/" + asset.GetProperty("name").GetString(),
            asset.GetProperty("sha256").GetString()!, asset.GetProperty("bytes").GetInt64(),
            scope.TryGetProperty("waiting_scope_digest", out _) ? "external-waiting-draft" : "external-frozen-research-experiment",
            scope.GetProperty("package_sha256").GetString()!, "research.keyframe.v1",
            scope.GetProperty("approval_id").GetString()!, scope.GetProperty("approval_request_digest").GetString()!);
    }
}
