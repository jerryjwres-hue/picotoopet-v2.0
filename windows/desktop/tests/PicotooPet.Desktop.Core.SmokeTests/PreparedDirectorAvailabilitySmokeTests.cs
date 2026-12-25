using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Only public synthetic RFC8032 seed and fixed reviewed metadata; no protected signer or live authority.</summary>
internal static class PreparedDirectorAvailabilitySmokeTests
{
    private const string Schema="picotoopet.prepared-director-availability-witness/1";
    private const long Expiry=1798156855000L;
    private const long Now=Expiry-10000L;
    private const string PublicKey="d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a";
    private const string KeyId="wk-21fe31dfa154a261626bf854046fd2271b7bed4b";
    private const string GoldenSha="3a2ff8cb097173816cc0bb3bf430d76d60d4979743836074abc2c7fa0ce7b2d2";
    private const string GoldenSignature="f2ba41f2d45aaa07c3a70cbf48c92a34b0faa4c8841fa7575752face902388383bd38aed1e3cc775054b552aac5fe91438c91de531f355357e8442d145a93900";
    private static MethodInfo? _unsigned;
    private static MethodInfo? _signed;
    private static MethodInfo? _verify;

    internal static void Run()
    {
        var type=typeof(ProductionExecutionService).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorAvailabilityWitnessEncoding");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_AVAILABILITY_RED: codec absent");
        const BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
        _unsigned=type!.GetMethod("UnsignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_AVAILABILITY_RED: unsigned absent");
        _signed=type.GetMethod("SignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_AVAILABILITY_RED: signed absent");
        _verify=type.GetMethod("VerifyExact",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_AVAILABILITY_RED: verifier absent");
        // RFC8032 public test seed ONLY; not a private workstation key, no file or protected key read.
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        try
        {
            var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
            SmokeAssert.Equal(PublicKey,Convert.ToHexStringLower(key),"public synthetic RFC key");
            CheckGolden(seed,key);
            CheckStrictShape(seed,key);
            CheckMismatches(seed,key);
        }
        finally {CryptographicOperations.ZeroMemory(seed);}
    }

    private static byte[] Raw(JsonNode node)=>CanonicalJson.Serialize(node);
    private static string Hash(byte[] value)=>Convert.ToHexStringLower(SHA256.HashData(value));
    private static byte[] Unsigned(byte[] raw)=>(byte[])_unsigned!.Invoke(null,[raw])!;
    private static byte[] Unsigned(JsonObject raw)=>Unsigned(Raw(raw));
    private static byte[] SignedPayload(byte[] raw)=>(byte[])_signed!.Invoke(null,[raw])!;
    private static void Verify(byte[] signed,byte[] expected,byte[] key,long now=Now)=>_verify!.Invoke(null,[signed,expected,key,now]);
    private static void Verify(JsonObject signed,JsonObject expected,byte[] key,long now=Now)=>Verify(Raw(signed),Raw(expected),key,now);
    private static void Reject(Action action,string test)
    {
        try{action();}catch(TargetInvocationException e) when(e.InnerException is InvalidDataException){return;}
        throw new InvalidOperationException("Availability codec accepted invalid proof: "+test);
    }

    internal static JsonObject Fixture()
    {
        var revision=PreparedDirectorNativeSmokeTests.Revision(19);
        var digest=Hash(Raw(revision));
        SmokeAssert.Equal("148fddacdf5a232a32124cff02726c4ff03773b8963edca48408c86782e57d01",digest,"same independent prepared revision");
        return new JsonObject{
            ["schema"]=Schema,["nonce"]=new string('1',64),["expires_unix_ms"]=Expiry,
            ["capability_id"]="10000000-0000-4000-8000-000000000001",["approval_id"]="10000000-0000-4000-8000-000000000002",
            ["approval_scope_sha256"]=new string('2',64),["worker_key_id"]=KeyId,["executor_id"]="windows-synthetic-r9",
            ["producer_profile"]="production.prepared-director-comfyui.v1",["build_sha256"]=new string('3',64),
            ["renderer_contract_sha256"]=new string('4',64),["runtime_manifest_sha256"]=new string('5',64),
            ["revision_digest"]=digest,["revision"]=revision};
    }
    private static JsonObject Signed(JsonObject unsigned,byte[] seed,byte[]? alternativePayload=null)
    {
        var payload=alternativePayload??Unsigned(unsigned);var signature=new byte[64];Ed25519.Sign(seed,0,payload,0,payload.Length,signature,0);
        var result=unsigned.DeepClone().AsObject();result["signature"]=Convert.ToHexStringLower(signature);return result;
    }
    private static void CheckGolden(byte[] seed,byte[] key)
    {
        var expected=Fixture();var payload=Unsigned(expected);
        SmokeAssert.Equal(13356,payload.Length,"exact Python witness payload bytes");
        SmokeAssert.Equal(GoldenSha,Hash(payload),"independent Python payload SHA");
        SmokeAssert.True(payload.AsSpan().StartsWith(Encoding.UTF8.GetBytes(Schema+"\n")),"distinct exact signature domain");
        var signed=Signed(expected,seed);
        SmokeAssert.Equal(GoldenSignature,signed["signature"]!.GetValue<string>(),"actual synthetic Ed25519 golden signature");
        SmokeAssert.True(SignedPayload(Raw(signed)).AsSpan().SequenceEqual(payload),"exact unsigned canonical bytes from signed proof");
        Verify(signed,expected,key);
        Verify(Encoding.UTF8.GetBytes(signed.ToJsonString(new() {WriteIndented=true})),Raw(expected),key);
        Verify(signed,expected,key,Expiry-30000L); // exactly the Core nonce horizon
        // Python strict JSON canonicalizes lexical -0 to 0; no double or signed seed conversion.
        var zero=Fixture();var rev=zero["revision"]!.AsObject();rev["shots"]![0]!["recipe"]!["seed"]=0UL;zero["revision_digest"]=Hash(Raw(rev));
        var canonical=Unsigned(zero);var minusZero=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Raw(zero))
            .Replace("\"seed\":0","\"seed\":-0",StringComparison.Ordinal).Replace("\"start_frame\":0","\"start_frame\":-0",StringComparison.Ordinal));
        SmokeAssert.True(Unsigned(minusZero).AsSpan().SequenceEqual(canonical),"nested negative-zero typed canonical parity");
        var signedZero=Signed(zero,seed);var signedMinus=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Raw(signedZero))
            .Replace("\"seed\":0","\"seed\":-0",StringComparison.Ordinal).Replace("\"start_frame\":0","\"start_frame\":-0",StringComparison.Ordinal));
        Verify(signedMinus,Raw(zero),key);
    }
    private static void CheckStrictShape(byte[] seed,byte[] key)
    {
        (string,Action<JsonObject>)[] mutations=[
            ("wrong schema",x=>x["schema"]="production.worker_witness.v1"),("wrong profile",x=>x["producer_profile"]="production.comfyui.v1"),
            ("nonce zero",x=>x["nonce"]=new string('0',64)),("nonce uppercase",x=>x["nonce"]=new string('A',64)),("nonce length",x=>x["nonce"]="a"),
            ("expiry zero",x=>x["expires_unix_ms"]=0),("expiry negative",x=>x["expires_unix_ms"]=-1),("expiry beyond DateTimeOffset",x=>x["expires_unix_ms"]=253402300800000L),
            ("expiry overflow",x=>x["expires_unix_ms"]=JsonNode.Parse("9223372036854775808")),("expiry float",x=>x["expires_unix_ms"]=JsonNode.Parse("1798156855000.0")),
            ("expiry exponent",x=>x["expires_unix_ms"]=JsonNode.Parse("1798156855e3")),("expiry bool",x=>x["expires_unix_ms"]=true),("expiry string",x=>x["expires_unix_ms"]="1798156855000"),
            ("nil cap",x=>x["capability_id"]=Guid.Empty.ToString("D")),("noncanonical approval",x=>x["approval_id"]="ABCDEF00-0000-4000-8000-000000000002"),
            ("scope zero",x=>x["approval_scope_sha256"]=new string('0',64)),("build zero",x=>x["build_sha256"]=new string('0',64)),
            ("renderer zero",x=>x["renderer_contract_sha256"]=new string('0',64)),("runtime zero",x=>x["runtime_manifest_sha256"]=new string('0',64)),
            ("digest uppercase",x=>x["runtime_manifest_sha256"]=new string('A',64)),("runtime digest short",x=>x["runtime_manifest_sha256"]="sha"),
            ("bad worker key",x=>x["worker_key_id"]="wk-not-identity"),("nonASCII executor",x=>x["executor_id"]="worker\u00e9"),("executor too long",x=>x["executor_id"]=new string('x',121)),
            ("revision digest mismatch",x=>x["revision_digest"]=new string('6',64)),("revision added path",x=>x["revision"]!["source_path"]="C:/synthetic/example.json"),
            ("invalid role",x=>x["revision"]!["shots"]![0]!["recipe"]!["materials"]![0]!["role"]="voice"),
            ("nested seed overflow",x=>x["revision"]!["shots"]![0]!["recipe"]!["seed"]=JsonNode.Parse("18446744073709551616")),
            ("unexpected endpoint",x=>x["endpoint"]="https://synthetic.invalid"),("unexpected graph",x=>x["graph_sha256"]=new string('a',64)),
            ("unexpected consent",x=>x["approved"]=true),("dummy signature in unsigned",x=>x["signature"]=new string('1',128))];
        foreach(var (name,mutate) in mutations){var x=Fixture();mutate(x);Reject(()=>Unsigned(x),name);}
        var fixture=Fixture();var raw=Encoding.UTF8.GetString(Raw(fixture));
        var needle="\"revision\":{";
        foreach(var bad in new[]{
            Encoding.UTF8.GetBytes(raw.Replace("\"expires_unix_ms\":1798156855000","\"expires_unix_ms\":1798156855000,\"expires_unix_ms\":1798156855000",StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(raw.Replace("\"role\":\"guide\"","\"role\":\"guide\",\"role\":\"guide\"",StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(raw.Replace(needle,needle+new string(' ',128<<10),StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(raw+new string(' ',160<<10)),new byte[]{0xff},Encoding.UTF8.GetBytes("{} {}"),Encoding.UTF8.GetBytes("[]")})
            Reject(()=>Unsigned(bad),"strict raw duplicate/bound/encoding");
        var signed=Signed(fixture,seed);
        foreach(var value in new[]{"",new string('0',128),new string('A',128),new string('a',127),new string('g',128)})
        {var x=signed.DeepClone().AsObject();x["signature"]=value;Reject(()=>SignedPayload(Raw(x)),"strict signature shape");}
        var missing=signed.DeepClone().AsObject();missing.Remove("signature");Reject(()=>SignedPayload(Raw(missing)),"signature required on signed envelope");
        var text=Encoding.UTF8.GetString(Raw(signed));var duplicate=text.Replace("\"signature\":", "\"signature\":\""+GoldenSignature+"\",\"signature\":",StringComparison.Ordinal);
        Reject(()=>SignedPayload(Encoding.UTF8.GetBytes(duplicate)),"duplicate signed signature");
        Reject(()=>Verify(signed,signed,key),"expected challenge is exact unsigned metadata");
        Reject(()=>Verify(signed,fixture,key,Expiry),"expiry equality");
        Reject(()=>Verify(signed,fixture,key,Expiry-30001L),"expiry beyond thirty seconds");
        Reject(()=>Verify(signed,fixture,key,0L),"bad now zero");
        Reject(()=>Verify(signed,fixture,key,253402300800000L),"bad now outside DateTimeOffset");
    }
    private static void CheckMismatches(byte[] seed,byte[] key)
    {
        var fixture=Fixture();var signed=Signed(fixture,seed);var payload=Unsigned(fixture);
        var wrongDomain=Encoding.UTF8.GetBytes("picotoopet.production.worker_witness.v1\n").Concat(payload.AsSpan(Encoding.UTF8.GetByteCount(Schema+"\n")).ToArray()).ToArray();
        Reject(()=>Verify(Signed(fixture,seed,wrongDomain),fixture,key),"other signature domain cannot be used");
        var tampered=signed.DeepClone().AsObject();tampered["signature"]="e"+GoldenSignature[1..];
        Reject(()=>Verify(tampered,fixture,key),"valid-shaped signature tamper");
        var wrongKey=(byte[])key.Clone();wrongKey[0]^=1;Reject(()=>Verify(signed,fixture,wrongKey),"wrong registered public key");
        Reject(()=>Verify(signed,fixture,[]),"missing registered public key");Reject(()=>Verify(signed,fixture,new byte[32]),"zero registered public key");
        // Even an actually valid signature over different facts must fail an independently expected challenge.
        Action<JsonObject>[] changes=[
            x=>x["nonce"]=new string('6',64),x=>x["capability_id"]="10000000-0000-4000-8000-000000000007",
            x=>x["approval_id"]="10000000-0000-4000-8000-000000000008",x=>x["approval_scope_sha256"]=new string('7',64),
            x=>x["executor_id"]="different-synthetic-worker",x=>x["build_sha256"]=new string('7',64),
            x=>x["renderer_contract_sha256"]=new string('8',64),x=>x["runtime_manifest_sha256"]=new string('9',64),
            x=>x["expires_unix_ms"]=Expiry+1,
            x=>{var r=x["revision"]!.AsObject();r["shots"]![0]!["recipe"]!["seed"]=ulong.MaxValue-1;x["revision_digest"]=Hash(Raw(r));},
            x=>{var r=x["revision"]!.AsObject();r["shots"]![0]!["recipe"]!["materials"]![0]!["sha256"]=new string('b',64);x["revision_digest"]=Hash(Raw(r));}];
        foreach(var mutate in changes)
        {
            var x=Fixture();mutate(x);var proof=Signed(x,seed);
            var differentPayload=Unsigned(x);
            SmokeAssert.True(Ed25519.Verify(Convert.FromHexString(proof["signature"]!.GetValue<string>()),0,key,0,differentPayload,0,differentPayload.Length),"different witness actually signed");
            Reject(()=>Verify(proof,fixture,key),"different valid signed challenge/revision facts");
        }
        // Even if the independent expected object mistakenly names another key, actual registered key binding is exact.
        var otherId=Fixture();otherId["worker_key_id"]="wk-"+new string('b',40);
        Reject(()=>Verify(Signed(otherId,seed),otherId,key),"key identity must derive from registered public key");
    }
}
