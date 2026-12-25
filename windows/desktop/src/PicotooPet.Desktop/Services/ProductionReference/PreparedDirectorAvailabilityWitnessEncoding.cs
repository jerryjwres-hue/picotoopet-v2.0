using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Pure byte contract. Verification needs separately authenticated expected metadata and a registered key.
/// It does not attest to local files/runtime, register a producer, consume a nonce, or confer authority.</summary>
internal static class PreparedDirectorAvailabilityWitnessEncoding
{
    internal const string SchemaId = "picotoopet.prepared-director-availability-witness/1";
    private const int EnvelopeLimit = 160 << 10;
    private const int RevisionLimit = 128 << 10;
    private const long UnixMsMax = 253402300799999L;
    private const long MaximumFreshnessMs = 30000L;
    private static readonly string[] UnsignedFields = [
        "schema", "nonce", "expires_unix_ms", "capability_id", "approval_id", "approval_scope_sha256",
        "worker_key_id", "executor_id", "producer_profile", "build_sha256", "renderer_contract_sha256",
        "runtime_manifest_sha256", "revision_digest", "revision"];
    private static readonly string[] SignedFields = [.. UnsignedFields, "signature"];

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
        // This boundary verifies existing public-key evidence only, never reads a private key or signs.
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
        var workerKeyId = PreparedDirectorJson.Text(root, "worker_key_id");
        if (workerKeyId.Length != 43 || !workerKeyId.StartsWith("wk-", StringComparison.Ordinal)
            || !workerKeyId[3..].All(IsLowerHex)) throw Invalid();
        var executor = PreparedDirectorJson.Text(root, "executor_id");
        if (executor.Length is < 1 or > 120
            || !executor.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw Invalid();
        var revisionDigest = NonzeroHex(root, "revision_digest", 64);
        var revisionRaw = Encoding.UTF8.GetBytes(root.GetProperty("revision").GetRawText());
        // The existing typed project parser checks strict raw shape/size, including nested duplicates, numeric kinds and uint64.
        var revision = PreparedDirectorProjectRevision.Parse(revisionRaw);
        var revisionNode = JsonSerializer.SerializeToNode(revision)!;
        var revisionCanonical = CanonicalJson.Serialize(revisionNode);
        if (revisionCanonical.Length > RevisionLimit || revision.CanonicalDigest != revisionDigest)
            throw Invalid();
        // Build only the exact validated unsigned fields. CanonicalJson preserves integral values including uint64,
        // while the prior typed revision decoder normalizes its accepted lexical negative zero.
        var value = new JsonObject
        {
            ["schema"] = SchemaId,
            ["nonce"] = NonzeroHex(root, "nonce", 64),
            ["expires_unix_ms"] = expiry,
            ["capability_id"] = CanonicalId(root, "capability_id"),
            ["approval_id"] = CanonicalId(root, "approval_id"),
            ["approval_scope_sha256"] = NonzeroHex(root, "approval_scope_sha256", 64),
            ["worker_key_id"] = workerKeyId,
            ["executor_id"] = executor,
            ["producer_profile"] = PreparedDirectorProjectRevision.ProducerProfileId,
            ["build_sha256"] = NonzeroHex(root, "build_sha256", 64),
            ["renderer_contract_sha256"] = NonzeroHex(root, "renderer_contract_sha256", 64),
            ["runtime_manifest_sha256"] = NonzeroHex(root, "runtime_manifest_sha256", 64),
            ["revision_digest"] = revisionDigest,
            ["revision"] = revisionNode,
        };
        byte[]? signature = signed ? Convert.FromHexString(NonzeroHex(root, "signature", 128)) : null;
        byte[] prefix = Encoding.UTF8.GetBytes(SchemaId + "\n");
        byte[] canonical = CanonicalJson.Serialize(value);
        return new Encoded([.. prefix, .. canonical], expiry, workerKeyId, signature);
    }

    private static string NonzeroHex(JsonElement root, string name, int length)
    {
        var value = PreparedDirectorJson.Text(root, name);
        if (value.Length != length || !value.All(IsLowerHex) || value.All(static c => c == '0'))
            throw Invalid();
        return value;
    }

    private static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';

    private static string CanonicalId(JsonElement root, string name)
    {
        var value = PreparedDirectorJson.Text(root, name);
        if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty || id.ToString("D") != value)
            throw Invalid();
        return value;
    }

    private static InvalidDataException Invalid() => new("PREPARED_DIRECTOR_AVAILABILITY_INVALID_OR_STALE");
    private sealed record Encoded(byte[] Payload, long Expiry, string WorkerKeyId, byte[]? Signature);
}
