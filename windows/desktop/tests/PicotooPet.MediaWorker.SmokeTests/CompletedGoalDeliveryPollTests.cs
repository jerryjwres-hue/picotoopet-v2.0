using System.IO;
using System.Net.Http;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Networking;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class CompletedGoalDeliveryPollTests
{
    private static readonly string Digest = new('a', 64);
    private static readonly string Wrong = new('b', 64);

    internal static async Task RunAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("p0-completed-cpu-delivery-");
        try
        {
            var journal = new ProductionSubmissionJournal(scratch.FullName);
            var hold = Path.Combine(scratch.FullName, "three-shot-acceptance.json");
            File.WriteAllText(hold, """{"schema_version":"1.0","mode":"hold"}""");
            var holdBytes = File.ReadAllBytes(hold);

            var a = Job("goal-", "production_ready"); // Same pending job must not be observed.
            var b = Job("goal-", "production_ready"); // Scoped #755 Core namespace.
            var old = Job("autonomous-goal:", "production_ready"); // Legacy namespace.
            var stale = Job("goal-", "production_ready");
            var fake = Job("goal-", "production_ready");
            var failedQa = Job("goal-", "production_ready");
            var foreignProject = Job("fixture-", "production_ready");
            var blocked = Job("goal-", "production_ready");
            var ltx = Job("goal-", "Ready") with { ProductionProfile = "production.ltx.desktop.local.v1" };
            var marker = new ProductionSubmission(a.ProductionJobId, "s01", Digest, Digest, "Submitting", null);
            journal.Save(marker);
            var before = journal.Read(a.ProductionJobId, "s01");
            var disk = Directory.GetFiles(scratch.FullName, "*.submission.json").Single();
            var journalBytes = File.ReadAllBytes(disk);
            var history = new UnknownHistory();
            var recovery = new ProductionPendingRecovery(journal, history, (_, _) => Task.FromResult(a));
            ProductionJobRecord[] all = [a, blocked, stale, fake, failedQa, foreignProject, b, old, ltx];
            var byGoal = all.ToDictionary(Goal);
            var byJob = all.ToDictionary(job => job.ProductionJobId);
            var listCalls = 0;
            List<string> continuationReads = [], packageReads = [], observed = [];
            Task<IReadOnlyList<ProductionJobRecord>> ReadJobs(CancellationToken _)
            { listCalls++; return Task.FromResult<IReadOnlyList<ProductionJobRecord>>(all); }
            Task<GoalVideoContinuationRecord> ReadContinuation(string goalId, CancellationToken _)
            {
                continuationReads.Add(goalId);
                if (goalId == Goal(blocked))
                    return Task.FromException<GoalVideoContinuationRecord>(new ApiException("GOAL_STATE_BLOCKED", "", false, null, 409));
                var row = Continuation(byGoal[goalId]);
                return Task.FromResult(goalId == Goal(stale) ? row with { CreativePackageDigest = Wrong } : row);
            }
            Task<ProductionPackageRecord?> ReadPackage(string jobId, CancellationToken _)
            {
                packageReads.Add(jobId);
                var package = Package(byJob[jobId]);
                return Task.FromResult<ProductionPackageRecord?>(jobId == fake.ProductionJobId
                    ? package with { PlanDigest = Wrong } : jobId == failedQa.ProductionJobId
                        ? package with { QualityOutcome = "FAIL" } : package);
            }

            var result = await CompletedGoalDeliveryPoll.RunAsync(recovery.ReconcileAsync,
                journal.Pending, ReadJobs, NoVisible, ReadContinuation, NoExactJob, ReadPackage,
                (id, _) => observed.Add(id), () => false, CancellationToken.None);
            RecoveryTests.Assert(result is { Pending: { HasPending: true, RecoverableJobId: null } }
                && listCalls == 1 && history.Reads == 1, "unknown real journal recovery must retain GPU block and reuse one listing");
            RecoveryTests.Assert(observed.ToHashSet().SetEquals(new[] { Goal(b), Goal(old) })
                && !continuationReads.Contains(Goal(a)) && !continuationReads.Contains(Goal(ltx))
                && !continuationReads.Contains(Goal(foreignProject))
                && !packageReads.Contains(stale.ProductionJobId),
                "only independent exact PASS packages from both canonical namespaces reach CPU delivery");
            RecoveryTests.Assert(before == marker && journal.Read(a.ProductionJobId, "s01") == before
                && File.ReadAllBytes(disk).SequenceEqual(journalBytes) && File.ReadAllBytes(hold).SequenceEqual(holdBytes),
                "no orphan retry, journal rewrite or change to HOLD");

            observed.Clear();
            var ltxTick = await CompletedGoalDeliveryPoll.RunAsync(_ => Task.FromResult(new ProductionPendingRecoveryResult(false, null)),
                () => throw new InvalidOperationException("no-pending path must not rescan journals"),
                _ => Task.FromResult<IReadOnlyList<ProductionJobRecord>>([ltx, b]), NoVisible, ReadContinuation, NoExactJob, ReadPackage,
                (id, _) => observed.Add(id), () => false, CancellationToken.None);
            RecoveryTests.Assert(ltxTick is not null && observed.SequenceEqual(new[] { Goal(b) }),
                "ready LTX choice cannot suppress the preceding CPU delivery");

            observed.Clear();
            var exited = false;
            var stopping = await CompletedGoalDeliveryPoll.RunAsync(_ => Task.FromResult(new ProductionPendingRecoveryResult(false, null)),
                () => [], _ => Task.FromResult<IReadOnlyList<ProductionJobRecord>>([b]), NoVisible, ReadContinuation, NoExactJob,
                (_, _) => { exited = true; return Task.FromResult<ProductionPackageRecord?>(Package(b)); },
                (id, _) => observed.Add(id), () => exited, CancellationToken.None);
            RecoveryTests.Assert(stopping is null && observed.Count == 0, "explicit Exit during the package await cancels new observation");

            var noIdentity = await CompletedGoalDeliveryPoll.RunAsync(
                _ => throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION"),
                () => [], _ => throw new InvalidOperationException("ambiguous identity cannot scan"),
                NoVisible, ReadContinuation, NoExactJob, ReadPackage, (_, _) => throw new InvalidOperationException("unsafe observation"),
                () => false, CancellationToken.None);
            RecoveryTests.Assert(noIdentity is { Pending.HasPending: true, Jobs.Count: 0 },
                "unattributed ambiguity fails closed");
            try
            {
                await CompletedGoalDeliveryPoll.RunAsync(
                    _ => throw new ProductionWorkerException("MEDIA_SUBMISSION_IDENTITY_CONFLICT"),
                    () => throw new InvalidOperationException("corrupt identity cannot scan"),
                    ReadJobs, NoVisible, ReadContinuation, NoExactJob, ReadPackage, (_, _) => throw new InvalidOperationException("unsafe observation"),
                    () => false, CancellationToken.None);
                throw new InvalidOperationException("identity conflict cannot be reinterpreted as recoverable");
            }
            catch (ProductionWorkerException ex) when (ex.Code == "MEDIA_SUBMISSION_IDENTITY_CONFLICT") { }
            await OutsideRecentAndSlowDiscoveryAsync(marker);
            await CleanJournalDeadlineKeepsCompleteDispatchInputsAsync();
            Console.WriteLine("P0_COMPLETED_CPU_DELIVERY_CONTINUATION=PASS; OLD_EXACT=PASS; BUDGET_RECOVERY=PASS; CLEAN_DISPATCH=PASS; NEW_GPU_POST=0");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task OutsideRecentAndSlowDiscoveryAsync(ProductionSubmission marker)
    {
        var known = new ProductionPendingRecoveryResult(true, marker.JobId);
        Task<ProductionPendingRecoveryResult> KeepRecovery(CancellationToken _) => Task.FromResult(known);
        var recent = Job("goal-", "production_ready");
        var older = Job("goal-", "production_ready");
        List<string> continuationReads = [], exactReads = [], packageReads = [], observed = [];
        var oldPoll = await CompletedGoalDeliveryPoll.RunAsync(KeepRecovery, () => [marker],
            // The OLD job must be absent from the recent/Core listing.
            _ => Task.FromResult<IReadOnlyList<ProductionJobRecord>>([recent]),
            _ => Task.FromResult(new[] { Visible(recent), Visible(older), Visible(recent) }),
            (id, _) => { continuationReads.Add(id); return Task.FromResult(Continuation(id == Goal(older) ? older : recent)); },
            (id, _) => { exactReads.Add(id); return Task.FromResult(older); },
            (id, _) => {
                packageReads.Add(id);
                return Task.FromResult<ProductionPackageRecord?>(Package(id == older.ProductionJobId ? older : recent));
            },
            (id, _) => observed.Add(id), () => false, CancellationToken.None);
        RecoveryTests.Assert(oldPoll?.Pending == known
            && oldPoll.Jobs.All(job => job.ProductionJobId != older.ProductionJobId)
            && observed.Count == 2 && observed.Contains(Goal(older))
            && exactReads.SequenceEqual(new[] { older.ProductionJobId })
            && continuationReads.Count == 2 && packageReads.Count == 2,
            "older visible exact job still reaches verified CPU delivery, with one lookup per Goal");

        var outage = await CompletedGoalDeliveryPoll.RunAsync(KeepRecovery, () => [marker],
            _ => throw new HttpRequestException("fixture transient"),
            _ => throw new InvalidOperationException("do not retry a failed Core listing"),
            (_, _) => throw new InvalidOperationException("unexpected lookup"), NoExactJob,
            (_, _) => throw new InvalidOperationException("unexpected package"),
            (_, _) => throw new InvalidOperationException("unexpected observation"), () => false, CancellationToken.None);
        RecoveryTests.Assert(outage?.Pending == known && outage.Jobs.Count == 0 && outage.Goals.Count == 0,
            "retryable listing error retains known existing recovery and does not admit work");

        var slow = Job("goal-", "production_ready") with { ProjectKey = "goal-10000000-0000-4000-8000-000000000001" };
        var independent = Job("goal-", "production_ready") with { ProjectKey = "goal-20000000-0000-4000-8000-000000000001" };
        Task<IReadOnlyList<ProductionJobRecord>> SlowAndReady(CancellationToken _) =>
            Task.FromResult<IReadOnlyList<ProductionJobRecord>>([slow, independent]);
        async Task<GoalVideoContinuationRecord> BlockFirst(string id, CancellationToken ct)
        {
            if (id == Goal(slow)) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Continuation(independent);
        }
        observed.Clear();
        var deadline = await CompletedGoalDeliveryPoll.RunAsync(KeepRecovery, () => [marker], SlowAndReady,
            NoVisible, BlockFirst, NoExactJob, (_, _) => Task.FromResult<ProductionPackageRecord?>(Package(independent)),
            (id, _) => observed.Add(id), () => false, CancellationToken.None, budget: TimeSpan.FromMilliseconds(150));
        RecoveryTests.Assert(deadline?.Pending == known && deadline.Cursor == Goal(slow)
            && deadline.Jobs.Count == 0 && observed.Count == 0,
            "slow CPU lookup is bounded and keeps the known GPU recovery decision");

        continuationReads.Clear();
        var next = await CompletedGoalDeliveryPoll.RunAsync(KeepRecovery, () => [marker], SlowAndReady,
            NoVisible, (id, _) =>
            {
                continuationReads.Add(id);
                return id == Goal(slow)
                    ? Task.FromException<GoalVideoContinuationRecord>(new ApiException("TEMPORARY", "", true, null, 503))
                    : Task.FromResult(Continuation(independent));
            }, NoExactJob, (_, _) => Task.FromResult<ProductionPackageRecord?>(Package(independent)),
            (id, _) => observed.Add(id), () => false, CancellationToken.None, deadline!.Cursor);
        RecoveryTests.Assert(next?.Pending == known && continuationReads[0] == Goal(independent)
            && observed.SequenceEqual(new[] { Goal(independent) }),
            "consuming time or failing cannot keep the independent Goal behind the same slow first candidate");

        using var caller = new CancellationTokenSource();
        try
        {
            await CompletedGoalDeliveryPoll.RunAsync(KeepRecovery, () => [marker], SlowAndReady,
                NoVisible, (_, ct) => { caller.Cancel(); return Task.FromCanceled<GoalVideoContinuationRecord>(ct); },
                NoExactJob, (_, _) => throw new InvalidOperationException("no package after cancellation"),
                (_, _) => throw new InvalidOperationException("no observation after cancellation"),
                () => false, caller.Token);
            throw new InvalidOperationException("real caller cancellation must propagate");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
    }

    private static async Task CleanJournalDeadlineKeepsCompleteDispatchInputsAsync()
    {
        var ltx = Job("goal-", "Ready") with { ProductionProfile = "production.ltx.desktop.local.v1" };
        var waiter = Job("goal-", "Ready") with { ProjectKey = "goal-10000000-0000-4000-8000-000000000001" };
        var slow = Job("goal-", "production_ready") with { ProjectKey = "goal-20000000-0000-4000-8000-000000000002" };
        var calls = new List<string>();
        Task<ProductionPendingRecoveryResult> Clean(CancellationToken _) => Task.FromResult(new ProductionPendingRecoveryResult(false, null));
        Task<IReadOnlyList<ProductionJobRecord>> GetJobs(CancellationToken _) =>
            Task.FromResult<IReadOnlyList<ProductionJobRecord>>([ltx, waiter, slow]);
        async Task<GoalVideoContinuationRecord> GetContinuation(string id, CancellationToken ct)
        {
            calls.Add(id);
            if (id == Goal(slow)) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Continuation(waiter);
        }
        var full = await CompletedGoalDeliveryPoll.RunAsync(Clean, () => [], GetJobs,
            _ => Task.FromResult(new[] { Visible(waiter), Visible(slow) }),
            GetContinuation, NoExactJob, (_, _) => throw new InvalidOperationException("timed out before any package"),
            (_, _) => throw new InvalidOperationException("no delivery"), () => false, CancellationToken.None,
            budget: TimeSpan.FromMilliseconds(150));
        RecoveryTests.Assert(full is not null && !full.Pending.HasPending && full.Jobs.Contains(ltx)
            && full.Goals.Any(g => g.GoalId == Goal(waiter))
            && full.Continuations.TryGetValue(Goal(waiter), out var cached) && cached == Continuation(waiter)
            && calls.SequenceEqual(new[] { Goal(waiter), Goal(slow) }),
            "candidate-only deadline must retain completed LTX/visible waiter inputs and its already valid continuation");

        var partial = await CompletedGoalDeliveryPoll.RunAsync(Clean, () => [], GetJobs,
            async ct => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return []; },
            (_, _) => throw new InvalidOperationException("incomplete listing cannot read candidates"),
            NoExactJob, (_, _) => throw new InvalidOperationException("incomplete listing cannot inspect a package"),
            (_, _) => throw new InvalidOperationException("no delivery"), () => false, CancellationToken.None,
            budget: TimeSpan.FromMilliseconds(150));
        RecoveryTests.Assert(partial is { Pending.HasPending: false, Jobs.Count: 0, Goals.Count: 0 },
            "deadline during a partial shared listing must not create fresh dispatch inputs");
    }

    private static Task<HumanGoalRecord[]> NoVisible(CancellationToken _) => Task.FromResult(Array.Empty<HumanGoalRecord>());
    private static Task<ProductionJobRecord> NoExactJob(string _, CancellationToken __) =>
        throw new InvalidOperationException("unexpected out-of-list lookup");
    private static HumanGoalRecord Visible(ProductionJobRecord job) =>
        new(Goal(job), null, null, "fixture", "video.creative", "fixture", "fixture", default, "fixture",
            false, null, "fixture", "fixture", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static ProductionJobRecord Job(string prefix, string status) =>
        new(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Digest,
            prefix + Guid.NewGuid().ToString("D"), "production.comfyui.v1", Digest, status,
            null, null, null, null, "fixture", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static string Goal(ProductionJobRecord job) => job.ProjectKey[^36..];
    private static GoalVideoContinuationRecord Continuation(ProductionJobRecord job) =>
        new(Goal(job), Digest, Digest, "fixture", job.CreativePackageId, job.CreativePackageDigest,
            "creative_ready", job.ProductionJobId, job.Status);
    private static ProductionPackageRecord Package(ProductionJobRecord job) =>
        new("fixture", job.ProductionJobId, job.CreativePackageId, Digest, Digest, "fixture", default, "PASS",
            DateTimeOffset.UtcNow);

    private sealed class UnknownHistory : IComfyPromptReconciler
    {
        public int Reads { get; private set; }
        public Task<string?> FindExactAsync(string graphDigest, CancellationToken ct)
        { Reads++; return Task.FromResult<string?>(null); }
        public Task<bool> IsFinishedAsync(string promptId, CancellationToken ct) =>
            throw new InvalidOperationException("unknown prompt cannot be reported finished");
    }
}
