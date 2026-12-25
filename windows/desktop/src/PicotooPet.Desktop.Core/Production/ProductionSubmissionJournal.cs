using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>只记录提交不确定性，不保存 lease/token/原文，不替代 Core 成功/失败事实。</summary>
public sealed record ProductionSubmission(string JobId, string TaskId, string PlanDigest,
    string GraphDigest, string Phase, string? PromptId, string? FailureCode = null,
    string? PreviousPromptId = null, DateTimeOffset? PreviousTaskUpdatedAtUtc = null,
    // 01. Omitted fields preserve the legacy Wan JSON shape and digest.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Renderer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VendorStartFrameAssetId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RejectionEvidenceSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RejectionEvidenceKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PreparedDirectorSubmissionState? PreparedDirector = null)
{
    public const string LtxRenderer = "ltx.desktop.local.i2v.v1";
    public const string KeyframeResearchRenderer = "qwen.keyframe.research.v1";
    public const string PreparedDirectorRenderer = "production.prepared-director-comfyui.v1";

    // 01. An archived rejection does not change the frozen graph or task.
    //     Prepared means no potentially enqueued POST for the next send.
    public bool IsPreparedFor(string jobId, string taskId, string planDigest) =>
        this with { RejectionEvidenceSha256 = null, RejectionEvidenceKind = null }
            == new ProductionSubmission(jobId, taskId, planDigest, GraphDigest, "Prepared", null);

    // 02. Legacy records have no renderer field and continue to mean Wan.
    [JsonIgnore]
    public bool IsLtx => Renderer == LtxRenderer;
    [JsonIgnore]
    public bool IsKeyframeResearch => Renderer == KeyframeResearchRenderer;
    [JsonIgnore]
    public bool IsPreparedDirector => Renderer == PreparedDirectorRenderer;
}

public sealed class ProductionWorkerException(string code) : Exception(code)
{
    public string Code { get; } = code;
    // 01. Diagnostics contain only a fixed lock basename and numeric Win32 error.
    public string? LockName { get; init; }
    public int? NativeHResult { get; init; }
    public bool IsFileLockContention => LockName is not null &&
        (NativeHResult == unchecked((int)0x80070020) || NativeHResult == unchecked((int)0x80070021));
}

/// <summary>每用户跨进程排他文件；崩溃自动释放句柄，未对账提交仍由 journal 阻止重复。</summary>
public sealed class ProductionSubmissionJournal
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PicotooPetV2", "MediaWorker", "v1");
    private readonly string _root;
    public ProductionSubmissionJournal(string root)
    {
        if (!Path.IsPathFullyQualified(root)) throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID");
        _root = Path.GetFullPath(root);
    }
    public GpuLease AcquireGpu()
    {
        var file = Acquire("gpu.lock");
        // 01. A stopped/uncertain creative draft runner must not be bypassed
        //     by a later production claim, even if its OS handle was released.
        try
        {
            var marker = Path.Combine(_root, "flux-draft-in-progress.json");
            if (File.Exists(marker) || Directory.Exists(marker))
                throw new ProductionWorkerException("MEDIA_FLUX_DRAFT_RECONCILIATION_REQUIRED");
            if (RuntimeMarkerExists())
                throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_RECONCILIATION_REQUIRED");
            return new(this, file);
        }
        catch { file.Dispose(); throw; }
    }
    /// <summary>Only the explicit research entry may wait before any claim or POST.</summary>
    public async Task<GpuLease> AcquireGpuForResearchAsync(CancellationToken ct)
    {
        // 02. Wait for a short OS sharing conflict, never for unknown I/O or a
        //     durable uncertainty marker. Every acquisition uses the existing
        //     exclusive handle and sentinel checks; no second lock or retry of work.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(10);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var lease = AcquireGpu();
                if (!ct.IsCancellationRequested) return lease;
                lease.Dispose();
                ct.ThrowIfCancellationRequested();
                throw new OperationCanceledException(ct);
            }
            catch (ProductionWorkerException error) when (error.Code == "MEDIA_WORKER_BUSY" && error.LockName == "gpu.lock")
            {
                var remaining = budget - clock.Elapsed;
                if (!error.IsFileLockContention || remaining <= TimeSpan.Zero)
                    throw new ProductionWorkerException(error.IsFileLockContention
                        ? "KEYFRAME_PRECLAIM_GPU_WAIT_TIMEOUT" : "KEYFRAME_PRECLAIM_GPU_ACCESS_FAILED")
                    { LockName = error.LockName, NativeHResult = error.NativeHResult };
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(100)
                    ? remaining : TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Evidence of the actual held file lock, scoped to this journal instance.</summary>
    public sealed class GpuLease : IDisposable
    {
        private readonly ProductionSubmissionJournal _owner;
        private FileStream? _file;
        internal GpuLease(ProductionSubmissionJournal owner, FileStream file) { _owner = owner; _file = file; }
        public void RequireOwnedBy(ProductionSubmissionJournal journal)
        {
            if (!ReferenceEquals(_owner, journal)) throw new ProductionWorkerException("MEDIA_GPU_LOCK_SCOPE_MISMATCH");
            ObjectDisposedException.ThrowIf(_file is null || _file.SafeFileHandle.IsClosed, this);
        }
        public void Dispose() => Interlocked.Exchange(ref _file, null)?.Dispose();
    }
    private const string RuntimeMarkerSchema="picotoopet.prepared-director-runtime-in-progress/1";
    private string RuntimeMarkerPath=>Path.Combine(_root,"prepared-director-runtime-in-progress.json");
    private bool RuntimeMarkerExists()
    {
        try{_=File.GetAttributes(RuntimeMarkerPath);return true;}
        catch(FileNotFoundException){return false;}catch(DirectoryNotFoundException){return false;}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_RECONCILIATION_REQUIRED");}
    }
    internal PreparedDirectorRuntimeIntent BeginPreparedDirectorRuntime(GpuLease gpu,string runId,string manifestSha256,string? revisionDigest)
    {
        gpu.RequireOwnedBy(this);
        if(!PreparedDirectorJournalPolicy.IsId(runId)||!Sha(manifestSha256)||manifestSha256.All(static c=>c=='0')
            || revisionDigest is not null && (!Sha(revisionDigest)||revisionDigest.All(static c=>c=='0')))
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_SCOPE_INVALID");
        EnsureRoot();using var gate=Acquire("journal.lock");
        if(RuntimeMarkerExists())throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_RECONCILIATION_REQUIRED");
        if(Directory.EnumerateFiles(_root,"*.submission.json").Any(file=>ReadFile(file).Phase!="Settled"))
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        var marker=new PreparedDirectorRuntimeMarker(RuntimeMarkerSchema,runId,manifestSha256,revisionDigest,"Prepared");
        gpu.RequireOwnedBy(this);
        using(var file=new FileStream(RuntimeMarkerPath,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
        {file.Write(JsonSerializer.SerializeToUtf8Bytes(marker));file.Flush(flushToDisk:true);}
        return new(this,gpu,marker);
    }
    internal void CompareRuntimeMarker(GpuLease gpu,PreparedDirectorRuntimeMarker expected,PreparedDirectorRuntimeMarker? next)
    {
        gpu.RequireOwnedBy(this);EnsureRoot();using var gate=Acquire("journal.lock");
        if(!RuntimeMarkerExists() || (File.GetAttributes(RuntimeMarkerPath)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_RECONCILIATION_REQUIRED");
        var expectedBytes=JsonSerializer.SerializeToUtf8Bytes(expected);
        using(var file=new FileStream(RuntimeMarkerPath,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(file.Length!=expectedBytes.Length || file.Length>4096)throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_RECONCILIATION_REQUIRED");
            var actual=new byte[expectedBytes.Length];file.ReadExactly(actual);
            if(file.ReadByte()!=-1 || !actual.AsSpan().SequenceEqual(expectedBytes))
                throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_RECONCILIATION_REQUIRED");
        }
        gpu.RequireOwnedBy(this);
        if(next is null)
        {
            if(expected.Phase is not ("Prepared" or "OwnedWaiting"))throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_SCOPE_INVALID");
            File.Delete(RuntimeMarkerPath);return;
        }
        // Exactly the local owner state transitions; no user or Core fields may be substituted.
        if(!(expected.Phase=="Prepared" && next==(expected with{Phase="StartIssued"})
            || expected.Phase=="StartIssued" && next.Pid is >0 && next.CreationFiletime is >0
                && next==(expected with{Phase="OwnedWaiting",Pid=next.Pid,CreationFiletime=next.CreationFiletime})))
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_SCOPE_INVALID");
        var temporary=Path.Combine(_root,Guid.NewGuid().ToString("N")+".runtime.tmp");
        try
        {
            using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
            {file.Write(JsonSerializer.SerializeToUtf8Bytes(next));file.Flush(flushToDisk:true);}
            gpu.RequireOwnedBy(this);File.Move(temporary,RuntimeMarkerPath,overwrite:true);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    // The only candidate-marker recovery transition. It never returns an unrestricted GPU
    // lease, never touches a production-bound marker, and never authorizes new execution.
    // Current proof callbacks run under the existing exclusive GPU lock, outside journal.lock.
    internal void ReconcilePreparedDirectorCandidateRuntime(PreparedDirectorRuntimeCandidateRecovery evidence,Action requireCurrent)
    {
        ArgumentNullException.ThrowIfNull(evidence);ArgumentNullException.ThrowIfNull(requireCurrent);
        static bool NonzeroSha(string value)=>Sha(value)&&value.Any(static c=>c!='0');
        if(!PreparedDirectorJournalPolicy.IsId(evidence.RunId)||!NonzeroSha(evidence.ManifestSha256)
            || !NonzeroSha(evidence.PriorBuildSha256)||!NonzeroSha(evidence.MarkerSha256)
            || !NonzeroSha(evidence.OuterReceiptSha256)||!NonzeroSha(evidence.ParentReceiptSha256)||!NonzeroSha(evidence.DiagnosticSha256)
            || evidence.ParentPid<=0||evidence.ChildPid<=0||evidence.ParentPid==evidence.ChildPid
            || evidence.ParentCreationFiletime<=0||evidence.ChildCreationFiletime<evidence.ParentCreationFiletime)
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_INVALID");
        // Private special acquisition solely for this one compare-and-archive operation.
        // Ordinary AcquireGpu continues to HOLD any prior runtime marker.
        using var gpu=new GpuLease(this,Acquire("gpu.lock"));
        requireCurrent();
        using(var gate=Acquire("journal.lock"))_ = RequireExactCandidateRecoveryMarker(evidence);
        requireCurrent();
        using(var gate=Acquire("journal.lock"))
        {
            gpu.RequireOwnedBy(this);
            var original=RequireExactCandidateRecoveryMarker(evidence);
            var archive=Path.Combine(_root,"prepared-director-runtime-reconciled-"+evidence.RunId+".marker.json");
            var receipt=Path.Combine(_root,"prepared-director-runtime-reconciled-"+evidence.RunId+".receipt.json");
            if(RecoveryPathExists(archive)||RecoveryPathExists(receipt))
                throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_EXISTS");
            // An intent written before move is NOT a clean stop or a completed archive.
            // A crash or failed rename retains the original marker and any written intent.
            var bytes=CanonicalJson.Serialize(new JsonObject{
                ["schema"]="picotoopet.prepared-director-runtime-candidate-reconciliation/1",
                ["state"]="CANDIDATE_HOLD_ARCHIVE_INTENT",["run_id"]=evidence.RunId,
                ["manifest_sha256"]=evidence.ManifestSha256,["prior_build_sha256"]=evidence.PriorBuildSha256,
                ["marker_sha256"]=evidence.MarkerSha256,["outer_receipt_sha256"]=evidence.OuterReceiptSha256,
                ["parent_receipt_sha256"]=evidence.ParentReceiptSha256,["diagnostic_sha256"]=evidence.DiagnosticSha256,
                ["parent_pid"]=evidence.ParentPid,["parent_creation_filetime"]=evidence.ParentCreationFiletime,
                ["child_pid"]=evidence.ChildPid,["child_creation_filetime"]=evidence.ChildCreationFiletime,
                ["prior_guard_failed"]=true,["prior_clean_stop_verified"]=false,["no_post"]=true,
                ["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,["render_or_post_allowed"]=false});
            using(var file=new FileStream(receipt,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
            {file.Write(bytes);file.Flush(flushToDisk:true);}
            gpu.RequireOwnedBy(this);
            if(!RequireExactCandidateRecoveryMarker(evidence).AsSpan().SequenceEqual(original))
                throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_INVALID");
            // Same ordinary journal namespace and exact known marker; never Delete or overwrite.
            File.Move(RuntimeMarkerPath,archive,overwrite:false);
            using var archived=new FileStream(archive,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(archived.Length!=original.Length)throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_INVALID");
            var actual=new byte[original.Length];archived.ReadExactly(actual);
            if(!actual.AsSpan().SequenceEqual(original)||archived.ReadByte()!=-1)
                throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_INVALID");
        }
    }

    private byte[] RequireExactCandidateRecoveryMarker(PreparedDirectorRuntimeCandidateRecovery evidence)
    {
        if(RecoveryPathExists(Path.Combine(_root,"flux-draft-in-progress.json"))
            || Directory.EnumerateFiles(_root,"*.submission.json").Any(file=>ReadFile(file).Phase!="Settled")
            || !RuntimeMarkerExists() || (File.GetAttributes(RuntimeMarkerPath)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_INVALID");
        var expected=JsonSerializer.SerializeToUtf8Bytes(new PreparedDirectorRuntimeMarker(RuntimeMarkerSchema,evidence.RunId,
            evidence.ManifestSha256,null,"OwnedWaiting",evidence.ChildPid,evidence.ChildCreationFiletime));
        using var fileStream=new FileStream(RuntimeMarkerPath,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(fileStream.Length!=expected.Length||fileStream.Length>4096)
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_INVALID");
        var raw=new byte[expected.Length];fileStream.ReadExactly(raw);
        if(fileStream.ReadByte()!=-1||!raw.AsSpan().SequenceEqual(expected)
            || Convert.ToHexStringLower(SHA256.HashData(raw))!=evidence.MarkerSha256)
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CANDIDATE_RECOVERY_INVALID");
        return raw;
    }

    private static bool RecoveryPathExists(string path)
    {
        try{_=File.GetAttributes(path);return true;}
        catch(FileNotFoundException){return false;}catch(DirectoryNotFoundException){return false;}
    }
    public IDisposable AcquireRuntime() => Acquire("runtime.lock");
    private FileStream Acquire(string name)
    {
        EnsureRoot();
        if (File.Exists(Path.Combine(_root, name)) && (File.GetAttributes(Path.Combine(_root, name)) & FileAttributes.ReparsePoint) != 0)
            throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID");
        try { return new FileStream(Path.Combine(_root, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error)
        {
            // 03. Preserve the legacy error code but distinguish sharing from
            //     other I/O without exposing a path, token or exception message.
            throw new ProductionWorkerException("MEDIA_WORKER_BUSY")
            { LockName = name, NativeHResult = error.HResult };
        }
    }
    private void EnsureRoot()
    {
        // 包括所有现有祖先，不跟随 junction / symlink 创建用户状态。
        for (DirectoryInfo? current = new(_root); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0) throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID");
        Directory.CreateDirectory(_root);
    }
    private string FileFor(string job, string task) => Path.Combine(_root, Hash(job + "\n" + task) + ".submission.json");
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    public static string GraphDigest(System.Text.Json.Nodes.JsonObject graph) => Convert.ToHexString(SHA256.HashData(CanonicalJson.Serialize(graph))).ToLowerInvariant();
    public ProductionSubmission? Read(string job, string task)
    {
        EnsureRoot();
        var file = FileFor(job, task);
        return File.Exists(file) ? ReadFile(file) : null;
    }
    public IReadOnlyList<ProductionSubmission> Pending() => Pending(pruneSettled: true);

    internal IReadOnlyList<ProductionSubmission> Pending(bool pruneSettled)
    {
        EnsureRoot();
        using var gate = Acquire("journal.lock");
        // Validate before pruning. Never remove uncertainty, malformed files, or links.
        var records = Directory.EnumerateFiles(_root, "*.submission.json")
            .Select(file => (File: file, Value: ReadFile(file))).ToArray();
        var pending = records.Where(r => r.Value.Phase != "Settled").Select(r => r.Value).ToArray();
        if (pending.Length > 1000) throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID");
        if (pruneSettled)
        {
            // Prepared-director prior failure/terminal receipts remain until an explicit verified Core retention policy exists.
            foreach (var old in records.Where(r => r.Value.Phase == "Settled" && !r.Value.IsPreparedDirector)
                .OrderByDescending(r => File.GetLastWriteTimeUtc(r.File)).ThenBy(r => r.File, StringComparer.Ordinal).Skip(128))
                File.Delete(old.File);
        }
        return pending;
    }
    private ProductionSubmission ReadFile(string file) => ReadFile(file,out _);

    private ProductionSubmission ReadFile(string file,out string rawSha256)
    {
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                || new FileInfo(file).Length is <= 0 or > 16384) throw new JsonException();
            // Read the existing bounded marker through one handle; no unbounded replacement read.
            byte[] data;
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length is <= 0 or > 16384) throw new JsonException();
                data = new byte[(int)input.Length]; input.ReadExactly(data);
                if (input.ReadByte() != -1) throw new JsonException();
            }
            // New journal identities may never contain duplicate JSON keys, including a duplicate renderer tag.
            using (var document = JsonDocument.Parse(data))
            {
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(static p =>
                    p.NameEquals("PreparedDirector") || p.NameEquals("Renderer") && p.Value.ValueKind == JsonValueKind.String
                        && p.Value.GetString() == ProductionSubmission.PreparedDirectorRenderer))
                    RejectDuplicatePreparedFields(root);
            }
            var value = JsonSerializer.Deserialize<ProductionSubmission>(data, Strict) ?? throw new JsonException();
            Validate(value);
            if (Path.GetFullPath(file) != FileFor(value.JobId, value.TaskId)) throw new JsonException();
            rawSha256=PreparedDirectorJson.Digest(data);
            return value;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        { throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID"); }
    }
    private static void RejectDuplicatePreparedFields(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw new JsonException();
                RejectDuplicatePreparedFields(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicatePreparedFields(item);
    }
    // 02. One bounded repair of a first Wan reservation, never an arbitrary
    //     reset. The original rejection evidence remains in every later phase.
    public ProductionSubmission RecordRejectedBeforeEnqueue(ProductionSubmission expected,
        string evidenceSha256, string evidenceKind, GpuLease gpu)
    {
        gpu.RequireOwnedBy(this);
        if (expected != new ProductionSubmission(expected.JobId, expected.TaskId, expected.PlanDigest,
                expected.GraphDigest, "Submitting", null)
            || !Sha(evidenceSha256) || evidenceKind is not ("comfy_validation_response_v1" or "local_operator_log_reconciliation_v1")
            || Pending().Count != 1 || Read(expected.JobId, expected.TaskId) != expected)
            throw new ProductionWorkerException("MEDIA_REJECTION_RECONCILIATION_UNVERIFIED");
        var prepared = expected with { Phase = "Prepared", RejectionEvidenceSha256 = evidenceSha256,
            RejectionEvidenceKind = evidenceKind };
        Save(prepared);
        return prepared;
    }

    public DateTimeOffset LastWriteUtc(ProductionSubmission expected, GpuLease gpu)
    {
        gpu.RequireOwnedBy(this);
        if (Read(expected.JobId, expected.TaskId) != expected)
            throw new ProductionWorkerException("MEDIA_SUBMISSION_IDENTITY_CONFLICT");
        return new DateTimeOffset(File.GetLastWriteTimeUtc(FileFor(expected.JobId, expected.TaskId)), TimeSpan.Zero);
    }

    public void Save(ProductionSubmission value)
    {
        Validate(value);
        if (value.IsPreparedDirector) throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CAS_REQUIRED");
        EnsureRoot();
        using var gate = Acquire("journal.lock");
        var target = FileFor(value.JobId, value.TaskId);
        if (File.Exists(target) && ReadFile(target).IsPreparedDirector)
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_CAS_REQUIRED");
        WriteAtomic(value,target);
    }

    // Existing global GPU lease and journal.lock fence the new profile's exact possible-POST transitions.
    // No caller-supplied authority is created or verified here; the typed producer integration must do that separately.
    internal string ReadSubmittedCheckpointSha256(ProductionSubmission expected,GpuLease gpu)
    {
        gpu.RequireOwnedBy(this);
        PreparedDirectorJournalPolicy.Validate(expected);
        PreparedDirectorJournalPolicy.Require(expected.Phase=="Submitted","MEDIA_PREPARED_DIRECTOR_CHECKPOINT_INVALID");
        EnsureRoot();
        using var gate=Acquire("journal.lock");
        var current=ReadFile(FileFor(expected.JobId,expected.TaskId),out var rawSha256);
        PreparedDirectorJournalPolicy.Require(current==expected,"MEDIA_SUBMISSION_IDENTITY_CONFLICT");
        gpu.RequireOwnedBy(this);
        return rawSha256;
    }

    // The verified terminal flow compares the actual original raw Submitted checkpoint within
    // the same existing journal.lock/GPU lease boundary as its final atomic replacement.
    // Never hold journal.lock across Core or renderer callbacks.
    internal ProductionSubmission CompareAndSettlePreparedDirector(ProductionSubmission expected,ProductionSubmission next,
        string submittedCheckpointSha256,GpuLease gpu)
    {
        PreparedDirectorJournalPolicy.Require(expected.Phase=="Submitted" && next.Phase=="Settled"
            && Sha(submittedCheckpointSha256),"MEDIA_PREPARED_DIRECTOR_CHECKPOINT_INVALID");
        return CompareAndSavePreparedDirectorCore(expected,next,gpu,submittedCheckpointSha256);
    }

    internal ProductionSubmission CompareAndSavePreparedDirector(ProductionSubmission? expected,ProductionSubmission next,GpuLease gpu)
        =>CompareAndSavePreparedDirectorCore(expected,next,gpu,null);

    private ProductionSubmission CompareAndSavePreparedDirectorCore(ProductionSubmission? expected,ProductionSubmission next,GpuLease gpu,
        string? submittedCheckpointSha256)
    {
        gpu.RequireOwnedBy(this);
        PreparedDirectorJournalPolicy.ValidateTransition(expected,next);
        EnsureRoot();
        using var gate = Acquire("journal.lock");
        var target = FileFor(next.JobId,next.TaskId);
        var actualCheckpoint=string.Empty;
        var current = File.Exists(target) ? ReadFile(target,out actualCheckpoint) : null;
        PreparedDirectorJournalPolicy.Require(submittedCheckpointSha256 is null || actualCheckpoint==submittedCheckpointSha256,
            "MEDIA_PREPARED_DIRECTOR_CHECKPOINT_CHANGED");
        PreparedDirectorJournalPolicy.Require(current == expected,"MEDIA_SUBMISSION_IDENTITY_CONFLICT");
        foreach (var file in Directory.EnumerateFiles(_root,"*.submission.json"))
        {
            var marker=ReadFile(file);
            PreparedDirectorJournalPolicy.Require(marker.Phase=="Settled" || marker==current,"MEDIA_PENDING_RECONCILIATION");
        }
        gpu.RequireOwnedBy(this);
        WriteAtomic(next,target);
        return next;
    }

    // Caller holds the same existing journal.lock; flush before atomic replace.
    private void WriteAtomic(ProductionSubmission value,string target)
    {
        var temporary = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(value));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static void Validate(ProductionSubmission s)
    {
        if (s.IsPreparedDirector) { PreparedDirectorJournalPolicy.Validate(s); return; }
        if (s.PreparedDirector is not null) throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID");
        // 03. LTX uses an explicitly tagged generation ID, never a Comfy
        //     prompt. Preserve asset identity once the upload is acknowledged.
        if ((s.RejectionEvidenceSha256 is null) != (s.RejectionEvidenceKind is null)
            || s.RejectionEvidenceSha256 is not null && (!Sha(s.RejectionEvidenceSha256)
                || s.RejectionEvidenceKind is not ("comfy_validation_response_v1" or "local_operator_log_reconciliation_v1")
                || s.Renderer is not null || s.PreviousPromptId is not null || s.PreviousTaskUpdatedAtUtc is not null
                || s.Phase is not ("Prepared" or "Submitting" or "Submitted" or "Settled" or "FailurePending"))
            || s.Renderer is not (null or ProductionSubmission.LtxRenderer or ProductionSubmission.KeyframeResearchRenderer)
            || (s.IsKeyframeResearch && (s.Phase is not ("Claiming" or "Claimed" or "Prepared" or "Submitting" or "Submitted" or "Settled")
                || s.FailureCode is not null || s.PreviousPromptId is not null || s.PreviousTaskUpdatedAtUtc is not null))
            || (!s.IsLtx && s.VendorStartFrameAssetId is not null)
            || (!s.IsLtx && !s.IsKeyframeResearch && s.Phase is ("Claiming" or "Claimed"))
            || (s.IsLtx && (s.Phase is not ("Claiming" or "Claimed" or "Submitting" or "Submitted" or "Settled")
                || (s.Phase is ("Claiming" or "Claimed") && (s.PromptId is not null || s.VendorStartFrameAssetId is not null))
                || s.FailureCode is not null || s.PreviousPromptId is not null
                || s.PreviousTaskUpdatedAtUtc is not null
                || (s.VendorStartFrameAssetId is not null
                    && !Guid.TryParseExact(s.VendorStartFrameAssetId, "D", out _))
                || (s.Phase == "Submitted" && (s.VendorStartFrameAssetId is null
                    || !Guid.TryParseExact(s.PromptId, "D", out _))))))
            throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID");

        if (string.IsNullOrWhiteSpace(s.JobId) || s.JobId.Length > 160 || string.IsNullOrWhiteSpace(s.TaskId) || s.TaskId.Length > 160
            || !Sha(s.PlanDigest) || !Sha(s.GraphDigest) || s.Phase is not ("Prepared" or "RetryPrepared" or "Claiming" or "Claimed" or "Submitting" or "Submitted" or "FailurePending" or "Settled")
            || s.PromptId is { Length: > 200 } || s.PreviousPromptId is { Length: > 200 } 
            || (s.Phase == "RetryPrepared" && (s.PromptId is not null || string.IsNullOrWhiteSpace(s.PreviousPromptId)
                || s.PreviousTaskUpdatedAtUtc is null))
            || s.Phase is "Submitted" or "FailurePending" && string.IsNullOrWhiteSpace(s.PromptId)
            || s.Phase == "FailurePending" && s.FailureCode != "COMFY_RETRY_BUDGET_EXHAUSTED"
            || s.FailureCode is not (null or "COMFY_RETRY_BUDGET_EXHAUSTED"))
            throw new ProductionWorkerException("MEDIA_JOURNAL_INVALID");
    }
    private static bool Sha(string s) => s.Length == 64 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
