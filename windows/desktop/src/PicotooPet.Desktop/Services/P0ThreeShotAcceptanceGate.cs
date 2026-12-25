using System.Security.Cryptography;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Services;

/// <summary>仅首次实机三镜头验收使用；配置不存在时沿用原无人值守调度。</summary>
internal static partial class P0ThreeShotAcceptanceGate
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PicotooPetV2", "MediaWorker", "v1", "three-shot-acceptance.json");

    // ── 首次看到验收配置就写入持久 armed 标记；进程重启不解除门禁。 ──
    private enum Mode { Unattended, Hold, Allow, AllowLtxBatch, DelegatedWan, ScopedWan, ScopedPreparedDirector, PreparedDirectorHeld }
    private sealed record Entry(string JobId, string PlanDigest);
    private sealed record Snapshot(Mode Mode, string? JobId = null, string? PlanDigest = null,
        Entry[]? Batch = null, ScopedGrant? Scoped = null)
    {
        // 01. Bind order and exact digests so a gate edit between discovery
        //     and acquisition cannot substitute or reorder a renderer job.
        public string? BatchIdentity => Batch is null ? null : ProductionSubmissionJournal.Hash(
            string.Join("\n", Batch.Select(item => item.JobId + ":" + item.PlanDigest)));
    }
    internal sealed record LtxSelection(ProductionJobRecord? Job, string? BatchIdentity,
        IReadOnlyList<ProductionJobRecord>? SettledJobs = null);

    // Candidate lookup only; execution still rechecks the Plan and retains
    // the exact existing permit. Unattended never selects a B pilot.
    internal static bool HasExplicitAllowFor(string jobId)
    {
        var gate = Read();
        return gate.Mode == Mode.Allow && gate.JobId == jobId;
    }

    // 01. Candidate discovery only; the Core admission read is still required.
    internal static bool MaySelectWanJob(ProductionJobRecord job)
    {
        var gate = Read();
        return (gate.Mode == Mode.ScopedWan && gate.Scoped is { } scoped
                && scoped.JobId == job.ProductionJobId && scoped.PlanDigest == job.PlanDigest
                && scoped.ExpiresAt > DateTimeOffset.UtcNow)
            || (gate.Mode == Mode.Allow && gate.JobId == job.ProductionJobId)
            || (gate.Mode == Mode.DelegatedWan
                && job.IdempotencyKey.StartsWith("delegated-wan-v11-", StringComparison.Ordinal));
    }

    // 02. Read the three explicitly named Core jobs in operator order.
    //     Only the first uncompleted shot may run. A failed, uncertain or
    //     already-out-of-order job blocks the remaining batch.
    internal static async Task<LtxSelection?> SelectLtxAsync(ControlCenterSession session,
        IReadOnlyList<ProductionJobRecord> listed, CancellationToken ct)
    {
        var gate = Read();
        if (gate.Mode == Mode.Allow)
        {
            var one = listed.FirstOrDefault(job => LtxProductionExecutor.IsSelected(job)
                && job.ProductionJobId == gate.JobId && job.PlanDigest == gate.PlanDigest);
            return one is null ? null : new(one, null);
        }
        if (gate.Mode != Mode.AllowLtxBatch || gate.Batch is null) return null;
        var jobs = await ReadBatchAsync(session, gate, false, ct).ConfigureAwait(false);
        if (jobs is null) return null;
        // 04. All settled candidates unlock CPU assembly only.
        if (jobs.All(LtxProductionExecutor.IsCandidateSettled))
            return new(null, gate.BatchIdentity, jobs);
        var next = NextLtxBatchJob(jobs);
        return next is null ? null : new(next, gate.BatchIdentity);
    }

    internal static async Task<IReadOnlyList<ProductionJobRecord>?> ReadActiveLtxBatchAsync(
        ControlCenterSession session, CancellationToken ct)
    {
        var gate = Read();
        return await ReadBatchAsync(session, gate, true, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ProductionJobRecord>?> ReadBatchAsync(
        ControlCenterSession session, Snapshot gate, bool includeRendering, CancellationToken ct)
    {
        if (gate.Mode != Mode.AllowLtxBatch || gate.Batch is null) return null;
        using var core = session.CreateWorkerChallengePreflightClient();
        var jobs = new List<ProductionJobRecord>();
        var refs = new List<ProductionReferenceAssetV11Record>();
        foreach (var entry in gate.Batch)
        {
            var job = await session.GetProductionJobAsync(entry.JobId, ct).ConfigureAwait(false);
            if (job.ProductionJobId != entry.JobId || job.PlanDigest != entry.PlanDigest
                || (!LtxProductionExecutor.IsSelected(job) && !LtxProductionExecutor.IsCandidateSettled(job)
                    && !(includeRendering && LtxProductionExecutor.IsRendering(job))))
                return null;
            var plan = await core.GetLtxPlanAsync(entry.JobId, ct).ConfigureAwait(false);
            var reference = LtxProductionExecutor.ValidatePlan(job, plan, allowSettled: true, allowRendering: includeRendering);
            if (jobs.Count > 0 && (job.CreativePackageId != jobs[0].CreativePackageId
                || job.CreativePackageDigest != jobs[0].CreativePackageDigest || job.ProjectKey != jobs[0].ProjectKey
                || reference.ApprovalId != refs[0].ApprovalId
                || reference.ApprovalRequestDigest != refs[0].ApprovalRequestDigest))
                return null;
            // 03. Require the exact same ordered keys created by reviewed
            //     three-shot freeze. Never accept unrelated single-shot jobs.
            var expectedKey = "reviewed-ltx-pilot-v12-" + reference.ApprovalId + "-"
                + reference.ApprovalRequestDigest + "-shot-" + (jobs.Count + 1);
            if (job.IdempotencyKey != expectedKey)
            {
                // 03a. A replacement is only a reroll of the original settled
                //      job in this exact position. No arbitrary new shot/job.
                if (!TryRerollOrigin(job.IdempotencyKey, out var sourceId)) return null;
                var source = await session.GetProductionJobAsync(sourceId, ct).ConfigureAwait(false);
                if (source.ProductionJobId != sourceId || source.IdempotencyKey != expectedKey
                    || !LtxProductionExecutor.IsCandidateSettled(source)
                    || source.CreativePackageId != job.CreativePackageId
                    || source.CreativePackageDigest != job.CreativePackageDigest || source.ProjectKey != job.ProjectKey)
                    return null;
                var original = await core.GetLtxPlanAsync(sourceId, ct).ConfigureAwait(false);
                var originalRef = LtxProductionExecutor.ValidatePlan(source, original, allowSettled: true);
                if (originalRef != (reference with { ProductionJobId = originalRef.ProductionJobId,
                        ProductionTaskId = originalRef.ProductionTaskId })
                    || original.GetProperty("prompt").GetString() != plan.GetProperty("prompt").GetString()
                    || original.GetProperty("seed").GetInt32() == plan.GetProperty("seed").GetInt32())
                    return null;
            }
            if (refs.Any(x => x.ShotId == reference.ShotId || x.AssetId == reference.AssetId
                    || x.Sha256 == reference.Sha256 || x.ProductionTaskId == reference.ProductionTaskId))
                return null;
            jobs.Add(job);
            refs.Add(reference);
        }
        return jobs.AsReadOnly();
    }

    internal static bool TryRerollOrigin(string key, out string sourceId)
    {
        const string prefix = "reviewed-ltx-reroll-v12-";
        sourceId = "";
        if (!key.StartsWith(prefix, StringComparison.Ordinal) || key.Length != prefix.Length + 73)
            return false;
        sourceId = key.Substring(prefix.Length, 36);
        return key[prefix.Length + 36] == '-' && ValidJobId(sourceId)
            && ValidJobId(key[(prefix.Length + 37)..]);
    }

    internal static ProductionJobRecord? NextLtxBatchJob(IReadOnlyList<ProductionJobRecord> jobs)
    {
        if (jobs.Count != 3) return null;
        // 01. For replacement, all other shots must already be settled;
        //     unlike initial production, later settled shots are expected.
        var replacements = jobs.Where(job => LtxProductionExecutor.IsSelected(job)
            && TryRerollOrigin(job.IdempotencyKey, out _)).ToArray();
        if (replacements.Length > 0)
            return replacements.Length == 1 && jobs.Count(LtxProductionExecutor.IsCandidateSettled) == 2
                ? replacements[0] : null;
        var first = jobs.FirstOrDefault(job => !LtxProductionExecutor.IsCandidateSettled(job));
        if (first is null || !LtxProductionExecutor.IsSelected(first)) return null;
        var index = Array.IndexOf(jobs.ToArray(), first);
        if (jobs.Skip(index).Any(job => !LtxProductionExecutor.IsSelected(job))) return null;
        return first;
    }

    /// <summary>只读 Core 的不可变 Plan 和真实 digest；失败时不领取 lease 或启动 GPU。</summary>
    internal static async Task<bool> AllowsJobAsync(
        ControlCenterSession session, string jobId, CancellationToken cancellationToken)
    {
        var gate = Read();
        if (gate.Mode == Mode.Unattended) return true;
        if (gate.Mode == Mode.ScopedWan)
        {
            try
            {
                // Selection must obey the same durable approval pin as claim/POST.
                using var permitted = await AcquireWanSubmissionPermitAsync(session, jobId,
                    gate.Scoped!.PlanDigest, cancellationToken).ConfigureAwait(false);
                return IsScopedWanPermit(permitted);
            }
            catch (ProductionWorkerException) { return false; }
        }
        if (gate.Mode != Mode.DelegatedWan && (gate.Mode != Mode.Allow || gate.JobId != jobId)) return false;

        try
        {
            if (gate.Mode == Mode.DelegatedWan)
            {
                // 01. No new authority from the local mode alone or an idempotency key.
                var proof = await session.GetDelegatedWanAdmissionAsync(jobId, cancellationToken)
                    .ConfigureAwait(false);
                return MatchesStandingWanAdmission(proof, jobId, null);
            }
            var jobTask = session.GetProductionJobAsync(jobId, cancellationToken);
            var planTask = session.GetProductionPlanAsync(jobId, cancellationToken);
            await Task.WhenAll(jobTask, planTask).ConfigureAwait(false);
            var job = await jobTask.ConfigureAwait(false);
            var plan = await planTask.ConfigureAwait(false);
            if (plan.SchemaVersion == "1.1")
            {
                // The first B pilot is one sealed four-second I2V shot. Reuse the
                // same exact ALLOW/armed-marker/held-file permit and Core facts.
                if (job.ProductionJobId != jobId || plan.ProductionJobId != jobId
                    || job.PlanDigest != gate.PlanDigest || plan.CreativePackageId != job.CreativePackageId
                    || plan.CreativePackageDigest != job.CreativePackageDigest || plan.ProjectKey != job.ProjectKey
                    || plan.ProductionProfile != "production.comfyui.v1" || plan.TargetRuntimeMs != 4000
                    || plan.Tasks is not { Length: 1 }) return false;
                ProductionExecutionService.ValidateV11FrozenReferenceIdentities(jobId, plan);
                var pilot = plan.Tasks[0];
                if (string.IsNullOrWhiteSpace(pilot.ProductionTaskId) || string.IsNullOrWhiteSpace(pilot.ShotId)
                    || pilot.Order != 1 || pilot.RenderIntent != "IMAGE_TO_VIDEO" || pilot.TargetDurationMs != 4000
                    || pilot.FrameCount != 97 || pilot.Fps != 24
                    // Existing signed v1.1 pilot can use either frozen Core output profile;
                    // v1.0 three-shot approval rules and every other permit check stay unchanged.
                    || !((pilot.Width == 832 && pilot.Height == 480)
                        || (pilot.Width == 480 && pilot.Height == 832))) return false;
                return Convert.ToHexStringLower(SHA256.HashData(CanonicalJson.Serialize(JsonSerializer.SerializeToNode(plan)!))) == gate.PlanDigest;
            }
            if (job.ProductionJobId != jobId
                || plan.ProductionJobId != jobId
                || job.PlanDigest != gate.PlanDigest
                || plan.CreativePackageId != job.CreativePackageId
                || plan.CreativePackageDigest != job.CreativePackageDigest
                || plan.ProjectKey != job.ProjectKey
                || plan.SchemaVersion != "1.0"
                || plan.ProductionProfile != "production.comfyui.v1"
                || plan.Tasks is not { Length: 3 }
                || plan.Tasks.Select(task => task.Order).Where((order, index) => order != index + 1).Any()
                || plan.Tasks.Select(task => task.ProductionTaskId).Distinct(StringComparer.Ordinal).Count() != 3
                || plan.Tasks.Select(task => task.ShotId).Distinct(StringComparer.Ordinal).Count() != 3
                || plan.Tasks.Any(task =>
                    // ── 身份必须非空白；Distinct 无法拒绝单个空 ShotId/TaskId。 ──
                    string.IsNullOrWhiteSpace(task.ProductionTaskId)
                    || string.IsNullOrWhiteSpace(task.ShotId)
                    || task.RenderIntent != "GENERATIVE_VIDEO"
                    || task.ExecutionDisposition != "Executable"
                    || task.WorkflowId != ComfyWorkflowTemplateValidator.T2VWorkflowId
                    || task.TrustedInputAssetRef is not null
                    || task.ReferenceAsset is not null))
            {
                return false;
            }
            // ── 与现有 executor 的 Journal plan digest 使用同一个规范化 JSON 实现。 ──
            var actualDigest = Convert.ToHexString(SHA256.HashData(
                CanonicalJson.Serialize(JsonSerializer.SerializeToNode(plan)!))).ToLowerInvariant();
            return actualDigest == gate.PlanDigest;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // ── 配对断线、Core 未就绪及 Plan 冲突均暂停，不降级到普通调度。 ──
            return false;
        }
    }

    /// <summary>
    /// 在每次新增 Comfy POST 的预留阶段持有只读文件句柄；
    /// Windows 写者无法在 POST 调用期间替换授权文件，已提交的 prompt 不会被撤回。
    /// </summary>
    internal static IDisposable? AcquireSubmissionPermit(string jobId, string planDigest) =>
        AcquireSubmissionPermitAtPath(jobId, planDigest, DefaultPath);

    // 04. Only a deliberate desktop action may arm the existing local gate.
    //     Keep the shared GPU lock and pending journal boundary unchanged.
    internal static void ArmReviewedLtxJobs(IReadOnlyList<ProductionJobRecord> jobs)
    {
        var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
        using var gpu = journal.AcquireGpu();
        if (journal.Pending().Count != 0)
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        ArmReviewedLtxJobsAtPath(jobs, DefaultPath);
    }

    internal static void ArmReviewedLtxJobsAtPath(IReadOnlyList<ProductionJobRecord> jobs, string path)
    {
        // 05. This method writes only the narrow exact operator permit.
        //     It cannot register references, claim leases or issue media POST.
        if (jobs.Count is not (1 or 3) || jobs.Any(job => !LtxProductionExecutor.IsSelected(job)
            || !ValidJobId(job.ProductionJobId) || !ValidDigest(job.PlanDigest))
            || jobs.Select(job => job.ProductionJobId).Distinct(StringComparer.Ordinal).Count() != jobs.Count
            || jobs.Select(job => job.PlanDigest).Distinct(StringComparer.Ordinal).Count() != jobs.Count
            || jobs.Any(job => job.CreativePackageId != jobs[0].CreativePackageId
                || job.CreativePackageDigest != jobs[0].CreativePackageDigest || job.ProjectKey != jobs[0].ProjectKey))
            throw new ProductionWorkerException("LTX_OPERATOR_BATCH_INVALID");
        var raw = jobs.Count == 1
            ? JsonSerializer.SerializeToUtf8Bytes(new { schema_version = "1.0", mode = "allow",
                production_job_id = jobs[0].ProductionJobId, plan_digest = jobs[0].PlanDigest })
            : JsonSerializer.SerializeToUtf8Bytes(new { schema_version = "1.1", mode = "allow_ltx_batch",
                jobs = jobs.Select(job => new { production_job_id = job.ProductionJobId, plan_digest = job.PlanDigest }) });
        if (raw.Length > 1024) throw new ProductionWorkerException("LTX_OPERATOR_BATCH_INVALID");

        // 06. Existing valid HOLD is the only writable starting mode.
        //     A different ALLOW or corrupt/missing armed file must not be
        //     silently overwritten. FileShare.None protects the pinned POST.
        for (DirectoryInfo? current = new(Path.GetDirectoryName(path)!);
            current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("P0_ACCEPTANCE_PATH_INVALID");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new ProductionWorkerException("LTX_OPERATOR_HOLD_REQUIRED");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 4096, options: FileOptions.WriteThrough);
        if (stream.Length is <= 0 or > 1024)
            throw new ProductionWorkerException("LTX_OPERATOR_HOLD_REQUIRED");
        var prior = new byte[(int)stream.Length];
        stream.ReadExactly(prior);
        if (prior.AsSpan().SequenceEqual(raw)) return;
        using var currentDocument = JsonDocument.Parse(prior);
        var currentRoot = currentDocument.RootElement;
        if (currentRoot.ValueKind != JsonValueKind.Object || currentRoot.EnumerateObject().Count() != 2
            || !currentRoot.TryGetProperty("schema_version", out var version) || version.ValueKind != JsonValueKind.String
            || version.GetString() != "1.0" || !currentRoot.TryGetProperty("mode", out var mode)
            || mode.ValueKind != JsonValueKind.String || mode.GetString() != "hold")
            throw new ProductionWorkerException("LTX_OPERATOR_HOLD_REQUIRED");
        var markerPath = path + ".armed";
        if (!MarkerExists(markerPath))
        {
            using var marker = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 8, FileOptions.WriteThrough);
            marker.WriteByte(1);
            marker.Flush(flushToDisk: true);
        }
        // 07. A crash during exclusive write leaves invalid JSON (HOLD).
        //     The durable armed marker prevents deletion from enabling work.
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(raw);
        stream.Flush(flushToDisk: true);
    }

    // 11. Story batch lifecycle (P0-A). A finished story returns its permit to
    //     HOLD in code, so the next story is armed without editing this file.
    //     HOLD only ever removes permission: it cannot claim, sign or POST.
    //     In-flight work (rendering / leased) is never closed; an unfinished
    //     story is closed only by an explicit abandon. Same GPU lock + journal.
    private static readonly HashSet<string> InFlightStatuses = new(StringComparer.Ordinal)
        { "Claimed", "Preflight", "Rendering", "Collecting", "QualityCheck" };

    // 11a. Before arming a DIFFERENT batch. An exact retry of the same batch is unchanged.
    internal static Task ReturnFinishedLtxBatchToHoldAsync(IReadOnlyList<ProductionJobRecord> next,
        Func<string, CancellationToken, Task<ProductionJobRecord>> readJob, CancellationToken ct) =>
        CloseActiveIfFinishedAsync(
            active => active.SequenceEqual(next.Select(job => new Entry(job.ProductionJobId, job.PlanDigest ?? ""))),
            _ => false, readJob, ct);

    // 11b. Before ANY FLUX first frames (same story or another). The FLUX
    //      runner only starts under HOLD, so a FINISHED batch must close here;
    //      keeping a finished same-story permit blocked its own rerolls.
    //      An unfinished batch is never closed: it stops with NOT_FINISHED.
    internal static Task ReturnFinishedLtxBatchToHoldBeforeFluxAsync(
        Func<string, CancellationToken, Task<ProductionJobRecord>> readJob, CancellationToken ct) =>
        ReturnFinishedLtxBatchToHoldBeforeFluxAtAsync(DefaultPath,
            new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot), readJob, ct);

    internal static async Task ReturnFinishedLtxBatchToHoldBeforeFluxAtAsync(string path,
        ProductionSubmissionJournal journal,
        Func<string, CancellationToken, Task<ProductionJobRecord>> readJob, CancellationToken ct)
    {
        var active = ActiveEntries(ReadAt(path));
        if (active is null) return;
        var current = new List<ProductionJobRecord>();
        foreach (var entry in active)
            current.Add(await readJob(entry.JobId, ct).ConfigureAwait(false));
        using var gpu = journal.AcquireGpu();
        if (journal.Pending().Count != 0) throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        ReturnLtxBatchToHoldAtPath(current, abandonUnfinished: false, path);
    }

    // 11c. Owner "放弃未开始的视频批次": close the ACTIVE batch from its own
    //      facts. In-flight or leased shots are refused by the writer below.
    internal static Task<int> AbandonUnstartedLtxBatchAsync(
        Func<string, CancellationToken, Task<ProductionJobRecord>> readJob, CancellationToken ct) =>
        AbandonUnstartedLtxBatchAtAsync(DefaultPath,
            new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot), readJob, ct);

    internal static async Task<int> AbandonUnstartedLtxBatchAtAsync(string path, ProductionSubmissionJournal journal,
        Func<string, CancellationToken, Task<ProductionJobRecord>> readJob, CancellationToken ct)
    {
        var active = ActiveEntries(ReadAt(path));
        if (active is null) return 0;
        var current = new List<ProductionJobRecord>();
        foreach (var entry in active)
            current.Add(await readJob(entry.JobId, ct).ConfigureAwait(false));
        using var gpu = journal.AcquireGpu();
        if (journal.Pending().Count != 0) throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        ReturnLtxBatchToHoldAtPath(current, abandonUnfinished: true, path);
        return current.Count;
    }

    internal static bool BelongsToStory(IReadOnlyList<ProductionJobRecord> jobs, string creativePackageId) =>
        jobs.Count != 0 && jobs.All(job => string.Equals(job.CreativePackageId, creativePackageId, StringComparison.Ordinal));

    private static async Task CloseActiveIfFinishedAsync(Func<Entry[], bool> keepByEntries,
        Func<IReadOnlyList<ProductionJobRecord>, bool> keepByJobs,
        Func<string, CancellationToken, Task<ProductionJobRecord>> readJob, CancellationToken ct)
    {
        var active = ActiveEntries(ReadAt(DefaultPath));
        if (active is null || keepByEntries(active)) return;
        var current = new List<ProductionJobRecord>();
        foreach (var entry in active)
            current.Add(await readJob(entry.JobId, ct).ConfigureAwait(false));
        if (keepByJobs(current)) return;
        var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
        using var gpu = journal.AcquireGpu();
        if (journal.Pending().Count != 0) throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        ReturnLtxBatchToHoldAtPath(current, abandonUnfinished: false, DefaultPath);
    }

    internal static void ReturnLtxBatchToHoldAtPath(IReadOnlyList<ProductionJobRecord> current,
        bool abandonUnfinished, string path)
    {
        for (DirectoryInfo? directory = new(Path.GetDirectoryName(path)!); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("P0_ACCEPTANCE_PATH_INVALID");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new ProductionWorkerException("LTX_BATCH_CHANGED");
        // FileShare.None: an active submission permit makes this throw IOException.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
            4096, FileOptions.WriteThrough);
        if (stream.Length is <= 0 or > 1024) throw new ProductionWorkerException("LTX_BATCH_CHANGED");
        var gate = Parse(stream);
        if (gate.Mode == Mode.Hold) return; // 11b. Already closed: idempotent.
        var active = ActiveEntries(gate);
        if (active is null || current.Count != active.Length
            || !active.SequenceEqual(current.Select(job => new Entry(job.ProductionJobId, job.PlanDigest ?? ""))))
            throw new ProductionWorkerException("LTX_BATCH_CHANGED");
        if (current.Any(job => InFlightStatuses.Contains(job.Status) || job.LeaseExecutorId is not null
                || job.LeaseExpiresAt is not null))
            throw new ProductionWorkerException("LTX_BATCH_IN_FLIGHT");
        var finished = current.All(job => LtxProductionExecutor.IsCandidateSettled(job)
            || job.Status is "Failed" or "Cancelled");
        if (!finished && !abandonUnfinished) throw new ProductionWorkerException("LTX_BATCH_NOT_FINISHED");
        var hold = JsonSerializer.SerializeToUtf8Bytes(new { schema_version = "1.0", mode = "hold" });
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(hold);
        stream.Flush(flushToDisk: true);
    }

    private static Entry[]? ActiveEntries(Snapshot gate) => gate.Mode switch
    {
        Mode.AllowLtxBatch when gate.Batch is not null => gate.Batch,
        Mode.Allow when gate.JobId is not null && gate.PlanDigest is not null => new[] { new Entry(gate.JobId, gate.PlanDigest) },
        _ => null,
    };

    // 08. Explicit single-shot replacement of an entirely settled batch.
    //     The same GPU lock and journal protect the compare-and-swap.
    internal static void ReplaceSettledLtxShot(IReadOnlyList<ProductionJobRecord> previous,
        int index, ProductionJobRecord replacement)
    {
        var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
        using var gpu = journal.AcquireGpu();
        if (journal.Pending().Count != 0) throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        ReplaceSettledLtxShotAtPath(previous, index, replacement, DefaultPath);
    }

    internal static void ReplaceSettledLtxShotAtPath(IReadOnlyList<ProductionJobRecord> previous,
        int index, ProductionJobRecord replacement, string path)
    {
        if (previous.Count != 3 || index is < 0 or > 2
            || previous.Any(job => !LtxProductionExecutor.IsCandidateSettled(job)
                || !ValidJobId(job.ProductionJobId) || !ValidDigest(job.PlanDigest))
            || previous.Select(job => job.ProductionJobId).Distinct().Count() != 3
            || previous.Select(job => job.PlanDigest).Distinct().Count() != 3
            || previous.Any(job => job.CreativePackageId != replacement.CreativePackageId
                || job.CreativePackageDigest != replacement.CreativePackageDigest || job.ProjectKey != replacement.ProjectKey)
            || !LtxProductionExecutor.IsSelected(replacement) || !ValidJobId(replacement.ProductionJobId)
            || !ValidDigest(replacement.PlanDigest) || !TryRerollOrigin(replacement.IdempotencyKey, out var source)
            || source != (TryRerollOrigin(previous[index].IdempotencyKey, out var original)
                ? original : previous[index].ProductionJobId)
            || previous.Any(job => job.ProductionJobId == replacement.ProductionJobId || job.PlanDigest == replacement.PlanDigest))
            throw new ProductionWorkerException("LTX_REROLL_BATCH_INVALID");

        // 09. Never replace a different, changed or active permit. Crash
        //     during exclusive write fails closed via the existing armed marker.
        for (DirectoryInfo? current = new(Path.GetDirectoryName(path)!); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("P0_ACCEPTANCE_PATH_INVALID");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || !MarkerExists(path + ".armed"))
            throw new ProductionWorkerException("LTX_REROLL_BATCH_INVALID");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
            4096, FileOptions.WriteThrough);
        if (stream.Length is <= 0 or > 1024) throw new ProductionWorkerException("LTX_REROLL_BATCH_INVALID");
        var gate = Parse(stream);
        if (gate.Mode != Mode.AllowLtxBatch || gate.Batch is null
            || !gate.Batch.SequenceEqual(previous.Select(job => new Entry(job.ProductionJobId, job.PlanDigest!))))
            throw new ProductionWorkerException("LTX_REROLL_BATCH_CHANGED");
        var jobs = previous.ToArray();
        jobs[index] = replacement;
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { schema_version = "1.1", mode = "allow_ltx_batch",
            jobs = jobs.Select(job => new { production_job_id = job.ProductionJobId, plan_digest = job.PlanDigest }) });
        if (raw.Length > 1024) throw new ProductionWorkerException("LTX_REROLL_BATCH_INVALID");
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(raw);
        stream.Flush(flushToDisk: true);
    }

    // 10. LTX alone may consume a batch permit. Legacy Wan permits below
    //     cannot use batch entries, and missing config never authorizes LTX.
    internal static IDisposable AcquireLtxSubmissionPermit(string jobId, string planDigest, string? batchIdentity) =>
        AcquireLtxSubmissionPermitAtPath(jobId, planDigest, batchIdentity, DefaultPath);

    internal static IDisposable AcquireLtxSubmissionPermitAtPath(
        string jobId, string planDigest, string? batchIdentity, string path)
    {
        FileStream? stream = null;
        try
        {
            stream = OpenGate(path) ?? throw new IOException("LTX_EXPLICIT_PERMIT_REQUIRED");
            var gate = Parse(stream);
            var allowed = batchIdentity is null
                ? gate.Mode == Mode.Allow && gate.JobId == jobId && gate.PlanDigest == planDigest
                : gate.Mode == Mode.AllowLtxBatch && gate.BatchIdentity == batchIdentity
                    && gate.Batch!.Any(item => item.JobId == jobId && item.PlanDigest == planDigest);
            if (!allowed) throw new IOException("LTX_EXPLICIT_PERMIT_REQUIRED");
            return stream;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            stream?.Dispose();
            throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
        }
    }

    // 01. Deliberate local configuration only. Neither the worker nor a Goal
    //     invokes this method. A single exact Prepared intent may survive upgrade HOLD.
    internal static async Task EnableDelegatedWanAtPathAsync(string jobId, string planDigest,
        string path, ProductionSubmissionJournal journal,
        Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> readAdmission,
        CancellationToken ct)
    {
        if (!ValidJobId(jobId) || !ValidDigest(planDigest))
            throw new ProductionWorkerException("DELEGATED_WAN_CONFIGURATION_INVALID");
        ct.ThrowIfCancellationRequested();
        using var gpu = journal.AcquireGpu();
        var pending = journal.Pending();
        if (pending.Count != 0 && (pending.Count != 1
            || !ValidJobId(pending[0].TaskId) || !ValidDigest(pending[0].GraphDigest)
            || !pending[0].IsPreparedFor(jobId, pending[0].TaskId, planDigest)))
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");

        // 02. Keep the existing gate exclusively open through the live Core
        //     admission check and policy write. Never replace an active LTX
        //     or exact-job permit, a missing file, or malformed HOLD.
        using var stream = OpenStandingPolicyForChange(path, out var mode);
        var proof = await readAdmission(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!MatchesStandingWanAdmission(proof, jobId, planDigest))
            throw new ProductionWorkerException("DELEGATED_WAN_ADMISSION_REQUIRED");
        // 03. Configuration never settles the journal or grants a recovery lease.
        //     The signed claimant must still prove the exact prior reservation.
        if (!journal.Pending().SequenceEqual(pending))
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        if (mode == Mode.Hold)
            WriteStandingPolicy(stream, "delegated_wan");
    }

    // 03. Explicit stop only removes permission. No Core access or new
    //     GPU work; an in-flight permit retains its existing file lock.
    internal static void DisableDelegatedWanAtPath(string path)
    {
        using var stream = OpenStandingPolicyForChange(path, out var mode);
        if (mode == Mode.DelegatedWan)
            WriteStandingPolicy(stream, "hold");
    }

    // 01. Evidence reconciliation is permission-neutral and must retain
    //     explicit armed HOLD for its entire local operation.
    internal static IDisposable RequireRecoveryHoldAtPath(string path)
    {
        var stream = OpenStandingPolicyForChange(path, out var mode);
        if (mode == Mode.Hold) return stream;
        stream.Dispose();
        throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
    }

    private static FileStream OpenStandingPolicyForChange(string path, out Mode mode)
    {
        // 04. Preserve the durable armed marker, reject links and require an
        //     already armed, explicit, well-formed policy. Do not create it.
        for (DirectoryInfo? current = new(Path.GetDirectoryName(path)!);
            current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("P0_ACCEPTANCE_PATH_INVALID");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || !MarkerExists(path + ".armed"))
            throw new ProductionWorkerException("DELEGATED_WAN_CONFIGURATION_INVALID");
        var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 4096, options: FileOptions.WriteThrough);
        try
        {
            if (stream.Length is <= 0 or > 512)
                throw new ProductionWorkerException("DELEGATED_WAN_CONFIGURATION_INVALID");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
                || !root.TryGetProperty("schema_version", out var version)
                || version.ValueKind != JsonValueKind.String || version.GetString() != "1.0"
                || !root.TryGetProperty("mode", out var value) || value.ValueKind != JsonValueKind.String
                || value.GetString() is not ("hold" or "delegated_wan"))
                throw new ProductionWorkerException("DELEGATED_WAN_CONFIGURATION_INVALID");
            mode = value.GetString() == "hold" ? Mode.Hold : Mode.DelegatedWan;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void WriteStandingPolicy(FileStream stream, string mode)
    {
        // 05. Existing armed marker makes an interrupted write fail closed.
        //     Future claims and POSTs still require their own fresh Core proof.
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { schema_version = "1.0", mode });
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(raw);
        stream.Flush(flushToDisk: true);
    }

    // 01. Only shipping v1.1 uses this method. Legacy, LTX and generic permit
    //     callers never acquire standing-mode permission. Hold the same local
    //     read handle while Core checks the live grant and throughout claim/POST.
    internal static Task<IDisposable> AcquireWanSubmissionPermitAsync(
        ControlCenterSession session, string jobId, string planDigest, CancellationToken ct) =>
        AcquireWanSubmissionPermitAtPathAsync(jobId, planDigest, DefaultPath,
            token => session.GetDelegatedWanAdmissionAsync(jobId, token), ct,
            token => session.GetScopedWanAdmissionAsync(jobId, token));

    internal static async Task<IDisposable> AcquireWanSubmissionPermitAtPathAsync(
        string jobId, string planDigest, string path,
        Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> readAdmission,
        CancellationToken ct,
        Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>>? readScopedAdmission = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        FileStream? stream = null;
        utcNow ??= static () => DateTimeOffset.UtcNow;
        try
        {
            stream = OpenGate(path);
            if (stream is null) throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
            var gate = Parse(stream);
            if (gate.Mode == Mode.Allow && gate.JobId == jobId && gate.PlanDigest == planDigest)
                return stream;
            if (gate.Mode == Mode.ScopedWan)
            {
                var scoped = gate.Scoped!;
                if (readScopedAdmission is null || !scoped.MatchesJob(jobId, planDigest, utcNow())
                    || !ScopedActivationMatches(path, scoped))
                    throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
                var live = await readScopedAdmission(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (ReadScopedGrant(live, jobId, planDigest, utcNow()) != scoped)
                    throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
                return new ScopedPermit(stream, scoped.ExpiresAt);
            }
            if (gate.Mode != Mode.DelegatedWan)
                throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
            var proof = await readAdmission(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!MatchesStandingWanAdmission(proof, jobId, planDigest))
                throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
            return stream;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stream?.Dispose();
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            stream?.Dispose();
            throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
        }
    }

    private static bool MatchesStandingWanAdmission(ProductionDelegatedWanAdmissionRecord? proof,
        string jobId, string? expectedDigest) =>
        proof is not null && proof.SchemaVersion == "delegated_wan_admission.v1"
        && proof.ScopeKind is null && proof.ExpiresAt is null
        && ValidJobId(jobId) && proof.ProductionJobId == jobId && ValidDigest(proof.PlanDigest)
        && (expectedDigest is null || proof.PlanDigest == expectedDigest)
        && ValidJobId(proof.ApprovalId) && ValidDigest(proof.ApprovalRequestDigest);

    // ── 参数化只读入口供现有 Windows smoke 使用；正式入口仍固定 LocalAppData。 ──
    internal static IDisposable? AcquireSubmissionPermitAtPath(string jobId, string planDigest, string path)
    {
        FileStream? stream = null;
        try
        {
            stream = OpenGate(path);
            if (stream is null) return null; // ── 默认无人值守完全不变。 ──
            var gate = Parse(stream);
            if (gate.Mode != Mode.Allow || gate.JobId != jobId || gate.PlanDigest != planDigest)
                throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
            return stream;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            stream?.Dispose();
            throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
        }
    }

    /// <summary>无文件表示原模式；有文件但任何错误均只能解释为 HOLD。</summary>
    private static Snapshot Read() => ReadAt(DefaultPath);

    private static Snapshot ReadAt(string path)
    {
        try
        {
            using var stream = OpenGate(path);
            return stream is null ? new(Mode.Unattended) : Parse(stream);
        }
        catch (ProductionWorkerException error) when (error.Code == "PREPARED_DIRECTOR_POLICY_ARMED_REQUIRED")
        {
            // A recognizable prepared reservation without its durable armed marker is still
            // excluded from old work; it never arms itself or becomes legacy research HOLD.
            return new(Mode.PreparedDirectorHeld);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // An unreadable/oversized/reparse or otherwise ambiguous policy cannot be
            // distinguished from a prepared reservation. Existing parsed legacy modes
            // retain their semantics; ordinary missing/unattended is unchanged.
            return new(Mode.PreparedDirectorHeld);
        }
    }

    private static FileStream? OpenGate(string path)
    {
        // ── 既有目录的重解析点不能用于替换验收文件或 armed 标记。 ──
        for (DirectoryInfo? current = new(Path.GetDirectoryName(path)!);
            current is not null; current = current.Parent)
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("P0_ACCEPTANCE_PATH_INVALID");
        }
        var markerPath = path + ".armed";
        FileAttributes gateAttributes;
        try
        {
            gateAttributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            // ── 尚未启用过时维持旧无人值守；已 armed 时删除配置只能 HOLD。 ──
            if (MarkerExists(markerPath))
                throw new IOException("P0_ACCEPTANCE_FILE_MISSING");
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            if (MarkerExists(markerPath))
                throw new IOException("P0_ACCEPTANCE_FILE_MISSING");
            return null;
        }
        if ((gateAttributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("P0_ACCEPTANCE_PATH_INVALID");

        // ── 先持久化 armed，再读取 HOLD/ALLOW；写入失败不能降级无人值守。 ──
        if (MarkerExists(markerPath) == false)
        {
            // Scoped permission is never implicitly armed by a read, including after deletion.
            using (var candidate = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    if (candidate.Length > PreparedDirectorScopedPolicy.MaximumBytes)
                        throw new IOException("P0_ACCEPTANCE_FILE_INVALID");
                    var scopedMode = Parse(candidate).Mode;
                    if (scopedMode is Mode.ScopedPreparedDirector or Mode.PreparedDirectorHeld)
                        throw new ProductionWorkerException("PREPARED_DIRECTOR_POLICY_ARMED_REQUIRED");
                    if (candidate.Length <= 512 && scopedMode == Mode.ScopedWan)
                        throw new IOException("P0_ACCEPTANCE_MARKER_INVALID");
                }
                catch (JsonException)
                {
                    // Do not let recognizable truncated prepared metadata create an armed
                    // marker. Preserve the established generic legacy-corrupt first-read rule.
                    if (ContainsPreparedModeToken(candidate))
                        throw new ProductionWorkerException("PREPARED_DIRECTOR_POLICY_ARMED_REQUIRED");
                    // Malformed legacy content still arms HOLD before parsing again.
                    // Deleting the corrupt policy later must never restore unattended.
                }
            }
            using var marker = new FileStream(markerPath, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.Read, bufferSize: 8, options: FileOptions.WriteThrough);
            if (marker.Length == 0)
            {
                marker.WriteByte(1);
                marker.Flush(flushToDisk: true);
            }
        }
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 1024)
        {
            stream.Dispose();
            throw new IOException("P0_ACCEPTANCE_FILE_INVALID");
        }
        return stream;
    }

    private static bool ContainsPreparedModeToken(Stream stream)
    {
        // Only inspect already held, bounded bytes; no unbounded parse or read, and no
        // path reopen. Valid JSON recognition is authoritative before this conservative guard.
        if (stream.Length > PreparedDirectorScopedPolicy.MaximumBytes) return true;
        stream.Position = 0;
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes.AsSpan().IndexOf("scoped_prepared_director"u8) >= 0;
    }
    private static bool MarkerExists(string markerPath)
    {
        try
        {
            var attributes = File.GetAttributes(markerPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("P0_ACCEPTANCE_MARKER_INVALID");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Snapshot Parse(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        // Never reinterpret a recognizable prepared mode with malformed fields as the legacy
        // research-permitted HOLD. Only an explicit new-format exact permit can later select it.
        if (PreparedDirectorScopedPolicy.Recognizes(root))
        {
            try
            {
                if (stream.Length > PreparedDirectorScopedPolicy.MaximumBytes) return new(Mode.PreparedDirectorHeld);
                _ = PreparedDirectorScopedPolicy.Parse(root);
                return new(Mode.ScopedPreparedDirector);
            }
            catch (InvalidDataException) { return new(Mode.PreparedDirectorHeld); }
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("schema_version", out var version)
            || version.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("mode", out var mode)
            || mode.ValueKind != JsonValueKind.String)
            return new(Mode.Hold);
        var count = root.EnumerateObject().Count();
        // 05. New explicit batch mode is distinct from the old exact single
        //     job gate. Reject extra/duplicate keys, nil IDs and duplicates.
        if (version.GetString() == "1.1")
        {
            if (mode.GetString() != "allow_ltx_batch" || count != 3
                || !root.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array
                || jobs.GetArrayLength() != 3) return new(Mode.Hold);
            var entries = new List<Entry>();
            foreach (var item in jobs.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2
                    || !item.TryGetProperty("production_job_id", out var id) || id.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("plan_digest", out var hash) || hash.ValueKind != JsonValueKind.String
                    || !ValidJobId(id.GetString()) || !ValidDigest(hash.GetString())
                    || entries.Any(x => x.JobId == id.GetString() || x.PlanDigest == hash.GetString()))
                    return new(Mode.Hold);
                entries.Add(new(id.GetString()!, hash.GetString()!));
            }
            return new(Mode.AllowLtxBatch, Batch: entries.ToArray());
        }
        if (version.GetString() != "1.0" || stream.Length > 512) return new(Mode.Hold);
        if (mode.GetString() == "hold" && count == 2)
            return new(Mode.Hold);
        // 02. Explicit standing policy, not a reinterpretation of the old HOLD.
        if (mode.GetString() == "delegated_wan" && count == 2)
            return new(Mode.DelegatedWan);
        if (mode.GetString() == "scoped_wan")
            return ParseScopedPolicy(root, count);
        if (mode.GetString() != "allow" || count != 4
            || !root.TryGetProperty("production_job_id", out var job)
            || !root.TryGetProperty("plan_digest", out var digest)
            || job.ValueKind != JsonValueKind.String
            || digest.ValueKind != JsonValueKind.String)
            return new(Mode.Hold);
        var jobId = job.GetString();
        var sha = digest.GetString();
        if (!Guid.TryParseExact(jobId, "D", out var parsedJobId)
            || !string.Equals(jobId, parsedJobId.ToString("D"), StringComparison.Ordinal)
            || sha is null || sha.Length != 64
            || sha.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            return new(Mode.Hold);
        return new(Mode.Allow, jobId, sha);
    }

    private static bool ValidJobId(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;

    private static bool ValidDigest(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
