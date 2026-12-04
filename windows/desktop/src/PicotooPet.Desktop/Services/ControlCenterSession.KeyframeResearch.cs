using System.Text.Json;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Services;

public sealed partial class ControlCenterSession
{
    private FrozenKeyframeResearchPackage? _keyframeResearchPackage;
    private string? _keyframeResearchJob;
    private readonly SemaphoreSlim _keyframeResearchAction = new(1, 1);

    // Explicit ZIP and independently supplied SHA, not a scan or automatic approval.
    // The Task Center C8B action supplies the already frozen SHA constant.
    public async Task<JsonElement> ImportKeyframeResearchPackageAsync(string path, string expectedPackageSha256, CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var cache = Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research", "packages");
            var package = await FrozenKeyframeResearchPackage.ImportAsync(path, cache, expectedPackageSha256,
                FrozenKeyframeResearchPackage.C8BExperiment, ct).ConfigureAwait(false);
            var receipt = await RequestKeyframeResearchAuthorizationAsync(package.Request, ct).ConfigureAwait(false);
            _keyframeResearchPackage = package;
            _keyframeResearchJob = receipt.GetProperty("job_id").GetString();
            return receipt;
        }
        finally { _keyframeResearchAction.Release(); }
    }

    public async Task<JsonElement> ReadImportedKeyframeResearchAsync(CancellationToken ct)
    {
        var job = _keyframeResearchJob ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
        using var core = CreateWorkerChallengePreflightClient();
        return await core.GetKeyframeResearchAsync(job, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> RevokeImportedKeyframeResearchAsync(CancellationToken ct)
    {
        var receipt = await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
        using var core = CreateWorkerChallengePreflightClient();
        return await core.RevokeKeyframeResearchAsync(receipt, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> ExecuteImportedKeyframeResearchAsync(CancellationToken ct)
    {
        if (!await _keyframeResearchAction.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("KEYFRAME_ACTION_BUSY");
        try
        {
            var package = _keyframeResearchPackage ?? throw new InvalidOperationException("KEYFRAME_IMPORT_REQUIRED");
            var receipt = await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
            var executor = ProductionExecutionService.NormalizeExecutorId("windows-production-" + Environment.MachineName);
            var pairing = WorkerLocalPairing.Require(executor);
            using var core = CreateWorkerChallengePreflightClient();
            await using var comfy = ComfyProductionClient.Create();
            var journal = new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            await KeyframeResearchExecutor.ExecuteAsync(core, package, receipt, ProductionLocalEnvironment.ResolveComfyDataRoot(),
                Path.Combine(ProductionSubmissionJournal.DefaultRoot, "research"), WorkerLocalPairing.KeyRoot,
                executor, pairing.Fingerprint, journal, comfy, ct).ConfigureAwait(false);
            return await ReadImportedKeyframeResearchAsync(ct).ConfigureAwait(false);
        }
        finally { _keyframeResearchAction.Release(); }
    }

    // Existing WPF paired session and approval center, not a second host or CLI.
    // This creates ONLY a Pending resource approval. No Worker/GPU starts here.
    public async Task<JsonElement> RequestKeyframeResearchAuthorizationAsync(JsonElement frozenScope, CancellationToken ct)
    {
        using var client = CreateWorkerChallengePreflightClient();
        return await client.RegisterKeyframeResearchAsync(frozenScope, ct).ConfigureAwait(false);
    }
}
