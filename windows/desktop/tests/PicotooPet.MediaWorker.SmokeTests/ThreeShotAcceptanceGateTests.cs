using System.IO;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services.ProductionReference;
using System.Text.Json;

namespace PicotooPet.MediaWorker.SmokeTests;

/// <summary>真实 Windows 文件共享语义，纯离线 HOLD/ALLOW/重启门禁回归。</summary>
internal static class ThreeShotAcceptanceGateTests
{
    private const string JobId = "eaad8d1e-4f83-48bd-88f5-3a1d7fa6b352";
    private static readonly string Digest = new('a', 64);

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "p0-three-shot-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "three-shot-acceptance.json");
        try
        {
            // ── 未曾创建配置时沿用旧无人值守行为，且不能隐式 armed。 ──
            using (var unattended = P0ThreeShotAcceptanceGate.AcquireSubmissionPermitAtPath(JobId, Digest, path))
                RecoveryTests.Assert(unattended is null, "missing never-armed config must remain unattended");
            RecoveryTests.Assert(!File.Exists(path + ".armed"), "missing default cannot create marker");

            // ── HOLD 和非法配置不允许 Core claim/Comfy POST 的任何许可。 ──
            File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}");
            AssertHeld(path, JobId, Digest);
            RecoveryTests.Assert(File.Exists(path + ".armed"), "first observation must persist armed marker");
            File.WriteAllText(path, "{invalid-json");
            AssertHeld(path, JobId, Digest);
            File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"allow\",\"production_job_id\":\"wrong\",\"plan_digest\":\"bad\"}");
            AssertHeld(path, JobId, Digest);

            // ── 精确匹配指定 Job + SHA-256 才能 ALLOW；其它 Job/digest 均 HOLD。 ──
            File.WriteAllText(path, Allow(JobId, Digest));
            AssertHeld(path, Guid.NewGuid().ToString("D"), Digest);
            AssertHeld(path, JobId, new string('b', 64));
            using (var allowed = P0ThreeShotAcceptanceGate.AcquireSubmissionPermitAtPath(JobId, Digest, path))
            {
                RecoveryTests.Assert(allowed is not null, "exact ALLOW must acquire read-only permit");
                // ── Permit 存续期间拒绝配置原地覆盖，覆盖 claim 或 POST 临界区。 ──
                var writeDenied = false;
                try { File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}"); }
                catch (IOException) { writeDenied = true; }
                catch (UnauthorizedAccessException) { writeDenied = true; }
                RecoveryTests.Assert(writeDenied, "active permit must prevent HOLD replacement on Windows");
            }

            // ── 配置删除后的持久标记模拟 Worker 进程完全重启，仍拒绝新 POST。 ──
            File.Delete(path);
            AssertHeld(path, JobId, Digest);
            File.WriteAllText(path, Allow(JobId, Digest));
            using (var resumed = P0ThreeShotAcceptanceGate.AcquireSubmissionPermitAtPath(JobId, Digest, path))
                RecoveryTests.Assert(resumed is not null, "explicit restored ALLOW may resume same job");
            File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}");
            AssertHeld(path, JobId, Digest);
            VerifyDelegatedWanMode(path);
            VerifyDelegatedWanConfiguration(Path.Combine(root, "delegated-config.json"));
            VerifyScopedWan(Path.Combine(root, "scoped-wan.json"));
            VerifyLtxBatch(path);
            VerifyStoryBatchLifecycle(Path.Combine(root, "lifecycle-acceptance.json"));
            Console.WriteLine("P0_THREE_SHOT_GATE_FILE_HOLD_ALLOW_RESTART=PASS");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void VerifyScopedWan(string path)
    {
        const string hold = "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}";
        // Malformed pre-existing policy must still arm durable HOLD on first read.
        var corruptFirstRead = path + ".corrupt-first-read";
        File.WriteAllText(corruptFirstRead, "{invalid");
        AssertHeld(corruptFirstRead, JobId, Digest);
        RecoveryTests.Assert(File.Exists(corruptFirstRead + ".armed"), "corrupt first read must preserve durable HOLD");
        File.Delete(corruptFirstRead);
        AssertHeld(corruptFirstRead, JobId, Digest);
        var journalRoot = Path.Combine(Path.GetDirectoryName(path)!, "scoped-wan-journal");
        var journal = new ProductionSubmissionJournal(journalRoot);
        for (var i = 0; i < 131; i++)
            journal.Save(new ProductionSubmission(JobId, $"archived-fixture-{i}", Digest, Digest, "Settled", null));
        void AssertHistory() => RecoveryTests.Assert(
            Directory.EnumerateFiles(journalRoot, "*.submission.json").Count() == 131,
            "scoped operator must never prune settled evidence during inspection");
        var now = DateTimeOffset.UtcNow;
        var proof = new ProductionDelegatedWanAdmissionRecord("delegated_wan_admission.v1",
            JobId, Digest, "10000000-0000-4000-8000-000000000002", new string('c', 64),
            "single_production", now.AddMinutes(10));
        var otherId = Guid.NewGuid().ToString("D");
        var reads = 0;
        Task<ProductionDelegatedWanAdmissionRecord> Good(CancellationToken _) { reads++; return Task.FromResult(proof); }
        void Enable(Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> get) =>
            P0ThreeShotAcceptanceGate.EnableScopedWanAtPathAsync(JobId, Digest, path, journal,
                get, CancellationToken.None, () => now).GetAwaiter().GetResult();
        IDisposable Acquire(string job, string digest, Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> get) =>
            P0ThreeShotAcceptanceGate.AcquireWanSubmissionPermitAtPathAsync(job, digest, path,
                _ => throw new InvalidOperationException("standing admission called from scoped gate"),
                CancellationToken.None, get, () => now).GetAwaiter().GetResult();
        static void Denied(string code, Action action)
        {
            try { action(); }
            catch (ProductionWorkerException error) when (error.Code == code) { return; }
            throw new InvalidOperationException("expected denial: " + code);
        }
        void NoPermit(string job, string digest, Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> get) =>
            Denied("P0_THREE_SHOT_ACCEPTANCE_HELD", () => { using var forbidden = Acquire(job, digest, get); });

        File.WriteAllText(path, hold);
        Denied("SCOPED_WAN_CONFIGURATION_INVALID", () => Enable(Good));
        AssertHistory();
        AssertHeld(path, JobId, Digest); // fixture-only marker creation
        File.WriteAllText(path, "{invalid");
        try { Enable(Good); throw new InvalidOperationException("malformed HOLD accepted"); }
        catch (JsonException) { }
        File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"delegated_wan\"}");
        Denied("SCOPED_WAN_CONFIGURATION_INVALID", () => Enable(Good));
        Denied("P0_THREE_SHOT_ACCEPTANCE_HELD", () =>
        {
            using var forbidden = P0ThreeShotAcceptanceGate.AcquireWanSubmissionPermitAtPathAsync(
                JobId, Digest, path, Good, CancellationToken.None).GetAwaiter().GetResult();
        });
        reads = 0;
        File.WriteAllText(path, hold);
        NoPermit(JobId, Digest, Good);
        RecoveryTests.Assert(reads == 0, "HOLD must not consult scoped Core");
        using (journal.AcquireGpu()) Denied("MEDIA_WORKER_BUSY", () => Enable(Good));
        var pending = new ProductionSubmission(JobId, "fixture-task", Digest, Digest, "Submitting", null);
        journal.Save(pending);
        Denied("MEDIA_PENDING_RECONCILIATION", () => Enable(Good));
        journal.Save(pending with { Phase = "Settled" });
        Denied("SCOPED_WAN_ADMISSION_REQUIRED", () => Enable(_ => Task.FromResult(proof with { PlanDigest = new string('b', 64) })));
        Denied("SCOPED_WAN_ADMISSION_REQUIRED", () => Enable(_ => Task.FromResult(proof with { ScopeKind = null })));
        Denied("SCOPED_WAN_ADMISSION_REQUIRED", () => Enable(_ => Task.FromResult(proof with { ExpiresAt = now })));
        RecoveryTests.Assert(File.ReadAllText(path) == hold, "failure must not change HOLD");

        Enable(Good);
        Denied("SCOPED_WAN_OTHER_MEDIA_HELD", () => P0ThreeShotAcceptanceGate.RequireNoScopedWanReservation(path));
        Denied("SCOPED_WAN_CONFIGURATION_INVALID", () => Enable(Good));
        var expectedReads = reads;
        NoPermit(otherId, Digest, Good);
        NoPermit(JobId, new string('d', 64), Good);
        AssertHeld(path, JobId, Digest); // legacy/LTX cannot use scoped permit
        RecoveryTests.Assert(reads == expectedReads, "another job/plan must not consult Core");
        NoPermit(JobId, Digest, _ => Task.FromResult(proof with { ApprovalRequestDigest = new string('f', 64) }));
        NoPermit(JobId, Digest, _ => Task.FromResult(proof with { ExpiresAt = proof.ExpiresAt!.Value.AddMinutes(1) }));
        NoPermit(JobId, Digest, _ => Task.FromException<ProductionDelegatedWanAdmissionRecord>(new IOException("revoked")));
        using (var permit = Acquire(JobId, Digest, Good))
        {
            P0ThreeShotAcceptanceGate.RequireCurrentScopedPermit(permit, () => now);
            var locked = false;
            try { P0ThreeShotAcceptanceGate.DisableScopedWanAtPath(JobId, Digest, path); }
            catch (IOException) { locked = true; }
            RecoveryTests.Assert(locked, "close must not interrupt an in-flight permit");
            now = proof.ExpiresAt!.Value;
            Denied("P0_THREE_SHOT_ACCEPTANCE_HELD", () =>
                P0ThreeShotAcceptanceGate.RequireCurrentScopedPermit(permit, () => now));
        }
        NoPermit(JobId, Digest, Good);
        Denied("SCOPED_WAN_OTHER_MEDIA_HELD", () => P0ThreeShotAcceptanceGate.RequireNoScopedWanReservation(path));
        Denied("SCOPED_WAN_CONFIGURATION_INVALID", () => P0ThreeShotAcceptanceGate.DisableScopedWanAtPath(otherId, Digest, path));
        P0ThreeShotAcceptanceGate.DisableScopedWanAtPath(JobId, Digest, path);
        P0ThreeShotAcceptanceGate.RequireNoScopedWanReservation(path);
        RecoveryTests.Assert(File.ReadAllText(path) == hold && File.Exists(path + ".armed"), "exact close restores armed HOLD");
        now = now.AddMinutes(-2);
        Denied("SCOPED_WAN_ALREADY_ACTIVATED", () => Enable(Good)); // replay of same receipt after close/crash
        AssertHeld(path, JobId, Digest);

        // A deadline after the durable arming record but before policy publication
        // must leave HOLD and still consume the local slot (crash-equivalent).
        var edge = proof with { ApprovalId = "10000000-0000-4000-8000-000000000003" };
        var clockReads = 0;
        Denied("SCOPED_WAN_ADMISSION_REQUIRED", () =>
            P0ThreeShotAcceptanceGate.EnableScopedWanAtPathAsync(JobId, Digest, path, journal,
                _ => Task.FromResult(edge), CancellationToken.None,
                () => ++clockReads == 1 ? now : edge.ExpiresAt!.Value).GetAwaiter().GetResult());
        RecoveryTests.Assert(File.ReadAllText(path) == hold, "deadline at write boundary leaves HOLD");
        Denied("SCOPED_WAN_ALREADY_ACTIVATED", () => Enable(_ => Task.FromResult(edge)));
        RecoveryTests.Assert(Directory.EnumerateFiles(journalRoot, "*.submission.json").Count() == 132,
            "scope arm checks and exact close preserve all old and newly settled records");
        Console.WriteLine("SCOPED_WAN_GATE=PASS; GPU_POST=0");
    }

    private static void VerifyDelegatedWanMode(string path)
    {
        // 01. Synthetic Core proof; real Windows file locks, no claim or GPU POST.
        var proof = new ProductionDelegatedWanAdmissionRecord("delegated_wan_admission.v1",
            JobId, Digest, "10000000-0000-4000-8000-000000000001", new string('c', 64));
        var mode = "{\"schema_version\":\"1.0\",\"mode\":\"delegated_wan\"}";
        File.WriteAllText(path, mode);
        AssertHeld(path, JobId, Digest); // legacy calls cannot consume delegated authority
        IDisposable Acquire(Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> read) =>
            P0ThreeShotAcceptanceGate.AcquireWanSubmissionPermitAtPathAsync(
                JobId, Digest, path, read, CancellationToken.None).GetAwaiter().GetResult();
        void Reject(Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> read)
        {
            try
            {
                using var denied = Acquire(read);
                throw new InvalidOperationException("standing mode unexpectedly allowed");
            }
            catch (ProductionWorkerException error) when (error.Code == "P0_THREE_SHOT_ACCEPTANCE_HELD") { }
        }
        using (var permit = Acquire(_ => Task.FromResult(proof)))
        {
            var blocked = false;
            try { File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}"); }
            catch (IOException) { blocked = true; }
            catch (UnauthorizedAccessException) { blocked = true; }
            RecoveryTests.Assert(blocked, "standing permit must pin the existing emergency-stop file");
        }
        Reject(_ => Task.FromResult(proof with { PlanDigest = new string('d', 64) }));
        Reject(_ => Task.FromResult(proof with { ProductionJobId = Guid.NewGuid().ToString("D") }));
        Reject(_ => Task.FromResult(proof with { ApprovalRequestDigest = "" }));
        Reject(_ => Task.FromException<ProductionDelegatedWanAdmissionRecord>(
            new InvalidDataException("revoked or disconnected")));
        // 02. True HOLD and corrupt or missing armed policy still deny even a good proof.
        File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}");
        Reject(_ => Task.FromResult(proof));
        File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"delegated_wan\",\"extra\":true}");
        Reject(_ => Task.FromResult(proof));
        File.Delete(path);
        Reject(_ => Task.FromResult(proof));
        Console.WriteLine("DELEGATED_WAN_GATE=PASS; GPU_POST=0");
    }

    private static void VerifyDelegatedWanConfiguration(string path)
    {
        // 01. Real Windows file locks with synthetic Core authority and
        //     isolated journal. No model, GPU, device credentials or network.
        const string hold = "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}";
        var journal = new ProductionSubmissionJournal(Path.Combine(Path.GetDirectoryName(path)!, "delegated-config-journal"));
        var proof = new ProductionDelegatedWanAdmissionRecord("delegated_wan_admission.v1",
            JobId, Digest, "10000000-0000-4000-8000-000000000001", new string('c', 64));
        var reads = 0;
        void Enable(Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> read) =>
            P0ThreeShotAcceptanceGate.EnableDelegatedWanAtPathAsync(JobId, Digest, path, journal,
                ct => { reads++; return read(ct); }, CancellationToken.None).GetAwaiter().GetResult();
        void Reject(string code, Action action)
        {
            try { action(); throw new InvalidOperationException("configuration unexpectedly accepted"); }
            catch (ProductionWorkerException error) when (error.Code == code) { }
        }
        Task<ProductionDelegatedWanAdmissionRecord> Good(CancellationToken _) => Task.FromResult(proof);
        string Mode() => JsonElement.Parse(File.ReadAllText(path)).GetProperty("mode").GetString()!;

        // 02. Missing marker, active exact-job permit and malformed policy
        //     cannot be silently converted into standing authorization.
        File.WriteAllText(path, hold);
        Reject("DELEGATED_WAN_CONFIGURATION_INVALID", () => Enable(Good));
        RecoveryTests.Assert(reads == 0 && !File.Exists(path + ".armed"), "configuration must not arm missing marker");
        AssertHeld(path, JobId, Digest);
        File.WriteAllText(path, Allow(JobId, Digest));
        Reject("DELEGATED_WAN_CONFIGURATION_INVALID", () => Enable(Good));
        RecoveryTests.Assert(Mode() == "allow" && reads == 0, "existing permit must stay unchanged");
        File.WriteAllText(path, hold);
        using (var busy = journal.AcquireGpu())
            Reject("MEDIA_WORKER_BUSY", () => Enable(Good));
        journal.Save(new ProductionSubmission(JobId, "fixture-task", Digest, Digest, "Prepared", null));
        Reject("MEDIA_PENDING_RECONCILIATION", () => Enable(Good));
        RecoveryTests.Assert(reads == 0 && Mode() == "hold", "busy/pending must not read admission or change policy");
        journal.Save(new ProductionSubmission(JobId, "fixture-task", Digest, Digest, "Settled", null));

        // 03. No valid live admission, no change; exact grant can configure
        //     once. Repeated explicit invocation still requires fresh proof.
        Reject("DELEGATED_WAN_ADMISSION_REQUIRED", () => Enable(_ => Task.FromResult(proof with { PlanDigest = new string('b', 64) })));
        RecoveryTests.Assert(Mode() == "hold", "wrong plan must retain HOLD");
        Enable(Good);
        Enable(Good);
        RecoveryTests.Assert(Mode() == "delegated_wan" && reads == 3, "enable and retry require live admission");
        AssertHeld(path, JobId, Digest); // old permit path remains denied

        // 04. Permission cannot be edited while a renderer holds the read
        //     permit. After disposal explicit stop restores persistent HOLD.
        using (var permit = P0ThreeShotAcceptanceGate.AcquireWanSubmissionPermitAtPathAsync(
            JobId, Digest, path, Good, CancellationToken.None).GetAwaiter().GetResult())
        {
            var blocked = false;
            try { P0ThreeShotAcceptanceGate.DisableDelegatedWanAtPath(path); }
            catch (IOException) { blocked = true; }
            RecoveryTests.Assert(blocked, "in-flight permit must prevent policy changes");
        }
        P0ThreeShotAcceptanceGate.DisableDelegatedWanAtPath(path);
        P0ThreeShotAcceptanceGate.DisableDelegatedWanAtPath(path);
        RecoveryTests.Assert(Mode() == "hold" && File.Exists(path + ".armed"), "stop must preserve durable HOLD");
        // 05. Reproduce the upgrade HOLD with the same single durable reservation.
        var recovery = new ProductionSubmission(JobId, Guid.NewGuid().ToString("D"), Digest,
            new string('e', 64), "Prepared", null);
        journal.Save(recovery with { Phase = "Submitting" });
        Reject("MEDIA_PENDING_RECONCILIATION", () => Enable(Good));
        journal.Save(recovery with { PlanDigest = new string('f', 64) });
        Reject("MEDIA_PENDING_RECONCILIATION", () => Enable(Good));
        journal.Save(recovery);
        Reject("DELEGATED_WAN_ADMISSION_REQUIRED", () => Enable(_ =>
            Task.FromResult(proof with { PlanDigest = new string('f', 64) })));
        RecoveryTests.Assert(Mode() == "hold" && journal.Read(JobId, recovery.TaskId) == recovery,
            "wrong live admission preserves upgrade HOLD and original reservation");
        Enable(Good);
        RecoveryTests.Assert(Mode() == "delegated_wan" && journal.Pending().Single() == recovery,
            "explicit upgrade resume retains the exact Prepared barrier");
        P0ThreeShotAcceptanceGate.DisableDelegatedWanAtPath(path);
        RecoveryTests.Assert(Mode() == "hold" && journal.Pending().Single() == recovery,
            "stop preserves the original reservation");
        // 06. A legacy rejected request is reconciled only with exact paired logs.
        var submitted = recovery with { Phase = "Submitting" };
        journal.Save(submitted);
        var now = DateTimeOffset.UtcNow;
        const string image = "PicotooPet/references/example/worker.png";
        var worker = $"{now:O}\tINFO\tP0_SHOT_METRIC job={submitted.JobId} task={submitted.TaskId} attempts_at_claim=1 known_prompt=False wall_ms=5 result=TRANSPORT_UNCERTAIN visual_quality=UNVERIFIED\n"
            + $"{now:O}\tERROR\tP0 journal 恢复失败，禁止调度新 GPU 作业 | HttpRequestException: COMFY_HTTP_ERROR:400\n";
        var server = "got prompt\nFailed to validate prompt for output 1\nInvalid image file: " + image
            + "\nOutput will be ignored\ninvalid prompt: prompt_outputs_failed_validation";
        Reject("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED", () =>
            DelegatedWanConfigurationCommand.RequireHistoricalRejection(submitted, image, now, worker, "empty history"));
        Reject("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED", () =>
            DelegatedWanConfigurationCommand.RequireHistoricalRejection(submitted, image, now, worker.Replace("400", "500"), server));
        var evidence = DelegatedWanConfigurationCommand.RequireHistoricalRejection(submitted, image, now, worker, server);
        using (var gpu = journal.AcquireGpu())
        {
            var prepared = journal.RecordRejectedBeforeEnqueue(submitted, evidence, "local_operator_log_reconciliation_v1", gpu);
            RecoveryTests.Assert(prepared.IsPreparedFor(JobId, recovery.TaskId, Digest)
                && prepared.RejectionEvidenceSha256 == evidence, "audited rejection stays on same intent");
            journal.Save(prepared with { Phase = "Submitting" });
            Reject("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED", () =>
                journal.RecordRejectedBeforeEnqueue(prepared with { Phase = "Submitting" }, evidence,
                    "local_operator_log_reconciliation_v1", gpu));
            journal.Save(prepared);
        }
        Enable(Good);
        RecoveryTests.Assert(journal.Pending().Single().RejectionEvidenceSha256 == evidence,
            "configuration cannot erase rejection evidence");
        P0ThreeShotAcceptanceGate.DisableDelegatedWanAtPath(path);
        Console.WriteLine("DELEGATED_WAN_REJECTED_RECONCILIATION=PASS; GPU_POST=0");
        Console.WriteLine("DELEGATED_WAN_PREPARED_UPGRADE=PASS; GPU_POST=0");
        Console.WriteLine("DELEGATED_WAN_CONFIGURATION=PASS; GPU_POST=0");
    }

    private static void VerifyLtxBatch(string path)
    {
        // 01. Use real Windows file semantics, but entirely synthetic jobs.
        var ids = new[] { JobId, "41dd22a4-b738-4931-9c62-55a2a4789690",
            "10000000-0000-4000-8000-000000000003" };
        var digests = new[] { Digest, new string('b', 64), new string('c', 64) };
        var entries = ids.Zip(digests, (id, sha) => new { production_job_id = id, plan_digest = sha }).ToArray();
        var identity = ProductionSubmissionJournal.Hash(string.Join("\n", ids.Zip(digests, (id, sha) => id + ":" + sha)));
        File.WriteAllText(path, JsonSerializer.Serialize(new { schema_version = "1.1", mode = "allow_ltx_batch", jobs = entries }));
        // 02. No legacy Wan permit can consume an LTX batch authorization.
        AssertHeld(path, ids[0], digests[0]);
        for (var i = 0; i < 3; i++)
            using (var permit = P0ThreeShotAcceptanceGate.AcquireLtxSubmissionPermitAtPath(ids[i], digests[i], identity, path))
                RecoveryTests.Assert(permit is not null, "exact batch member must acquire LTX permit");
        void Reject(string id, string sha, string? batch)
        {
            try
            {
                using var permit = P0ThreeShotAcceptanceGate.AcquireLtxSubmissionPermitAtPath(id, sha, batch, path);
                throw new InvalidOperationException("LTX batch unexpectedly allowed");
            }
            catch (ProductionWorkerException error) when (error.Code == "P0_THREE_SHOT_ACCEPTANCE_HELD") { }
        }
        Reject(ids[0], digests[0], null);
        Reject(ids[0], digests[1], identity);
        Reject(ids[0], digests[0], new string('f', 64));
        File.WriteAllText(path, JsonSerializer.Serialize(new { schema_version = "1.1", mode = "allow_ltx_batch", jobs = entries.Reverse() }));
        Reject(ids[0], digests[0], identity);
        File.WriteAllText(path, JsonSerializer.Serialize(new { schema_version = "1.1", mode = "allow_ltx_batch", jobs = new[] { entries[0], entries[0], entries[2] } }));
        Reject(ids[0], digests[0], identity);

        // 03. The next-shot policy never skips an unresolved predecessor.
        var now = DateTimeOffset.UtcNow;
        var jobs = ids.Select((id, i) => new ProductionJobRecord(id, "creative", Digest, "project",
            "production.ltx.desktop.local.v1", digests[i], "NeedsHuman", null, null,
            "LTX_SIGNED_WORKER_NOT_ENABLED", null, "fixture-" + i, now, now, now)).ToArray();
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.NextLtxBatchJob(jobs) == jobs[0], "shot one must run first");
        var settled = jobs[0] with { FailureCode = "LTX_PILOT_REVIEW_REQUIRED" };
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.NextLtxBatchJob([settled, jobs[1], jobs[2]]) == jobs[1],
            "only technical candidate settlement may advance");
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.NextLtxBatchJob([jobs[0] with { Status = "Rendering" }, jobs[1], jobs[2]]) is null,
            "unresolved predecessor must hold batch");
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.NextLtxBatchJob([jobs[0], jobs[1] with { FailureCode = "LTX_PILOT_REVIEW_REQUIRED" }, jobs[2]]) is null,
            "out-of-order settlement must hold batch");
        // 04. Exercise the actual desktop writer from an explicit HOLD;
        //     an existing unrelated allow cannot be replaced by this action.
        File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}");
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(jobs, path);
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(jobs, path); // exact retry
        using (var permit = P0ThreeShotAcceptanceGate.AcquireLtxSubmissionPermitAtPath(ids[0], digests[0], identity, path))
        {
            var blocked = false;
            try { P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(jobs, path); }
            catch (IOException) { blocked = true; }
            RecoveryTests.Assert(blocked, "active GPU permit must prevent writer access");
        }
        try
        {
            P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath([jobs[0]], path);
            throw new InvalidOperationException("different ALLOW overwritten");
        }
        catch (ProductionWorkerException error) when (error.Code == "LTX_OPERATOR_HOLD_REQUIRED") { }
        // 05. Replacement permits preserve the two settled neighbors and
        //     allow exactly one new held shot, even at position two.
        var settledJobs = jobs.Select(job => job with { FailureCode = "LTX_PILOT_REVIEW_REQUIRED" }).ToArray();
        var rerollId = "10000000-0000-4000-8000-000000000004";
        var variant = "10000000-0000-4000-8000-000000000005";
        var replacement = jobs[1] with { ProductionJobId = rerollId, PlanDigest = new string('d', 64),
            IdempotencyKey = $"reviewed-ltx-reroll-v12-{ids[1]}-{variant}" };
        P0ThreeShotAcceptanceGate.ReplaceSettledLtxShotAtPath(settledJobs, 1, replacement, path);
        var changed = new[] { settledJobs[0], replacement, settledJobs[2] };
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.NextLtxBatchJob(changed) == replacement,
            "single reroll should not regenerate settled neighbors");
        var changedIdentity = ProductionSubmissionJournal.Hash(string.Join("\n", changed.Select(job =>
            job.ProductionJobId + ":" + job.PlanDigest)));
        using (var permit = P0ThreeShotAcceptanceGate.AcquireLtxSubmissionPermitAtPath(
            rerollId, replacement.PlanDigest!, changedIdentity, path))
            RecoveryTests.Assert(permit is not null, "only replaced exact job gets the new permit");
        Reject(ids[1], digests[1], changedIdentity);
        Reject(rerollId, replacement.PlanDigest!, identity);
        File.Delete(path);
        Reject(ids[0], digests[0], identity);
        Console.WriteLine("LTX_ORDERED_BATCH_GATE=PASS; GPU_POST=0");
    }

    // P0-A: consecutive stories. A finished batch returns to HOLD in code, so
    // story B / C never require a hand-edited acceptance file. HOLD only
    // removes permission; in-flight or unfinished batches are never closed.
    private static void VerifyStoryBatchLifecycle(string path)
    {
        var now = DateTimeOffset.UtcNow;
        ProductionJobRecord[] Story(char seed) => Enumerable.Range(1, 3).Select(i => new ProductionJobRecord(
            $"{seed}0000000-0000-4000-8000-00000000000{i}", "creative-" + seed, Digest, "project-" + seed,
            "production.ltx.desktop.local.v1", new string((char)('0' + i), 63) + seed, "NeedsHuman", null, null,
            "LTX_SIGNED_WORKER_NOT_ENABLED", null, $"fixture-{seed}-{i}", now, now, null)).ToArray();
        ProductionJobRecord[] Settled(ProductionJobRecord[] jobs) =>
            jobs.Select(job => job with { FailureCode = "LTX_PILOT_REVIEW_REQUIRED", FinishedAt = now }).ToArray();
        string Mode() => JsonElement.Parse(File.ReadAllText(path)).GetProperty("mode").GetString()!;
        void Expect(string code, Action action, string message)
        {
            try { action(); throw new InvalidOperationException(message); }
            catch (ProductionWorkerException error) when (error.Code == code) { }
        }

        var a = Story('a'); var b = Story('b'); var c = Story('c');
        RecoveryTests.Assert(a.All(LtxProductionExecutor.IsSelected) && Settled(a).All(LtxProductionExecutor.IsCandidateSettled),
            "lifecycle fixtures must use the real executor predicates");
        File.WriteAllText(path, "{\"schema_version\":\"1.0\",\"mode\":\"hold\"}");
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(a, path);

        // 01. Old behaviour (the reported blocker) is still enforced for an
        //     UNFINISHED previous batch: no silent overwrite of a live permit.
        Expect("LTX_OPERATOR_HOLD_REQUIRED", () => P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(b, path),
            "unfinished story A must not be replaced by B");
        Expect("LTX_BATCH_NOT_FINISHED", () => P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(a, false, path),
            "unfinished story A must not be closed implicitly");
        Expect("LTX_BATCH_IN_FLIGHT", () => P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(
            [a[0] with { Status = "Rendering" }, a[1], a[2]], true, path), "rendering batch must never be closed");
        Expect("LTX_BATCH_IN_FLIGHT", () => P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(
            [a[0] with { LeaseExecutorId = "worker" }, a[1], a[2]], true, path), "leased batch must never be closed");
        Expect("LTX_BATCH_CHANGED", () => P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(Settled(b), false, path),
            "a different batch's facts cannot close the active permit");
        RecoveryTests.Assert(Mode() == "allow_ltx_batch", "rejected closes must leave the permit untouched");

        // 02. Story A finished -> HOLD -> story B armed, with no file editing.
        P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(Settled(a), false, path);
        RecoveryTests.Assert(Mode() == "hold", "finished story A must return to HOLD");
        P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(Settled(a), false, path); // idempotent
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(b, path);
        var identityB = ProductionSubmissionJournal.Hash(string.Join("\n", b.Select(job => job.ProductionJobId + ":" + job.PlanDigest)));
        using (var permit = P0ThreeShotAcceptanceGate.AcquireLtxSubmissionPermitAtPath(b[0].ProductionJobId, b[0].PlanDigest!, identityB, path))
            RecoveryTests.Assert(permit is not null, "story B must be admitted after A returned to HOLD");
        var identityA = ProductionSubmissionJournal.Hash(string.Join("\n", a.Select(job => job.ProductionJobId + ":" + job.PlanDigest)));
        Expect("P0_THREE_SHOT_ACCEPTANCE_HELD", () =>
        {
            using var stale = P0ThreeShotAcceptanceGate.AcquireLtxSubmissionPermitAtPath(a[0].ProductionJobId, a[0].PlanDigest!, identityA, path);
        }, "closed story A must never regain a permit");

        // 03. An explicit abandon may close an unfinished, idle story B
        //     (never-run shots and a failed shot), then story C proceeds.
        P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath([Settled(b)[0], b[1] with { Status = "Failed", FailureCode = "LTX_RENDER_FAILED" }, b[2]], true, path);
        RecoveryTests.Assert(Mode() == "hold", "explicit abandon must return idle story B to HOLD");
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(c, path);
        RecoveryTests.Assert(Mode() == "allow_ltx_batch", "story C must be armed after B was abandoned");

        // 04. An active GPU permit blocks the HOLD writer, like every writer.
        var settledC = Settled(c);
        var identityC = ProductionSubmissionJournal.Hash(string.Join("\n", c.Select(job => job.ProductionJobId + ":" + job.PlanDigest)));
        using (var permit = P0ThreeShotAcceptanceGate.AcquireLtxSubmissionPermitAtPath(c[2].ProductionJobId, c[2].PlanDigest!, identityC, path))
        {
            var blocked = false;
            try { P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(settledC, false, path); }
            catch (IOException) { blocked = true; }
            RecoveryTests.Assert(blocked, "active GPU permit must prevent the HOLD writer");
        }
        P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath(settledC, false, path);
        RecoveryTests.Assert(Mode() == "hold", "story C returns to HOLD once finished");

        // 05. Single-shot ALLOW (schema 1.0) follows the same lifecycle.
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath([a[0]], path);
        P0ThreeShotAcceptanceGate.ReturnLtxBatchToHoldAtPath([Settled(a)[0]], false, path);
        RecoveryTests.Assert(Mode() == "hold", "finished single-shot pilot returns to HOLD");
        // 06. FLUX first frames for another story close a finished permit; the
        //     same story's permit is kept so its own rerolls are not revoked.
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.BelongsToStory(a, "creative-a")
            && !P0ThreeShotAcceptanceGate.BelongsToStory(a, "creative-b")
            && !P0ThreeShotAcceptanceGate.BelongsToStory([a[0], b[1]], "creative-a")
            && !P0ThreeShotAcceptanceGate.BelongsToStory([], "creative-a"),
            "FLUX story boundary must match the creative package exactly");

        // 08. Owner "放弃未开始的视频批次": read the ACTIVE batch's own facts and
        //     close it only when nothing is in flight; HOLD is an idempotent no-op.
        var journalRoot = Path.Combine(Path.GetDirectoryName(path)!, "abandon-journal");
        Directory.CreateDirectory(journalRoot);
        var journal = new ProductionSubmissionJournal(journalRoot);
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.AbandonUnstartedLtxBatchAtAsync(path, journal,
                (id, _) => Task.FromResult(a.Single(job => job.ProductionJobId == id)), CancellationToken.None,
                a[0].CreativePackageId, a[0].CreativePackageDigest, a[0].ProjectKey)
            .GetAwaiter().GetResult() == 0, "HOLD has nothing to abandon");
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(b, path);
        Expect("LTX_BATCH_PROJECT_MISMATCH", () => P0ThreeShotAcceptanceGate.AbandonUnstartedLtxBatchAtAsync(path, journal,
                (id, _) => Task.FromResult(b.Single(job => job.ProductionJobId == id)), CancellationToken.None,
                a[0].CreativePackageId, a[0].CreativePackageDigest, a[0].ProjectKey).GetAwaiter().GetResult(),
            "One project must not release another project's batch");
        RecoveryTests.Assert(Mode() == "allow_ltx_batch", "Cross-project cancellation must not modify the grant");
        Expect("LTX_BATCH_IN_FLIGHT", () => P0ThreeShotAcceptanceGate.AbandonUnstartedLtxBatchAtAsync(path, journal,
                (id, _) => Task.FromResult(b.Single(job => job.ProductionJobId == id) is var job && job == b[1]
                    ? job with { Status = "Rendering" } : b.Single(x => x.ProductionJobId == id)),
                CancellationToken.None,
                b[0].CreativePackageId, b[0].CreativePackageDigest, b[0].ProjectKey).GetAwaiter().GetResult(),
            "a rendering shot must never be abandoned");
        RecoveryTests.Assert(Mode() == "allow_ltx_batch", "rejected abandon must keep the permit");
        RecoveryTests.Assert(P0ThreeShotAcceptanceGate.AbandonUnstartedLtxBatchAtAsync(path, journal,
                (id, _) => Task.FromResult(b.Single(job => job.ProductionJobId == id)), CancellationToken.None,
                b[0].CreativePackageId, b[0].CreativePackageDigest, b[0].ProjectKey)
            .GetAwaiter().GetResult() == 3, "three never-started shots are abandoned");
        RecoveryTests.Assert(Mode() == "hold", "abandoned batch must return to HOLD");
        P0ThreeShotAcceptanceGate.ArmReviewedLtxJobsAtPath(c, path);
        RecoveryTests.Assert(Mode() == "allow_ltx_batch", "a new batch may be armed after abandon");
        Console.WriteLine("LTX_ABANDON_UNSTARTED_BATCH=PASS");

        // 09. FLUX first frames for the SAME story or another: a FINISHED batch
        //     returns to HOLD (the FLUX runner refuses any other gate). Real
        //     case 2026-12-03: rerolling S01 after S01-S03 settled was refused.
        Expect("LTX_BATCH_NOT_FINISHED", () => P0ThreeShotAcceptanceGate.ReturnFinishedLtxBatchToHoldBeforeFluxAtAsync(
                path, journal, (id, _) => Task.FromResult(c.Single(job => job.ProductionJobId == id)),
                CancellationToken.None).GetAwaiter().GetResult(),
            "an unfinished batch keeps its permit before FLUX");
        RecoveryTests.Assert(Mode() == "allow_ltx_batch", "unfinished batch must stay armed");
        P0ThreeShotAcceptanceGate.ReturnFinishedLtxBatchToHoldBeforeFluxAtAsync(path, journal,
            (id, _) => Task.FromResult(Settled(c).Single(job => job.ProductionJobId == id)),
            CancellationToken.None).GetAwaiter().GetResult();
        RecoveryTests.Assert(Mode() == "hold", "finished same-story batch must return to HOLD before a FLUX reroll");
        P0ThreeShotAcceptanceGate.ReturnFinishedLtxBatchToHoldBeforeFluxAtAsync(path, journal,
            (_, _) => throw new InvalidOperationException("HOLD must not read jobs"),
            CancellationToken.None).GetAwaiter().GetResult();
        RecoveryTests.Assert(Mode() == "hold", "HOLD before FLUX is an idempotent no-op");
        Console.WriteLine("LTX_FLUX_REROLL_AFTER_FINISHED_BATCH=PASS");

        // 07. FLUX paths come only from the SHA-pinned runner's own constants.
        var runnerSource = "COMFY = Path(r\"D:\\x\\ComfyUI\")\nPY = Path(r\"D:\\x\\python.exe\")\n";
        var (comfy, python) = FluxRunnerLocalPaths.ParseRunnerPaths(runnerSource);
        RecoveryTests.Assert(comfy == @"D:\x\ComfyUI" && python == @"D:\x\python.exe", "runner paths parse");
        foreach (var bad in new[] { "", runnerSource + runnerSource, runnerSource.Replace("D:\\x\\ComfyUI", "ComfyUI") })
            try { FluxRunnerLocalPaths.ParseRunnerPaths(bad); throw new InvalidOperationException("ambiguous runner paths accepted"); }
            catch (InvalidDataException error) when (error.Message == "FLUX_DRAFT_RUNNER_PATHS_INVALID") { }
        Console.WriteLine("LTX_STORY_BATCH_LIFECYCLE_A_B_C=PASS; FLUX_RUNNER_PATHS=PASS; GPU_POST=0");
    }

    private static string Allow(string jobId, string digest) =>
        "{\"schema_version\":\"1.0\",\"mode\":\"allow\",\"production_job_id\":\"" +
        jobId + "\",\"plan_digest\":\"" + digest + "\"}";

    private static void AssertHeld(string path, string jobId, string digest)
    {
        try
        {
            using var permit = P0ThreeShotAcceptanceGate.AcquireSubmissionPermitAtPath(jobId, digest, path);
            throw new InvalidOperationException("HOLD unexpectedly returned a permit");
        }
        catch (ProductionWorkerException ex) when (ex.Code == "P0_THREE_SHOT_ACCEPTANCE_HELD")
        {
            // ── 仅接受正式 fail-closed code，不把任意运行错误算作通过。 ──
        }
    }
}
