using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

// 01. Collection-only local evidence. No renderer client, submit callback,
//     lease renewal, input snapshot mutation or production asset registration.
internal sealed class KeyframeResearchRecovery : IDisposable
{
    private readonly List<IDisposable> _pins = [];
    private readonly string _directory;
    private readonly string _task;
    private readonly string _kind;
    private readonly byte[] _history;
    private readonly byte[] _journal;
    internal KeyframeResearchPngCollector.Measurement Png { get; }

    private KeyframeResearchRecovery(string directory, string task, string kind, byte[] history,
        byte[] journal, KeyframeResearchPngCollector.Measurement png, List<IDisposable> pins)
    {
        _directory = directory; _task = task; _kind = kind;
        _history = history; _journal = journal; Png = png; _pins = pins;
    }

    internal static string DirectoryFor(string researchRoot, FrozenKeyframeResearchPackage package) =>
        Path.Combine(researchRoot, "keyframes", package.Sha256);

    internal static string EvidenceFile(string directory, string task) => Path.Combine(directory, task + ".recovery-evidence.json");
    internal static string ProposalFile(string directory, string task) => Path.Combine(directory, task + ".recovery-approval.json");

    internal static byte[] ReadPinned(string path, long max)
    {
        using var parents = new WorkerKeyNamespace(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = WorkerKeyNamespace.ReadSharedPinned(path);
        if (file.Length <= 0 || file.Length > max) throw Invalid();
        var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes);
        return bytes;
    }

    internal static JsonElement ReadJson(string path)
    {
        using var document = JsonDocument.Parse(ReadPinned(path, 65536));
        return document.RootElement.Clone();
    }

    internal static ProductionSubmission RequireSubmitted(string job, ProductionSubmissionJournal journal)
    {
        var pending = journal.Pending();
        if (pending.Count != 1 || pending[0] is not { IsKeyframeResearch: true, Phase: "Submitted" } marker
            || marker.JobId != job || marker.PromptId is null
            || !FrozenKeyframeResearchPackage.TaskIds.Contains(marker.TaskId, StringComparer.Ordinal))
            throw Invalid();
        return marker;
    }

    internal static KeyframeResearchRecovery Measure(JsonElement scope, FrozenKeyframeResearchPackage package,
        ProductionSubmission marker, string outputRoot, string researchRoot, string? legacyHistoryPath,
        ProductionSubmissionJournal journal, ProductionSubmissionJournal.GpuLease gpu, bool archived)
    {
        gpu.RequireOwnedBy(journal);
        var pins = new List<IDisposable>();
        byte[] Read(string path, long max)
        {
            var parents = new WorkerKeyNamespace(Path.GetDirectoryName(Path.GetFullPath(path))!);
            pins.Add(parents);
            var file = WorkerKeyNamespace.ReadSharedPinned(path); pins.Add(file);
            if (file.Length <= 0 || file.Length > max) throw Invalid();
            var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes); return bytes;
        }
        string S(string name) => scope.GetProperty(name).GetString() ?? throw Invalid();
        try
        {
            // 02. Frozen ZIP, local task graph, original Submitted identity.
            //     The Core admission already pinned model/input bytes; recovery
            //     does not open models or claim that another render occurred.
            var task = marker.TaskId;
            var job = marker.JobId;
            if (RequireSubmitted(job, journal) != marker || S("task_id") != task
                || S("plan_digest") != marker.PlanDigest || S("package_sha256") != package.Sha256)
                throw Invalid();
            var frozen = package.Request.GetProperty("tasks").EnumerateArray()
                .Single(t => t.GetProperty("task_id").GetString() == task);
            if (ProductionSubmissionJournal.GraphDigest(JsonNode.Parse(frozen.GetRawText())!.AsObject()) != S("task_digest")
                || frozen.GetProperty("workflow_sha256").GetString() != marker.GraphDigest
                || FrozenKeyframeResearchPackage.Hash(Read(package.ZipPath, 64 * 1024 * 1024)) != package.Sha256)
                throw Invalid();
            using var graph = JsonDocument.Parse(Read(Path.Combine(package.Root, "workflows", task + ".json"), 8 * 1024 * 1024));
            // Measure RAW workflow bytes separately, not reserialized JSON.
            if (FrozenKeyframeResearchPackage.Hash(Read(Path.Combine(package.Root, "workflows", task + ".json"), 8 * 1024 * 1024))
                != marker.GraphDigest) throw Invalid();
            var journalPath = Path.Combine(ProductionSubmissionJournal.DefaultRoot,
                ProductionSubmissionJournal.Hash(job + "\n" + task) + ".submission.json");
            var journalBytes = Read(journalPath, 16384);
            if (JsonSerializer.Deserialize<ProductionSubmission>(journalBytes) != marker) throw Invalid();
            var directory = DirectoryFor(researchRoot, package);
            Directory.CreateDirectory(directory);
            ProductionLocalEnvironment.AssertNoLinkEscape(researchRoot, directory);
            pins.Add(new WorkerKeyNamespace(directory));
            var full = Path.Combine(directory, task + ".history.json");
            var kind = archived ? S("history_kind") : legacyHistoryPath is null ? "complete_history" : "legacy_status_outputs";
            if (kind is not ("complete_history" or "legacy_status_outputs")) throw Invalid();
            if (kind == "legacy_status_outputs" && File.Exists(full)) throw Invalid();
            var path = archived ? Path.Combine(directory, task + ".recovery-history.json")
                : kind == "complete_history" ? full : Path.GetFullPath(legacyHistoryPath!);
            var history = Read(path, 16 * 1024 * 1024);
            // 05. Windows PowerShell may export legacy JSON with a UTF-8 BOM.
            //     Skip exactly one BOM for parsing only; the signed measurement
            //     and archive retain the full original byte array unchanged.
            var offset = kind == "legacy_status_outputs"
                && history.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
            JsonObject body;
            try { body = JsonNode.Parse(history.AsSpan(offset))?.AsObject() ?? throw Invalid(); }
            catch (JsonException) { throw new InvalidDataException("KEYFRAME_RECOVERY_HISTORY_JSON_INVALID"); }
            JsonObject run;
            if (kind == "complete_history")
            {
                if (body.Count != 1) throw Invalid();
                run = body[marker.PromptId!]?.AsObject() ?? throw Invalid();
            }
            else
            {
                // 03. Accept a bounded old status/outputs export only. Never
                //     manufacture a prompt property or a full history response.
                run = body[marker.PromptId!]?.AsObject() ?? body;
                if (run.ContainsKey("prompt") || run["status"] is null || run["outputs"] is null) throw Invalid();
                if (run["prompt_id"] is JsonValue id && id.GetValue<string>() != marker.PromptId) throw Invalid();
            }
            if (scope.TryGetProperty("prompt_id", out var prompt) && prompt.ValueKind != JsonValueKind.Null
                && prompt.GetString() != marker.PromptId) throw Invalid();
            // The same frozen asset used by original signed admission must
            // authorize a renderer-added cache marker; never trust PNG alone.
            var assetSha = frozen.GetProperty("assets")[0].GetProperty("sha256").GetString() ?? throw Invalid();
            var png = KeyframeResearchPngCollector.Measure(run, marker.PromptId!, graph.RootElement, outputRoot,
                kind == "legacy_status_outputs", assetSha);
            // Preserve the original bytes measured under the source pin. If a
            // prior collection published a candidate, only exact bytes match.
            var existing = Path.Combine(directory, task + ".png");
            if (File.Exists(existing) && !Read(existing, 64 * 1024 * 1024).SequenceEqual(png.Bytes)) throw Invalid();
            return new(directory, task, kind, history, journalBytes, png, pins);
        }
        catch
        {
            for (var i = pins.Count - 1; i >= 0; i--) pins[i].Dispose();
            throw;
        }
    }

    internal Dictionary<string, object?> BuildEvidence(JsonElement scope, string keyId, string executor, string executableSha)
    {
        string S(string name) => scope.GetProperty(name).GetString() ?? throw Invalid();
        // Prompt identity comes from the actual original Submitted journal.
        var marker = JsonSerializer.Deserialize<ProductionSubmission>(_journal) ?? throw Invalid();
        return new(StringComparer.Ordinal)
        {
            ["schema_version"] = "research.keyframe.recovery_evidence.v1",
            ["production_job_id"] = marker.JobId, ["task_id"] = marker.TaskId,
            ["production_attempt_id"] = S("production_attempt_id"), ["plan_digest"] = marker.PlanDigest,
            ["task_digest"] = S("task_digest"), ["package_sha256"] = S("package_sha256"),
            ["worker_key_id"] = keyId, ["executor_id"] = executor,
            ["admitted_witness_sha256"] = S("admitted_witness_sha256"),
            ["worker_executable_sha256"] = executableSha, ["prompt_id"] = marker.PromptId,
            ["journal_sha256"] = FrozenKeyframeResearchPackage.Hash(_journal), ["workflow_sha256"] = marker.GraphDigest,
            ["png_sha256"] = Png.Sha256, ["png_bytes"] = Png.Bytes.Length, ["width"] = Png.Width, ["height"] = Png.Height,
            ["embedded_prompt_digest"] = Png.EmbeddedPromptDigest, ["history_kind"] = _kind,
            ["history_sha256"] = FrozenKeyframeResearchPackage.Hash(_history), ["signature"] = new string('0', 128)
        };
    }

    internal void Archive(JsonElement evidence)
    {
        // 04. Preserve original raw bytes, including the pre-settlement journal.
        //     All evidence files are create-only or exact byte matches.
        FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(_directory, _task + ".recovery-history.json"), _history);
        FrozenKeyframeResearchPackage.WriteNewOrMatch(Path.Combine(_directory, _task + ".recovery-submitted.json"), _journal);
        FrozenKeyframeResearchPackage.WriteNewOrMatch(EvidenceFile(_directory, _task), JsonSerializer.SerializeToUtf8Bytes(evidence));
    }

    internal void RequireSameEvidence(JsonElement evidence)
    {
        var actual = BuildEvidence(evidence, evidence.GetProperty("worker_key_id").GetString()!,
            evidence.GetProperty("executor_id").GetString()!, evidence.GetProperty("worker_executable_sha256").GetString()!);
        actual["signature"] = evidence.GetProperty("signature").GetString();
        if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(actual), JsonNode.Parse(evidence.GetRawText()))) throw Invalid();
        if (!ReadPinned(Path.Combine(_directory, _task + ".recovery-submitted.json"), 16384).SequenceEqual(_journal)) throw Invalid();
    }

    internal static InvalidDataException Invalid() => new("KF_RECOVERY_EVIDENCE_INVALID");
    public void Dispose()
    {
        for (var i = _pins.Count - 1; i >= 0; i--) _pins[i].Dispose();
        _pins.Clear();
    }
}
