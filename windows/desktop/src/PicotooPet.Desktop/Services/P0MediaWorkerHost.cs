using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Core.Logging;
using PicotooPet.Desktop.Core.Security;
using PicotooPet.Desktop.Core.State;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Services;

/// <summary>
/// P0 原生 Windows 无窗口执行入口。独立进程持有自身 Session 和固定 Comfy executor；
/// WPF 关闭、最小化和页面切换都不拥有或取消任何 GPU lease。
/// </summary>
public static class P0MediaWorkerHost
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(2);

    // 00. Name only a closed UPPER_SNAKE failure code; any free-text message
    //     (URLs, vendor bodies, credentials) is reduced to UNCLASSIFIED.
    internal static string LtxPauseLine(Exception error)
    {
        var raw = (error as PicotooPet.Desktop.Core.Networking.ApiException)?.Code ?? error.Message;
        var code = raw is { Length: >= 5 and <= 120 }
            && raw.All(character => character is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_')
            ? raw : "UNCLASSIFIED";
        // 40+ character runs are masked by SafeFileLogger's token filter.
        if (code.Length >= 40) code = code.Replace('_', '.');
        return $"LTX_PILOT_PAUSED; pending journal retained; exception_type={error.GetType().Name} code={code}";
    }
    private const string ExplicitStopEventName = @"Local\PicotooPetV2.P0MediaWorker.ExplicitExit";

    // Pin the worker's already-created stop endpoint through GUI dispatch. Never create an
    // early signal that is lost before the worker registers, and never signal a wrong PID.
    internal static bool TryPinExplicitStop(out EventWaitHandle? handle) =>
        EventWaitHandle.TryOpenExisting(ExplicitStopEventName, out handle);

    /// <summary>Only explicit Exit stops background work; ordinary WPF close never signals.</summary>
    public static void RequestExplicitStop()
    {
        // ── AutoReset signal is owned by the current user session, not a service. ──
        using var signal = new EventWaitHandle(
            initialState: false, mode: EventResetMode.AutoReset, name: ExplicitStopEventName);
        signal.Set();
    }

    public static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        // ── 同一用户会话最多一个 GPU host，杜绝多个 WPF 窗口同时发起渲染。 ──
        using var mutex = new Mutex(initiallyOwned: false, @"Local\PicotooPetV2.P0MediaWorker");
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // ── Previous GPU host crashed; its abandoned lock must not block restart. ──
            acquired = true;
        }
        if (!acquired)
        {
            return 0;
        }
        // ── Explicit Exit is cooperative: finish any started GPU call before exiting. ──
        using var stopSignal = new EventWaitHandle(
            initialState: false, mode: EventResetMode.AutoReset, name: ExplicitStopEventName);

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PicotooPetV2", "Desktop");
        var logger = new SafeFileLogger(Path.Combine(root, "logs", "media-worker.log"));
        try
        {
            var session = new ControlCenterSession(
                new CredentialManagerTokenStore(),
                new DesktopSettingsStore(Path.Combine(root, "settings.json")),
                logger,
                new ConnectionStateStore(),
                new CapabilityStateStore(),
                new TaskStateStore());

            // ── Only this independent same-EXE host may assemble and QA final videos. ──
            session.EnableHeadlessFinalVideoProduction();
            // ── Worker 按计划串行执行 GPU，不自建数据库或第二套 Comfy client。 ──
            await using (session)
            await using (var executor = ProductionExecutionService.Create(session, shot =>
                logger.Info($"P0_SHOT_METRIC job={shot.JobId} task={shot.TaskId} attempts_at_claim={shot.AttemptCountAtClaim} known_prompt={shot.KnownPromptAtClaim} wall_ms={shot.WallElapsedMs} result={shot.ResultCode} visual_quality=UNVERIFIED"),
                (jobId, digest) => P0ThreeShotAcceptanceGate.AcquireSubmissionPermit(jobId, digest)))
            {
                // ── Durable uncertainty is consulted before all newly-discovered Goal work. ──
                var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
                using var reconciler = ComfyPromptReconciler.Create();
                var pendingRecovery = new ProductionPendingRecovery(
                    journal, reconciler, session.GetProductionJobAsync);
                var backoff = new System.Collections.Generic.Dictionary<string, DateTimeOffset>(
                    StringComparer.Ordinal);
                // 01. Avoid reassembling a verified immutable rough cut every poll.
                var assembledLtxBatches = new HashSet<string>(StringComparer.Ordinal);
                var connected = false;
                var explicitStop = false;
                while (!cancellationToken.IsCancellationRequested && !explicitStop)
                {
                    // ── A normal window close does not signal; explicit Exit does. ──
                    if (stopSignal.WaitOne(0))
                    {
                        break;
                    }
                    try
                    {
                        if (!connected)
                        {
                            await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
                            connected = true;
                        }
                        // ── Fail-closed: terminal/draining/unknown GPU journal always wins. ──
                        var pending = await pendingRecovery.ReconcileAsync(cancellationToken)
                            .ConfigureAwait(false);
                        if (pending.HasPending)
                        {
                            // ── Recover exactly one known job, never enumerate fresh GPU work. ──
                            var resumeJobId = pending.RecoverableJobId;
                            // ── LTX restart recovery collects already-started media only. ──
                            if (pending.RecoverableIsLtx && !string.IsNullOrWhiteSpace(resumeJobId))
                            {
                                if (!backoff.TryGetValue(resumeJobId, out var ltxResumeAfter)
                                    || ltxResumeAfter <= DateTimeOffset.UtcNow)
                                {
                                    try
                                    {
                                        if (stopSignal.WaitOne(0)) break;
                                        await LtxProductionExecutor.RecoverAsync(session, resumeJobId, journal,
                                            cancellationToken).ConfigureAwait(false);
                                        backoff.Remove(resumeJobId);
                                        logger.Info("LTX_RECOVERY_SETTLED; VISUAL_REVIEW_REQUIRED");
                                    }
                                    catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                                    {
                                        logger.Info(LtxPauseLine(error));
                                        backoff[resumeJobId] = DateTimeOffset.UtcNow + FailureBackoff;
                                    }
                                }
                            }
                            else if (!string.IsNullOrWhiteSpace(resumeJobId)
                                // ── 未指定放行的旧 job 只允许只读 journal 对账，不得新 POST。 ──
                                && await P0ThreeShotAcceptanceGate.AllowsJobAsync(
                                    session, resumeJobId, cancellationToken).ConfigureAwait(false)
                                && (!backoff.TryGetValue(resumeJobId, out var resumeAfter)
                                    || resumeAfter <= DateTimeOffset.UtcNow))
                            {
                                try
                                {
                                    if (stopSignal.WaitOne(0)) break;
                                    _ = await executor.RunAsync(resumeJobId, cancellationToken)
                                        .ConfigureAwait(false);
                                    backoff.Remove(resumeJobId);
                                }
                                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                                {
                                    // ── The unresolved journal persists; no alternate POST follows. ──
                                    logger.Error("P0 journal 恢复失败，禁止调度新 GPU 作业", error);
                                    backoff[resumeJobId] = DateTimeOffset.UtcNow + FailureBackoff;
                                }
                            }
                        }
                        else
                        {
                        // 01. Explicit LTX pilot takes the same exclusive scheduling
                        //     slot as Wan. Never route a v1.2 job to the Wan parser.
                        var ltxJobs = await session.GetProductionJobsAsync(cancellationToken).ConfigureAwait(false);
                        var ltxSelection = await P0ThreeShotAcceptanceGate.SelectLtxAsync(
                            session, ltxJobs, cancellationToken).ConfigureAwait(false);
                        if (ltxSelection is not null)
                        {
                            if (stopSignal.WaitOne(0)) break;
                            // 01. Candidate assembly uses the same authenticated session
                            //     and the existing FFmpeg/QA primitives, no new GPU work.
                            if (ltxSelection.SettledJobs is { Count: 3 } completed
                                && ltxSelection.BatchIdentity is string batchId)
                            {
                                if (!assembledLtxBatches.Contains(batchId)
                                    && (!backoff.TryGetValue(batchId, out var assembleAfter)
                                        || assembleAfter <= DateTimeOffset.UtcNow))
                                {
                                    try
                                    {
                                        await LtxRoughCutAssembly.AssembleAsync(session, completed, batchId,
                                            cancellationToken).ConfigureAwait(false);
                                        assembledLtxBatches.Add(batchId);
                                        backoff.Remove(batchId);
                                        logger.Info("LTX_ROUGH_CUT_READY; VISUAL_REVIEW_REQUIRED");
                                    }
                                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                                    {
                                        logger.Info("LTX_ROUGH_CUT_PAUSED; source candidates retained");
                                        backoff[batchId] = DateTimeOffset.UtcNow + FailureBackoff;
                                    }
                                }
                                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                                continue;
                            }
                            var ltxJob = ltxSelection.Job
                                ?? throw new InvalidDataException("LTX_SELECTION_INVALID");
                            if (!backoff.TryGetValue(ltxJob.ProductionJobId, out var ltxAfter)
                                || ltxAfter <= DateTimeOffset.UtcNow)
                            {
                                try
                                {
                                    await LtxProductionExecutor.RunAsync(session, ltxJob, journal, cancellationToken,
                                        ltxSelection.BatchIdentity)
                                        .ConfigureAwait(false);
                                    backoff.Remove(ltxJob.ProductionJobId);
                                }
                                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                                {
                                    // 02. Do not log vendor data or credentials. Any
                                    //     uncertain reservation remains in the shared journal.
                                    logger.Info(LtxPauseLine(error));
                                    backoff[ltxJob.ProductionJobId] = DateTimeOffset.UtcNow + FailureBackoff;
                                }
                            }
                            // 03. A selected LTX slot cannot fall through into Wan.
                            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                        var goals = await session.GetGoalsAsync(cancellationToken).ConfigureAwait(false);
                        foreach (var goal in goals)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (stopSignal.WaitOne(0))
                            {
                                // ── Stop between jobs, never revoke an in-flight Comfy prompt. ──
                                explicitStop = true;
                                break;
                            }
                            if (goal.IntentType is not ("video.creative" or "product.research_to_video"))
                            {
                                continue;
                            }
                            PicotooPet.Desktop.Core.Contracts.GoalVideoContinuationRecord continuation;
                            try
                            {
                                continuation = await session.GetGoalVideoContinuationAsync(
                                    goal.GoalId, cancellationToken).ConfigureAwait(false);
                            }
                            catch (PicotooPet.Desktop.Core.Networking.ApiException ex) when (ex.StatusCode == 404)
                            {
                                // ── 本地 Creative 尚未通过质量门；不创建人工 WebGPT 占位返回。 ──
                                continue;
                            }

                            var jobId = continuation.ProductionJobId;
                            if (string.IsNullOrWhiteSpace(jobId))
                            {
                                continue;
                            }
                            if (continuation.ProductionStatus is "production_ready")
                            {
                                // ── HOLD denies NEW GPU POST, not immutable-package C004/C011 QA.
                                // ── Journal recovery has already won above; this path never claims a lease.
                                _ = session.FinalVideoDelivery.Observe(goal.GoalId, continuation);
                                continue;
                            }
                            // ── New GPU work still needs the exact frozen three-shot ALLOW.
                            // ── Never move the permit behind executor.RunAsync.
                            if (!await P0ThreeShotAcceptanceGate.AllowsJobAsync(
                                session, jobId, cancellationToken).ConfigureAwait(false))
                            {
                                continue;
                            }
                            if (continuation.ProductionStatus is not ("Ready" or "Claimed" or "Rendering"))
                            {
                                continue;
                            }
                            if (backoff.TryGetValue(jobId, out var after) && after > DateTimeOffset.UtcNow)
                            {
                                continue;
                            }
                            // Discovery/admission awaits can outlive an Exit signal.
                            if (stopSignal.WaitOne(0))
                            {
                                explicitStop = true;
                                break;
                            }
                            try
                            {
                                _ = await executor.RunAsync(jobId, cancellationToken).ConfigureAwait(false);
                                backoff.Remove(jobId);
                            }
                            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                            {
                                // ── 模型缺失/不确定 submit 等待修复，不在循环中热重投 GPU。 ──
                                logger.Error("P0 生产工作失败，已实施有界退避", error);
                                backoff[jobId] = DateTimeOffset.UtcNow + FailureBackoff;
                            }
                        }

                        // ── CPU-only recovery for a frozen, already-passed autonomous Goal package. ──
                        // ── Historical autonomous video Goals may be hidden from the GUI's 200-Goal
                        // ── list. Their Core continuation and Production Package still bind an exact
                        // ── identity; never treat this recovery as permission to Claim or POST GPU.
                        var readyJobs = await session.GetProductionJobsAsync(cancellationToken)
                            .ConfigureAwait(false);
                        // A new B pilot can share a Creative Package with an
                        // older Goal continuation. Reuse this existing poll,
                        // sole executor and exact ALLOW, never another queue.
                        var pilotJob = await FindExplicitPilotJobAsync(session, readyJobs, cancellationToken)
                            .ConfigureAwait(false);
                        if (pilotJob is not null && (!backoff.TryGetValue(pilotJob, out var pilotAfter)
                            || pilotAfter <= DateTimeOffset.UtcNow))
                        {
                            try
                            {
                                // Discovery awaits can outlive an Exit signal;
                                // preserve the same stop-between-jobs boundary.
                                if (explicitStop || stopSignal.WaitOne(0)) explicitStop = true;
                                else
                                {
                                    _ = await executor.RunAsync(pilotJob, cancellationToken).ConfigureAwait(false);
                                    backoff.Remove(pilotJob);
                                }
                            }
                            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                            {
                                logger.Error("P0 私有 I2V 样片暂停，保留原门禁与 Journal", error);
                                backoff[pilotJob] = DateTimeOffset.UtcNow + FailureBackoff;
                            }
                        }
                        foreach (var completedJob in readyJobs)
                        {
                            if (completedJob.Status != "production_ready"
                                || !completedJob.ProjectKey.StartsWith(
                                    "autonomous-goal:", StringComparison.Ordinal))
                            {
                                continue;
                            }
                            var hiddenGoalId = completedJob.ProjectKey["autonomous-goal:".Length..];
                            if (!Guid.TryParseExact(hiddenGoalId, "D", out var parsedGoal)
                                || !string.Equals(hiddenGoalId, parsedGoal.ToString("D"),
                                    StringComparison.Ordinal)
                                || goals.Any(item => item.GoalId == hiddenGoalId))
                            {
                                continue;
                            }
                            PicotooPet.Desktop.Core.Contracts.GoalVideoContinuationRecord hiddenContinuation;
                            try
                            {
                                hiddenContinuation = await session.GetGoalVideoContinuationAsync(
                                    hiddenGoalId, cancellationToken).ConfigureAwait(false);
                            }
                            catch (PicotooPet.Desktop.Core.Networking.ApiException ex)
                                when (ex.StatusCode == 404)
                            {
                                // ── No trusted Core continuation, no CPU recovery. ──
                                continue;
                            }
                            if (hiddenContinuation.GoalId != hiddenGoalId
                                || hiddenContinuation.ProductionJobId != completedJob.ProductionJobId
                                || hiddenContinuation.ProductionStatus != "production_ready"
                                || hiddenContinuation.CreativePackageId != completedJob.CreativePackageId
                                || hiddenContinuation.CreativePackageDigest != completedJob.CreativePackageDigest
                                || hiddenContinuation.ProductionStatus != completedJob.Status)
                            {
                                continue;
                            }
                            var completedPackage = await session.GetProductionPackageAsync(
                                completedJob.ProductionJobId, cancellationToken).ConfigureAwait(false);
                            if (completedPackage is null
                                || completedPackage.QualityOutcome != "PASS"
                                || completedPackage.ProductionJobId != completedJob.ProductionJobId
                                || completedPackage.CreativePackageId != completedJob.CreativePackageId
                                || completedPackage.PlanDigest != completedJob.PlanDigest)
                            {
                                continue;
                            }
                            // ── Reuse the sole existing C004/C009/C011 coordinator; not an executor.
                            _ = session.FinalVideoDelivery.Observe(hiddenGoalId, hiddenContinuation);
                        }
                        } // ── End fresh Goal dispatch, only allowed with zero pending journal. ──
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (ProductionWorkerException error) when (error.Code == "MEDIA_WORKER_BUSY" && error.LockName is not null)
                    {
                        // 04. Local lock contention is not a Core outage. Stop this
                        //     poll before dispatch, retain the journal and wait normally.
                        logger.Info($"P0_LOCAL_LOCK_BLOCKED lock={error.LockName} hresult={error.NativeHResult.GetValueOrDefault():X8}");
                    }
                    catch (Exception error)
                    {
                        // ── Only reinitialize after an actual Core failure; no 15s churn. ──
                        connected = false;
                        logger.Error("P0 Mac Core 检查失败", error);
                    }
                    if (explicitStop || stopSignal.WaitOne(0))
                    {
                        break;
                    }
                    await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                }
            }
            return 0;
        }
        catch (Exception error)
        {
            logger.Error("P0 独立媒体 Worker 启动失败", error);
            return 1;
        }
        finally
        {
            await logger.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static async Task<string?> FindExplicitPilotJobAsync(ControlCenterSession session,
        System.Collections.Generic.IReadOnlyList<ProductionJobRecord> jobs, CancellationToken ct)
    {
        foreach (var job in jobs)
        {
            // The existing Wan worker is not the LTX signed worker.
            if (job.ProductionProfile != "production.comfyui.v1"
                || job.Status is not ("Ready" or "Claimed")
                || !P0ThreeShotAcceptanceGate.MaySelectWanJob(job)) continue;
            var plan = await session.GetProductionPlanAsync(job.ProductionJobId, ct).ConfigureAwait(false);
            if (plan.SchemaVersion == "1.1"
                && await P0ThreeShotAcceptanceGate.AllowsJobAsync(session, job.ProductionJobId, ct).ConfigureAwait(false))
                return job.ProductionJobId;
        }
        return null;
    }
}
