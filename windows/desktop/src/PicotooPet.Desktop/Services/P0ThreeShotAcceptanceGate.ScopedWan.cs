using System.Globalization;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services;

internal static partial class P0ThreeShotAcceptanceGate
{
    // A tombstone survives explicit close, expiry, restart and an interrupted gate write.
    // It is not a lease or a substitute for live, exact Core authority.
    private sealed record ScopedGrant(string JobId, string PlanDigest, string ApprovalId,
        string ApprovalDigest, DateTimeOffset ExpiresAt)
    {
        public bool MatchesJob(string jobId, string planDigest, DateTimeOffset now) =>
            JobId == jobId && PlanDigest == planDigest && ExpiresAt > now;

        public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = "1.0", mode = "scoped_wan", production_job_id = JobId,
            plan_digest = PlanDigest, approval_id = ApprovalId,
            approval_request_digest = ApprovalDigest, expires_at = ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
        });
    }

    private sealed class ScopedPermit(FileStream stream, DateTimeOffset expiresAt) : IDisposable
    {
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public void Dispose() => stream.Dispose();
    }

    internal static bool IsScopedWanPermit(IDisposable? permit) => permit is ScopedPermit;

    // Independent research uses the same GPU exclusion but historically may
    // execute in legacy HOLD. It must not use a scoped Wan production window.
    internal static void RequireNoScopedWanReservation(string? path = null)
    {
        var mode = ReadAt(path ?? DefaultPath).Mode;
        if (mode == Mode.ScopedWan)
            throw new ProductionWorkerException("SCOPED_WAN_OTHER_MEDIA_HELD");
        if (mode is Mode.ScopedPreparedDirector or Mode.PreparedDirectorHeld)
            throw new ProductionWorkerException("PREPARED_DIRECTOR_OTHER_MEDIA_HELD");
    }

    // Recheck after slow file/network work, not just when the gate handle was taken.
    internal static void RequireCurrentScopedPermit(IDisposable? permit, Func<DateTimeOffset>? utcNow = null)
    {
        if (permit is ScopedPermit scoped && scoped.ExpiresAt <= (utcNow?.Invoke() ?? DateTimeOffset.UtcNow))
            throw new ProductionWorkerException("P0_THREE_SHOT_ACCEPTANCE_HELD");
    }

    private static ScopedGrant? ReadScopedGrant(ProductionDelegatedWanAdmissionRecord? proof,
        string jobId, string planDigest, DateTimeOffset now) =>
        proof is { SchemaVersion: "delegated_wan_admission.v1", ScopeKind: "single_production", ExpiresAt: { } expires }
        && expires.Offset == TimeSpan.Zero && expires > now
        && ValidJobId(jobId) && proof.ProductionJobId == jobId
        && ValidDigest(planDigest) && proof.PlanDigest == planDigest
        && ValidJobId(proof.ApprovalId) && ValidDigest(proof.ApprovalRequestDigest)
            ? new(jobId, planDigest, proof.ApprovalId, proof.ApprovalRequestDigest, expires)
            : null;

    private static Snapshot ParseScopedPolicy(JsonElement root, int count)
    {
        static string? String(JsonElement root, string key) =>
            root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        var job = String(root, "production_job_id");
        var plan = String(root, "plan_digest");
        var approval = String(root, "approval_id");
        var approvalDigest = String(root, "approval_request_digest");
        var stamp = String(root, "expires_at");
        if (count != 7 || !ValidJobId(job) || !ValidDigest(plan) || !ValidJobId(approval)
            || !ValidDigest(approvalDigest) || !DateTimeOffset.TryParseExact(stamp, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var expiry) || expiry.Offset != TimeSpan.Zero)
            return new(Mode.Hold);
        return new(Mode.ScopedWan, Scoped: new(job!, plan!, approval!, approvalDigest!, expiry));
    }

    internal static async Task EnableScopedWanAtPathAsync(string jobId, string planDigest, string path,
        ProductionSubmissionJournal journal, Func<CancellationToken, Task<ProductionDelegatedWanAdmissionRecord>> read,
        CancellationToken ct, Func<DateTimeOffset>? utcNow = null)
    {
        if (!ValidJobId(jobId) || !ValidDigest(planDigest))
            throw new ProductionWorkerException("SCOPED_WAN_CONFIGURATION_INVALID");
        utcNow ??= static () => DateTimeOffset.UtcNow;
        ct.ThrowIfCancellationRequested();
        using var gpu = journal.AcquireGpu();
        if (journal.Pending(pruneSettled: false).Count != 0)
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        using var stream = OpenScopedPolicyForChange(path);
        using (var document = JsonDocument.Parse(stream))
        {
            var node = document.RootElement;
            if (node.ValueKind != JsonValueKind.Object || node.EnumerateObject().Count() != 2
                || !node.TryGetProperty("schema_version", out var version)
                || version.ValueKind != JsonValueKind.String || version.GetString() != "1.0"
                || !node.TryGetProperty("mode", out var mode)
                || mode.ValueKind != JsonValueKind.String || mode.GetString() != "hold")
                throw new ProductionWorkerException("SCOPED_WAN_CONFIGURATION_INVALID");
        }

        var live = await read(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var grant = ReadScopedGrant(live, jobId, planDigest, utcNow())
            ?? throw new ProductionWorkerException("SCOPED_WAN_ADMISSION_REQUIRED");
        if (journal.Pending(pruneSettled: false).Count != 0)
            throw new ProductionWorkerException("MEDIA_PENDING_RECONCILIATION");
        var raw = grant.Encode();
        var tombstone = ScopedActivationPath(path, grant.ApprovalId);
        if (File.Exists(tombstone))
            throw new ProductionWorkerException("SCOPED_WAN_ALREADY_ACTIVATED");
        // Claiming the durable local arming slot must happen before the policy
        // becomes usable. No crash or explicit close automatically clears it.
        using (var consume = new FileStream(tombstone, FileMode.CreateNew, FileAccess.Write,
                   FileShare.None, 4096, FileOptions.WriteThrough))
        {
            consume.Write(raw);
            consume.Flush(flushToDisk: true);
        }
        ct.ThrowIfCancellationRequested();
        if (grant.ExpiresAt <= utcNow())
            throw new ProductionWorkerException("SCOPED_WAN_ADMISSION_REQUIRED");
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(raw);
        stream.Flush(flushToDisk: true);
    }

    internal static void DisableScopedWanAtPath(string jobId, string planDigest, string path)
    {
        if (!ValidJobId(jobId) || !ValidDigest(planDigest))
            throw new ProductionWorkerException("SCOPED_WAN_CONFIGURATION_INVALID");
        using var stream = OpenScopedPolicyForChange(path);
        var scoped = Parse(stream).Scoped;
        if (scoped is null || scoped.JobId != jobId || scoped.PlanDigest != planDigest)
            throw new ProductionWorkerException("SCOPED_WAN_CONFIGURATION_INVALID");
        // Don't remove the paired marker, tombstone, journal or any bound prompt.
        WriteStandingPolicy(stream, "hold");
    }

    private static FileStream OpenScopedPolicyForChange(string path)
    {
        for (DirectoryInfo? folder = new(Path.GetDirectoryName(path)!); folder is not null; folder = folder.Parent)
            if (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ProductionWorkerException("SCOPED_WAN_CONFIGURATION_INVALID");
        if (!ArmedMarkerIsNonempty(path) || !File.Exists(path)
            || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new ProductionWorkerException("SCOPED_WAN_CONFIGURATION_INVALID");
        var opened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
        if (opened.Length is > 0 and <= 512)
            return opened;
        opened.Dispose();
        throw new ProductionWorkerException("SCOPED_WAN_CONFIGURATION_INVALID");
    }

    private static bool ArmedMarkerIsNonempty(string path) =>
        MarkerExists(path + ".armed") && new FileInfo(path + ".armed").Length > 0;

    private static string ScopedActivationPath(string path, string approvalId) =>
        Path.Combine(Path.GetDirectoryName(path)!, "scoped-wan-activation-" + approvalId + ".json");

    private static bool ScopedActivationMatches(string path, ScopedGrant grant)
    {
        if (!ArmedMarkerIsNonempty(path)) return false;
        var receipt = ScopedActivationPath(path, grant.ApprovalId);
        if (!File.Exists(receipt) || (File.GetAttributes(receipt) & FileAttributes.ReparsePoint) != 0)
            return false;
        using var stream = new FileStream(receipt, FileMode.Open, FileAccess.Read, FileShare.Read);
        var raw = grant.Encode();
        if (stream.Length != raw.Length) return false;
        Span<byte> stored = stackalloc byte[raw.Length];
        stream.ReadExactly(stored);
        return stored.SequenceEqual(raw);
    }
}
