using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Pure synthetic public RFC8032 first-shot reservation wire examples. No lease, key, signer, renderer or endpoint.</summary>
internal static class PreparedDirectorReservationWitnessSmokeTests
{
    private const string Schema = "picotoopet.prepared-director-reservation-witness/1";
    private const long ClaimTime = 1798156845000L;
    private const long Now = ClaimTime + 1000L;
    private const long Expiry = 1798156856000L;
    private const string PublicKey = "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a";
    private const string ClaimSha = "c7b3f6cb23535ae5218e39b62a831dbcfa76128fc2f1c0f6119eccc66e923431";
    private const string LeaseSha = "e8d3888d051acfe7b24a5db38dc28dd60d057d00148162e56a9f8073578b74ba";
    private const string TokenSha = "b6014ac4130be89cbfa3f14daba903aadb0910531ecf3f783ca92e377f2b3287";
    private const string GoldenPayloadSha = "588b5ed8b7c351f1d05418f99692c8101fb6a6361c4ffff7297dc792e6c43daf";
    private const string GoldenSignature = "d9f95611bf7c48398958ef2fe88a9d257b815a1d20f52b38d96de71625e6d81537214919199172f0abc2132b1c618725d766817c66fb83f7d72c6a7351b57006";
    private const string GoldenSignedSha = "61367748c2c4ef22558480853a75db3f761d4e082a75a40676bafdbfc09f0559";
    private static readonly string[] ExecutionIds = ["project_task_id","shot_task_id","lease_id","project_attempt_id","run_id"];
    private static readonly string[] DigestFields = [
        "nonce","revision_digest","approval_scope_sha256","build_sha256","renderer_contract_sha256","runtime_manifest_sha256",
        "accepted_witness_sha256","shot_mapping_sha256","claim_witness_sha256","lease_receipt_sha256","lease_token_sha256",
        "recipe_sha256","dispatcher_fingerprint","graph_sha256"];
    private static MethodInfo? _unsigned;
    private static MethodInfo? _signed;
    private static MethodInfo? _verify;

    internal static void Run()
    {
        var type=typeof(ProductionExecutionService).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReservationWitnessEncoding");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_RESERVATION_RED: codec absent");
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
        _unsigned=type!.GetMethod("UnsignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_RESERVATION_RED: unsigned absent");
        _signed=type.GetMethod("SignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_RESERVATION_RED: signed absent");
        _verify=type.GetMethod("VerifyExact",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_RESERVATION_RED: verifier absent");
        // Known PUBLIC RFC8032 test vector, never a real workstation key or actual lease token.
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        try
        {
            var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
            SmokeAssert.Equal(PublicKey,Convert.ToHexStringLower(key),"public synthetic key");
            var expected=Fixture(seed);
            CheckGolden(expected,seed,key);
            CheckStrictShape(expected,seed,key);
            CheckMismatches(expected,seed,key);
        }
        finally{CryptographicOperations.ZeroMemory(seed);}
    }

    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static string Hash(byte[] value)=>Convert.ToHexStringLower(SHA256.HashData(value));
    private static string HashText(string value)=>Hash(Encoding.UTF8.GetBytes(value));
    private static JsonObject Clone(JsonObject value)=>value.DeepClone().AsObject();
    private static byte[] Unsigned(byte[] raw)=>(byte[])_unsigned!.Invoke(null,[raw])!;
    private static byte[] Unsigned(JsonObject value)=>Unsigned(Raw(value));
    private static byte[] SignedPayload(byte[] raw)=>(byte[])_signed!.Invoke(null,[raw])!;
    private static void Verify(byte[] signed,byte[] expected,byte[] key,long now=Now)=>_verify!.Invoke(null,[signed,expected,key,now]);
    private static void Verify(JsonObject signed,JsonObject expected,byte[] key,long now=Now)=>Verify(Raw(signed),Raw(expected),key,now);
    private static void Reject(Action action,string test)
    {
        try{action();}
        catch(TargetInvocationException error) when(error.InnerException is InvalidDataException){return;}
        throw new InvalidOperationException("Reservation codec admitted invalid evidence: "+test);
    }
    private static string Signature(byte[] payload,byte[] seed)
    {
        var signature=new byte[64];Ed25519.Sign(seed,0,payload,0,payload.Length,signature,0);
        return Convert.ToHexStringLower(signature);
    }
    private static JsonObject Sign(JsonObject unsigned,byte[] seed,byte[]? alternate=null)
    {
        var result=Clone(unsigned);result["signature"]=Signature(alternate??Unsigned(unsigned),seed);return result;
    }

    internal static JsonObject Fixture(byte[] seed)
    {
        // Real prior pure claim codec constructs public-synthetic claim bytes; its complete signed
        // canonical envelope, not its domain-prefixed unsigned payload hash, identifies accepted history.
        var claim=PreparedDirectorClaimWitnessSmokeTests.Fixture(seed);
        var signedClaim=Clone(claim);
        signedClaim["signature"]=Signature(PreparedDirectorClaimWitnessEncoding.UnsignedPayload(Raw(claim)),seed);
        var actualClaimSha=Hash(Raw(signedClaim));
        SmokeAssert.Equal(ClaimSha,actualClaimSha,"synthetic complete signed prior claim");
        var lease=new JsonObject{["schema"]="picotoopet.prepared-director-project-lease/1"};
        foreach(var field in new[]{"project_task_id","revision_digest","approval_id","approval_scope_sha256","capability_id",
            "worker_key_id","executor_id","accepted_witness_sha256","shot_mapping_sha256"})
            lease[field]=claim[field]!.DeepClone();
        lease["claim_witness_sha256"]=actualClaimSha;
        lease["lease_id"]="30000000-0000-4000-8000-000000000001";
        lease["attempt_id"]="30000000-0000-4000-8000-000000000002";
        lease["lease_token_sha256"]=HashText(new string('8',64));
        lease["claimed_at_unix_ms"]=ClaimTime;
        lease["lease_expires_unix_ms"]=ClaimTime+120000L;
        SmokeAssert.Equal(TokenSha,lease["lease_token_sha256"]!.GetValue<string>(),"synthetic token hash only");
        var leaseBytes=Raw(lease);
        SmokeAssert.Equal(1032,leaseBytes.Length,"independent previous immutable lease receipt bytes");
        SmokeAssert.Equal(LeaseSha,Hash(leaseBytes),"independent lease receipt SHA");

        var result=Clone(claim);
        var first=result["shots"]![0]!.DeepClone().AsObject();
        result.Remove("shots");
        result["schema"]=Schema;result["nonce"]=new string('6',64);result["expires_unix_ms"]=Expiry;
        result["claim_witness_sha256"]=actualClaimSha;
        result["lease_receipt_sha256"]=Hash(leaseBytes);
        result["lease_id"]=lease["lease_id"]!.DeepClone();
        result["project_attempt_id"]=lease["attempt_id"]!.DeepClone();
        result["lease_token_sha256"]=lease["lease_token_sha256"]!.DeepClone();
        foreach(var field in first)result[field.Key]=field.Value!.DeepClone();
        result["frames"]=49;result["shot_attempt"]=1;
        result["run_id"]="30000000-0000-4000-8000-000000000003";
        return result;
    }

    private static void CheckGolden(JsonObject expected,byte[] seed,byte[] key)
    {
        var payload=Unsigned(expected);
        SmokeAssert.Equal(2002,payload.Length,"cross-language exact one-shot payload length");
        SmokeAssert.Equal(GoldenPayloadSha,Hash(payload),"cross-language reservation payload SHA");
        SmokeAssert.True(payload.AsSpan().StartsWith(Encoding.UTF8.GetBytes(Schema+"\n")),"distinct reservation domain");
        var signed=Sign(expected,seed);
        SmokeAssert.Equal(GoldenSignature,signed["signature"]!.GetValue<string>(),"actual synthetic Ed25519 signature");
        SmokeAssert.Equal(GoldenSignedSha,Hash(Raw(signed)),"complete signed canonical envelope SHA");
        SmokeAssert.True(SignedPayload(Raw(signed)).AsSpan().SequenceEqual(payload),"extract exact unsigned signed payload");
        Verify(signed,expected,key);
        Verify(Encoding.UTF8.GetBytes(signed.ToJsonString(new(){WriteIndented=true})),Raw(expected),key);
        Verify(signed,expected,key,Expiry-1L);Verify(signed,expected,key,Expiry-30000L);
        // Pure fixture shape boundary, NOT a claim that any alternate measured recipe was authorized.
        foreach(var frames in new[]{49,65,97,121})
        {
            var variant=Clone(expected);variant["frames"]=frames;
            Verify(Sign(variant,seed),variant,key);
        }
    }

    private static void CheckStrictShape(JsonObject expected,byte[] seed,byte[] key)
    {
        (string,Action<JsonObject>)[] invalid=[
            ("prior claim schema",x=>x["schema"]="picotoopet.prepared-director-claim-witness/1"),
            ("other profile",x=>x["producer_profile"]="production.comfyui.v1"),
            ("expiry zero",x=>x["expires_unix_ms"]=0),("expiry negative",x=>x["expires_unix_ms"]=-1),
            ("expiry overflow",x=>x["expires_unix_ms"]=JsonNode.Parse("9223372036854775808")),
            ("expiry beyond DateTimeOffset",x=>x["expires_unix_ms"]=253402300800000L),
            ("expiry float",x=>x["expires_unix_ms"]=JsonNode.Parse("1798156856000.0")),
            ("expiry exponent",x=>x["expires_unix_ms"]=JsonNode.Parse("1798156856e3")),
            ("expiry bool",x=>x["expires_unix_ms"]=true),("expiry string",x=>x["expires_unix_ms"]="1798156856000"),
            ("invalid executor",x=>x["executor_id"]="worker\u00e9"),("long executor",x=>x["executor_id"]=new string('x',121)),
            ("key invalid",x=>x["worker_key_id"]="wk-not-identity"),("nil cap",x=>x["capability_id"]=Guid.Empty.ToString("D")),
            ("uppercase approval",x=>x["approval_id"]="ABCDEF00-0000-4000-8000-000000000002"),
            ("ordinal zero",x=>x["ordinal"]=0),("ordinal huge",x=>x["ordinal"]=37),
            ("ordinal bool",x=>x["ordinal"]=true),("ordinal float",x=>x["ordinal"]=JsonNode.Parse("1.0")),("ordinal string",x=>x["ordinal"]="1"),
            ("shot invalid",x=>x["shot_id"]="_bad"),("request upper",x=>x["request_id"]="SYNTHETIC"),
            ("frames unknown",x=>x["frames"]=120),("frames zero",x=>x["frames"]=0),("frames bool",x=>x["frames"]=true),
            ("frames float",x=>x["frames"]=JsonNode.Parse("49.0")),("frames string",x=>x["frames"]="49"),
            ("attempt2 excluded",x=>x["shot_attempt"]=2),("attempt zero",x=>x["shot_attempt"]=0),
            ("attempt bool",x=>x["shot_attempt"]=true),("attempt float",x=>x["shot_attempt"]=JsonNode.Parse("1.0")),
            ("attempt string",x=>x["shot_attempt"]="1"),("token raw excluded",x=>x["lease_token"]=new string('8',64)),
            ("arbitrary graph",x=>x["graph"]=new JsonObject()),("arbitrary path",x=>x["output_path"]="C:/synthetic/example"),
            ("old plural shots",x=>x["shots"]=new JsonArray()),("reservation issued field",x=>x["reservation_id"]=Guid.Empty.ToString("D")),
            ("prior failure excluded",x=>x["previous_terminal_receipt_sha256"]=new string('a',64)),
            ("prompt not yet issued",x=>x["prompt_id"]=Guid.Empty.ToString("D")),("signature in unsigned",x=>x["signature"]=new string('1',128))];
        foreach(var (name,mutate) in invalid){var x=Clone(expected);mutate(x);Reject(()=>Unsigned(x),name);}
        foreach(var field in DigestFields)
        {
            foreach(var bad in new[]{new string('0',64),new string('A',64),"short",new string('g',64)})
            {var x=Clone(expected);x[field]=bad;Reject(()=>Unsigned(x),"strict digest "+field);}
        }
        foreach(var field in ExecutionIds)
        {
            foreach(var bad in new[]{Guid.Empty.ToString("D"),"ABCDEF00-0000-4000-8000-000000000002","malformed"})
            {var x=Clone(expected);x[field]=bad;Reject(()=>Unsigned(x),"strict execution UUID "+field);}
        }
        for(var i=0;i<ExecutionIds.Length;i++)
            for(var j=i+1;j<ExecutionIds.Length;j++)
            {var x=Clone(expected);x[ExecutionIds[j]]=x[ExecutionIds[i]]!.DeepClone();Reject(()=>Unsigned(x),"pairwise distinct execution IDs");}
        var without=Clone(expected);without.Remove("graph_sha256");Reject(()=>Unsigned(without),"missing exact graph field");
        var raw=Encoding.UTF8.GetString(Raw(expected));
        foreach(var bad in new[]{
            Encoding.UTF8.GetBytes(raw.Replace("\"shot_attempt\":1","\"shot_attempt\":1,\"shot_attempt\":1",StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(raw.Replace("\"nonce\":","\"nonce\":\""+new string('6',64)+"\",\"nonce\":",StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(raw+new string(' ',64<<10)),new byte[]{0xff},Encoding.UTF8.GetBytes("{} {}"),Encoding.UTF8.GetBytes("[]")})
            Reject(()=>Unsigned(bad),"strict raw duplicate/size/UTF8/object");
        var signed=Sign(expected,seed);
        foreach(var sig in new[]{"",new string('0',128),new string('A',128),new string('a',127),new string('g',128)})
        {var x=Clone(signed);x["signature"]=sig;Reject(()=>SignedPayload(Raw(x)),"strict signed signature shape");}
        var missing=Clone(signed);missing.Remove("signature");Reject(()=>SignedPayload(Raw(missing)),"required signed signature");
        var text=Encoding.UTF8.GetString(Raw(signed));
        Reject(()=>SignedPayload(Encoding.UTF8.GetBytes(text.Replace("\"signature\":","\"signature\":\""+GoldenSignature+"\",\"signature\":",StringComparison.Ordinal))),"duplicate signed signature");
        Reject(()=>Verify(signed,signed,key),"expected strictly unsigned");
        Reject(()=>Verify(signed,expected,key,Expiry),"expired equal");
        Reject(()=>Verify(signed,expected,key,Expiry+1),"expired past");
        Reject(()=>Verify(signed,expected,key,Expiry-30001L),"future beyond TTL");
        Reject(()=>Verify(signed,expected,key,0),"invalid now");
        Reject(()=>Verify(signed,expected,key,253402300800000L),"now beyond DateTimeOffset");
    }

    private static void CheckMismatches(JsonObject expected,byte[] seed,byte[] key)
    {
        var signed=Sign(expected,seed);var payload=Unsigned(expected);
        var wrongDomain=Encoding.UTF8.GetBytes("picotoopet.prepared-director-claim-witness/1\n")
            .Concat(payload.AsSpan(Encoding.UTF8.GetByteCount(Schema+"\n")).ToArray()).ToArray();
        Reject(()=>Verify(Sign(expected,seed,wrongDomain),expected,key),"distinct prior claim domain");
        var tampered=Clone(signed);tampered["signature"]="a"+GoldenSignature[1..];
        Reject(()=>Verify(tampered,expected,key),"valid-shaped signature tamper");
        var wrongKey=(byte[])key.Clone();wrongKey[0]^=1;
        Reject(()=>Verify(signed,expected,wrongKey),"wrong registered key");
        Reject(()=>Verify(signed,expected,[]),"missing key");Reject(()=>Verify(signed,expected,new byte[32]),"zero key");
        foreach(var field in DigestFields)
        {
            var x=Clone(expected);x[field]=HashText("different-synthetic-"+field);
            CheckAltered(expected,x,seed,key);
        }
        foreach(var field in ExecutionIds)
        {
            var x=Clone(expected);x[field]="40000000-0000-4000-8000-000000000099";
            CheckAltered(expected,x,seed,key);
        }
        Action<JsonObject>[] changes=[
            x=>x["approval_id"]="10000000-0000-4000-8000-000000000009",
            x=>x["capability_id"]="10000000-0000-4000-8000-000000000008",
            x=>x["executor_id"]="other-synthetic-worker",x=>x["expires_unix_ms"]=Expiry+1,
            x=>x["shot_id"]="Q99",x=>x["ordinal"]=2,x=>x["request_id"]="synthetic-other-request",x=>x["frames"]=65];
        foreach(var mutate in changes){var x=Clone(expected);mutate(x);CheckAltered(expected,x,seed,key);}
        var other=Clone(expected);other["worker_key_id"]="wk-"+new string('b',40);
        Reject(()=>Verify(Sign(other,seed),other,key),"derived key ID must equal registered public identity");
    }
    private static void CheckAltered(JsonObject expected,JsonObject changed,byte[] seed,byte[] key)
    {
        var proof=Sign(changed,seed);var payload=Unsigned(changed);
        SmokeAssert.True(Ed25519.Verify(Convert.FromHexString(proof["signature"]!.GetValue<string>()),0,key,0,payload,0,payload.Length),"different reservation genuinely signed");
        Reject(()=>Verify(proof,expected,key),"actually signed altered expected reservation mismatch");
    }
}
