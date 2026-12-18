using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Frozen Core byte contract, not a trusted challenge decoder or admission token.</summary>
internal static partial class WorkerWitnessEncoding
{
    internal const string ScopedWanSchema = "production.scoped_wan.worker_witness.v1";
    private const string Fields = "schema_version algorithm worker_key_id executor_id production_job_id plan_digest issued_at expires_at nonce worker_executable_sha256 journal_digest journal_generation journal_state references signature";
    private const string ReferenceFields = "production_task_id shot_id asset_id approval_id approval_request_digest source_sha256 source_bytes source_relative_path snapshot_sha256 snapshot_bytes snapshot_receipt_sha256 graph_digest snapshot_relative_path";
    // 01. Keep the Wan entry point closed to LTX. Only an explicit LTX caller
    //     may encode the renderer-specific, first-shot witness.
    internal static byte[] Payload(JsonElement witness) => Encode(witness, false);
    internal static byte[] LtxPayload(JsonElement witness) => Encode(witness, true);
    internal static byte[] KeyframePayload(JsonElement witness) => Encode(witness, false, true);
    private const string RecoveryFields = "schema_version algorithm worker_key_id executor_id production_job_id plan_digest vendor_intent_digest generation_id start_frame_asset_id issued_at expires_at nonce worker_executable_sha256 signature";

    // 04. Restart re-admission of one already-submitted LTX generation.
    //     Its own fields and signature domain; never a claim witness.
    internal static byte[] LtxRecoveryPayload(JsonElement witness)
    {
        Shape(witness, RecoveryFields);
        Equal(witness, "schema_version", "production.ltx.recovery_witness.v1");
        Equal(witness, "algorithm", "ed25519");
        Identifier(Text(witness, "executor_id", 120));
        Identifier(Text(witness, "worker_key_id", 128), 16);
        Text(witness, "production_job_id", 160);
        foreach (var name in new[] { "plan_digest", "vendor_intent_digest", "nonce", "worker_executable_sha256" }) Hex(witness, name, 64);
        Hex(witness, "signature", 128);
        foreach (var name in new[] { "nonce", "signature", "worker_executable_sha256" })
            if (witness.GetProperty(name).GetString()!.All(c => c == '0')) throw Invalid();
        foreach (var name in new[] { "generation_id", "start_frame_asset_id" })
        {
            var text = Text(witness, name, 36);
            if (!Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty
                || !string.Equals(id.ToString("D"), text, StringComparison.Ordinal)) throw Invalid();
        }
        var issued = Date(witness, "issued_at"); var expires = Date(witness, "expires_at");
        if (expires <= issued || expires - issued > TimeSpan.FromSeconds(30)) throw Invalid();
        var output = new StringBuilder("picotoopet.production.ltx.recovery_witness.v1\n");
        Write(output, witness, true);
        return new UTF8Encoding(false, true).GetBytes(output.ToString());
    }

    // 05. Separate result-only domain; all keys/strings here are closed ASCII,
    //     and integers are encoded exactly as Python's canonical evidence JSON.
    internal static byte[] KeyframeRecoveryPayload(JsonElement evidence)
    {
        Shape(evidence, "schema_version production_job_id task_id production_attempt_id plan_digest task_digest package_sha256 worker_key_id executor_id admitted_witness_sha256 worker_executable_sha256 prompt_id journal_sha256 workflow_sha256 png_sha256 png_bytes width height embedded_prompt_digest history_kind history_sha256 signature");
        Equal(evidence, "schema_version", "research.keyframe.recovery_evidence.v1");
        foreach (var field in new[] { "production_job_id", "task_id", "production_attempt_id", "worker_key_id", "executor_id", "prompt_id" })
            Identifier(Text(evidence, field, 120));
        foreach (var field in new[] { "plan_digest", "task_digest", "package_sha256", "admitted_witness_sha256", "worker_executable_sha256",
            "journal_sha256", "workflow_sha256", "png_sha256", "embedded_prompt_digest", "history_sha256" })
            Hex(evidence, field, 64);
        Hex(evidence, "signature", 128);
        if (evidence.GetProperty("history_kind").GetString() is not ("complete_history" or "legacy_status_outputs")
            || evidence.GetProperty("png_bytes").GetInt64() is < 57 or > 67108864
            || evidence.GetProperty("width").GetInt64() is < 1 or > 8192
            || evidence.GetProperty("height").GetInt64() is < 1 or > 8192) throw Invalid();
        var output = new StringBuilder("picotoopet.research.keyframe.recovery_evidence.v1\n");
        Write(output, evidence, true);
        return new UTF8Encoding(false, true).GetBytes(output.ToString());
    }

    internal static string KeyframeRecoveryDigest(JsonElement evidence)
    {
        _ = KeyframeRecoveryPayload(evidence);
        var output = new StringBuilder();
        Write(output, evidence);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(output.ToString())));
    }

    private static byte[] Encode(JsonElement witness, bool ltx, bool keyframe = false)
    {
        Shape(witness, keyframe ? Fields + " task_id task_digest package_sha256" : Fields);
        if (ltx || keyframe)
            Equal(witness, "schema_version", keyframe ? "research.keyframe.worker_witness.v1"
                : "production.ltx.worker_witness.v1");
        else if (witness.GetProperty("schema_version").GetString() is not ("production.worker_witness.v1" or ScopedWanSchema))
            throw Invalid();
        // Keep the Core's shared Wan prefix; the scope marker is inside the signed canonical JSON.
        if (keyframe)
        {
            Identifier(Text(witness, "task_id", 120));
            Hex(witness, "task_digest", 64); Hex(witness, "package_sha256", 64);
        }
        Equal(witness, "algorithm", "ed25519");
        Identifier(Text(witness, "executor_id", 120));
        Identifier(Text(witness, "worker_key_id", 128), 16);
        Text(witness, "production_job_id", 160);
        foreach (var name in new[] { "plan_digest", "nonce", "worker_executable_sha256", "journal_digest" }) Hex(witness, name, 64);
        Hex(witness, "signature", 128);
        foreach (var name in new[] { "nonce", "signature", "worker_executable_sha256" })
            if (witness.GetProperty(name).GetString()!.All(c => c == '0')) throw Invalid();
        if (!witness.GetProperty("journal_generation").TryGetInt64(out var generation) || generation < 0) throw Invalid();
        // 01. Only Wan supports the signed, exact pre-POST recovery state.
        if (ltx || keyframe || witness.GetProperty("journal_state").GetString() != "PREPARED_NO_POST")
            Equal(witness, "journal_state", "NO_PRIOR_POST");
        var issued = Date(witness, "issued_at"); var expires = Date(witness, "expires_at");
        if (expires <= issued || expires - issued > TimeSpan.FromSeconds(30)) throw Invalid();
        var references = witness.GetProperty("references");
        if (references.ValueKind != JsonValueKind.Array || references.GetArrayLength() is < 1 or > 12) throw Invalid();
        // 02. The current LTX Core contract admits exactly one reference.
        var waiting = keyframe && (references.GetArrayLength() is 2 or 3);
        if ((ltx || keyframe) && references.GetArrayLength() != 1 && !waiting) throw Invalid();
        HashSet<string> tasks = new(StringComparer.Ordinal), shots = new(StringComparer.Ordinal), assets = new(StringComparer.Ordinal);
        foreach (var reference in references.EnumerateArray())
        {
            Shape(reference, ReferenceFields);
            var taskId = Text(reference, "production_task_id", 160);
            var shotId = Text(reference, "shot_id", 80);
            var assetId = Text(reference, "asset_id", 160);
            if (waiting)
            {
                tasks.Add(taskId); shots.Add(shotId);
                if (tasks.Count != 1 || shots.Count != 1 || !assets.Add(assetId)
                    || shotId != witness.GetProperty("task_id").GetString()) throw Invalid();
            }
            else if (!tasks.Add(taskId) || !shots.Add(shotId)) throw Invalid();
            Text(reference, "approval_id", 160);
            foreach (var name in new[] { "approval_request_digest", "source_sha256", "snapshot_sha256", "snapshot_receipt_sha256", "graph_digest" }) Hex(reference, name, 64);
            foreach (var name in new[] { "source_bytes", "snapshot_bytes" })
                if (!reference.GetProperty(name).TryGetInt64(out var count) || count is <= 0 or > 33554432) throw Invalid();
            foreach (var name in new[] { "source_relative_path", "snapshot_relative_path" })
            {
                var path = Text(reference, name, 300);
                if (path.Contains('\\', StringComparison.Ordinal) || path.StartsWith('/') || path.Contains(':', StringComparison.Ordinal)
                    || path.Split('/').Any(p => p is "" or "." or "..")) throw Invalid();
            }
        }
        // 03. Canonical JSON is shared; the signature domain is never shared.
        var output = new StringBuilder(keyframe ? "picotoopet.research.keyframe.worker_witness.v1\n" : ltx
            ? "picotoopet.production.ltx.worker_witness.v1\n"
            : "picotoopet.production.worker_witness.v1\n");
        Write(output, witness, true);
        return new UTF8Encoding(false, true).GetBytes(output.ToString());
    }

    internal static void RequireFresh(JsonElement witness, DateTimeOffset now)
    {
        if (now.Offset != TimeSpan.Zero || Date(witness, "issued_at") > now.AddSeconds(5) || Date(witness, "expires_at") <= now) throw Invalid();
    }

    private static DateTimeOffset Date(JsonElement value, string name)
    {
        var text = value.GetProperty(name).GetString() ?? throw Invalid();
        if (!UtcStamp().IsMatch(text) || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date.Offset != TimeSpan.Zero) throw Invalid();
        return date;
    }
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?(Z|\+00:00)$", RegexOptions.CultureInvariant)]
    private static partial Regex UtcStamp();
    private static void Shape(JsonElement value, string fields)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var expected = fields.Split(' ').ToHashSet(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject()) if (!expected.Remove(property.Name)) throw Invalid();
        if (expected.Count != 0) throw Invalid();
    }
    private static string Text(JsonElement value, string name, int max)
    {
        var text = value.GetProperty(name).GetString() ?? throw Invalid();
        if (text.Length < 1 || text.EnumerateRunes().Count() > max) throw Invalid();
        return text;
    }
    private static void Identifier(string value, int min = 1)
    {
        if (value.Length < min || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))) throw Invalid();
    }
    private static void Hex(JsonElement value, string name, int length)
    {
        var text = value.GetProperty(name).GetString() ?? throw Invalid();
        if (text.Length != length || text.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))) throw Invalid();
    }
    private static void Equal(JsonElement value, string name, string expected)
    {
        if (value.GetProperty(name).GetString() != expected) throw Invalid();
    }
    private static InvalidDataException Invalid() => new("WORKER_WITNESS_INVALID_OR_STALE");

    // Python ensure_ascii=False is not System.Text.Json's HTML/Unicode escaping.
    // All object keys in this closed schema are ASCII. Integers never pass through double.
    private static void Write(StringBuilder output, JsonElement value, bool outer = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('\u007b'); var first = true;
                foreach (var property in value.EnumerateObject().Where(p => !outer || p.Name != "signature").OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) output.Append(','); first = false;
                    String(output, property.Name); output.Append(':');
                    if (outer && property.Name is "issued_at" or "expires_at")
                    {
                        var date = Date(value, property.Name);
                        var stamp = date.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
                        var micros = date.Ticks % TimeSpan.TicksPerSecond / 10;
                        if (micros != 0) stamp += "." + micros.ToString("D6", CultureInfo.InvariantCulture);
                        String(output, stamp + "Z");
                    }
                    else Write(output, property.Value);
                }
                output.Append('\u007d'); break;
            case JsonValueKind.Array:
                output.Append('\u005b'); var separator = false;
                foreach (var item in value.EnumerateArray()) { if (separator) output.Append(','); separator = true; Write(output, item); }
                output.Append('\u005d'); break;
            case JsonValueKind.String: String(output, value.GetString()!); break;
            case JsonValueKind.Number: output.Append(value.GetInt64().ToString(CultureInfo.InvariantCulture)); break;
            default: throw Invalid();
        }
    }
    private static void String(StringBuilder output, string value)
    {
        output.Append('\u0022');
        foreach (var c in value)
            switch (c)
            {
                case '\u0022': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                default:
                    if (c < 32) output.Append("\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else output.Append(c);
                    break;
            }
        output.Append('\u0022');
    }
}
