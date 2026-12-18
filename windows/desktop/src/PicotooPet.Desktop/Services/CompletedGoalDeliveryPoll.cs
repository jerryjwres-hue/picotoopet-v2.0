using System.Net.Http;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Networking;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services;

/// <summary>Observe only exact completed packages, without owning a GPU slot or a new queue.</summary>
internal sealed record CompletedGoalDeliveryPoll(
    ProductionPendingRecoveryResult Pending,
    IReadOnlyList<ProductionJobRecord> Jobs,
    IReadOnlyList<HumanGoalRecord> Goals,
    IReadOnlyDictionary<string, GoalVideoContinuationRecord?> Continuations,
    string? Cursor)
{
    private const int CandidateLimit = 16;
    private static readonly TimeSpan DiscoveryBudget = TimeSpan.FromSeconds(3);

    internal static async Task<CompletedGoalDeliveryPoll?> RunAsync(
        Func<CancellationToken, Task<ProductionPendingRecoveryResult>> reconcile,
        Func<IReadOnlyList<ProductionSubmission>> readPending,
        Func<CancellationToken, Task<IReadOnlyList<ProductionJobRecord>>> readJobs,
        Func<CancellationToken, Task<HumanGoalRecord[]>> readVisibleGoals,
        Func<string, CancellationToken, Task<GoalVideoContinuationRecord>> readContinuation,
        Func<string, CancellationToken, Task<ProductionJobRecord>> readExactJob,
        Func<string, CancellationToken, Task<ProductionPackageRecord?>> readPackage,
        Action<string, GoalVideoContinuationRecord> observe,
        Func<bool> isStopping,
        CancellationToken caller,
        string? cursor = null,
        TimeSpan? budget = null)
    {
        bool Stopping() { caller.ThrowIfCancellationRequested(); return isStopping(); }
        if (Stopping()) return null;
        var ambiguous = false;
        ProductionPendingRecoveryResult pending;
        try { pending = await reconcile(caller).ConfigureAwait(false); }
        catch (ProductionWorkerException error) when (error.Code == "MEDIA_PENDING_RECONCILIATION")
        {
            // The existing unknown-POST barrier remains. No lease, retry, or
            // alternate renderer candidate may be selected in this tick.
            pending = new(true, null);
            ambiguous = true;
        }

        if (Stopping()) return null;
        var continuations = new Dictionary<string, GoalVideoContinuationRecord?>(StringComparer.Ordinal);
        CompletedGoalDeliveryPoll Defer() => new(pending, [], [], continuations, cursor);
        var excluded = pending.HasPending
            ? readPending().Select(r => r.JobId).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (ambiguous && excluded.Count == 0) return Defer();

        // Production HTTP timeouts are measured in minutes. Discovery must
        // not take that budget away from already established GPU recovery.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(caller);
        limit.CancelAfter(budget ?? DiscoveryBudget);
        var ct = limit.Token;
        CompletedGoalDeliveryPoll? completeDispatch = null;
        try
        {
            var jobs = await readJobs(ct).ConfigureAwait(false);
            if (Stopping()) return null;
            ct.ThrowIfCancellationRequested();
            var visible = await readVisibleGoals(ct).ConfigureAwait(false);
            if (Stopping()) return null;
            ct.ThrowIfCancellationRequested();
            completeDispatch = new(pending, jobs, visible, continuations, cursor);

            var byJob = jobs.ToLookup(job => job.ProductionJobId, StringComparer.Ordinal);
            var visibleIds = visible.Where(goal => goal.IntentType is "video.creative" or "product.research_to_video")
                .Select(goal => goal.GoalId).ToHashSet(StringComparer.Ordinal);
            var ids = jobs.Where(job => job.Status == "production_ready"
                    && !excluded.Contains(job.ProductionJobId) && FinalQaIdentity.Sha(job.PlanDigest))
                .Select(job => CanonicalGoalId(job.ProjectKey)).OfType<string>()
                .Concat(visibleIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var ordered = ids.Where(id => string.CompareOrdinal(id, cursor) > 0)
                .Concat(ids.Where(id => string.CompareOrdinal(id, cursor) <= 0)).Take(CandidateLimit).ToArray();
            foreach (var goalId in ordered)
            {
                if (Stopping()) return null;
                ct.ThrowIfCancellationRequested();
                // Rotate even when one candidate consumes the remaining budget.
                cursor = goalId;
                GoalVideoContinuationRecord? continuation;
                try { continuation = await readContinuation(goalId, ct).ConfigureAwait(false); }
                catch (Exception error) when (IsUnavailableCandidate(error)) { continuation = null; }
                if (Stopping()) return null;
                ct.ThrowIfCancellationRequested();
                if (continuation?.GoalId != goalId) continuation = null;
                continuations.Add(goalId, continuation);
                if (continuation?.ProductionStatus != "production_ready"
                    || continuation.ProductionJobId is not { Length: > 0 } jobId || excluded.Contains(jobId)) continue;

                var recentMatches = byJob[jobId].Take(2).ToArray();
                var completed = recentMatches.Length == 1 ? recentMatches[0] : null;
                // A visible exact Goal can point to an older job outside the
                // recent-200 listing; never scan history or choose a sibling.
                if (recentMatches.Length == 0 && visibleIds.Contains(goalId))
                {
                    try { completed = await readExactJob(jobId, ct).ConfigureAwait(false); }
                    catch (Exception error) when (IsUnavailableCandidate(error)) { continue; }
                }
                if (Stopping()) return null;
                ct.ThrowIfCancellationRequested();
                if (completed is null || completed.Status != "production_ready"
                    || completed.ProductionJobId != jobId || CanonicalGoalId(completed.ProjectKey) != goalId
                    || completed.CreativePackageId != continuation.CreativePackageId
                    || completed.CreativePackageDigest != continuation.CreativePackageDigest
                    || !FinalQaIdentity.Sha(completed.PlanDigest)) continue;
                ProductionPackageRecord? package;
                try { package = await readPackage(completed.ProductionJobId, ct).ConfigureAwait(false); }
                catch (Exception error) when (IsUnavailableCandidate(error)) { continue; }
                if (Stopping()) return null;
                ct.ThrowIfCancellationRequested();
                if (package is null || package.QualityOutcome != "PASS"
                    || package.ProductionJobId != completed.ProductionJobId
                    || package.CreativePackageId != completed.CreativePackageId
                    || package.PlanDigest != completed.PlanDigest) continue;
                observe(goalId, continuation); // Existing C004/C011 verifies real bytes and authority.
            }
            return completeDispatch with { Cursor = cursor };
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && limit.IsCancellationRequested)
        {
            if (Stopping()) return null;
            // A candidate-local timeout cannot erase an already-complete
            // clean-journal dispatch snapshot. Never promote a partial list
            // or a pending tick into new GPU work.
            return !pending.HasPending && completeDispatch is not null
                ? completeDispatch with { Cursor = cursor } : Defer();
        }
        catch (Exception error) when (pending.HasPending && IsRetryableDiscoveryError(error))
        {
            return Stopping() ? null : Defer(); // Retain an already verified recoverable job.
        }
    }

    private static bool IsUnavailableCandidate(Exception error) =>
        error is ApiException { StatusCode: 404 or 409 } || IsRetryableDiscoveryError(error);

    private static bool IsRetryableDiscoveryError(Exception error) => error switch
    {
        ApiException api => RetryableStatus(api.StatusCode),
        HttpRequestException http => http.StatusCode is null || RetryableStatus((int)http.StatusCode),
        TimeoutException => true,
        _ => false, // In particular, never swallow caller cancellation or invalid data.
    };

    private static bool RetryableStatus(int status) => status is 408 or 429 or >= 500 and <= 599;

    private static string? CanonicalGoalId(string projectKey)
    {
        // Core's local/scoped continuation uses goal-; its older WebGPT
        // video-return adoption uses autonomous-goal:.
        var id = projectKey?.StartsWith("goal-", StringComparison.Ordinal) == true ? projectKey["goal-".Length..]
            : projectKey?.StartsWith("autonomous-goal:", StringComparison.Ordinal) == true
                ? projectKey["autonomous-goal:".Length..] : null;
        return Guid.TryParseExact(id, "D", out var parsed) && id == parsed.ToString("D") ? id : null;
    }
}
