using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class WorkerSignerTests
{
    internal static void Vectors()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(VectorPath()));
        var pub = Convert.FromHexString(vectors.RootElement.GetProperty("public_key_hex").GetString()!);
        var seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        try
        {
            foreach (var item in vectors.RootElement.GetProperty("cases").EnumerateArray())
            {
                var witness = item.GetProperty("witness");
                var bytes = WorkerWitnessEncoding.Payload(witness);
                Assert(Convert.ToHexString(bytes).Equals(item.GetProperty("signed_payload_utf8_hex").GetString(), StringComparison.OrdinalIgnoreCase), "Core canonical bytes");
                var sig = new byte[64];
                Ed25519.Sign(seed, 0, bytes, 0, bytes.Length, sig, 0);
                Assert(Convert.ToHexString(sig).Equals(witness.GetProperty("signature").GetString(), StringComparison.OrdinalIgnoreCase), "Core exact Ed25519 signature");
                Assert(Ed25519.Verify(sig, 0, pub, 0, bytes, 0, bytes.Length), "valid signature");
                // 01. Reuse the Core-generated canonical fixtures, changing
                //     only the two protocol literals defined by LTX Core.
                var ltx = JsonNode.Parse(witness.GetRawText())!;
                ltx["schema_version"] = "production.ltx.worker_witness.v1";
                var ltxWitness = JsonSerializer.SerializeToElement(ltx);
                var ltxBytes = WorkerWitnessEncoding.LtxPayload(ltxWitness);
                var expectedLtx = System.Text.Encoding.UTF8.GetBytes(
                    System.Text.Encoding.UTF8.GetString(bytes)
                        .Replace("picotoopet.production.worker_witness.v1\n", "picotoopet.production.ltx.worker_witness.v1\n", StringComparison.Ordinal)
                        .Replace("\"schema_version\":\"production.worker_witness.v1\"", "\"schema_version\":\"production.ltx.worker_witness.v1\"", StringComparison.Ordinal));
                Assert(ltxBytes.AsSpan().SequenceEqual(expectedLtx), "LTX canonical domain and schema");
                Assert(!Ed25519.Verify(sig, 0, pub, 0, ltxBytes, 0, ltxBytes.Length), "Wan signature denied for LTX");
                var ltxSig = new byte[64];
                Ed25519.Sign(seed, 0, ltxBytes, 0, ltxBytes.Length, ltxSig, 0);
                Assert(Ed25519.Verify(ltxSig, 0, pub, 0, ltxBytes, 0, ltxBytes.Length), "LTX domain signature");
                Assert(!Ed25519.Verify(ltxSig, 0, pub, 0, bytes, 0, bytes.Length), "LTX signature denied for Wan");
                Throws(() => WorkerWitnessEncoding.Payload(ltxWitness));
                Throws(() => WorkerWitnessEncoding.LtxPayload(witness));
                var refs = ltx["references"]!.AsArray();
                var extra = refs[0]!.DeepClone();
                extra["production_task_id"] = "other-task";
                extra["shot_id"] = "other-shot";
                refs.Add(extra);
                Throws(() => WorkerWitnessEncoding.LtxPayload(JsonSerializer.SerializeToElement(ltx)));
                bytes[^1] ^= 1;
                Assert(!Ed25519.Verify(sig, 0, pub, 0, bytes, 0, bytes.Length), "tamper rejected");
                Throws(() => WorkerWitnessEncoding.RequireFresh(witness, DateTimeOffset.Parse("2026-10-29T12:01:00Z", System.Globalization.CultureInfo.InvariantCulture)));
                var changed = JsonNode.Parse(witness.GetRawText())!;
                changed["nonce"] = new string('0', 64);
                Throws(() => WorkerWitnessEncoding.Payload(JsonSerializer.SerializeToElement(changed)));
                changed["nonce"] = new string('2', 64);
                changed["journal_state"] = "UNCERTAIN";
                Throws(() => WorkerWitnessEncoding.Payload(JsonSerializer.SerializeToElement(changed)));
            }
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
        Console.WriteLine("P0_WORKER_ED25519_CORE_BYTES=PASS");
    }

    internal static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("CI") != "true")
            throw new InvalidOperationException("WORKER_KEY_REQUIRES_DISPOSABLE_NATIVE_CI");
        Vectors();
        await PublishDependencyAsync();
        using var f = new DurableReferenceSnapshotTests.Fixture();
        var root = Path.Combine(f.Root, "signing-key");
        const string executor = "windows-same-exe-worker";
        var identity = ProtectedWorkerSigningKey.Create(root, executor);
        var fingerprint = identity.Fingerprint;
        Assert(identity.KeyId == "wk-" + fingerprint[..40], "Core key id");
        Throws(() => ProtectedWorkerSigningKey.Create(root, executor));
        Throws(() => ProtectedWorkerSigningKey.Open(root, executor, new string('a', 64)));
        Throws(() => ProtectedWorkerSigningKey.Open(root, "other-worker", fingerprint));
        using var lease = await f.PrepareAsync();
        var now = DateTimeOffset.UtcNow;
        var witness = await MeasuredAsync(f, lease, identity, now);
        var key = ProtectedWorkerSigningKey.Open(root, executor, fingerprint);
        var dll = JsonNode.Parse(witness.GetRawText())!;
        dll["worker_executable_sha256"] = Hash(File.ReadAllBytes(typeof(ProtectedWorkerSigningKey).Assembly.Location));
        await DeniedAsync(() => key.SignMeasuredAsync(JsonSerializer.SerializeToElement(dll), f.Plan, [lease], f.Journal, now, CancellationToken.None));
        Assert(!Directory.EnumerateFiles(root, "used-*").Any(), "DLL witness denied before reserving a nonce");
        var signature = await key.SignMeasuredAsync(witness, f.Plan, [lease], f.Journal, now, CancellationToken.None);
        var payload = WorkerWitnessEncoding.Payload(witness);
        Assert(Ed25519.Verify(Convert.FromHexString(signature), 0, Convert.FromHexString(identity.PublicKeyHex), 0, payload, 0, payload.Length), "real protected key signature");
        await DeniedAsync(() => key.SignMeasuredAsync(witness, f.Plan, [lease], f.Journal, now, CancellationToken.None));
        await ChildAsync(root, fingerprint, false); // Reopen actual DPAPI key and deny nonce reuse in another process.
        var changed = JsonNode.Parse(witness.GetRawText())!;
        changed["nonce"] = new string('c', 64);
        changed["plan_digest"] = new string('b', 64);
        await DeniedAsync(() => key.SignMeasuredAsync(JsonSerializer.SerializeToElement(changed), f.Plan, [lease], f.Journal, now, CancellationToken.None));
        f.Approved = false;
        changed["plan_digest"] = f.Digest;
        await DeniedAsync(() => key.SignMeasuredAsync(JsonSerializer.SerializeToElement(changed), f.Plan, [lease], f.Journal, now, CancellationToken.None));
        f.Approved = true;
        var journalRecord = new ProductionSubmission(f.Plan.ProductionJobId, f.Task.ProductionTaskId, f.Digest,
            new string('e', 64), "Submitting", null);
        f.Journal.Save(journalRecord);
        await DeniedAsync(() => key.SignMeasuredAsync(JsonSerializer.SerializeToElement(changed), f.Plan, [lease], f.Journal, now, CancellationToken.None));
        Assert(f.Journal.Read(f.Plan.ProductionJobId, f.Task.ProductionTaskId) == journalRecord, "unknown POST untouched");
        using (var other = new DurableReferenceSnapshotTests.Fixture())
        {
            using var disposed = await other.PrepareAsync();
            var measured = await MeasuredAsync(other, disposed, identity, DateTimeOffset.UtcNow);
            disposed.Dispose();
            await DeniedAsync(() => key.SignMeasuredAsync(measured, other.Plan, [disposed], other.Journal, DateTimeOffset.UtcNow, CancellationToken.None));
        }
        using (var concurrent = new DurableReferenceSnapshotTests.Fixture())
        {
            using var retained = await concurrent.PrepareAsync();
            var measured = await MeasuredAsync(concurrent, retained, identity, DateTimeOffset.UtcNow);
            concurrent.ApprovalProbe = _ =>
            {
                retained.Dispose();
                Throws(() => File.WriteAllBytes(concurrent.Full(concurrent.Reference.InputRelativePath), [0]));
                return Task.CompletedTask;
            };
            await DeniedAsync(() => key.SignMeasuredAsync(measured, concurrent.Plan, [retained], concurrent.Journal, DateTimeOffset.UtcNow, CancellationToken.None));
        }
        var rotatedRoot = Path.Combine(f.Root, "rotated-key");
        var rotated = ProtectedWorkerSigningKey.Create(rotatedRoot, executor);
        Assert(rotated.Fingerprint != fingerprint, "rotation is a new manual identity");
        Throws(() => ProtectedWorkerSigningKey.Open(rotatedRoot, executor, fingerprint));
        var partialRoot = Path.Combine(f.Root, "partial-key");
        Directory.CreateDirectory(partialRoot);
        Throws(() => ProtectedWorkerSigningKey.Create(partialRoot, executor));
        Throws(() => ProtectedWorkerSigningKey.Open(partialRoot, executor, fingerprint));
        var blob = Path.Combine(root, "key.dpapi");
        var original = File.ReadAllBytes(blob);
        var tamper = (byte[])original.Clone(); tamper[^1] ^= 1;
        File.WriteAllBytes(blob, tamper);
        await ChildAsync(root, fingerprint, true);
        File.WriteAllBytes(blob, original);
        var acl = new DirectoryInfo(root).GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
        new DirectoryInfo(root).SetAccessControl(acl);
        Throws(() => ProtectedWorkerSigningKey.Open(root, executor, fingerprint));
        acl.RemoveAccessRuleAll(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
        new DirectoryInfo(root).SetAccessControl(acl);
        File.Delete(blob);
        Throws(() => ProtectedWorkerSigningKey.Open(root, executor, fingerprint));
        Throws(() => ProtectedWorkerSigningKey.Create(root, executor));
        LtxDispatchPlan();
        await LtxMeasuredAsync();
        LtxRecoveryVector();
        await LtxRecoveryAsync();
        Console.WriteLine("P0_WORKER_DPAPI_RESTART_TAMPER_REPLAY=PASS; GPU_POSTS=0; I2V=BLOCKED");
    }

    internal static void Probe(string root, string fingerprint, bool corrupt)
    {
        if (Environment.GetEnvironmentVariable("CI") != "true") throw new InvalidOperationException("CI only");
        if (corrupt) Throws(() => ProtectedWorkerSigningKey.Open(root, "windows-same-exe-worker", fingerprint));
        else
        {
            var key = ProtectedWorkerSigningKey.Open(root, "windows-same-exe-worker", fingerprint);
            Assert(key.Identity.Fingerprint == fingerprint, "restart preserves public identity");
            Throws(() => key.ReserveNonce(new string('2', 64)));
        }
    }

    private static async Task PublishDependencyAsync()
    {
        var library = typeof(Ed25519).Assembly.Location;
        const string expected = "ef92fc661e8d7ba8ec4d39a7cdfcdba41f14cb327f0d24fe79d0b5bb428899b5";
        Assert(Hash(File.ReadAllBytes(library)) == expected, "exact approved net6.0 BouncyCastle artifact");
        var root = new DirectoryInfo(Path.GetDirectoryName(VectorPath())!);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AGENTS.md"))) root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("repository");
        var output = Path.Combine(Path.GetTempPath(), "p0-witness-publish-" + Guid.NewGuid().ToString("N"));
        try
        {
            var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "publish", Path.Combine(root.FullName, "windows/desktop/src/PicotooPet.Desktop/PicotooPet.Desktop.csproj"),
                "--no-build", "--no-restore", "-c", "Release", "-o", output }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { process.Kill(entireProcessTree: true); throw; }
            Assert(process.ExitCode == 0, "native portable publish: " + await stdout + await stderr);
            Assert(Hash(File.ReadAllBytes(Path.Combine(output, "BouncyCastle.Cryptography.dll"))) == expected, "portable publish includes exact managed signing primitive");
            Assert(File.Exists(Path.Combine(output, "Picotoo Pet AI.exe")), "existing same EXE portable payload");
            Assert(typeof(ProtectedWorkerSigningKey).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Any(a =>
                a.Key == "ThirdParty.BouncyCastle.Cryptography.2.7.0" && a.Value!.Contains("MIT License", StringComparison.Ordinal)), "shipping license notice");
        }
        finally { if (Directory.Exists(output)) Directory.Delete(output, true); }
        Console.WriteLine("P0_WORKER_ED25519_NATIVE_PORTABLE_PUBLISH=PASS");
    }

    private static async Task ChildAsync(string root, string fingerprint, bool corrupt)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in new[] { "--worker-key-probe", root, fingerprint, corrupt.ToString(System.Globalization.CultureInfo.InvariantCulture) }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        Assert(process.ExitCode == 0, "restart child: " + await output + await errors);
    }

    // 01. Real Windows snapshot + existing protected key; fixture-only
    //     consent. The separate Core HTTP test exercises actual approval.
    // 01. Real dispatch selector and frozen plan validation. Synthetic IDs
    //     exercise both renderer separation and digest binding without GPU.
    private static void LtxDispatchPlan()
    {
        using var fixture = new DurableReferenceSnapshotTests.Fixture();
        var jobId = Guid.NewGuid().ToString("D");
        var taskId = Guid.NewGuid().ToString("D");
        var reference = fixture.Reference with { ProductionJobId = jobId,
            ProductionTaskId = taskId, RightsScope = "ltx.desktop.local.i2v.production.v1" };
        var plan = JsonSerializer.SerializeToNode(new
        {
            schema_version = "1.2", production_profile = "production.ltx.desktop.local.v1",
            workflow_id = "ltx.desktop.local.i2v.v1", production_job_id = jobId,
            creative_package_id = reference.CreativePackageId,
            creative_package_digest = reference.CreativePackageDigest, project_key = "goal-goal",
            source_output_profile = "video.vertical.v1", shot_id = reference.ShotId,
            production_task_id = taskId, prompt = "synthetic test", seed = 73,
            model = "ltx-2.5-fast", resolution = "720p", aspect_ratio = "9:16",
            duration_seconds = 4, fps = 24, reference_asset = reference,
        })!;
        var now = DateTimeOffset.UtcNow;
        var job = new ProductionJobRecord(jobId, reference.CreativePackageId,
            reference.CreativePackageDigest, "goal-goal", "production.ltx.desktop.local.v1",
            Hash(CanonicalJson.Serialize(plan)), "NeedsHuman", null, null,
            "LTX_SIGNED_WORKER_NOT_ENABLED", null, "fixture", now, now, now);
        Assert(LtxProductionExecutor.IsSelected(job), "explicit frozen LTX candidate recognized");
        Assert(LtxProductionExecutor.ValidatePlan(job, JsonSerializer.SerializeToElement(plan)) == reference,
            "exact frozen LTX reference identity");
        Assert(!LtxProductionExecutor.IsSelected(job with { ProductionProfile = "production.comfyui.v1" }),
            "Wan must never enter LTX executor");
        Assert(!LtxProductionExecutor.IsSelected(job with { FailureCode = "LTX_PILOT_REVIEW_REQUIRED" }),
            "completed candidate must never be dispatched again");
        plan["seed"] = 74;
        Throws(() => LtxProductionExecutor.ValidatePlan(job, JsonSerializer.SerializeToElement(plan)));
        Console.WriteLine("P0_LTX_DISPATCH_PLAN_SCOPE=PASS; GPU_POSTS=0");
    }

    private static async Task LtxMeasuredAsync()
    {
        using var f = new DurableReferenceSnapshotTests.Fixture();
        const string executor = "windows-same-exe-worker";
        var root = Path.Combine(f.Root, "ltx-signing-key");
        var id = ProtectedWorkerSigningKey.Create(root, executor);
        var key = ProtectedWorkerSigningKey.Open(root, executor, id.Fingerprint);
        var reference = f.Reference with { RightsScope = "ltx.desktop.local.i2v.production.v1" };
        var digest = Hash("ltx-frozen-fixture"u8.ToArray());
        var intent = Hash("ltx-intent-fixture"u8.ToArray());
        using var gpu = f.Journal.AcquireGpu();
        using var snapshot = await f.Store().PrepareLtxAsync(reference, digest, intent,
            new LtxFixtureConsent(f), f.Journal, gpu, CancellationToken.None);
        Assert(File.ReadAllBytes(f.Full(snapshot.RelativePath)).SequenceEqual(f.Bytes), "exact LTX snapshot bytes");
        var now = DateTimeOffset.UtcNow;
        var draft = JsonNode.Parse((await MeasuredAsync(f, snapshot, id, now)).GetRawText())!;
        draft["schema_version"] = "production.ltx.worker_witness.v1";
        Task<string> Sign() => key.SignLtxMeasuredUnderLockAsync(JsonSerializer.SerializeToElement(draft),
            reference, digest, intent, snapshot, f.Journal, gpu, now, CancellationToken.None);
        f.Approved = false;
        await DeniedAsync(Sign);
        f.Approved = true;
        draft["references"]!.AsArray()[0]!["graph_digest"] = new string('f', 64);
        await DeniedAsync(Sign);
        draft["references"]!.AsArray()[0]!["graph_digest"] = intent;
        Assert(!Directory.EnumerateFiles(root, "used-*").Any(), "failed LTX scope does not reserve nonce");
        var signature = await Sign();
        var payload = WorkerWitnessEncoding.LtxPayload(JsonSerializer.SerializeToElement(draft));
        Assert(Ed25519.Verify(Convert.FromHexString(signature), 0, Convert.FromHexString(id.PublicKeyHex),
            0, payload, 0, payload.Length), "actual DPAPI LTX signature");
        await DeniedAsync(Sign);
        Assert(f.Journal.Pending().Count == 0, "LTX measurement never submits media");
        // 02. Claim ambiguity is a durable reservation, not a vendor ID.
        var marker = new ProductionSubmission(reference.ProductionJobId, reference.ProductionTaskId,
            digest, intent, "Claiming", null, Renderer: ProductionSubmission.LtxRenderer);
        f.Journal.Save(marker);
        Assert(f.Journal.Pending().Single() == marker, "uncertain LTX claim stays pending");
        Throws(() => f.Journal.Save(marker with { Renderer = null }));
        Throws(() => f.Journal.Save(marker with { PromptId = Guid.NewGuid().ToString("D") }));
        f.Journal.Save(marker with { Phase = "Claimed" });
        Assert(f.Journal.Read(marker.JobId, marker.TaskId)?.Phase == "Claimed", "LTX reservation persists");
        await DeniedAsync(Sign);
        Console.WriteLine("P0_LTX_DPAPI_MEASURED_SIGNATURE=PASS; GPU_POSTS=0");
    }

    // 03. Frozen byte contract shared with Core test
    //     test_ltx_recovery_payload_is_a_distinct_signature_domain.
    private static JsonObject RecoveryDraft() => new()
    {
        ["schema_version"] = "production.ltx.recovery_witness.v1", ["algorithm"] = "ed25519",
        ["worker_key_id"] = "wk-" + new string('a', 40), ["executor_id"] = "windows-production-wla",
        ["production_job_id"] = "fd1f082b-c265-4986-a4af-f797793e67a6", ["plan_digest"] = new string('1', 64),
        ["vendor_intent_digest"] = new string('2', 64),
        ["generation_id"] = "8251325d-0000-4000-8000-000000000001",
        ["start_frame_asset_id"] = "c80ea104-0000-4000-8000-000000000002",
        ["issued_at"] = "2026-12-03T17:00:00.123456Z", ["expires_at"] = "2026-12-03T17:00:15.123456Z",
        ["nonce"] = new string('3', 64), ["worker_executable_sha256"] = new string('4', 64),
        ["signature"] = new string('5', 128),
    };

    private static void LtxRecoveryVector()
    {
        var expected = "picotoopet.production.ltx.recovery_witness.v1\n"
            + "{\"algorithm\":\"ed25519\",\"executor_id\":\"windows-production-wla\","
            + "\"expires_at\":\"2026-12-03T17:00:15.123456Z\","
            + "\"generation_id\":\"8251325d-0000-4000-8000-000000000001\","
            + "\"issued_at\":\"2026-12-03T17:00:00.123456Z\",\"nonce\":\"" + new string('3', 64) + "\","
            + "\"plan_digest\":\"" + new string('1', 64) + "\","
            + "\"production_job_id\":\"fd1f082b-c265-4986-a4af-f797793e67a6\","
            + "\"schema_version\":\"production.ltx.recovery_witness.v1\","
            + "\"start_frame_asset_id\":\"c80ea104-0000-4000-8000-000000000002\","
            + "\"vendor_intent_digest\":\"" + new string('2', 64) + "\","
            + "\"worker_executable_sha256\":\"" + new string('4', 64) + "\",\"worker_key_id\":\"wk-" + new string('a', 40) + "\"}";
        var draft = RecoveryDraft();
        var bytes = WorkerWitnessEncoding.LtxRecoveryPayload(JsonSerializer.SerializeToElement(draft));
        Assert(System.Text.Encoding.UTF8.GetString(bytes) == expected, "Core recovery canonical bytes");
        // A claim witness and a recovery witness never share an encoder.
        Throws(() => WorkerWitnessEncoding.LtxPayload(JsonSerializer.SerializeToElement(draft)));
        foreach (var (name, value) in new[] {
            ("generation_id", "8251325D-0000-4000-8000-000000000001"),
            ("start_frame_asset_id", "00000000-0000-0000-0000-000000000000"),
            ("schema_version", "production.ltx.worker_witness.v1"),
            ("nonce", new string('0', 64)) })
        {
            var changed = RecoveryDraft();
            changed[name] = value;
            Throws(() => WorkerWitnessEncoding.LtxRecoveryPayload(JsonSerializer.SerializeToElement(changed)));
        }
        var extra = RecoveryDraft();
        extra["journal_state"] = "BOUND_RECOVERY";
        Throws(() => WorkerWitnessEncoding.LtxRecoveryPayload(JsonSerializer.SerializeToElement(extra)));
        Console.WriteLine("P0_LTX_RECOVERY_CORE_BYTES=PASS");
    }

    private static async Task LtxRecoveryAsync()
    {
        using var f = new DurableReferenceSnapshotTests.Fixture();
        const string executor = "windows-same-exe-worker";
        var root = Path.Combine(f.Root, "ltx-recovery-key");
        var id = ProtectedWorkerSigningKey.Create(root, executor);
        var key = ProtectedWorkerSigningKey.Open(root, executor, id.Fingerprint);
        var marker = new ProductionSubmission(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
            Hash("ltx-frozen-fixture"u8.ToArray()), Hash("ltx-intent-fixture"u8.ToArray()), "Submitted",
            Guid.NewGuid().ToString("D"), Renderer: ProductionSubmission.LtxRenderer,
            VendorStartFrameAssetId: Guid.NewGuid().ToString("D"));
        using var gpu = f.Journal.AcquireGpu();
        using var image = await CoreWorkerChallengeClient.MeasureProcessImageAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var draft = RecoveryDraft();
        draft["worker_key_id"] = id.KeyId; draft["executor_id"] = executor;
        draft["production_job_id"] = marker.JobId; draft["plan_digest"] = marker.PlanDigest;
        draft["vendor_intent_digest"] = marker.GraphDigest; draft["generation_id"] = marker.PromptId;
        draft["start_frame_asset_id"] = marker.VendorStartFrameAssetId;
        draft["issued_at"] = now.ToString("yyyy-MM-ddTHH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        draft["expires_at"] = now.AddSeconds(25).ToString("yyyy-MM-ddTHH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        draft["worker_executable_sha256"] = image.Sha256;
        Task<string> Sign() => key.SignLtxRecoveryUnderLockAsync(JsonSerializer.SerializeToElement(draft),
            marker, f.Journal, gpu, now, CancellationToken.None);
        // 01. Only one durable Submitted vendor generation may be re-admitted.
        await DeniedAsync(Sign);
        f.Journal.Save(marker with { Phase = "Submitting", PromptId = null });
        await DeniedAsync(Sign);
        f.Journal.Save(marker);
        draft["generation_id"] = Guid.NewGuid().ToString("D");
        await DeniedAsync(Sign);
        draft["generation_id"] = marker.PromptId;
        var other = marker with { JobId = Guid.NewGuid().ToString("D") };
        f.Journal.Save(other);
        await DeniedAsync(Sign);
        f.Journal.Save(other with { Phase = "Settled" });
        Assert(!Directory.EnumerateFiles(root, "used-*").Any(), "failed recovery scope does not reserve nonce");
        var signature = await Sign();
        var payload = WorkerWitnessEncoding.LtxRecoveryPayload(JsonSerializer.SerializeToElement(draft));
        Assert(Ed25519.Verify(Convert.FromHexString(signature), 0, Convert.FromHexString(id.PublicKeyHex),
            0, payload, 0, payload.Length), "actual DPAPI LTX recovery signature");
        await DeniedAsync(Sign); // nonce is one-use
        Assert(f.Journal.Read(marker.JobId, marker.TaskId) == marker, "recovery signing never mutates the journal");
        Console.WriteLine("P0_LTX_RECOVERY_DPAPI_SIGNATURE=PASS; GPU_POSTS=0");
    }

    private sealed class LtxFixtureConsent(DurableReferenceSnapshotTests.Fixture fixture) : ITrustedReferenceApprovalSource
    {
        public Task<bool> IsApprovedAsync(TrustedReferenceDescriptor descriptor, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var r = fixture.Reference;
            return Task.FromResult(fixture.Approved && descriptor == new TrustedReferenceDescriptor(
                r.ApprovalId, r.ShotId, r.AssetId, r.InputRelativePath, r.Sha256, r.Bytes));
        }
    }

    private static async Task<JsonElement> MeasuredAsync(DurableReferenceSnapshotTests.Fixture f, DurableReferenceSnapshot lease, WorkerPublicIdentity id, DateTimeOffset now)
    {
        using var image = await CoreWorkerChallengeClient.MeasureProcessImageAsync(CancellationToken.None);
        var m = lease.Measurement;
        return JsonSerializer.SerializeToElement(new
        {
            schema_version = "production.worker_witness.v1", algorithm = "ed25519", worker_key_id = id.KeyId,
            executor_id = "windows-same-exe-worker", production_job_id = m.JobId, plan_digest = m.PlanDigest,
            issued_at = now.ToString("yyyy-MM-ddTHH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            expires_at = now.AddSeconds(25).ToString("yyyy-MM-ddTHH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            nonce = new string('2', 64), worker_executable_sha256 = image.Sha256,
            journal_digest = Hash("[]"u8.ToArray()), journal_generation = 0, journal_state = "NO_PRIOR_POST",
            references = new[] { new { production_task_id = m.TaskId, shot_id = m.ShotId, asset_id = m.AssetId, approval_id = m.ApprovalId,
                approval_request_digest = f.Reference.ApprovalRequestDigest, source_sha256 = m.SourceSha256, source_bytes = m.SourceBytes,
                source_relative_path = f.Reference.InputRelativePath, snapshot_sha256 = m.SnapshotSha256, snapshot_bytes = m.SnapshotBytes,
                snapshot_receipt_sha256 = m.ReceiptSha256, graph_digest = m.GraphDigest, snapshot_relative_path = m.SnapshotRelativePath } },
            signature = new string('a', 128),
        });
    }
    private static string VectorPath()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null)
        {
            var path = Path.Combine(root.FullName, "windows/desktop/tests/PicotooPet.MediaWorker.SmokeTests/WorkerWitnessV11Vectors/vectors.json");
            if (File.Exists(path)) return path;
            root = root.Parent;
        }
        throw new FileNotFoundException("Core vectors");
    }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Throws(Action action) { try { action(); } catch (Exception e) when (e is IOException or CryptographicException or InvalidDataException or UnauthorizedAccessException or ArgumentException or ProductionWorkerException or ObjectDisposedException) { return; } throw new InvalidOperationException("expected denial"); }
    private static async Task DeniedAsync(Func<Task<string>> action) { try { await action(); } catch (Exception e) when (e is IOException or CryptographicException or InvalidDataException or UnauthorizedAccessException or ArgumentException or ProductionWorkerException or ObjectDisposedException) { return; } throw new InvalidOperationException("expected signing denial"); }
}
