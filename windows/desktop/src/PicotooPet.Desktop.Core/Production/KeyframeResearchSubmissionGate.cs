using System.Globalization;
using System.Text.Json;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>
/// Explicit research submission under the EXISTING shared GPU lock and Journal.
/// No allow file, scheduler, renderer or modification of the installed LTX gate.
/// Callbacks are composed by the same-EXE Worker using authenticated Core receipts.
/// A Core claim has already reserved this task's only attempt before this method.
/// </summary>
public static class KeyframeResearchSubmissionGate
{
    public static async Task SubmitOnceAsync(ProductionSubmissionJournal journal,
        string jobId, string taskId, string planDigest, string taskDigest, string workflowSha256,
        string packageSha256, Func<CancellationToken, Task<JsonElement>> recheck,
        Func<CancellationToken, Task<string>> submit, Func<string, CancellationToken, Task> commit,
        CancellationToken ct = default)
    {
        using var gpu = journal.AcquireGpu();
        await SubmitOnceUnderLockAsync(journal, gpu, jobId, taskId, planDigest, taskDigest,
            workflowSha256, packageSha256, () => { }, recheck, submit, commit, ct).ConfigureAwait(false);
    }

    public static async Task SubmitOnceUnderLockAsync(ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu, string jobId, string taskId, string planDigest,
        string taskDigest, string workflowSha256, string packageSha256, Action requirePinnedInputs,
        Func<CancellationToken, Task<JsonElement>> recheck, Func<CancellationToken, Task<string>> submit,
        Func<string, CancellationToken, Task> commit, CancellationToken ct = default)
    {
        gpu.RequireOwnedBy(journal);
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Length > 160 || !Name(taskId)
            || !Sha(planDigest) || !Sha(taskDigest) || !Sha(workflowSha256) || !Sha(packageSha256))
            throw new ProductionWorkerException("KEYFRAME_SUBMISSION_SCOPE_INVALID");
        var prior = journal.Read(jobId, taskId);
        var pending = journal.Pending();
        var claimed = prior is { IsKeyframeResearch: true, Phase: "Claimed", PromptId: null }
            && prior.PlanDigest == planDigest && prior.GraphDigest == workflowSha256;
        if ((!claimed && (pending.Count != 0 || prior is not null))
            || (claimed && (pending.Count != 1 || pending[0] != prior)))
            throw new ProductionWorkerException("KEYFRAME_PRIOR_ATTEMPT_UNCERTAIN");
        void Validate(JsonElement receipt)
        {
            var names = new HashSet<string>(["job_id", "task_id", "plan_digest", "task_digest", "lease_expires_at", "output_relative_path"], StringComparer.Ordinal);
            if (receipt.ValueKind != JsonValueKind.Object) throw Invalid();
            foreach (var property in receipt.EnumerateObject()) if (!names.Remove(property.Name)) throw Invalid();
            if (names.Count != 0 || receipt.GetProperty("job_id").GetString() != jobId
                || receipt.GetProperty("task_id").GetString() != taskId
                || receipt.GetProperty("plan_digest").GetString() != planDigest
                || receipt.GetProperty("task_digest").GetString() != taskDigest
                || receipt.GetProperty("output_relative_path").GetString() != $"research/keyframes/{packageSha256}/{taskId}.png"
                || !DateTimeOffset.TryParse(receipt.GetProperty("lease_expires_at").GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var expires) || expires.Offset != TimeSpan.Zero || expires <= DateTimeOffset.UtcNow)
                throw Invalid();
        }
        requirePinnedInputs();
        Validate(await recheck(ct).ConfigureAwait(false));
        var intent = new ProductionSubmission(jobId, taskId, planDigest, workflowSha256,
            "Prepared", null, Renderer: ProductionSubmission.KeyframeResearchRenderer);
        journal.Save(intent);
        // Revocation/expiry after reservation is checked again, immediately before POST.
        Validate(await recheck(ct).ConfigureAwait(false));
        requirePinnedInputs();
        ct.ThrowIfCancellationRequested();
        gpu.RequireOwnedBy(journal);
        journal.Save(intent with { Phase = "Submitting" });
        // Never retry this callback: an exception may follow a successful remote POST.
        var prompt = await submit(ct).ConfigureAwait(false);
        intent = intent with { Phase = "Submitted", PromptId = prompt };
        journal.Save(intent);
        await commit(prompt, ct).ConfigureAwait(false);
        journal.Save(intent with { Phase = "Settled" });
    }

    private static bool Sha(string value) => value.Length == 64 && value.Any(c => c != '0')
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Name(string value) => value.Length is > 0 and <= 120
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
    private static ProductionWorkerException Invalid() => new("KEYFRAME_CORE_PERMIT_MISMATCH");
}
