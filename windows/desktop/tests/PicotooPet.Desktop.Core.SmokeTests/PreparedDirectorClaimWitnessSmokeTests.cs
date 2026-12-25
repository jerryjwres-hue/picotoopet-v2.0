using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Only public RFC8032 test key and synthetic task mapping metadata. No producer, lease, signer or endpoint.</summary>
internal static class PreparedDirectorClaimWitnessSmokeTests
{
    private const string Schema = "picotoopet.prepared-director-claim-witness/1";
    private const string MappingSchema = "picotoopet.prepared-director-shot-mapping/1";
    private const long Expiry = 1798156855000L;
    private const long Now = Expiry - 10000L;
    private const string PublicKey = "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a";
    private const string ProjectTaskId = "20000000-0000-4000-8000-000000000001";
    private const string GoldenAvailabilitySha = "d9140dbd9e2bb5f48e7db3c69dd4da31b18e9c77a847b9c0f31d190e32134a70";
    private const string GoldenMappingSha = "481004ea3b85dbaf7bdefc63ad31290e93c4efba8320a8b9ac53f69ba757f887";
    private const string GoldenPayloadSha = "1b4bc6df69a55d0953a4daf2883d19dacf03bea2565b01a1c7ed445197caa7a9";
    private const string GoldenSignature = "6c27f536c50ec92f55aebaea3d7935b7ffefbd9abf05dd8f8ed8c0fba93d3a758a374d405ced1420d31f518fa1a40e17b07bda1552f7ef140eeb7849a3297a01";
    private static MethodInfo? _unsigned;
    private static MethodInfo? _signed;
    private static MethodInfo? _verify;

    internal static void Run()
    {
        var type = typeof(ProductionExecutionService).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorClaimWitnessEncoding");
        SmokeAssert.True(type is not null, "PREPARED_DIRECTOR_CLAIM_RED: codec absent");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        _unsigned = type!.GetMethod("UnsignedPayload", flags) ?? throw new InvalidOperationException("PREPARED_DIRECTOR_CLAIM_RED: unsigned absent");
        _signed = type.GetMethod("SignedPayload", flags) ?? throw new InvalidOperationException("PREPARED_DIRECTOR_CLAIM_RED: signed absent");
        _verify = type.GetMethod("VerifyExact", flags) ?? throw new InvalidOperationException("PREPARED_DIRECTOR_CLAIM_RED: verifier absent");
        // Public RFC8032 known test seed only. Never read a user key or an actual registered worker.
        var seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        try
        {
            var key = new byte[32]; Ed25519.GeneratePublicKey(seed, 0, key, 0);
            SmokeAssert.Equal(PublicKey, Convert.ToHexStringLower(key), "public synthetic key");
            var expected = Fixture(seed);
            CheckGolden(expected, seed, key);
            CheckStrictShape(expected, seed, key);
            CheckMismatches(expected, seed, key);
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private static byte[] Raw(JsonNode value) => CanonicalJson.Serialize(value);
    private static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
    private static string HashText(string value) => Hash(Encoding.UTF8.GetBytes(value));
    private static JsonObject Clone(JsonObject value) => value.DeepClone().AsObject();
    private static JsonArray Rows(JsonObject value) => value["shots"]!.AsArray();
    private static JsonObject Row(JsonObject value, int index = 0) => Rows(value)[index]!.AsObject();
    private static byte[] Unsigned(byte[] raw) => (byte[])_unsigned!.Invoke(null, [raw])!;
    private static byte[] Unsigned(JsonObject value) => Unsigned(Raw(value));
    private static byte[] SignedPayload(byte[] raw) => (byte[])_signed!.Invoke(null, [raw])!;
    private static void Verify(byte[] signed, byte[] expected, byte[] key, long now = Now) => _verify!.Invoke(null, [signed, expected, key, now]);
    private static void Verify(JsonObject signed, JsonObject expected, byte[] key, long now = Now) => Verify(Raw(signed), Raw(expected), key, now);
    private static void Reject(Action action, string test)
    {
        try { action(); }
        catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { return; }
        throw new InvalidOperationException("Claim codec admitted invalid evidence: " + test);
    }

    private static string Signature(byte[] payload, byte[] seed)
    {
        var signature = new byte[64];
        Ed25519.Sign(seed, 0, payload, 0, payload.Length, signature, 0);
        return Convert.ToHexStringLower(signature);
    }

    private static JsonObject Sign(JsonObject unsigned, byte[] seed, byte[]? alternatePayload = null)
    {
        var result = Clone(unsigned);
        result["signature"] = Signature(alternatePayload ?? Unsigned(unsigned), seed);
        return result;
    }

    private static JsonObject Mapping(JsonObject claim)
    {
        var mapRows = new JsonArray();
        foreach (var item in Rows(claim))
        {
            var row = item!.DeepClone().AsObject();
            row.Remove("graph_sha256");
            mapRows.Add(row);
        }
        return new JsonObject
        {
            ["schema"] = MappingSchema, ["revision_digest"] = claim["revision_digest"]!.DeepClone(),
            ["approval_id"] = claim["approval_id"]!.DeepClone(), ["capability_id"] = claim["capability_id"]!.DeepClone(),
            ["project_task_id"] = claim["project_task_id"]!.DeepClone(), ["shots"] = mapRows
        };
    }

    private static void RebindMapping(JsonObject claim) => claim["shot_mapping_sha256"] = Hash(Raw(Mapping(claim)));

    internal static JsonObject Fixture(byte[] seed, int count = 19)
    {
        var availability = PreparedDirectorAvailabilitySmokeTests.Fixture();
        if (count != 19)
        {
            var revision = PreparedDirectorNativeSmokeTests.Revision(count);
            availability["revision"] = revision;
            availability["revision_digest"] = Hash(Raw(revision));
        }
        // Bind a real public-synthetic prior signed envelope including signature, not merely its payload digest.
        availability["signature"] = Signature(PreparedDirectorAvailabilityWitnessEncoding.UnsignedPayload(Raw(availability)), seed);
        var prior = Hash(Raw(availability));
        var rows = new JsonArray();
        foreach (var entry in availability["revision"]!["shots"]!.AsArray())
        {
            var shot = entry!.AsObject();
            var recipe = shot["recipe"]!.AsObject();
            var ordinal = shot["ordinal"]!.GetValue<int>();
            var taskId = "20000000-0000-4000-8000-" + (ordinal + 10).ToString("x12", CultureInfo.InvariantCulture);
            rows.Add(new JsonObject
            {
                ["shot_task_id"] = taskId, ["shot_id"] = shot["shot_id"]!.DeepClone(), ["ordinal"] = ordinal,
                ["request_id"] = recipe["request_id"]!.DeepClone(), ["recipe_sha256"] = recipe["recipe_sha256"]!.DeepClone(),
                ["dispatcher_fingerprint"] = recipe["dispatcher_fingerprint"]!.DeepClone(),
                // Synthetic digest only. This fixture does not represent a verified rendered/bound graph.
                ["graph_sha256"] = HashText("synthetic-graph/" + taskId)
            });
        }
        var claim = Clone(availability);
        claim.Remove("revision"); claim.Remove("signature");
        claim["schema"] = Schema; claim["nonce"] = new string('7', 64);
        claim["project_task_id"] = ProjectTaskId; claim["accepted_witness_sha256"] = prior;
        claim["shots"] = rows; RebindMapping(claim);
        return claim;
    }

    private static void CheckGolden(JsonObject expected, byte[] seed, byte[] key)
    {
        SmokeAssert.Equal(GoldenAvailabilitySha, expected["accepted_witness_sha256"]!.GetValue<string>(), "complete prior signed identity golden");
        SmokeAssert.Equal(5912, Raw(Mapping(expected)).Length, "independent mapped ordered shot bytes");
        SmokeAssert.Equal(GoldenMappingSha, expected["shot_mapping_sha256"]!.GetValue<string>(), "independent mapping SHA");
        var payload = Unsigned(expected);
        SmokeAssert.Equal(8325, payload.Length, "independent claim payload byte count");
        SmokeAssert.Equal(GoldenPayloadSha, Hash(payload), "Python and ordinal JSON claim payload golden");
        SmokeAssert.True(payload.AsSpan().StartsWith(Encoding.UTF8.GetBytes(Schema + "\n")), "separate exact claim domain");
        var signed = Sign(expected, seed);
        SmokeAssert.Equal(GoldenSignature, signed["signature"]!.GetValue<string>(), "actual synthetic Ed25519 golden");
        SmokeAssert.True(SignedPayload(Raw(signed)).AsSpan().SequenceEqual(payload), "extract exact unsigned signed payload");
        Verify(signed, expected, key);
        Verify(Encoding.UTF8.GetBytes(signed.ToJsonString(new() { WriteIndented = true })), Raw(expected), key);
        Verify(signed, expected, key, Expiry - 1L);
        Verify(signed, expected, key, Expiry - 30000L);
        foreach (var count in new[] { 1, 36 })
        {
            var bounded = Fixture(seed, count);
            Verify(Sign(bounded, seed), bounded, key);
        }
        var graphChanged = Clone(expected);
        Row(graphChanged)["graph_sha256"] = HashText("synthetic-other-graph");
        RebindMapping(graphChanged);
        SmokeAssert.Equal(GoldenMappingSha, graphChanged["shot_mapping_sha256"]!.GetValue<string>(), "mapping excludes only graph hash");
        SmokeAssert.True(Hash(Unsigned(graphChanged)) != GoldenPayloadSha, "signed claim still binds actual graph field");
    }

    private static void CheckStrictShape(JsonObject expected, byte[] seed, byte[] key)
    {
        (string, Action<JsonObject>)[] invalid = [
            ("other schema", x=>x["schema"]="picotoopet.prepared-director-availability-witness/1"),
            ("other profile", x=>x["producer_profile"]="production.comfyui.v1"),
            ("nonce zero", x=>x["nonce"]=new string('0',64)), ("nonce upper", x=>x["nonce"]=new string('A',64)),
            ("expiry float", x=>x["expires_unix_ms"]=JsonNode.Parse("1798156855000.0")),
            ("expiry exponent", x=>x["expires_unix_ms"]=JsonNode.Parse("1798156855e3")),
            ("expiry string", x=>x["expires_unix_ms"]="1798156855000"), ("expiry bool", x=>x["expires_unix_ms"]=true),
            ("expiry zero", x=>x["expires_unix_ms"]=0), ("expiry negative", x=>x["expires_unix_ms"]=-1),
            ("expiry overflow", x=>x["expires_unix_ms"]=JsonNode.Parse("9223372036854775808")),
            ("expiry beyond DateTimeOffset", x=>x["expires_unix_ms"]=253402300800000L),
            ("nil cap", x=>x["capability_id"]=Guid.Empty.ToString("D")), ("nil approval", x=>x["approval_id"]=Guid.Empty.ToString("D")),
            ("uppercase project UUID", x=>x["project_task_id"]="ABCDEF00-0000-4000-8000-000000000002"),
            ("executor Unicode", x=>x["executor_id"]="worker\u00e9"), ("executor too long", x=>x["executor_id"]=new string('x',121)),
            ("key invalid", x=>x["worker_key_id"]="wk-not-identity"), ("scope zero", x=>x["approval_scope_sha256"]=new string('0',64)),
            ("build zero", x=>x["build_sha256"]=new string('0',64)), ("profile digest zero", x=>x["renderer_contract_sha256"]=new string('0',64)),
            ("runtime zero", x=>x["runtime_manifest_sha256"]=new string('0',64)), ("runtime upper", x=>x["runtime_manifest_sha256"]=new string('A',64)),
            ("revision zero", x=>x["revision_digest"]=new string('0',64)), ("prior witness zero", x=>x["accepted_witness_sha256"]=new string('0',64)),
            ("prior witness short", x=>x["accepted_witness_sha256"]="hash"), ("mapping wrong", x=>x["shot_mapping_sha256"]=new string('2',64)),
            ("mapping zero", x=>x["shot_mapping_sha256"]=new string('0',64)), ("empty shots", x=>x["shots"]=new JsonArray()),
            ("rows object", x=>x["shots"]=new JsonObject()), ("raw revision", x=>x["revision"]=new JsonObject()),
            ("lease token", x=>x["lease_token"]=new string('a',64)), ("attempt authority", x=>x["attempt"]=1),
            ("arbitrary graph", x=>x["graph"]=new JsonObject()), ("endpoint", x=>x["endpoint"]="https://synthetic.invalid"),
            ("signature in unsigned", x=>x["signature"]=new string('1',128))];
        foreach (var (name, mutate) in invalid)
        {
            var x = Clone(expected); mutate(x); Reject(()=>Unsigned(x), name);
        }
        // Correct the mapping hash after every invalid row mutation. Rejection cannot be attributed only
        // to stale mapping bytes: it must enforce exact row types, field sets, ordinal and uniqueness.
        (string, Action<JsonObject>)[] badRows = [
            ("nil shot UUID", x=>Row(x)["shot_task_id"]=Guid.Empty.ToString("D")),
            ("shot equals project UUID", x=>Row(x)["shot_task_id"]=ProjectTaskId),
            ("duplicate shot UUID", x=>Row(x,1)["shot_task_id"]=Row(x)["shot_task_id"]!.DeepClone()),
            ("duplicate casefold shot id", x=>Row(x,1)["shot_id"]="q01"),
            ("duplicate request", x=>Row(x,1)["request_id"]=Row(x)["request_id"]!.DeepClone()),
            ("duplicate recipe SHA", x=>Row(x,1)["recipe_sha256"]=Row(x)["recipe_sha256"]!.DeepClone()),
            ("duplicate fingerprint", x=>Row(x,1)["dispatcher_fingerprint"]=Row(x)["dispatcher_fingerprint"]!.DeepClone()),
            ("duplicate graph SHA", x=>Row(x,1)["graph_sha256"]=Row(x)["graph_sha256"]!.DeepClone()),
            ("shot id invalid", x=>Row(x)["shot_id"]="_bad"), ("request upper", x=>Row(x)["request_id"]="SYNTHETIC"),
            ("ordinal zero", x=>Row(x)["ordinal"]=0), ("ordinal gap", x=>Row(x)["ordinal"]=2),
            ("ordinal float", x=>Row(x)["ordinal"]=JsonNode.Parse("1.0")), ("ordinal bool", x=>Row(x)["ordinal"]=true),
            ("ordinal string", x=>Row(x)["ordinal"]="1"), ("recipe zero", x=>Row(x)["recipe_sha256"]=new string('0',64)),
            ("fingerprint zero", x=>Row(x)["dispatcher_fingerprint"]=new string('0',64)),
            ("graph zero", x=>Row(x)["graph_sha256"]=new string('0',64)), ("graph upper", x=>Row(x)["graph_sha256"]=new string('A',64)),
            ("graph short", x=>Row(x)["graph_sha256"]="hash"), ("path field", x=>Row(x)["path"]="C:/synthetic/example"),
            ("missing role identity", x=>Row(x).Remove("request_id")),
            ("reordered rows", x=>{var a=Rows(x);var first=a[0]!.DeepClone();a.RemoveAt(0);a.Add(first);})];
        foreach (var (name, mutate) in badRows)
        {
            var x = Clone(expected); mutate(x); RebindMapping(x); Reject(()=>Unsigned(x), name);
        }
        var tooMany = Fixture(seed, 36);
        var extra = Clone(Row(tooMany,35)); extra["ordinal"] = 37;
        extra["shot_task_id"] = "20000000-0000-4000-8000-000000000099";
        extra["shot_id"] = "Q37"; extra["request_id"] = "synthetic-extra-r1";
        extra["recipe_sha256"] = HashText("recipe-extra"); extra["dispatcher_fingerprint"] = HashText("fingerprint-extra");
        extra["graph_sha256"] = HashText("graph-extra"); Rows(tooMany).Add(extra); RebindMapping(tooMany);
        Reject(()=>Unsigned(tooMany), "37 complete unique rows exceed bound");

        var raw = Encoding.UTF8.GetString(Raw(expected));
        foreach (var malformed in new[] {
            Encoding.UTF8.GetBytes(raw.Replace("\"expires_unix_ms\":1798156855000","\"expires_unix_ms\":1798156855000,\"expires_unix_ms\":1798156855000",StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(raw.Replace("\"ordinal\":1,","\"ordinal\":1,\"ordinal\":1,",StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(raw+new string(' ',64<<10)), new byte[]{0xff}, Encoding.UTF8.GetBytes("{} {}"), Encoding.UTF8.GetBytes("[]") })
            Reject(()=>Unsigned(malformed), "strict raw duplicate/size/UTF8/object");
        var signed = Sign(expected, seed);
        var missing = Clone(signed); missing.Remove("signature"); Reject(()=>SignedPayload(Raw(missing)), "required signed sig");
        foreach(var sig in new[] {"",new string('0',128),new string('A',128),new string('a',127),new string('g',128)})
        {
            var x=Clone(signed);x["signature"]=sig;Reject(()=>SignedPayload(Raw(x)), "signature exact shape");
        }
        var signedText = Encoding.UTF8.GetString(Raw(signed));
        Reject(()=>SignedPayload(Encoding.UTF8.GetBytes(signedText.Replace("\"signature\":","\"signature\":\""+GoldenSignature+"\",\"signature\":",StringComparison.Ordinal))), "duplicate signature");
        Reject(()=>Verify(signed,signed,key), "expected challenge unsigned only");
        Reject(()=>Verify(signed,expected,key,Expiry), "expired equality");
        Reject(()=>Verify(signed,expected,key,Expiry+1L), "expired past");
        Reject(()=>Verify(signed,expected,key,Expiry-30001L), "too far future");
        Reject(()=>Verify(signed,expected,key,0), "invalid now");
        Reject(()=>Verify(signed,expected,key,253402300800000L), "now outside range");
    }

    private static void CheckMismatches(JsonObject expected, byte[] seed, byte[] key)
    {
        var signed = Sign(expected,seed); var payload = Unsigned(expected);
        var wrongDomain = Encoding.UTF8.GetBytes("picotoopet.prepared-director-availability-witness/1\n")
            .Concat(payload.AsSpan(Encoding.UTF8.GetByteCount(Schema+"\n")).ToArray()).ToArray();
        Reject(()=>Verify(Sign(expected,seed,wrongDomain),expected,key), "prior availability domain distinct");
        var tampered=Clone(signed);tampered["signature"]="a"+GoldenSignature[1..];
        Reject(()=>Verify(tampered,expected,key), "valid-shaped signature tamper");
        var wrongKey=(byte[])key.Clone();wrongKey[0]^=1;
        Reject(()=>Verify(signed,expected,wrongKey), "wrong registered public key");
        Reject(()=>Verify(signed,expected,[],Now), "missing key");
        Reject(()=>Verify(signed,expected,new byte[32],Now), "zero key");
        Action<JsonObject>[] changes = [
            x=>x["nonce"]=new string('6',64), x=>x["expires_unix_ms"]=Expiry+1,
            x=>x["approval_id"]="10000000-0000-4000-8000-000000000009", x=>x["capability_id"]="10000000-0000-4000-8000-000000000008",
            x=>x["approval_scope_sha256"]=new string('8',64), x=>x["build_sha256"]=new string('7',64),
            x=>x["renderer_contract_sha256"]=new string('8',64), x=>x["runtime_manifest_sha256"]=new string('9',64),
            x=>x["executor_id"]="other-synthetic-worker", x=>x["accepted_witness_sha256"]=HashText("other-accepted-witness"),
            x=>x["revision_digest"]=HashText("other-revision"), x=>x["project_task_id"]="20000000-0000-4000-8000-000000000090",
            x=>Row(x)["shot_id"]="Q99", x=>Row(x)["request_id"]="synthetic-other-request",
            x=>Row(x)["recipe_sha256"]=HashText("other-recipe"), x=>Row(x)["dispatcher_fingerprint"]=HashText("other-fingerprint"),
            x=>Row(x)["graph_sha256"]=HashText("other-graph"),
            x=>{const string task="20000000-0000-4000-8000-000000000099";Row(x)["shot_task_id"]=task;Row(x)["graph_sha256"]=HashText("synthetic-graph/"+task);}];
        foreach (var mutate in changes)
        {
            var x=Clone(expected);mutate(x);RebindMapping(x);
            var proof=Sign(x,seed);var changedPayload=Unsigned(x);
            SmokeAssert.True(Ed25519.Verify(Convert.FromHexString(proof["signature"]!.GetValue<string>()),0,key,0,changedPayload,0,changedPayload.Length), "altered claim actually signed");
            Reject(()=>Verify(proof,expected,key), "valid altered signed expected claim mismatch");
        }
        var otherId=Clone(expected);otherId["worker_key_id"]="wk-"+new string('b',40);
        Reject(()=>Verify(Sign(otherId,seed),otherId,key), "key ID derives from actual registered pub");
    }
}
