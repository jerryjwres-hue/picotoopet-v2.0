using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

internal sealed record WorkerPublicIdentity(string PublicKeyHex, string Fingerprint, string KeyId);

/// <summary>
/// Same-EXE measured signer for explicitly enrolled operator-trusted private hosts.
/// DPAPI protects at rest against other accounts, not malware running as this user.
/// Key possession and local image integrity are not hardware or remote attestation.
/// Only Core's explicitly enrolled trust policy may admit the signed claim.
/// </summary>
internal sealed class ProtectedWorkerSigningKey
{
    private readonly string _root;
    private readonly string _executor;
    internal WorkerPublicIdentity Identity { get; }
    private ProtectedWorkerSigningKey(string root, string executor, WorkerPublicIdentity identity)
    { _root = root; _executor = executor; Identity = identity; }

    internal static WorkerPublicIdentity Create(string root, string executor)
    {
        ValidateExecutor(executor);
        root = ValidatePath(root);
        using var parentPin = new WorkerKeyNamespace(Path.GetDirectoryName(root)!);
        // Explicit first-use only. Partial creation, rotation and corruption NEVER regenerate.
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("WORKER_KEY_ALREADY_INITIALIZED");
        var acl = new DirectorySecurity();
        var sid = CurrentUser();
        acl.SetOwner(sid); acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).Create(acl);
        AssertPrivate(new DirectoryInfo(root));
        var seed = RandomNumberGenerator.GetBytes(32);
        var executorBytes = Encoding.UTF8.GetBytes(executor);
        var clear = new byte[8 + executorBytes.Length + 64];
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(clear, 1);
            BinaryPrimitives.WriteInt32LittleEndian(clear.AsSpan(4), executorBytes.Length);
            executorBytes.CopyTo(clear, 8);
            var publicKey = new byte[32];
            Ed25519.GeneratePublicKey(seed, 0, publicKey, 0);
            publicKey.CopyTo(clear, 8 + executorBytes.Length);
            seed.CopyTo(clear, 40 + executorBytes.Length);
            var encrypted = WorkerKeyProtection.Protect(clear);
            // Direct create-only, WriteThrough+Flush(true). A torn write is an unusable key,
            // never an invitation to replace it. No plaintext/temp key file is published.
            using (var file = CreatePrivateFile(Path.Combine(root, "key.dpapi")))
            { file.Write(encrypted); file.Flush(true); }
            return Open(root, executor, Fingerprint(publicKey)).Identity;
        }
        finally { CryptographicOperations.ZeroMemory(seed); CryptographicOperations.ZeroMemory(clear); }
    }

    internal static ProtectedWorkerSigningKey Open(string root, string executor, string expectedFingerprint)
    {
        ValidateExecutor(executor);
        root = ValidatePath(root);
        var identity = ReadKey(root, executor, expectedFingerprint, null);
        return new(root, executor, identity);
    }

    // Reserve before signing. A crash or failed signature burns the nonce, including
    // after process restart. Do not prune, overwrite, or retry an uncertain signature.
    internal void ReserveNonce(string nonce)
    {
        if (nonce.Length != 64 || nonce.All(c => c == '0') || nonce.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidDataException("WORKER_NONCE_INVALID");
        ValidatePath(_root);
        using var namespacePin = new WorkerKeyNamespace(_root);
        AssertPrivate(new DirectoryInfo(_root));
        using var file = CreatePrivateFile(Path.Combine(_root, "used-" + ProductionSubmissionJournal.Hash(nonce)));
        file.WriteByte(1); file.Flush(true);
    }

    internal async Task<string> SignMeasuredAsync(JsonElement witness, ProductionPlanRecord plan,
        IReadOnlyList<DurableReferenceSnapshot> snapshots, ProductionSubmissionJournal journal,
        DateTimeOffset now, CancellationToken ct)
    {
        using var gpu = journal.AcquireGpu();
        return await SignMeasuredUnderLockAsync(witness, plan, snapshots, journal, gpu, now, ct).ConfigureAwait(false);
    }

    internal async Task<string> SignMeasuredUnderLockAsync(JsonElement witness, ProductionPlanRecord plan,
        IReadOnlyList<DurableReferenceSnapshot> snapshots, ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu, DateTimeOffset now, CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);
        ct.ThrowIfCancellationRequested();
        var payload = WorkerWitnessEncoding.Payload(witness);
        WorkerWitnessEncoding.RequireFresh(witness, now);
        snapshots = snapshots.ToArray();
        using var witnessPins = new SnapshotPins(snapshots);
        ProductionExecutionService.ValidateV11FrozenReferenceIdentities(plan.ProductionJobId, plan);
        var planDigest = Hash(CanonicalJson.Serialize(JsonSerializer.SerializeToNode(plan)!));
        Match(witness, "executor_id", _executor); Match(witness, "worker_key_id", Identity.KeyId);
        Match(witness, "production_job_id", plan.ProductionJobId); Match(witness, "plan_digest", planDigest);
        // 01. Sign only locally measured journal state, never a caller's assertion.
        var recovery = CoreWorkerChallengeClient.ReadPreparedRecoveryMarker(journal, plan, planDigest);
        Match(witness, "journal_state", recovery is null ? "NO_PRIOR_POST" : "PREPARED_NO_POST");
        Match(witness, "journal_digest", recovery is null ? Hash("[]"u8.ToArray())
            : CoreWorkerChallengeClient.PreparedRecoveryDigest(recovery));
        if (recovery is null && plan.Tasks.Any(t => journal.Read(plan.ProductionJobId, t.ProductionTaskId) is not null)
            || recovery is not null && !snapshots.Any(s => s.Measurement.TaskId == recovery.TaskId
                && s.Measurement.GraphDigest == recovery.GraphDigest))
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        var referenceTasks = plan.Tasks.Where(t => t.RenderIntent == "IMAGE_TO_VIDEO").ToArray();
        if (witness.GetProperty("journal_generation").GetInt64() != (recovery is null ? 0 : 1)
            || snapshots.Count != referenceTasks.Length) throw InvalidScope();
        // Reuse the OS-derived EXE measurement, never the managed DLL or caller
        // path. Retain the file/namespace pins through nonce reservation/signing.
        // This remains local integrity evidence, NOT remote process attestation.
        using var executable = await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
        Match(witness, "worker_executable_sha256", executable.Sha256);
        var references = witness.GetProperty("references").EnumerateArray().ToArray();
        if (references.Length != snapshots.Count) throw InvalidScope();
        foreach (var task in referenceTasks)
        {
            var lease = snapshots.SingleOrDefault(s => s.Measurement.TaskId == task.ProductionTaskId) ?? throw InvalidScope();
            await lease.RecheckForWitnessAsync(ct).ConfigureAwait(false);
            var m = lease.Measurement;
            var r = task.ReferenceAsset ?? throw InvalidScope();
            var reference = references.SingleOrDefault(item => item.GetProperty("production_task_id").GetString() == task.ProductionTaskId);
            if (reference.ValueKind != JsonValueKind.Object || m.JobId != plan.ProductionJobId || m.PlanDigest != planDigest
                || m.ShotId != task.ShotId || m.AssetId != r.AssetId || m.ApprovalId != r.ApprovalId
                || m.SourceSha256 != r.Sha256 || m.SourceBytes != r.Bytes) throw InvalidScope();
            Match(reference, "shot_id", m.ShotId); Match(reference, "asset_id", m.AssetId); Match(reference, "approval_id", m.ApprovalId);
            Match(reference, "approval_request_digest", r.ApprovalRequestDigest);
            Match(reference, "source_relative_path", r.InputRelativePath); Match(reference, "source_sha256", m.SourceSha256);
            Match(reference, "snapshot_sha256", m.SnapshotSha256); Match(reference, "snapshot_receipt_sha256", m.ReceiptSha256);
            Match(reference, "snapshot_relative_path", m.SnapshotRelativePath); Match(reference, "graph_digest", m.GraphDigest);
            if (reference.GetProperty("source_bytes").GetInt64() != m.SourceBytes || reference.GetProperty("snapshot_bytes").GetInt64() != m.SnapshotBytes) throw InvalidScope();
        }
        if (CoreWorkerChallengeClient.ReadPreparedRecoveryMarker(journal, plan, planDigest) != recovery
            || recovery is null && plan.Tasks.Any(t => journal.Read(plan.ProductionJobId, t.ProductionTaskId) is not null))
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        return await SignPinnedAsync(witness, payload, executable, journal, gpu, ct).ConfigureAwait(false);
    }

    // 01. Same measured protected key, same nonce ledger and GPU mutex.
    //     An LTX snapshot is not a Wan plan; never project one into the other.
    internal async Task<string> SignLtxMeasuredUnderLockAsync(JsonElement witness,
        ProductionReferenceAssetV11Record reference, string planDigest, string vendorIntentDigest,
        DurableReferenceSnapshot snapshot, ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu, DateTimeOffset now, CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);
        ct.ThrowIfCancellationRequested();
        var payload = WorkerWitnessEncoding.LtxPayload(witness);
        WorkerWitnessEncoding.RequireFresh(witness, now);
        using var witnessPins = new SnapshotPins([snapshot]);
        if (journal.Pending().Count != 0 || journal.Read(reference.ProductionJobId, reference.ProductionTaskId) is not null)
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        if (reference.SchemaVersion != "reference_asset.v1" || reference.RightsScope != "ltx.desktop.local.i2v.production.v1"
            || witness.GetProperty("journal_generation").GetInt64() != 0) throw InvalidScope();
        Match(witness, "executor_id", _executor); Match(witness, "worker_key_id", Identity.KeyId);
        Match(witness, "production_job_id", reference.ProductionJobId); Match(witness, "plan_digest", planDigest);
        Match(witness, "journal_digest", Hash("[]"u8.ToArray()));
        using var executable = await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
        Match(witness, "worker_executable_sha256", executable.Sha256);
        await snapshot.RecheckForWitnessAsync(ct).ConfigureAwait(false);
        var m = snapshot.Measurement;
        if (m.JobId != reference.ProductionJobId || m.TaskId != reference.ProductionTaskId
            || m.ShotId != reference.ShotId || m.AssetId != reference.AssetId || m.ApprovalId != reference.ApprovalId
            || m.PlanDigest != planDigest || m.GraphDigest != vendorIntentDigest
            || m.SourceSha256 != reference.Sha256 || m.SourceBytes != reference.Bytes
            || m.SnapshotSha256 != m.SourceSha256 || m.SnapshotBytes != m.SourceBytes) throw InvalidScope();
        var observed = witness.GetProperty("references")[0];
        Match(observed, "production_task_id", m.TaskId); Match(observed, "shot_id", m.ShotId);
        Match(observed, "asset_id", m.AssetId); Match(observed, "approval_id", m.ApprovalId);
        Match(observed, "approval_request_digest", reference.ApprovalRequestDigest);
        Match(observed, "source_relative_path", reference.InputRelativePath);
        Match(observed, "source_sha256", m.SourceSha256); Match(observed, "snapshot_sha256", m.SnapshotSha256);
        Match(observed, "snapshot_receipt_sha256", m.ReceiptSha256);
        Match(observed, "snapshot_relative_path", m.SnapshotRelativePath); Match(observed, "graph_digest", m.GraphDigest);
        if (observed.GetProperty("source_bytes").GetInt64() != m.SourceBytes
            || observed.GetProperty("snapshot_bytes").GetInt64() != m.SnapshotBytes) throw InvalidScope();
        return await SignPinnedAsync(witness, payload, executable, journal, gpu, ct).ConfigureAwait(false);
    }

    // Explicit image-research domain. Reuse this key, nonce ledger, snapshot
    // ACLs, measured same-EXE identity and actual shared GPU-lock ownership.
    // Hash/pin large model files BEFORE requesting the 30-second Core nonce.
    internal static async Task<ResearchFilePins> PrepareKeyframeResearchFilesAsync(JsonElement frozenTask,
        string packageSha256, string packagePath, IReadOnlyDictionary<string, string> inputPaths,
        string comfyInputRoot, CancellationToken ct, string? waitingScopeDigest = null)
    {
        var pins = new ResearchFilePins(packageSha256, ProductionSubmissionJournal.GraphDigest(
            System.Text.Json.Nodes.JsonNode.Parse(frozenTask.GetRawText())!.AsObject()));
        try
        {
            async Task<FileStream> CheckFile(string path, string hash)
            {
                var file = pins.Open(path);
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)) != hash)
                    throw InvalidScope();
                return file;
            }
            var package = await CheckFile(packagePath, packageSha256).ConfigureAwait(false);
            var originalPrompts = VerifyFrozenResearchBundle(package, frozenTask, waitingScopeDigest);
            var names = new HashSet<string>(["workflow", "positive_prompt", "negative_prompt"], StringComparer.Ordinal);
            foreach (var model in frozenTask.GetProperty("model_sha256").EnumerateObject()) names.Add("model:" + model.Name);
            if (!names.SetEquals(inputPaths.Keys)) throw InvalidScope();
            await CheckFile(inputPaths["workflow"], frozenTask.GetProperty("workflow_sha256").GetString()!).ConfigureAwait(false);
            foreach (var (name, original) in originalPrompts)
            {
                var file = await CheckFile(inputPaths[name], original.RawSha256).ConfigureAwait(false);
                file.Position = 0;
                var bytes = new byte[checked((int)file.Length)];
                await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                var measured = KeyframeResearchPromptHash.Measure(bytes);
                if (measured.TextSha256 != frozenTask.GetProperty(name + "_sha256").GetString()) throw InvalidScope();
            }
            foreach (var model in frozenTask.GetProperty("model_sha256").EnumerateObject())
                await CheckFile(inputPaths["model:" + model.Name], model.Value.GetString()!).ConfigureAwait(false);
            // The actual frozen LoadImage alias must also name pinned approved bytes;
            // a separate good snapshot cannot authorize a different mutable input.
            var workflowFile = pins.Open(inputPaths["workflow"]);
            using var graphDocument = await JsonDocument.ParseAsync(workflowFile, cancellationToken: ct).ConfigureAwait(false);
            pins.VerifiedWorkflow = graphDocument.RootElement.Clone();
            if (waitingScopeDigest is null)
                KeyframeResearchGraphBindings.Validate(pins.VerifiedWorkflow, frozenTask, comfyInputRoot, inputPaths);
            else KeyframeResearchGraphBindings.ValidateWaiting(pins.VerifiedWorkflow, frozenTask, waitingScopeDigest, comfyInputRoot, inputPaths);
            var images = pins.VerifiedWorkflow.EnumerateObject().Select(p => p.Value)
                .Where(node => node.GetProperty("class_type").GetString() == "LoadImage").ToArray();
            var assets = frozenTask.GetProperty("assets").EnumerateArray().ToArray();
            if (images.Length != assets.Length || (waitingScopeDigest is null ? images.Length != 1 : images.Length is not (2 or 3))) throw InvalidScope();
            // Canonical graph JSON key order may differ; the B alias comes from
            // its explicit role, not enumeration order or a guessed filename.
            foreach (var asset in assets)
            {
                var alias = waitingScopeDigest is null ? images[0].GetProperty("inputs").GetProperty("image").GetString()!
                    : KeyframeResearchGraphBindings.WaitingAlias(waitingScopeDigest, asset.GetProperty("name").GetString()!);
                if (!Path.IsPathFullyQualified(comfyInputRoot) || Path.IsPathRooted(alias)
                    || alias.Contains(':', StringComparison.Ordinal)
                    || alias.Replace('\\', '/').Split('/').Any(p => p is "" or "." or "..")) throw InvalidScope();
                var aliasPath = Path.GetFullPath(Path.Combine(comfyInputRoot, alias));
                ProductionLocalEnvironment.AssertNoLinkEscape(comfyInputRoot, aliasPath);
                var aliasFile = await CheckFile(aliasPath, asset.GetProperty("sha256").GetString()!).ConfigureAwait(false);
                if (aliasFile.Length != asset.GetProperty("bytes").GetInt64()) throw InvalidScope();
            }
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    internal async Task<string> SignKeyframeResearchUnderLockAsync(JsonElement witness,
        JsonElement frozenTask, ResearchFilePins pins,
        DurableReferenceSnapshot snapshot, ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu, DateTimeOffset now, CancellationToken ct) =>
        await SignKeyframeResearchUnderLockAsync(witness, frozenTask, pins, [snapshot], journal, gpu, now, ct).ConfigureAwait(false);

    internal async Task<string> SignKeyframeResearchUnderLockAsync(JsonElement witness,
        JsonElement frozenTask, ResearchFilePins pins,
        IReadOnlyList<DurableReferenceSnapshot> snapshots, ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu, DateTimeOffset now, CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);
        var payload = WorkerWitnessEncoding.KeyframePayload(witness);
        WorkerWitnessEncoding.RequireFresh(witness, now);
        if (journal.Pending().Count != 0 || witness.GetProperty("journal_generation").GetInt64() != 0)
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        var job = witness.GetProperty("production_job_id").GetString()!;
        var task = witness.GetProperty("task_id").GetString()!;
        if (journal.Read(job, task) is not null || frozenTask.GetProperty("task_id").GetString() != task
            || frozenTask.GetProperty("task_type").GetString() != "gen.keyframe") throw InvalidScope();
        Match(witness, "executor_id", _executor); Match(witness, "worker_key_id", Identity.KeyId);
        Match(witness, "journal_digest", Hash("[]"u8.ToArray()));
        Match(witness, "task_digest", ProductionSubmissionJournal.GraphDigest(
            System.Text.Json.Nodes.JsonNode.Parse(frozenTask.GetRawText())!.AsObject()));
        pins.RequireLive();
        Match(witness, "package_sha256", pins.PackageSha256);
        Match(witness, "task_digest", pins.TaskDigest);
        var assets = frozenTask.GetProperty("assets").EnumerateArray().ToArray();
        var observations = witness.GetProperty("references").EnumerateArray().ToArray();
        if (snapshots.Count != assets.Length || observations.Length != assets.Length || assets.Length is not (1 or 2 or 3)) throw InvalidScope();
        // Snapshot handles stay owned by the caller throughout the whole signed submission.
        for (var index = 0; index < assets.Length; index++)
        {
        var snapshot = snapshots[index];
        using var snapshotPin = snapshot.RetainForWitness();
        await snapshot.RecheckForWitnessAsync(ct).ConfigureAwait(false);
        var m = snapshot.Measurement;
        var asset = assets[index];
        var observed = observations[index];
        if (m.JobId != job || m.ShotId != task || m.PlanDigest != witness.GetProperty("plan_digest").GetString()
            || m.GraphDigest != frozenTask.GetProperty("workflow_sha256").GetString()
            || m.SourceSha256 != asset.GetProperty("sha256").GetString()
            || m.SourceBytes != asset.GetProperty("bytes").GetInt64()
            || m.SnapshotSha256 != m.SourceSha256 || m.SnapshotBytes != m.SourceBytes) throw InvalidScope();
        Match(observed, "production_task_id", m.TaskId); Match(observed, "shot_id", task);
        Match(observed, "asset_id", asset.GetProperty("name").GetString()!);
        Match(observed, "approval_id", m.ApprovalId);
        Match(observed, "source_relative_path", "assets/" + asset.GetProperty("name").GetString());
        Match(observed, "source_sha256", m.SourceSha256); Match(observed, "snapshot_sha256", m.SnapshotSha256);
        Match(observed, "snapshot_receipt_sha256", m.ReceiptSha256);
        Match(observed, "snapshot_relative_path", m.SnapshotRelativePath); Match(observed, "graph_digest", m.GraphDigest);
        if (observed.GetProperty("source_bytes").GetInt64() != m.SourceBytes
            || observed.GetProperty("snapshot_bytes").GetInt64() != m.SnapshotBytes
            || !m.SnapshotRelativePath.StartsWith("PicotooPet/research/", StringComparison.Ordinal)) throw InvalidScope();
        }
        using var executable = await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
        Match(witness, "worker_executable_sha256", executable.Sha256);
        return await SignPinnedAsync(witness, payload, executable, journal, gpu, ct).ConfigureAwait(false);
    }

    private static Dictionary<string, KeyframeResearchPromptHash> VerifyFrozenResearchBundle(FileStream file, JsonElement frozenTask, string? waitingScopeDigest = null)
    {
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is < 1 or > 64 || zip.Entries.Sum(e => e.Length) > 64 * 1024 * 1024
            || zip.Entries.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != zip.Entries.Count
            || zip.Entries.Any(e => e.Length > 32 * 1024 * 1024 || e.FullName.StartsWith('/')
                || e.FullName.Contains(':', StringComparison.Ordinal) || e.FullName.Contains('\\', StringComparison.Ordinal)
                || e.FullName.Split('/').Any(p => p is "." or ".."))) throw InvalidScope();
        ZipArchiveEntry Entry(string name) => zip.GetEntry(name) ?? throw InvalidScope();
        string HashEntry(ZipArchiveEntry entry)
        { using var stream = entry.Open(); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
        using var taskStream = Entry("tasks/" + frozenTask.GetProperty("task_id").GetString() + ".json").Open();
        using var taskDocument = JsonDocument.Parse(taskStream);
        var original = taskDocument.RootElement;
        if (original.GetProperty("task_id").GetString() != frozenTask.GetProperty("task_id").GetString()
            || original.GetProperty("seed").GetInt64() != frozenTask.GetProperty("seed").GetInt64()) throw InvalidScope();
        foreach (var field in new[] { "workflow_sha256", "positive_prompt_sha256", "negative_prompt_sha256" })
            if (original.GetProperty(field).GetString() != frozenTask.GetProperty(field).GetString()) throw InvalidScope();
        if (HashEntry(Entry("workflows/" + frozenTask.GetProperty("task_id").GetString() + ".json"))
            != frozenTask.GetProperty("workflow_sha256").GetString()) throw InvalidScope();
        if (waitingScopeDigest is not null && !System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(original.GetRawText()), System.Text.Json.Nodes.JsonNode.Parse(frozenTask.GetRawText()))) throw InvalidScope();
        foreach (var asset in frozenTask.GetProperty("assets").EnumerateArray())
        {
            var entry = Entry("assets/" + asset.GetProperty("name").GetString());
            if (entry.Length != asset.GetProperty("bytes").GetInt64() || HashEntry(entry) != asset.GetProperty("sha256").GetString()
                || (waitingScopeDigest is null && original.GetProperty("asset_sha256").GetString() != asset.GetProperty("sha256").GetString())) throw InvalidScope();
        }
        using var graphStream = Entry("workflows/" + frozenTask.GetProperty("task_id").GetString() + ".json").Open();
        using var graphDocument = JsonDocument.Parse(graphStream);
        var prompts = new Dictionary<string, KeyframeResearchPromptHash>(StringComparer.Ordinal);
        var taskId = frozenTask.GetProperty("task_id").GetString()!;
        var promptPaths = waitingScopeDigest is null ? new[] {
            ("positive_prompt", original.GetProperty("positive_prompt_file").GetString()!),
            ("negative_prompt", original.GetProperty("controls").GetProperty("negative_prompt_file").GetString()!) }
            : new[] { ("positive_prompt", taskId + ".positive.txt"), ("negative_prompt", taskId + ".negative.txt") };
        foreach (var (role, path) in promptPaths)
        {
            using var stream = Entry("prompts/" + FrozenKeyframeResearchPackage.Basename(path)).Open();
            using var contents = new MemoryStream();
            stream.CopyTo(contents);
            var measured = KeyframeResearchPromptHash.Measure(contents.ToArray());
            if (waitingScopeDigest is null)
                measured.RequireGraph(graphDocument.RootElement, frozenTask.GetProperty(role + "_sha256").GetString()!);
            else if (measured.TextSha256 != frozenTask.GetProperty(role + "_sha256").GetString()
                || (role == "negative_prompt" ? measured.Text != "" : measured.Text != KeyframeResearchPromptHash.Measure(
                    graphDocument.RootElement.GetProperty("4").GetProperty("inputs").GetProperty("text").GetString()!).Text)) throw InvalidScope();
            prompts.Add(role, measured);
        }
        using var modelStream = Entry("MODEL_IDENTITIES.json").Open();
        using var modelDocument = JsonDocument.Parse(modelStream);
        foreach (var model in frozenTask.GetProperty("model_sha256").EnumerateObject())
            if (!modelDocument.RootElement.EnumerateArray().Any(item => Path.GetFileName(item.GetProperty("path").GetString()) == model.Name
                && item.GetProperty("sha256").GetString() == model.Value.GetString())) throw InvalidScope();
        return prompts;
    }

    internal sealed class ResearchFilePins : IDisposable
    {
        private readonly List<FileStream> _files = [];
        private readonly List<WorkerKeyNamespace> _parents = [];
        private bool _disposed;
        internal string PackageSha256 { get; }
        internal string TaskDigest { get; }
        internal JsonElement VerifiedWorkflow { get; set; }
        internal ResearchFilePins(string packageSha256, string taskDigest)
        { PackageSha256 = packageSha256; TaskDigest = taskDigest; }
        internal void RequireLive()
        { if (_disposed || _files.Count == 0 || _files.Any(f => f.SafeFileHandle.IsClosed)) throw InvalidScope(); }
        internal FileStream Open(string path)
        {
            if (!Path.IsPathFullyQualified(path)) throw InvalidScope();
            var parents = new WorkerKeyNamespace(Path.GetDirectoryName(path)!);
            _parents.Add(parents);
            var file = WorkerKeyNamespace.ReadSharedPinned(path);
            _files.Add(file);
            return file;
        }
        public void Dispose()
        {
            _disposed = true;
            foreach (var file in _files) file.Dispose();
            for (var i = _parents.Count - 1; i >= 0; i--) _parents[i].Dispose();
        }
    }

    // 01a. Restart recovery: sign only for the single durable Submitted LTX
    //      generation in this journal. No snapshot, claim or vendor request.
    internal async Task<string> SignLtxRecoveryUnderLockAsync(JsonElement witness, ProductionSubmission marker,
        ProductionSubmissionJournal journal, ProductionSubmissionJournal.GpuLease gpu, DateTimeOffset now, CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);
        ct.ThrowIfCancellationRequested();
        var payload = WorkerWitnessEncoding.LtxRecoveryPayload(witness);
        WorkerWitnessEncoding.RequireFresh(witness, now);
        var pending = journal.Pending();
        if (pending.Count != 1 || pending[0] != marker || !marker.IsLtx || marker.Phase != "Submitted"
            || !Guid.TryParseExact(marker.PromptId, "D", out var generation)
            || !Guid.TryParseExact(marker.VendorStartFrameAssetId, "D", out var asset))
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        Match(witness, "executor_id", _executor); Match(witness, "worker_key_id", Identity.KeyId);
        Match(witness, "production_job_id", marker.JobId); Match(witness, "plan_digest", marker.PlanDigest);
        Match(witness, "vendor_intent_digest", marker.GraphDigest);
        Match(witness, "generation_id", generation.ToString("D"));
        Match(witness, "start_frame_asset_id", asset.ToString("D"));
        using var executable = await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
        Match(witness, "worker_executable_sha256", executable.Sha256);
        return await SignPinnedAsync(witness, payload, executable, journal, gpu, ct).ConfigureAwait(false);
    }

    // 02a. Collection-only evidence is built from the actual local files under
    //      the shared lock, not supplied by a caller as arbitrary bytes to sign.
    //      Replays of the same evidence are safe; Core binds a one-use approval.
    internal async Task<JsonElement> MeasureAndSignKeyframeRecoveryAsync(JsonElement scope,
        FrozenKeyframeResearchPackage package, ProductionSubmission marker, string outputRoot, string researchRoot,
        string? legacyHistoryPath, ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu, CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);
        Match(scope, "worker_key_id", Identity.KeyId);
        Match(scope, "executor_id", _executor);
        using var executable = await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
        using var measurement = KeyframeResearchRecovery.Measure(scope, package, marker, outputRoot,
            researchRoot, legacyHistoryPath, journal, gpu, false);
        var evidence = measurement.BuildEvidence(scope, Identity.KeyId, _executor, executable.Sha256);
        var payload = WorkerWitnessEncoding.KeyframeRecoveryPayload(JsonSerializer.SerializeToElement(evidence));
        await executable.RequireCurrentAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        gpu.RequireOwnedBy(journal);
        byte[]? signature = null;
        ReadKey(_root, _executor, Identity.Fingerprint, seed =>
        {
            signature = new byte[64];
            Ed25519.Sign(seed, 0, payload, 0, payload.Length, signature, 0);
        });
        evidence["signature"] = Convert.ToHexStringLower(signature ?? throw new CryptographicException("WORKER_SIGNING_FAILED"));
        var signed = JsonSerializer.SerializeToElement(evidence);
        measurement.Archive(signed);
        return signed;
    }

    // 02. Keep the sensitive DPAPI and nonce operation in one implementation.
    private async Task<string> SignPinnedAsync(JsonElement witness, byte[] payload,
        CoreWorkerChallengeClient.ProcessImageMeasurement executable, ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Use actual current UTC again after potentially slow disk/approval work.
        await executable.RequireCurrentAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        WorkerWitnessEncoding.RequireFresh(witness, DateTimeOffset.UtcNow);
        gpu.RequireOwnedBy(journal);
        ReserveNonce(witness.GetProperty("nonce").GetString()!);
        // A failed recheck burns the nonce safely and emits no signature. Pins
        // continue denying writes/deletes while DPAPI reads the protected key.
        await executable.RequireCurrentAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        WorkerWitnessEncoding.RequireFresh(witness, DateTimeOffset.UtcNow);
        gpu.RequireOwnedBy(journal);
        byte[]? signature = null;
        ReadKey(_root, _executor, Identity.Fingerprint, seed =>
        {
            signature = new byte[64];
            Ed25519.Sign(seed, 0, payload, 0, payload.Length, signature, 0);
        });
        return Convert.ToHexStringLower(signature ?? throw new CryptographicException("WORKER_SIGNING_FAILED"));
    }

    private static WorkerPublicIdentity ReadKey(string root, string executor, string expectedFingerprint, Action<byte[]>? sign)
    {
        ValidatePath(root);
        using var namespacePin = new WorkerKeyNamespace(root);
        AssertPrivate(new DirectoryInfo(root));
        var path = Path.Combine(root, "key.dpapi");
        AssertPrivate(new FileInfo(path));
        // Exclusive file handle denies concurrent writes/deletes while decrypting/signing.
        using var file = WorkerKeyNamespace.ReadKey(path);
        if (file.Length is < 1 or > 16384) throw new CryptographicException("WORKER_KEY_CORRUPT");
        var encrypted = new byte[(int)file.Length]; file.ReadExactly(encrypted);
        var clear = WorkerKeyProtection.Unprotect(encrypted);
        byte[]? seed = null;
        try
        {
            var id = Encoding.UTF8.GetBytes(executor);
            if (clear.Length != 8 + id.Length + 64 || BinaryPrimitives.ReadInt32LittleEndian(clear) != 1
                || BinaryPrimitives.ReadInt32LittleEndian(clear.AsSpan(4)) != id.Length || !clear.AsSpan(8, id.Length).SequenceEqual(id))
                throw new CryptographicException("WORKER_KEY_SCOPE_INVALID");
            seed = clear.AsSpan(40 + id.Length, 32).ToArray();
            var publicKey = new byte[32]; Ed25519.GeneratePublicKey(seed, 0, publicKey, 0);
            var fingerprint = Fingerprint(publicKey);
            if (!clear.AsSpan(8 + id.Length, 32).SequenceEqual(publicKey) || fingerprint != expectedFingerprint)
                throw new CryptographicException("WORKER_KEY_FINGERPRINT_MISMATCH");
            sign?.Invoke(seed);
            return new(Convert.ToHexStringLower(publicKey), fingerprint, "wk-" + fingerprint[..40]);
        }
        finally { if (seed is not null) CryptographicOperations.ZeroMemory(seed); CryptographicOperations.ZeroMemory(clear); }
    }
    private static string Fingerprint(byte[] publicKey) => Hash(publicKey);
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static InvalidDataException InvalidScope() => new("WORKER_WITNESS_LOCAL_SCOPE_MISMATCH");
    private static void Match(JsonElement value, string name, string expected) { if (value.GetProperty(name).GetString() != expected) throw InvalidScope(); }
    private static void ValidateExecutor(string executor)
    {
        if (executor.Length is < 1 or > 120 || executor.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-')))
            throw new ArgumentException("WORKER_EXECUTOR_INVALID", nameof(executor));
    }
    private sealed class SnapshotPins : IDisposable
    {
        private readonly List<IDisposable> _pins = [];
        internal SnapshotPins(IReadOnlyList<DurableReferenceSnapshot> snapshots)
        {
            try { foreach (var snapshot in snapshots) _pins.Add(snapshot.RetainForWitness()); }
            catch { Dispose(); throw; }
        }
        public void Dispose() { for (var i = _pins.Count - 1; i >= 0; i--) _pins[i].Dispose(); _pins.Clear(); }
    }
    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new UnauthorizedAccessException("Windows user required");
    }
    private static string ValidatePath(string root)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("WORKER_KEY_LOCAL_ROOT_REQUIRED", nameof(root));
        root = Path.GetFullPath(root);
        for (DirectoryInfo? current = new(root); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("WORKER_KEY_REPARSE_DENIED");
        if (!Directory.Exists(Path.GetDirectoryName(root))) throw new DirectoryNotFoundException("key parent must already exist");
        return root;
    }
    private static FileStream CreatePrivateFile(string path)
    {
        var sid = CurrentUser();
        var acl = new FileSecurity(); acl.SetOwner(sid); acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.WriteThrough, acl);
    }
    private static void AssertPrivate(FileSystemInfo info)
    {
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("WORKER_KEY_PATH_INVALID");
        var sid = CurrentUser();
        var acl = info is DirectoryInfo directory ? (FileSystemSecurity)directory.GetAccessControl() : ((FileInfo)info).GetAccessControl();
        if ((info is DirectoryInfo && !acl.AreAccessRulesProtected) || !sid.Equals(acl.GetOwner(typeof(SecurityIdentifier)))) throw new UnauthorizedAccessException("WORKER_KEY_OWNER_INVALID");
        var allowsOwner = false;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (!sid.Equals(rule.IdentityReference) || rule.AccessControlType != AccessControlType.Allow)
                throw new UnauthorizedAccessException("WORKER_KEY_ACL_INVALID");
            allowsOwner |= (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl;
        }
        if (!allowsOwner) throw new UnauthorizedAccessException("WORKER_KEY_ACL_REQUIRED");
    }
}
