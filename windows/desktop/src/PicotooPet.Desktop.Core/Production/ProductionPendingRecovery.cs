using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>HasPending forbids fresh GPU work, including when waiting for a lease or draining terminal work.</summary>
public sealed record ProductionPendingRecoveryResult(bool HasPending, string? RecoverableJobId, bool RecoverableIsLtx = false);

/// <summary>Shared by the approved same-EXE host. No window, scheduling loop, credentials or second renderer.</summary>
public sealed class ProductionPendingRecovery(ProductionSubmissionJournal journal, IComfyPromptReconciler reconciler,
    Func<string, CancellationToken, Task<ProductionJobRecord>> getExactJob)
{
    public async Task<ProductionPendingRecoveryResult> ReconcileAsync(CancellationToken ct = default)
    {
        using var gpu = journal.AcquireGpu();
        var pending = journal.Pending();
        if (pending.Count == 0) return new(false, null);
        // Only a dedicated future authenticated prepared-director recovery may resolve these markers.
        if (pending.Any(p => p.IsPreparedDirector)) return new(true, null);
        // Research never falls into Wan/LTX recovery or automatic resubmission.
        if (pending.Any(p => p.IsKeyframeResearch)) return new(true, null);
        // 01. Never send a Desktop generation ID to the Comfy reconciler.
        //     Only one durable Submitted generation whose Core lease has
        //     expired may be collected by the dedicated LTX recovery path.
        if (pending.Any(p => p.IsLtx))
        {
            if (pending.Count != 1) return new(true, null);
            var marker = pending[0];
            if (marker.Phase != "Submitted" || !Guid.TryParseExact(marker.JobId, "D", out _)
                || !Guid.TryParseExact(marker.PromptId, "D", out _)
                || !Guid.TryParseExact(marker.VendorStartFrameAssetId, "D", out _))
                return new(true, null);
            var ltx = await getExactJob(marker.JobId, ct).ConfigureAwait(false);
            if (ltx.ProductionJobId != marker.JobId) throw new ProductionWorkerException("MEDIA_SUBMISSION_IDENTITY_CONFLICT");
            if (ltx.ProductionProfile != "production.ltx.desktop.local.v1" || ltx.Status != "Rendering"
                || ltx.PlanDigest != marker.PlanDigest
                || ltx.LeaseExpiresAt is not { } expires || expires > DateTimeOffset.UtcNow)
                return new(true, null);
            return new(true, marker.JobId, true);
        }
        string? recover = null;
        foreach (var group in pending.GroupBy(p => p.JobId, StringComparer.Ordinal))
        {
            var job = await getExactJob(group.Key, ct).ConfigureAwait(false);
            if (job.ProductionJobId != group.Key) throw new ProductionWorkerException("MEDIA_SUBMISSION_IDENTITY_CONFLICT");
            if (job.Status is "Cancelled" or "Failed" or "NeedsHuman" or "production_ready")
            {
                foreach (var item in group)
                    await ReconcileTerminalAsync(journal, reconciler, item, ct).ConfigureAwait(false);
            }
            else if (job.Status is "Ready" or "Claimed" or "Rendering")
            {
                if (job.LeaseExpiresAt > DateTimeOffset.UtcNow) return new(true, null);
                if (recover is not null && recover != group.Key)
                    throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
                recover = group.Key;
            }
            else throw new ProductionWorkerException("MEDIA_PENDING_CORE_JOB_UNAVAILABLE");
        }
        return new(true, recover);
    }

    /// <summary>Caller holds AcquireGpu. Core terminal status is not evidence that CUDA has stopped.</summary>
    public static async Task ReconcileTerminalAsync(ProductionSubmissionJournal journal, IComfyPromptReconciler reconciler,
        ProductionSubmission item, CancellationToken ct = default)
    {
        if (item.IsPreparedDirector) throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RECOVERY_REQUIRED");
        if (item.Phase == "Settled") return;
        if (item.IsKeyframeResearch) throw new ProductionWorkerException("MEDIA_RESEARCH_RECONCILIATION_REQUIRED");
        // 02. Direct terminal reconciliation must also fail closed.
        if (item.IsLtx) throw new ProductionWorkerException("MEDIA_LTX_RECOVERY_REQUIRED");
        if (item.Phase == "Prepared" && item.PromptId is null)
        { journal.Save(item with { Phase = "Settled" }); return; }
        var prompt = item.PromptId ?? await reconciler.FindExactAsync(item.GraphDigest, ct).ConfigureAwait(false);
        if (prompt is null) throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        item = item with { PromptId = prompt, Phase = item.Phase == "FailurePending" ? "FailurePending" : "Submitted" };
        journal.Save(item);
        if (!await reconciler.IsFinishedAsync(prompt, ct).ConfigureAwait(false))
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        journal.Save(item with { Phase = "Settled" });
    }
}
