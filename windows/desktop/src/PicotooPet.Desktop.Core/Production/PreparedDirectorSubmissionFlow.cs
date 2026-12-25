using System.Text.Json.Nodes;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>
/// Isolated local state transition component. No registration, live transport, claims or credentials.
/// A future paired Core adapter must authenticate the exact current reservation and owned renderer before integration.
/// </summary>
internal static class PreparedDirectorSubmissionFlow
{
    internal static async Task<ProductionSubmission> SubmitOnceAsync(
        ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        ProductionSubmission expectedPrepared,PreparedDirectorBoundGraph graph,
        Func<ProductionSubmission,CancellationToken,Task<ProductionSubmission>> verifyCurrent,
        Func<ProductionSubmission,JsonObject,CancellationToken,Task<string>> send,
        Func<DateTimeOffset> utcNow,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(expectedPrepared);ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(verifyCurrent);ArgumentNullException.ThrowIfNull(send);ArgumentNullException.ThrowIfNull(utcNow);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        PreparedDirectorJournalPolicy.Validate(expectedPrepared);
        PreparedDirectorJournalPolicy.Require(expectedPrepared.Phase=="Prepared" && expectedPrepared.GraphDigest==graph.GraphDigest
            && journal.Read(expectedPrepared.JobId,expectedPrepared.TaskId)==expectedPrepared,
            "MEDIA_PREPARED_DIRECTOR_SUBMISSION_SCOPE_INVALID");
        var bound=graph.CopyGraph();
        PreparedDirectorJournalPolicy.Require(ProductionSubmissionJournal.GraphDigest(bound)==expectedPrepared.GraphDigest,
            "MEDIA_PREPARED_DIRECTOR_SUBMISSION_SCOPE_INVALID");
        // A trusted adapter must verify the actual owner/lease/reservation/producer proof. A mock here has no live authority.
        var current=await verifyCurrent(expectedPrepared,ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        PreparedDirectorJournalPolicy.Require(current==expectedPrepared,"MEDIA_PREPARED_DIRECTOR_AUTHORITY_MISMATCH");
        RequireFresh(expectedPrepared,utcNow());
        ct.ThrowIfCancellationRequested();
        var submitting=journal.CompareAndSavePreparedDirector(expectedPrepared,expectedPrepared with {Phase="Submitting"},gpu);
        // Irreversible boundary: no retry wrapper, reset, error-to-failure conversion, or POST before durable intent.
        // Once Submitting exists any failure/cancel/time or lost lease leaves it conservatively unresolved.
        RequireFresh(submitting,utcNow());ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        // Recheck the original global barrier without pruning immediately before the external call.
        // The shared GPU lease fences supported producers; this is not an atomic network transaction.
        var pending=journal.Pending(pruneSettled:false);
        PreparedDirectorJournalPolicy.Require(pending.Count==1 && pending[0]==submitting,"MEDIA_PENDING_RECONCILIATION");
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        var prompt=await send(submitting,bound,ct).ConfigureAwait(false);
        PreparedDirectorJournalPolicy.Require(prompt==submitting.PreparedDirector!.RunId,"MEDIA_PREPARED_DIRECTOR_PROMPT_INVALID");
        return journal.CompareAndSavePreparedDirector(submitting,submitting with {Phase="Submitted",PromptId=prompt},gpu);
    }

    internal static async Task<ProductionSubmission> ReconcilePromptAsync(
        ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        ProductionSubmission expectedSubmitting,
        Func<ProductionSubmission,CancellationToken,Task<ProductionSubmission?>> findExact,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(expectedSubmitting);ArgumentNullException.ThrowIfNull(findExact);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        PreparedDirectorJournalPolicy.Validate(expectedSubmitting);
        PreparedDirectorJournalPolicy.Require(expectedSubmitting.Phase=="Submitting"
            && journal.Read(expectedSubmitting.JobId,expectedSubmitting.TaskId)==expectedSubmitting,
            "MEDIA_PREPARED_DIRECTOR_RECOVERY_SCOPE_INVALID");
        // Read-only lookup must bind the actual same owned run and graph. Absence/conflict is never evidence for another POST.
        var observed=await findExact(expectedSubmitting,ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        PreparedDirectorJournalPolicy.Require(journal.Read(expectedSubmitting.JobId,expectedSubmitting.TaskId)==expectedSubmitting,
            "MEDIA_PREPARED_DIRECTOR_RECOVERY_SCOPE_INVALID");
        if(observed is null)return expectedSubmitting;
        PreparedDirectorJournalPolicy.Require(observed.PromptId==expectedSubmitting.PreparedDirector!.RunId
            && observed==(expectedSubmitting with {Phase="Submitted",PromptId=observed.PromptId}),
            "MEDIA_PREPARED_DIRECTOR_RECOVERY_SCOPE_INVALID");
        // This records only an observed original prompt. No new intent or lease is created, even after expiry.
        return journal.CompareAndSavePreparedDirector(expectedSubmitting,observed,gpu);
    }

    private static void RequireFresh(ProductionSubmission marker,DateTimeOffset now)
        =>PreparedDirectorJournalPolicy.Require(now.Offset==TimeSpan.Zero && marker.PreparedDirector!.ExpiresAtUtc>now,
            "MEDIA_PREPARED_DIRECTOR_AUTHORITY_EXPIRED");
}
