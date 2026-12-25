using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Public synthetic terminal byte contract only. No signer, lease, runtime, output media or POST.</summary>
internal static class PreparedDirectorTerminalWitnessSmokeTests
{
    private const string Schema="picotoopet.prepared-director-terminal-witness/1";
    private const long Now=1798156975000L, Expiry=1798156985000L;
    private const string PublicKey="d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a";
    private const string PreviousWitness="61367748c2c4ef22558480853a75db3f761d4e082a75a40676bafdbfc09f0559";
    private const string ReservationReceipt="0c0196f7f01b80c828b0286fa8efc3cfab60834aac07b5914a0824b475fb5e89";
    private const string SuccessPayload="f0b32b4eda9c09ccbb53e7ca2944a3e5657295324036cc37dae9b8007755814e";
    private const string SuccessSig="76cdb13c33e259b0f137af63ddb30aca5aa3838ca38c959ebe5c6b8719797e5a04ec46203e2cf7f9cf592580ac0194e9565a22297b9c84130a820687fdebbd08";
    private const string SuccessSigned="7c9ad709216d8380842845509e431964cafd910a0e379512cca3cfb3d0449147";
    private const string FailurePayload="212888ca2a0cf13c378dcbb371eb580e2d188e58f0e747133b65aba392ddece7";
    private const string FailureSig="9802e53e9f4a4b1da94ab1547f48b045aa526922b4582fdd64c3211e2a187b02b9a9594338daccbeeebb9b10ceb54096f8c3d0611ef0047fd67bb2c11ea5f402";
    private const string FailureSigned="019bcd997acb3c0486b183c65037327b4c6fef179c958e5def7bc8639b82d4d6";
    private static readonly string[] ExecutionIds=["project_task_id","shot_task_id","lease_id","project_attempt_id","run_id","reservation_id"];
    private static readonly string[] Digests=[
        "nonce","revision_digest","approval_scope_sha256","build_sha256","renderer_contract_sha256","runtime_manifest_sha256",
        "accepted_witness_sha256","shot_mapping_sha256","claim_witness_sha256","lease_receipt_sha256","lease_token_sha256",
        "recipe_sha256","dispatcher_fingerprint","graph_sha256","reservation_witness_sha256","reservation_receipt_sha256",
        "submitted_journal_sha256","history_sha256","output_sha256","media_probe_sha256"];
    private static readonly string[] SuccessFields=["output_sha256","output_bytes","output_width","output_height",
        "output_frames","output_fps","output_mime_type","media_probe_sha256"];
    private static readonly string[] NumericFields=["expires_unix_ms","ordinal","frames","shot_attempt","output_bytes","output_width","output_height","output_frames","output_fps"];
    private static MethodInfo? _unsigned,_signed,_verify;

    internal static void Run()
    {
        var type=typeof(ProductionExecutionService).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorTerminalWitnessEncoding");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_TERMINAL_RED: codec absent");
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
        _unsigned=type!.GetMethod("UnsignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_TERMINAL_RED: unsigned absent");
        _signed=type.GetMethod("SignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_TERMINAL_RED: signed absent");
        _verify=type.GetMethod("VerifyExact",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_TERMINAL_RED: verifier absent");
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        try
        {
            var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
            SmokeAssert.Equal(PublicKey,Convert.ToHexStringLower(key),"public RFC8032 vector");
            var (success,failure)=Fixture(seed);
            CheckGolden(success,seed,key,2794,SuccessPayload,SuccessSig,SuccessSigned);
            CheckGolden(failure,seed,key,2539,FailurePayload,FailureSig,FailureSigned);
            CheckShape(success,failure,seed,key);
            CheckMismatches(success,failure,seed,key);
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
        throw new InvalidOperationException("Terminal codec admitted invalid evidence: "+test);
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

    internal static (JsonObject,JsonObject) Fixture(byte[] seed)
    {
        // Bind the actual preceding canonical synthetic signed witness and receipt. No invented
        // runtime history or real output authority is implied by either fixture.
        var reservation=PreparedDirectorReservationWitnessSmokeTests.Fixture(seed);
        var signedReservation=Clone(reservation);
        signedReservation["signature"]=Signature(PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(reservation)),seed);
        SmokeAssert.Equal(PreviousWitness,Hash(Raw(signedReservation)),"complete previous reservation signed envelope SHA");
        var receipt=Clone(reservation);
        receipt.Remove("nonce");receipt.Remove("expires_unix_ms");
        receipt["schema"]="picotoopet.prepared-director-shot-reservation/1";
        receipt["reservation_id"]="30000000-0000-4000-8000-000000000004";
        receipt["reservation_witness_sha256"]=Hash(Raw(signedReservation));
        receipt["reserved_at_unix_ms"]=1798156846000L;
        receipt["reservation_expires_unix_ms"]=1798156965000L;
        var receiptBytes=Raw(receipt);
        SmokeAssert.Equal(2073,receiptBytes.Length,"previous immutable reservation receipt length");
        SmokeAssert.Equal(ReservationReceipt,Hash(receiptBytes),"independent reservation receipt SHA");
        SmokeAssert.True(Now>receipt["reservation_expires_unix_ms"]!.GetValue<long>(),"terminal freshness is separate from historical POST cutoff");

        var common=Clone(reservation);common["schema"]=Schema;common["expires_unix_ms"]=Expiry;
        common["reservation_id"]=receipt["reservation_id"]!.DeepClone();
        common["reservation_witness_sha256"]=receipt["reservation_witness_sha256"]!.DeepClone();
        common["reservation_receipt_sha256"]=Hash(receiptBytes);
        common["prompt_id"]=common["run_id"]!.DeepClone();
        common["submitted_journal_sha256"]=new string('a',64);
        common["history_sha256"]=new string('b',64);
        var success=Clone(common);success["nonce"]=new string('9',64);success["outcome"]="succeeded";
        success["output_sha256"]=new string('c',64);success["output_bytes"]=123456;
        success["output_width"]=576;success["output_height"]=1024;success["output_frames"]=49;success["output_fps"]=24;
        success["output_mime_type"]="video/mp4";success["media_probe_sha256"]=new string('d',64);
        var failure=Clone(common);failure["nonce"]=new string('e',64);failure["outcome"]="known_failure";
        failure["failure_code"]="COMFY_EXECUTION_FAILED";
        return (success,failure);
    }

    private static void CheckGolden(JsonObject expected,byte[] seed,byte[] key,int length,string sha,string sig,string signedSha)
    {
        var payload=Unsigned(expected);SmokeAssert.Equal(length,payload.Length,"cross-language terminal payload length");
        SmokeAssert.Equal(sha,Hash(payload),"cross-language terminal payload SHA");
        SmokeAssert.True(payload.AsSpan().StartsWith(Encoding.UTF8.GetBytes(Schema+"\n")),"separate terminal domain");
        var signed=Sign(expected,seed);
        SmokeAssert.Equal(sig,signed["signature"]!.GetValue<string>(),"actual synthetic Ed25519 signature");
        SmokeAssert.Equal(signedSha,Hash(Raw(signed)),"complete terminal signed canonical SHA");
        SmokeAssert.True(SignedPayload(Raw(signed)).AsSpan().SequenceEqual(payload),"exact unsigned extraction");
        Verify(signed,expected,key);
        Verify(Encoding.UTF8.GetBytes(signed.ToJsonString(new(){WriteIndented=true})),Raw(expected),key);
        Verify(signed,expected,key,Expiry-1);Verify(signed,expected,key,Expiry-30000);
        foreach(var frames in new[]{49,65,97,121})
        {
            var x=Clone(expected);x["frames"]=frames;if(x.ContainsKey("output_frames"))x["output_frames"]=frames;
            Verify(Sign(x,seed),x,key);
        }
    }

    private static void CheckShape(JsonObject success,JsonObject failure,byte[] seed,byte[] key)
    {
        (string,Action<JsonObject>)[] invalid=[
            ("wrong schema",x=>x["schema"]= "picotoopet.prepared-director-reservation-witness/1"),
            ("wrong profile",x=>x["producer_profile"]="production.other"),("unknown",x=>x["outcome"]="unknown"),
            ("interrupted",x=>x["outcome"]="interrupted"),("success alias",x=>x["outcome"]="success"),
            ("prompt not run",x=>x["prompt_id"]="40000000-0000-4000-8000-000000000099"),
            ("nil cap",x=>x["capability_id"]=Guid.Empty.ToString("D")),
            ("uppercase approval",x=>x["approval_id"]="ABCDEF00-0000-4000-8000-000000000002"),
            ("key invalid",x=>x["worker_key_id"]="wk-bad"),("executor invalid",x=>x["executor_id"]="x\u00e9"),
            ("executor long",x=>x["executor_id"]=new string('x',121)),("shot invalid",x=>x["shot_id"]="_bad"),
            ("request uppercase",x=>x["request_id"]="SYNTHETIC"),("ordinal0",x=>x["ordinal"]=0),("ordinal37",x=>x["ordinal"]=37),
            ("frame budget",x=>x["frames"]=120),("second attempt not yet allowed",x=>x["shot_attempt"]=2),
            ("expiry zero",x=>x["expires_unix_ms"]=0),("expiry high",x=>x["expires_unix_ms"]=253402300800000L),
            ("expiry overflow",x=>x["expires_unix_ms"]=JsonNode.Parse("9223372036854775808")),
            ("raw bearer",x=>x["lease_token"]=new string('8',64)),("mode",x=>x["reconciliation_mode"]="history"),
            ("private path",x=>x["output_path"]="C:/synthetic/example"),("extra graph",x=>x["graph"]=new JsonObject())];
        foreach(var shape in new[]{success,failure})
        {
            foreach(var (name,mutate) in invalid){var x=Clone(shape);mutate(x);Reject(()=>Unsigned(x),name);}
            foreach(var field in Digests.Where(shape.ContainsKey))
                foreach(var bad in new[]{new string('0',64),new string('A',64),"short",new string('g',64)})
                {var x=Clone(shape);x[field]=bad;Reject(()=>Unsigned(x),"strict digest "+field);}
            foreach(var field in ExecutionIds)
                foreach(var bad in new[]{Guid.Empty.ToString("D"),"ABCDEF00-0000-4000-8000-000000000002","malformed"})
                {var x=Clone(shape);x[field]=bad;Reject(()=>Unsigned(x),"strict execution UUID "+field);}
            for(var i=0;i<ExecutionIds.Length;i++)for(var j=i+1;j<ExecutionIds.Length;j++)
            {
                var x=Clone(shape);x[ExecutionIds[j]]=x[ExecutionIds[i]]!.DeepClone();
                x["prompt_id"]=x["run_id"]!.DeepClone();Reject(()=>Unsigned(x),"six distinct operational IDs");
            }
            foreach(var field in NumericFields.Where(shape.ContainsKey))
            {
                var numeric=shape[field]!.ToJsonString();
                foreach(var bad in new[]{JsonValue.Create(true)!,JsonValue.Create(numeric)!,JsonNode.Parse(numeric+".0")!,JsonNode.Parse(numeric+"e0")!})
                {var x=Clone(shape);x[field]=bad.DeepClone();Reject(()=>Unsigned(x),"strict integer "+field);}
            }
            foreach(var field in shape.Select(x=>x.Key).ToArray())
            {var x=Clone(shape);x.Remove(field);Reject(()=>Unsigned(x),"missing required "+field);}
            var raw=Encoding.UTF8.GetString(Raw(shape));
            Reject(()=>Unsigned(Encoding.UTF8.GetBytes(raw.Replace("\"shot_attempt\":1","\"shot_attempt\":1,\"shot_attempt\":1",StringComparison.Ordinal))),"duplicate unsigned");
            foreach(var bad in new[]{Encoding.UTF8.GetBytes(raw+new string(' ',64<<10)),new byte[]{0xff},Encoding.UTF8.GetBytes("{} {}"),Encoding.UTF8.GetBytes("[]")})
                Reject(()=>Unsigned(bad),"bounded raw UTF8/object");
        }
        foreach(var bytes in new long[]{1,134217727})
        {var x=Clone(success);x["output_bytes"]=bytes;Verify(Sign(x,seed),x,key);}
        foreach(var bytes in new long[]{0,-1,134217728,long.MaxValue})
        {var x=Clone(success);x["output_bytes"]=bytes;Reject(()=>Unsigned(x),"exact output byte bound");}
        (string,int)[] wrongMedia=[("output_width",575),("output_height",1023),("output_frames",48),("output_frames",65),("output_fps",30)];
        foreach(var (field,val) in wrongMedia)
        {var x=Clone(success);x[field]=val;Reject(()=>Unsigned(x),"exact output profile "+field);}
        var badMime=Clone(success);badMime["output_mime_type"]="video/webm";Reject(()=>Unsigned(badMime),"exact MP4 type");
        var mixed=Clone(success);mixed["failure_code"]="COMFY_EXECUTION_FAILED";Reject(()=>Unsigned(mixed),"no failure in success");
        foreach(var field in SuccessFields)
        {var x=Clone(failure);x[field]=success[field]!.DeepClone();Reject(()=>Unsigned(x),"no output on failure "+field);}
        foreach(var code in new[]{"COMFY_EXECUTION_INTERRUPTED","ABSENT","TIMEOUT","CANCELED"})
        {var x=Clone(failure);x["failure_code"]=code;Reject(()=>Unsigned(x),"never unknown/absence as known failure");}
        var signed=Sign(success,seed);
        foreach(var sig in new[]{"",new string('0',128),new string('A',128),new string('a',127),new string('g',128)})
        {var x=Clone(signed);x["signature"]=sig;Reject(()=>SignedPayload(Raw(x)),"strict signature shape");}
        var unsigned=Clone(signed);unsigned.Remove("signature");Reject(()=>SignedPayload(Raw(unsigned)),"signature required");
        var st=Encoding.UTF8.GetString(Raw(signed));
        Reject(()=>SignedPayload(Encoding.UTF8.GetBytes(st.Replace("\"signature\":","\"signature\":\""+SuccessSig+"\",\"signature\":",StringComparison.Ordinal))),"duplicate signed signature");
        Reject(()=>Verify(signed,signed,key),"expected unsigned only");
        Reject(()=>Verify(signed,success,key,Expiry),"expired equal");Reject(()=>Verify(signed,success,key,Expiry+1),"expired past");
        Reject(()=>Verify(signed,success,key,Expiry-30001),"future beyond TTL");Reject(()=>Verify(signed,success,key,0),"invalid now");
        Reject(()=>Verify(signed,success,key,253402300800000L),"now beyond DateTimeOffset");
    }
    private static void CheckMismatches(JsonObject success,JsonObject failure,byte[] seed,byte[] key)
    {
        var signed=Sign(success,seed);var payload=Unsigned(success);
        var oldDomain=Encoding.UTF8.GetBytes("picotoopet.prepared-director-reservation-witness/1\n")
            .Concat(payload.AsSpan(Encoding.UTF8.GetByteCount(Schema+"\n")).ToArray()).ToArray();
        Reject(()=>Verify(Sign(success,seed,oldDomain),success,key),"previous reservation domain");
        var tampered=Clone(signed);tampered["signature"]="a"+SuccessSig[1..];Reject(()=>Verify(tampered,success,key),"tampered signature");
        var wrongKey=(byte[])key.Clone();wrongKey[0]^=1;Reject(()=>Verify(signed,success,wrongKey),"wrong registered key");
        Reject(()=>Verify(signed,success,[]),"missing registered key");Reject(()=>Verify(signed,success,new byte[32]),"zero key");
        foreach(var field in Digests)
        {var x=Clone(success);x[field]=HashText("different-synthetic-"+field);Altered(success,x,seed,key);}
        foreach(var field in ExecutionIds)
        {
            var x=Clone(success);x[field]="40000000-0000-4000-8000-000000000099";
            x["prompt_id"]=x["run_id"]!.DeepClone();Altered(success,x,seed,key);
        }
        Action<JsonObject>[] changes=[
            x=>x["approval_id"]="10000000-0000-4000-8000-000000000009",x=>x["capability_id"]="10000000-0000-4000-8000-000000000008",
            x=>x["executor_id"]="other-synthetic-worker",x=>x["expires_unix_ms"]=Expiry+1,
            x=>x["shot_id"]="Q99",x=>x["ordinal"]=2,x=>x["request_id"]="synthetic-other-request",
            x=>{x["frames"]=65;x["output_frames"]=65;},x=>x["output_bytes"]=123457];
        foreach(var mutate in changes){var x=Clone(success);mutate(x);Altered(success,x,seed,key);}
        Altered(success,failure,seed,key);
        var other=Clone(success);other["worker_key_id"]="wk-"+new string('b',40);
        Reject(()=>Verify(Sign(other,seed),other,key),"derived registered key ID");
    }
    private static void Altered(JsonObject expected,JsonObject changed,byte[] seed,byte[] key)
    {
        var proof=Sign(changed,seed);var payload=Unsigned(changed);
        SmokeAssert.True(Ed25519.Verify(Convert.FromHexString(proof["signature"]!.GetValue<string>()),0,key,0,payload,0,payload.Length),"altered synthetic terminal genuinely signed");
        Reject(()=>Verify(proof,expected,key),"actually signed altered independently expected terminal mismatch");
    }
}
