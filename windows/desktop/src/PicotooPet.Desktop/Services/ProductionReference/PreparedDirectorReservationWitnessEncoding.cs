using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Pure bounded two-attempt reservation byte contract. Requires independently authenticated expected current
/// lease/shot metadata and registered key. No token handling, nonce consumption, signer, reservation or renderer.</summary>
internal static class PreparedDirectorReservationWitnessEncoding
{
    internal const string SchemaId = "picotoopet.prepared-director-reservation-witness/1";
    private const int EnvelopeLimit = 64 << 10;
    private const long UnixMsMax = 253402300799999L;
    private const long MaximumFreshnessMs = 30000L;
    private static readonly string[] UnsignedFields = [
        "schema", "nonce", "expires_unix_ms", "project_task_id", "revision_digest", "approval_id",
        "approval_scope_sha256", "capability_id", "worker_key_id", "executor_id", "producer_profile",
        "build_sha256", "renderer_contract_sha256", "runtime_manifest_sha256", "accepted_witness_sha256",
        "shot_mapping_sha256", "claim_witness_sha256", "lease_receipt_sha256", "lease_id",
        "project_attempt_id", "lease_token_sha256", "shot_task_id", "shot_id", "ordinal", "request_id",
        "recipe_sha256", "dispatcher_fingerprint", "graph_sha256", "frames", "shot_attempt", "run_id"];
    private static readonly string[] SignedFields = [.. UnsignedFields, "signature"];
    private static readonly string[] RetryFields = [.. UnsignedFields, "previous_terminal_receipt_sha256",
        "previous_reservation_receipt_sha256", "previous_run_id", "previous_prompt_id"];
    private static readonly string[] RetrySignedFields = [.. RetryFields, "signature"];

    internal static byte[] UnsignedPayload(byte[] rawUnsigned) => Parse(rawUnsigned, false).Payload;
    internal static byte[] SignedPayload(byte[] rawSigned) => Parse(rawSigned, true).Payload;

    internal static void VerifyExact(byte[] rawSigned, byte[] exactExpectedUnsigned, byte[] registeredPublicKey, long nowUnixMs)
    {
        var actual = Parse(rawSigned, true);
        var expected = Parse(exactExpectedUnsigned, false);
        if (nowUnixMs is < 1 or > UnixMsMax || actual.Expiry <= nowUnixMs
            || actual.Expiry - nowUnixMs > MaximumFreshnessMs)
            throw Invalid();
        if (!CryptographicOperations.FixedTimeEquals(actual.Payload, expected.Payload))
            throw Invalid();
        if (registeredPublicKey is null || registeredPublicKey.Length != 32)
            throw Invalid();
        var key = (byte[])registeredPublicKey.Clone();
        if (key.All(static b => b == 0) || actual.WorkerKeyId != "wk-" + PreparedDirectorJson.Digest(key)[..40])
            throw Invalid();
        if (!Ed25519.Verify(actual.Signature!, 0, key, 0, actual.Payload, 0, actual.Payload.Length))
            throw Invalid();
    }

    private static Encoded Parse(byte[] raw, bool signed)
    {
        if (raw is null) throw Invalid();
        using var document = PreparedDirectorJson.Parse(raw, EnvelopeLimit);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw Invalid();
        var shotAttempt = PreparedDirectorJson.Integer(root, "shot_attempt", 1, 2);
        PreparedDirectorJson.Exact(root, shotAttempt == 1
            ? signed ? SignedFields : UnsignedFields
            : signed ? RetrySignedFields : RetryFields);
        if (PreparedDirectorJson.Text(root, "schema") != SchemaId
            || PreparedDirectorJson.Text(root, "producer_profile") != PreparedDirectorProjectRevision.ProducerProfileId)
            throw Invalid();

        var expiryValue = root.GetProperty("expires_unix_ms");
        if (expiryValue.ValueKind != JsonValueKind.Number || !expiryValue.TryGetInt64(out var expiry)
            || expiry is < 1 or > UnixMsMax)
            throw Invalid();
        var keyId = PreparedDirectorJson.Text(root, "worker_key_id");
        if (keyId.Length != 43 || !keyId.StartsWith("wk-", StringComparison.Ordinal)
            || !keyId[3..].All(IsLowerHex)) throw Invalid();
        var executor = PreparedDirectorJson.Text(root, "executor_id");
        if (executor.Length is < 1 or > 120
            || !executor.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw Invalid();

        var projectTaskId = CanonicalId(root, "project_task_id");
        var shotTaskId = CanonicalId(root, "shot_task_id");
        var leaseId = CanonicalId(root, "lease_id");
        var projectAttemptId = CanonicalId(root, "project_attempt_id");
        var runId = CanonicalId(root, "run_id");
        // Distinct logical execution identities. The capability and approval are separate authority scopes.
        var ids = new HashSet<string>(StringComparer.Ordinal) { projectTaskId, shotTaskId, leaseId, projectAttemptId, runId };
        if (ids.Count != 5) throw Invalid();
        var frames = PreparedDirectorJson.Integer(root, "frames", 49, 121);
        if (frames is not (49 or 65 or 97 or 121)) throw Invalid();


        // Only validated typed fields enter the canonical object. The accepted claim/lease and
        // exact shot/frame/graph provenance are authenticated by the independent expected request,
        // not inferred from these opaque digest values or elevated to an execution capability.
        var value = new JsonObject
        {
            ["schema"] = SchemaId,
            ["nonce"] = NonzeroHex(root, "nonce", 64),
            ["expires_unix_ms"] = expiry,
            ["project_task_id"] = projectTaskId,
            ["revision_digest"] = NonzeroHex(root, "revision_digest", 64),
            ["approval_id"] = CanonicalId(root, "approval_id"),
            ["approval_scope_sha256"] = NonzeroHex(root, "approval_scope_sha256", 64),
            ["capability_id"] = CanonicalId(root, "capability_id"),
            ["worker_key_id"] = keyId,
            ["executor_id"] = executor,
            ["producer_profile"] = PreparedDirectorProjectRevision.ProducerProfileId,
            ["build_sha256"] = NonzeroHex(root, "build_sha256", 64),
            ["renderer_contract_sha256"] = NonzeroHex(root, "renderer_contract_sha256", 64),
            ["runtime_manifest_sha256"] = NonzeroHex(root, "runtime_manifest_sha256", 64),
            ["accepted_witness_sha256"] = NonzeroHex(root, "accepted_witness_sha256", 64),
            ["shot_mapping_sha256"] = NonzeroHex(root, "shot_mapping_sha256", 64),
            ["claim_witness_sha256"] = NonzeroHex(root, "claim_witness_sha256", 64),
            ["lease_receipt_sha256"] = NonzeroHex(root, "lease_receipt_sha256", 64),
            ["lease_id"] = leaseId,
            ["project_attempt_id"] = projectAttemptId,
            ["lease_token_sha256"] = NonzeroHex(root, "lease_token_sha256", 64),
            ["shot_task_id"] = shotTaskId,
            ["shot_id"] = PreparedDirectorJson.Id(root, "shot_id", 1, 80),
            ["ordinal"] = PreparedDirectorJson.Integer(root, "ordinal", 1, 36),
            ["request_id"] = PreparedDirectorJson.Id(root, "request_id", 3, 97, lowercase: true),
            ["recipe_sha256"] = NonzeroHex(root, "recipe_sha256", 64),
            ["dispatcher_fingerprint"] = NonzeroHex(root, "dispatcher_fingerprint", 64),
            ["graph_sha256"] = NonzeroHex(root, "graph_sha256", 64),
            ["frames"] = frames,
            ["shot_attempt"] = shotAttempt,
            ["run_id"] = runId,
        };
        // The only permitted retry branch carries the immutable previous known-failure
        // reservation/terminal identities. A pure signed shape does not itself prove failure;
        // independently authenticated Core history and the retained local journal must do so.
        if (shotAttempt == 2)
        {
            var previousRunId = CanonicalId(root, "previous_run_id");
            var previousPromptId = CanonicalId(root, "previous_prompt_id");
            var previousTerminal = NonzeroHex(root, "previous_terminal_receipt_sha256", 64);
            var previousReservation = NonzeroHex(root, "previous_reservation_receipt_sha256", 64);
            if (previousRunId != previousPromptId || ids.Contains(previousRunId) || previousTerminal == previousReservation)
                throw Invalid();
            value["previous_terminal_receipt_sha256"] = previousTerminal;
            value["previous_reservation_receipt_sha256"] = previousReservation;
            value["previous_run_id"] = previousRunId;
            value["previous_prompt_id"] = previousPromptId;
        }
        byte[]? signature = signed ? Convert.FromHexString(NonzeroHex(root, "signature", 128)) : null;
        byte[] prefix = Encoding.UTF8.GetBytes(SchemaId + "\n");
        byte[] canonical = CanonicalJson.Serialize(value);
        return new Encoded([.. prefix, .. canonical], expiry, keyId, signature);
    }

    private static string NonzeroHex(JsonElement root, string field, int length)
    {
        var value = PreparedDirectorJson.Text(root, field);
        if (value.Length != length || !value.All(IsLowerHex) || value.All(static c => c == '0'))
            throw Invalid();
        return value;
    }

    private static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';

    private static string CanonicalId(JsonElement root, string field)
    {
        var value = PreparedDirectorJson.Text(root, field);
        if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty || id.ToString("D") != value)
            throw Invalid();
        return value;
    }

    private static InvalidDataException Invalid() => new("PREPARED_DIRECTOR_RESERVATION_INVALID_OR_STALE");
    private sealed record Encoded(byte[] Payload, long Expiry, string WorkerKeyId, byte[]? Signature);
}
