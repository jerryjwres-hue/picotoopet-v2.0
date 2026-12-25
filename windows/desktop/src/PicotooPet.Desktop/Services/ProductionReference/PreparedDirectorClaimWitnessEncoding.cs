using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Pure claim byte contract. Requires separately authenticated expected challenge/mapping and registered key.
/// It does not measure a local graph, consume a nonce, grant a lease, sign, or submit anything.</summary>
internal static class PreparedDirectorClaimWitnessEncoding
{
    internal const string SchemaId = "picotoopet.prepared-director-claim-witness/1";
    private const string MappingSchemaId = "picotoopet.prepared-director-shot-mapping/1";
    private const int EnvelopeLimit = 64 << 10;
    private const long UnixMsMax = 253402300799999L;
    private const long MaximumFreshnessMs = 30000L;
    private static readonly string[] UnsignedFields = [
        "schema", "nonce", "expires_unix_ms", "capability_id", "approval_id", "approval_scope_sha256",
        "worker_key_id", "executor_id", "producer_profile", "build_sha256", "renderer_contract_sha256",
        "runtime_manifest_sha256", "project_task_id", "revision_digest", "accepted_witness_sha256",
        "shot_mapping_sha256", "shots"];
    private static readonly string[] SignedFields = [.. UnsignedFields, "signature"];
    private static readonly string[] RowFields = [
        "shot_task_id", "shot_id", "ordinal", "request_id", "recipe_sha256", "dispatcher_fingerprint", "graph_sha256"];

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
        PreparedDirectorJson.Exact(root, signed ? SignedFields : UnsignedFields);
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

        var capabilityId = CanonicalId(root, "capability_id");
        var approvalId = CanonicalId(root, "approval_id");
        var projectTaskId = CanonicalId(root, "project_task_id");
        var revisionDigest = NonzeroHex(root, "revision_digest", 64);
        var mappingDigest = NonzeroHex(root, "shot_mapping_sha256", 64);
        var array = root.GetProperty("shots");
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 36)
            throw Invalid();

        var taskIds = new HashSet<string>(StringComparer.Ordinal);
        var shotIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requestIds = new HashSet<string>(StringComparer.Ordinal);
        var recipes = new HashSet<string>(StringComparer.Ordinal);
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        var graphs = new HashSet<string>(StringComparer.Ordinal);
        var mappingRows = new JsonArray();
        var claimRows = new JsonArray();
        foreach (var item in array.EnumerateArray())
        {
            PreparedDirectorJson.Exact(item, RowFields);
            var taskId = CanonicalId(item, "shot_task_id");
            var shotId = PreparedDirectorJson.Id(item, "shot_id", 1, 80);
            var ordinal = PreparedDirectorJson.Integer(item, "ordinal", 1, 36);
            var requestId = PreparedDirectorJson.Id(item, "request_id", 3, 97, lowercase: true);
            var recipe = NonzeroHex(item, "recipe_sha256", 64);
            var fingerprint = NonzeroHex(item, "dispatcher_fingerprint", 64);
            var graph = NonzeroHex(item, "graph_sha256", 64);
            if (ordinal != mappingRows.Count + 1 || taskId == projectTaskId
                || !taskIds.Add(taskId) || !shotIds.Add(shotId) || !requestIds.Add(requestId)
                || !recipes.Add(recipe) || !fingerprints.Add(fingerprint) || !graphs.Add(graph))
                throw Invalid();

            // Derive the immutable mapping from the exact validated row identity, excluding only graph SHA.
            var row = new JsonObject
            {
                ["shot_task_id"] = taskId, ["shot_id"] = shotId, ["ordinal"] = ordinal,
                ["request_id"] = requestId, ["recipe_sha256"] = recipe, ["dispatcher_fingerprint"] = fingerprint,
            };
            var claimedRow = row.DeepClone().AsObject();
            claimedRow["graph_sha256"] = graph;
            mappingRows.Add(row);
            claimRows.Add(claimedRow);
        }
        var mapping = new JsonObject
        {
            ["schema"] = MappingSchemaId, ["revision_digest"] = revisionDigest, ["approval_id"] = approvalId,
            ["capability_id"] = capabilityId, ["project_task_id"] = projectTaskId, ["shots"] = mappingRows,
        };
        if (PreparedDirectorJson.Digest(CanonicalJson.Serialize(mapping)) != mappingDigest)
            throw Invalid();

        // No lease token or previous raw project/graph. The independent expected claim is the authority
        // context for these identities; this codec only checks their exact signed representation.
        var value = new JsonObject
        {
            ["schema"] = SchemaId,
            ["nonce"] = NonzeroHex(root, "nonce", 64),
            ["expires_unix_ms"] = expiry,
            ["capability_id"] = capabilityId,
            ["approval_id"] = approvalId,
            ["approval_scope_sha256"] = NonzeroHex(root, "approval_scope_sha256", 64),
            ["worker_key_id"] = keyId,
            ["executor_id"] = executor,
            ["producer_profile"] = PreparedDirectorProjectRevision.ProducerProfileId,
            ["build_sha256"] = NonzeroHex(root, "build_sha256", 64),
            ["renderer_contract_sha256"] = NonzeroHex(root, "renderer_contract_sha256", 64),
            ["runtime_manifest_sha256"] = NonzeroHex(root, "runtime_manifest_sha256", 64),
            ["project_task_id"] = projectTaskId,
            ["revision_digest"] = revisionDigest,
            ["accepted_witness_sha256"] = NonzeroHex(root, "accepted_witness_sha256", 64),
            ["shot_mapping_sha256"] = mappingDigest,
            ["shots"] = claimRows,
        };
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

    private static InvalidDataException Invalid() => new("PREPARED_DIRECTOR_CLAIM_INVALID_OR_STALE");
    private sealed record Encoded(byte[] Payload, long Expiry, string WorkerKeyId, byte[]? Signature);
}
