using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Pure historical terminal proof byte contract. An independently authenticated expected
/// reservation/history and measured output fact set is required; no terminal authority, signer, lease
/// renewal, raw token, IO, production or renderer operation is conferred by this codec.</summary>
internal static class PreparedDirectorTerminalWitnessEncoding
{
    internal const string SchemaId = "picotoopet.prepared-director-terminal-witness/1";
    private const int EnvelopeLimit = 64 << 10;
    private const long UnixMsMax = 253402300799999L;
    private const long MaximumFreshnessMs = 30000L;
    private static readonly string[] ReservationFields = [
        "schema", "nonce", "expires_unix_ms", "project_task_id", "revision_digest", "approval_id",
        "approval_scope_sha256", "capability_id", "worker_key_id", "executor_id", "producer_profile",
        "build_sha256", "renderer_contract_sha256", "runtime_manifest_sha256", "accepted_witness_sha256",
        "shot_mapping_sha256", "claim_witness_sha256", "lease_receipt_sha256", "lease_id",
        "project_attempt_id", "lease_token_sha256", "shot_task_id", "shot_id", "ordinal", "request_id",
        "recipe_sha256", "dispatcher_fingerprint", "graph_sha256", "frames", "shot_attempt", "run_id"];
    private static readonly string[] PreviousFields = ["previous_terminal_receipt_sha256", "previous_reservation_receipt_sha256", "previous_run_id", "previous_prompt_id"];
    private static readonly string[] RetryReservationFields = [.. ReservationFields, .. PreviousFields];
    private static readonly string[] CommonFields = [.. ReservationFields,
        "reservation_id", "reservation_witness_sha256", "reservation_receipt_sha256", "prompt_id",
        "submitted_journal_sha256", "history_sha256", "outcome"];
    private static readonly string[] SuccessFields = [.. CommonFields,
        "output_sha256", "output_bytes", "output_width", "output_height", "output_frames",
        "output_fps", "output_mime_type", "media_probe_sha256"];
    private static readonly string[] FailureFields = [.. CommonFields, "failure_code"];
    private static readonly string[] SuccessSignedFields = [.. SuccessFields, "signature"];
    private static readonly string[] FailureSignedFields = [.. FailureFields, "signature"];
    private static readonly string[] RetrySuccessFields = [.. SuccessFields, .. PreviousFields];
    private static readonly string[] RetryFailureFields = [.. FailureFields, .. PreviousFields];
    private static readonly string[] RetrySuccessSignedFields = [.. RetrySuccessFields, "signature"];
    private static readonly string[] RetryFailureSignedFields = [.. RetryFailureFields, "signature"];
    private static readonly string[] OperationalIds = ["project_task_id", "shot_task_id", "lease_id", "project_attempt_id", "run_id"];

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
        var outcome = PreparedDirectorJson.Text(root, "outcome");
        if (outcome is not ("succeeded" or "known_failure")) throw Invalid();
        var succeeded = outcome == "succeeded";
        var attempt = PreparedDirectorJson.Integer(root, "shot_attempt", 1, 2);
        PreparedDirectorJson.Exact(root, attempt == 1
            ? succeeded ? signed ? SuccessSignedFields : SuccessFields : signed ? FailureSignedFields : FailureFields
            : succeeded ? signed ? RetrySuccessSignedFields : RetrySuccessFields : signed ? RetryFailureSignedFields : RetryFailureFields);
        if (PreparedDirectorJson.Text(root, "schema") != SchemaId) throw Invalid();

        // The inherited exact attempt scope is exactly the previous proven codec. Project the validated
        // terminal object without coercion: JsonElement.WriteTo preserves raw JSON number spelling,
        // so the existing reservation decoder still rejects float/exponent/bool/string aliases.
        // Its synthetic domain here is solely for typed canonicalization, not verification or authority.
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var field in attempt == 1 ? ReservationFields : RetryReservationFields)
            {
                writer.WritePropertyName(field);
                if (field == "schema") writer.WriteStringValue(PreparedDirectorReservationWitnessEncoding.SchemaId);
                else root.GetProperty(field).WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        var inherited = PreparedDirectorReservationWitnessEncoding.UnsignedPayload(buffer.ToArray());
        var priorPrefix = Encoding.UTF8.GetBytes(PreparedDirectorReservationWitnessEncoding.SchemaId + "\n");
        if (!inherited.AsSpan().StartsWith(priorPrefix)) throw Invalid();
        var value = JsonNode.Parse(inherited.AsSpan(priorPrefix.Length))!.AsObject();

        var reservationId = CanonicalId(root, "reservation_id");
        if (OperationalIds.Any(field => value[field]!.GetValue<string>() == reservationId))
            throw Invalid();
        var promptId = PreparedDirectorJson.Text(root, "prompt_id");
        if (promptId != value["run_id"]!.GetValue<string>()) throw Invalid();
        value["schema"] = SchemaId;
        value["reservation_id"] = reservationId;
        value["reservation_witness_sha256"] = NonzeroHex(root, "reservation_witness_sha256", 64);
        var reservationReceipt = NonzeroHex(root, "reservation_receipt_sha256", 64);
        if (attempt == 2 && (reservationId == value["previous_run_id"]!.GetValue<string>()
            || reservationReceipt == value["previous_terminal_receipt_sha256"]!.GetValue<string>()
            || reservationReceipt == value["previous_reservation_receipt_sha256"]!.GetValue<string>()))
            throw Invalid();
        value["reservation_receipt_sha256"] = reservationReceipt;
        value["prompt_id"] = promptId;
        value["submitted_journal_sha256"] = NonzeroHex(root, "submitted_journal_sha256", 64);
        value["history_sha256"] = NonzeroHex(root, "history_sha256", 64);
        value["outcome"] = outcome;
        if (succeeded)
        {
            var frames = value["frames"]!.GetValue<int>();
            value["output_sha256"] = NonzeroHex(root, "output_sha256", 64);
            value["output_bytes"] = PreparedDirectorJson.Integer(root, "output_bytes", 1, 134217727);
            value["output_width"] = PreparedDirectorJson.Integer(root, "output_width", 576, 576);
            value["output_height"] = PreparedDirectorJson.Integer(root, "output_height", 1024, 1024);
            value["output_frames"] = PreparedDirectorJson.Integer(root, "output_frames", frames, frames);
            value["output_fps"] = PreparedDirectorJson.Integer(root, "output_fps", 24, 24);
            if (PreparedDirectorJson.Text(root, "output_mime_type") != "video/mp4") throw Invalid();
            value["output_mime_type"] = "video/mp4";
            value["media_probe_sha256"] = NonzeroHex(root, "media_probe_sha256", 64);
        }
        else
        {
            if (PreparedDirectorJson.Text(root, "failure_code") != "COMFY_EXECUTION_FAILED") throw Invalid();
            value["failure_code"] = "COMFY_EXECUTION_FAILED";
        }
        byte[]? signature = signed ? Convert.FromHexString(NonzeroHex(root, "signature", 128)) : null;
        var expiry = value["expires_unix_ms"]!.GetValue<long>();
        var keyId = value["worker_key_id"]!.GetValue<string>();
        byte[] prefix = Encoding.UTF8.GetBytes(SchemaId + "\n");
        byte[] canonical = CanonicalJson.Serialize(value);
        return new Encoded([.. prefix, .. canonical], expiry, keyId, signature);
    }

    private static string NonzeroHex(JsonElement root, string field, int length)
    {
        var value = PreparedDirectorJson.Text(root, field);
        if (value.Length != length || !value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            || value.All(static c => c == '0')) throw Invalid();
        return value;
    }

    private static string CanonicalId(JsonElement root, string field)
    {
        var value = PreparedDirectorJson.Text(root, field);
        if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty || id.ToString("D") != value)
            throw Invalid();
        return value;
    }

    private static InvalidDataException Invalid() => new("PREPARED_DIRECTOR_TERMINAL_INVALID_OR_STALE");
    private sealed record Encoded(byte[] Payload, long Expiry, string WorkerKeyId, byte[]? Signature);
}
