using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Public synthetic heartbeat and post-terminal continuation wire only.
/// No actual renewed lease, bearer, signer, authority, media, renderer or endpoint.</summary>
internal static class PreparedDirectorLeaseContinuationSmokeTests
{
    private const string Schema="picotoopet.prepared-director-project-lease-continuation/1";
    private const string ReceiptSchema="picotoopet.prepared-director-project-lease-continuation-receipt/1";
    private const long HeartbeatNow=1798156905000L,HeartbeatExpiry=1798156935000L,PriorExpiry=1798156965000L,ExtendedExpiry=1798157025000L;
    private const long RecoveryNow=1798157035000L,RecoveryExpiry=1798157065000L,RecoveryNext=1798157155000L;
    private const string ClaimSha="c7b3f6cb23535ae5218e39b62a831dbcfa76128fc2f1c0f6119eccc66e923431";
    private const string InitialReceipt="e8d3888d051acfe7b24a5db38dc28dd60d057d00148162e56a9f8073578b74ba";
    private const string InitialTokenSha="b6014ac4130be89cbfa3f14daba903aadb0910531ecf3f783ca92e377f2b3287";
    private const string HeartbeatPayload="c809cca31af46226ccb06ffad12db912d650bdc69f06830ed70be2559d429486";
    private const string HeartbeatSig="88911a0f3cec482b414bac0031896e108bc71f6aeb4593213e77bc5ea2308ceaf7d90660edaafe1196b6d1249c21020c34ad2fc41ee518a0e4a88d97c9a16601";
    private const string HeartbeatSigned="75aaa531c736214f16dc2f06b19277d35edf4d7a225b77c8764c87b9a6a65624";
    private const string HeartbeatReceipt="1887b8c11b2a77c50f426c51249acb31f12855a3393daea7b6beb9f4ead3ef61";
    private const string TerminalSigned="7c9ad709216d8380842845509e431964cafd910a0e379512cca3cfb3d0449147";
    private const string TerminalReceipt="cc3eeb3a6e74180c1a95eb423493e6e21ec788cf2ef7a604ac55dbd6f7c3549b";
    private const string RecoveryPayload="3dd3f28cb33ef2a44e97fc03282217eee6aeb952c742bf6c919324cecaa189f4";
    private const string RecoverySig="48e546b2f8f25b3925ec347e55b0376a523c5b709d8d944dfbfd4b9c0534c4b4fc8ea399e6e16bf7e06d5558ff03d0b23e3785d931aca33ba49bd7e5fd1d2400";
    private const string RecoverySigned="405a7dfe0ae902cb1ae5fc2ec9fc82216047d86d5e8f914600fc9d592de2b841";
    private static readonly string[] CopyPriorFields=["project_task_id","revision_digest","approval_id","approval_scope_sha256","capability_id",
        "worker_key_id","executor_id","producer_profile","build_sha256","renderer_contract_sha256","runtime_manifest_sha256",
        "accepted_witness_sha256","shot_mapping_sha256","claim_witness_sha256","project_attempt_id"];
    private static readonly string[] Digests=["nonce","revision_digest","approval_scope_sha256","build_sha256","renderer_contract_sha256",
        "runtime_manifest_sha256","accepted_witness_sha256","shot_mapping_sha256","claim_witness_sha256","initial_lease_receipt_sha256",
        "prior_effective_lease_receipt_sha256","prior_lease_token_sha256","settled_terminal_receipt_sha256"];
    private static readonly string[] Ids=["project_task_id","project_attempt_id","prior_lease_id"];
    private static readonly string[] NumericFields=["expires_unix_ms","prior_effective_lease_expires_unix_ms","continuation_index","next_lease_expires_unix_ms"];
    private static MethodInfo? _unsigned,_signed,_verify;

    internal static void Run()
    {
        var type=typeof(ProductionExecutionService).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorLeaseContinuationWitnessEncoding");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_CONTINUATION_RED: codec absent");
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
        _unsigned=type!.GetMethod("UnsignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_CONTINUATION_RED: unsigned absent");
        _signed=type.GetMethod("SignedPayload",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_CONTINUATION_RED: signed absent");
        _verify=type.GetMethod("VerifyExact",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_CONTINUATION_RED: verifier absent");
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        try
        {
            var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
            var (heartbeat,recovery)=Fixture(seed,key);
            CheckGolden(heartbeat,seed,key,HeartbeatNow,1885,HeartbeatPayload,HeartbeatSig,HeartbeatSigned);
            CheckGolden(recovery,seed,key,RecoveryNow,1999,RecoveryPayload,RecoverySig,RecoverySigned);
            CheckShape(heartbeat,recovery,seed,key);
            CheckTime(heartbeat,recovery,seed,key);
            CheckMismatches(heartbeat,recovery,seed,key);
        }
        finally{CryptographicOperations.ZeroMemory(seed);}
    }
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static string Hash(byte[] data)=>Convert.ToHexStringLower(SHA256.HashData(data));
    private static string HashText(string value)=>Hash(Encoding.UTF8.GetBytes(value));
    private static JsonObject Clone(JsonObject value)=>value.DeepClone().AsObject();
    private static string Text(JsonObject node,string field)=>node[field]!.GetValue<string>();
    private static byte[] Unsigned(byte[] raw)=>(byte[])_unsigned!.Invoke(null,[raw])!;
    private static byte[] Unsigned(JsonObject value)=>Unsigned(Raw(value));
    private static byte[] SignedPayload(byte[] raw)=>(byte[])_signed!.Invoke(null,[raw])!;
    private static void Verify(byte[] signed,byte[] expected,byte[] key,long now)=>_verify!.Invoke(null,[signed,expected,key,now]);
    private static void Verify(JsonObject signed,JsonObject expected,byte[] key,long now)=>Verify(Raw(signed),Raw(expected),key,now);
    private static void Reject(Action action,string reason)
    {
        try{action();}
        catch(TargetInvocationException error)when(error.InnerException is InvalidDataException){return;}
        throw new InvalidOperationException("Continuation admitted invalid evidence: "+reason);
    }
    private static JsonObject Sign(JsonObject unsigned,byte[] seed,byte[]? payload=null)
    {
        payload??=Unsigned(unsigned);var signature=new byte[64];Ed25519.Sign(seed,0,payload,0,payload.Length,signature,0);
        var result=Clone(unsigned);result["signature"]=Convert.ToHexStringLower(signature);return result;
    }
    internal static (JsonObject,JsonObject) Fixture(byte[] seed,byte[] key)
    {
        // Reuse the actual prior pure fixture, which independently constructs prior signed
        // claim and canonical initial lease SHA. No actual lease or raw bearer is obtained.
        var prior=PreparedDirectorReservationWitnessSmokeTests.Fixture(seed);
        SmokeAssert.Equal(ClaimSha,Text(prior,"claim_witness_sha256"),"actual prior synthetic claim");
        SmokeAssert.Equal(InitialReceipt,Text(prior,"lease_receipt_sha256"),"actual prior synthetic initial receipt");
        SmokeAssert.Equal(InitialTokenSha,Text(prior,"lease_token_sha256"),"opaque synthetic token hash");
        var heartbeat=new JsonObject{["schema"]=Schema,["mode"]="heartbeat",["nonce"]=new string('a',64),["expires_unix_ms"]=HeartbeatExpiry};
        foreach(var field in CopyPriorFields)heartbeat[field]=prior[field]!.DeepClone();
        heartbeat["initial_lease_receipt_sha256"]=InitialReceipt;heartbeat["prior_effective_lease_receipt_sha256"]=InitialReceipt;
        heartbeat["prior_lease_id"]=prior["lease_id"]!.DeepClone();heartbeat["prior_lease_token_sha256"]=InitialTokenSha;
        heartbeat["prior_effective_lease_expires_unix_ms"]=PriorExpiry;heartbeat["continuation_index"]=1;
        heartbeat["next_lease_id"]=prior["lease_id"]!.DeepClone();heartbeat["next_lease_expires_unix_ms"]=ExtendedExpiry;
        var signedHeartbeat=Sign(heartbeat,seed,PreparedDirectorLeaseContinuationWitnessEncoding.UnsignedPayload(Raw(heartbeat)));
        PreparedDirectorLeaseContinuationWitnessEncoding.VerifyExact(Raw(signedHeartbeat),Raw(heartbeat),key,HeartbeatNow);
        var receipt=Clone(heartbeat);receipt.Remove("nonce");receipt.Remove("expires_unix_ms");
        receipt["schema"]=ReceiptSchema;receipt["continuation_id"]="30000000-0000-4000-8000-000000000007";
        receipt["continuation_witness_sha256"]=Hash(Raw(signedHeartbeat));receipt["accepted_at_unix_ms"]=HeartbeatNow;
        receipt["effective_lease_token_sha256"]=InitialTokenSha;
        var receiptBytes=Raw(receipt);
        SmokeAssert.Equal(2016,receiptBytes.Length,"independent chained heartbeat receipt bytes");
        SmokeAssert.Equal(HeartbeatReceipt,Hash(receiptBytes),"independent exact chained heartbeat receipt SHA");

        var (success,_)=PreparedDirectorTerminalWitnessSmokeTests.Fixture(seed);
        var terminal=Sign(success,seed,PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(Raw(success)));
        SmokeAssert.Equal(TerminalSigned,Hash(Raw(terminal)),"actual previous complete signed terminal envelope");
        var terminalReceipt=Clone(success);terminalReceipt.Remove("nonce");terminalReceipt.Remove("expires_unix_ms");
        terminalReceipt["schema"]="picotoopet.prepared-director-shot-terminal/1";
        terminalReceipt["terminal_id"]="30000000-0000-4000-8000-000000000006";
        terminalReceipt["settled_at_unix_ms"]=1798156975000L;terminalReceipt["terminal_witness_sha256"]=Hash(Raw(terminal));
        SmokeAssert.Equal(TerminalReceipt,Hash(Raw(terminalReceipt)),"exact independent historical terminal receipt");
        var recovery=Clone(heartbeat);recovery["mode"]="recover_after_terminal";recovery["nonce"]=new string('b',64);
        recovery["expires_unix_ms"]=RecoveryExpiry;recovery["prior_effective_lease_receipt_sha256"]=Hash(receiptBytes);
        recovery["prior_effective_lease_expires_unix_ms"]=ExtendedExpiry;recovery["continuation_index"]=2;
        recovery["next_lease_id"]="30000000-0000-4000-8000-000000000005";recovery["next_lease_expires_unix_ms"]=RecoveryNext;
        recovery["settled_terminal_receipt_sha256"]=Hash(Raw(terminalReceipt));
        return (heartbeat,recovery);
    }
    private static void CheckGolden(JsonObject expected,byte[] seed,byte[] key,long now,int length,string hash,string sig,string signedSha)
    {
        var payload=Unsigned(expected);SmokeAssert.Equal(length,payload.Length,"cross-language continuation payload length");
        SmokeAssert.Equal(hash,Hash(payload),"independent payload SHA");
        SmokeAssert.True(payload.AsSpan().StartsWith(Encoding.UTF8.GetBytes(Schema+"\n")),"exact distinct signature domain");
        var signed=Sign(expected,seed);SmokeAssert.Equal(sig,Text(signed,"signature"),"actual public synthetic Ed25519 signature");
        SmokeAssert.Equal(signedSha,Hash(Raw(signed)),"complete canonical signed SHA");
        SmokeAssert.True(SignedPayload(Raw(signed)).AsSpan().SequenceEqual(payload),"exact canonical signed payload extraction");
        Verify(signed,expected,key,now);Verify(Encoding.UTF8.GetBytes(signed.ToJsonString(new(){WriteIndented=true})),Raw(expected),key,now);
        Verify(signed,expected,key,expected["expires_unix_ms"]!.GetValue<long>()-1);
    }
    private static void CheckShape(JsonObject heartbeat,JsonObject recovery,byte[] seed,byte[] key)
    {
        (string,Action<JsonObject>)[] invalid=[
            ("wrong domain",x=>x["schema"]="picotoopet.prepared-director-claim-witness/1"),
            ("unknown mode",x=>x["mode"]="recover"),("wrong producer",x=>x["producer_profile"]="production.other"),
            ("raw token excluded",x=>x["lease_token"]=new string('a',64)),("next raw token excluded",x=>x["next_lease_token"]=new string('a',64)),
            ("new task excluded",x=>x["shot_task_id"]="40000000-0000-4000-8000-000000000099"),
            ("path excluded",x=>x["output_path"]="C:/synthetic/example"),("graph excluded",x=>x["graph"]=new JsonObject()),
            ("nonce expiry zero",x=>x["expires_unix_ms"]=0),("prior expiry zero",x=>x["prior_effective_lease_expires_unix_ms"]=0),
            ("next expiry zero",x=>x["next_lease_expires_unix_ms"]=0),("expiry beyond DateTimeOffset",x=>x["expires_unix_ms"]=253402300800000L),
            ("prior expiry beyond DateTimeOffset",x=>x["prior_effective_lease_expires_unix_ms"]=253402300800000L),
            ("next expiry beyond DateTimeOffset",x=>x["next_lease_expires_unix_ms"]=253402300800000L),
            ("integer overflow",x=>x["next_lease_expires_unix_ms"]=JsonNode.Parse("9223372036854775808")),
            ("index zero",x=>x["continuation_index"]=0),("index too high",x=>x["continuation_index"]=2049),
            ("key invalid",x=>x["worker_key_id"]="wk-invalid"),("executor invalid",x=>x["executor_id"]="worker\u00e9"),
            ("executor too long",x=>x["executor_id"]=new string('x',121)),("nil approval",x=>x["approval_id"]=Guid.Empty.ToString("D")),
            ("uppercase cap",x=>x["capability_id"]="ABCDEF00-0000-4000-8000-000000000001"),
            ("challenge beyond next expiry",x=>x["expires_unix_ms"]=x["next_lease_expires_unix_ms"]!.GetValue<long>()+1),
            ("next expiry no extension",x=>x["next_lease_expires_unix_ms"]=x["prior_effective_lease_expires_unix_ms"]!.DeepClone())];
        foreach(var shape in new[]{heartbeat,recovery})
        {
            foreach(var (reason,change) in invalid){var x=Clone(shape);change(x);Reject(()=>Unsigned(x),reason);}
            foreach(var field in Digests.Where(shape.ContainsKey))
                foreach(var bad in new[]{new string('0',64),new string('A',64),"short",new string('g',64)})
                {var x=Clone(shape);x[field]=bad;Reject(()=>Unsigned(x),"strict digest "+field);}
            foreach(var field in Ids.Append("next_lease_id"))
                foreach(var bad in new[]{Guid.Empty.ToString("D"),"ABCDEF00-0000-4000-8000-000000000001","malformed"})
                {var x=Clone(shape);x[field]=bad;Reject(()=>Unsigned(x),"strict operational ID "+field);}
            for(var i=0;i<Ids.Length;i++)for(var j=i+1;j<Ids.Length;j++)
            {
                var x=Clone(shape);x[Ids[j]]=x[Ids[i]]!.DeepClone();
                if(Text(shape,"mode")=="heartbeat")x["next_lease_id"]=x["prior_lease_id"]!.DeepClone();
                Reject(()=>Unsigned(x),"distinct project/attempt/prior IDs");
            }
            foreach(var field in NumericFields)
            {
                var numeric=shape[field]!.ToJsonString();
                foreach(var bad in new[]{JsonValue.Create(true)!,JsonValue.Create(numeric)!,JsonNode.Parse(numeric+".0")!,JsonNode.Parse(numeric+"e0")!})
                {var x=Clone(shape);x[field]=bad.DeepClone();Reject(()=>Unsigned(x),"strict integer "+field);}
            }
            foreach(var field in shape.Select(x=>x.Key).ToArray())
            {var x=Clone(shape);x.Remove(field);Reject(()=>Unsigned(x),"required field "+field);}
            var raw=Encoding.UTF8.GetString(Raw(shape));
            Reject(()=>Unsigned(Encoding.UTF8.GetBytes(raw.Replace("\"mode\":","\"mode\":\"heartbeat\",\"mode\":",StringComparison.Ordinal))),"duplicate mode");
            foreach(var bad in new[]{Encoding.UTF8.GetBytes(raw+new string(' ',64<<10)),new byte[]{0xff},Encoding.UTF8.GetBytes("{} {}"),Encoding.UTF8.GetBytes("[]")})
                Reject(()=>Unsigned(bad),"strict raw bound and object");
        }
        var changed=Clone(heartbeat);changed["settled_terminal_receipt_sha256"]=TerminalReceipt;Reject(()=>Unsigned(changed),"heartbeat never terminal recovery");
        changed=Clone(heartbeat);changed["next_lease_id"]=recovery["next_lease_id"]!.DeepClone();Reject(()=>Unsigned(changed),"heartbeat cannot replace lease identity");
        changed=Clone(heartbeat);changed["prior_effective_lease_receipt_sha256"]=HeartbeatReceipt;Reject(()=>Unsigned(changed),"index1 exact initial receipt");
        changed=Clone(heartbeat);changed["continuation_index"]=2;Reject(()=>Unsigned(changed),"later index cannot reuse initial receipt");
        changed=Clone(heartbeat);changed["expires_unix_ms"]=PriorExpiry+1;Reject(()=>Unsigned(changed),"heartbeat challenge cannot exceed old cutoff");
        changed=Clone(heartbeat);changed["next_lease_expires_unix_ms"]=PriorExpiry+120001;Reject(()=>Unsigned(changed),"heartbeat next−prior bounded");
        changed=Clone(recovery);changed["next_lease_id"]=changed["prior_lease_id"]!.DeepClone();Reject(()=>Unsigned(changed),"recovery cannot reuse old lease identity");
        foreach(var field in Ids[..2])
        {changed=Clone(recovery);changed["next_lease_id"]=changed[field]!.DeepClone();Reject(()=>Unsigned(changed),"new recovery lease distinct from "+field);}
        changed=Clone(recovery);changed["expires_unix_ms"]=ExtendedExpiry;Reject(()=>Unsigned(changed),"recovery challenge expiry after prior");
        changed=Clone(recovery);changed["prior_effective_lease_receipt_sha256"]=InitialReceipt;Reject(()=>Unsigned(changed),"index2 exact chained noninitial receipt");
        changed=Clone(recovery);changed["continuation_index"]=2048;Verify(Sign(changed,seed),changed,key,RecoveryNow);
        var signed=Sign(heartbeat,seed);
        foreach(var sig in new[]{"",new string('0',128),new string('A',128),new string('a',127),new string('g',128)})
        {var x=Clone(signed);x["signature"]=sig;Reject(()=>SignedPayload(Raw(x)),"strict signature shape");}
        var missing=Clone(signed);missing.Remove("signature");Reject(()=>SignedPayload(Raw(missing)),"required signed signature");
        var text=Encoding.UTF8.GetString(Raw(signed));
        Reject(()=>SignedPayload(Encoding.UTF8.GetBytes(text.Replace("\"signature\":","\"signature\":\""+HeartbeatSig+"\",\"signature\":",StringComparison.Ordinal))),"duplicate signed signature");
        Reject(()=>Verify(signed,signed,key,HeartbeatNow),"expected strictly unsigned only");
    }
    private static void CheckTime(JsonObject heartbeat,JsonObject recovery,byte[] seed,byte[] key)
    {
        var heartbeatSigned=Sign(heartbeat,seed);var recoverySigned=Sign(recovery,seed);
        Reject(()=>Verify(heartbeatSigned,heartbeat,key,HeartbeatExpiry),"heartbeat nonce expired");
        Reject(()=>Verify(heartbeatSigned,heartbeat,key,HeartbeatNow-1),"heartbeat challenge before initial freshness");
        Reject(()=>Verify(recoverySigned,recovery,key,RecoveryExpiry),"recovery nonce expired");
        Reject(()=>Verify(recoverySigned,recovery,key,RecoveryNow-1),"recovery challenge before initial freshness");
        Reject(()=>Verify(heartbeatSigned,heartbeat,key,0),"invalid now");Reject(()=>Verify(recoverySigned,recovery,key,253402300800000L),"now beyond maximum");
        var longHeartbeat=Clone(heartbeat);longHeartbeat["next_lease_expires_unix_ms"]=HeartbeatNow+120001L;
        Reject(()=>Verify(Sign(longHeartbeat,seed),longHeartbeat,key,HeartbeatNow),"heartbeat effective lease cannot exceed120s from now");
        var longRecovery=Clone(recovery);longRecovery["next_lease_expires_unix_ms"]=RecoveryNow+120001L;
        Reject(()=>Verify(Sign(longRecovery,seed),longRecovery,key,RecoveryNow),"recovery effective lease cannot exceed120s from now");
        var boundary=Clone(recovery);boundary["expires_unix_ms"]=ExtendedExpiry+10000L;boundary["next_lease_expires_unix_ms"]=ExtendedExpiry+119999L;
        Reject(()=>Verify(Sign(boundary,seed),boundary,key,ExtendedExpiry-1),"active prior lease may not recover even with fresh challenge");
        Verify(Sign(boundary,seed),boundary,key,ExtendedExpiry); // equality is expired, so historical recovery is shape-valid.
        // First continuation can be a recovery (no heartbeat), at exact initial cutoff.
        // This alternate opaque terminal pin is synthetic shape evidence only, not an assertion
        // that the shared later-terminal golden had already been accepted at the earlier time.
        var initialRecovery=Clone(recovery);initialRecovery["continuation_index"]=1;
        initialRecovery["prior_effective_lease_receipt_sha256"]=InitialReceipt;
        initialRecovery["prior_effective_lease_expires_unix_ms"]=PriorExpiry;
        initialRecovery["settled_terminal_receipt_sha256"]=HashText("synthetic-terminal-accepted-before-initial-cutoff");
        initialRecovery["expires_unix_ms"]=PriorExpiry+10000L;initialRecovery["next_lease_expires_unix_ms"]=PriorExpiry+10000L;
        Verify(Sign(initialRecovery,seed),initialRecovery,key,PriorExpiry); // challenge cutoff may tie next effective expiry.
        var noNext=Clone(initialRecovery);noNext["next_lease_expires_unix_ms"]=PriorExpiry;Reject(()=>Unsigned(noNext),"no future effective lease");
        var beyondNext=Clone(initialRecovery);beyondNext["expires_unix_ms"]=PriorExpiry+10001L;Reject(()=>Unsigned(beyondNext),"challenge cutoff cannot exceed next effective lease");
        var tied=Clone(heartbeat);tied["expires_unix_ms"]=PriorExpiry;tied["next_lease_expires_unix_ms"]=PriorExpiry+1;
        Verify(Sign(tied,seed),tied,key,PriorExpiry-1);
        Reject(()=>Verify(Sign(tied,seed),tied,key,PriorExpiry),"heartbeat cannot renew an expired prior lease");
    }
    private static void CheckMismatches(JsonObject heartbeat,JsonObject recovery,byte[] seed,byte[] key)
    {
        var signed=Sign(heartbeat,seed);var payload=Unsigned(heartbeat);
        var otherDomain=Encoding.UTF8.GetBytes("picotoopet.prepared-director-claim-witness/1\n")
            .Concat(payload.AsSpan(Encoding.UTF8.GetByteCount(Schema+"\n")).ToArray()).ToArray();
        Reject(()=>Verify(Sign(heartbeat,seed,otherDomain),heartbeat,key,HeartbeatNow),"domain separation");
        var wrongKey=(byte[])key.Clone();wrongKey[0]^=1;
        Reject(()=>Verify(signed,heartbeat,wrongKey,HeartbeatNow),"wrong registered key");
        Reject(()=>Verify(signed,heartbeat,[],HeartbeatNow),"missing key");
        var tampered=Clone(signed);tampered["signature"]="a"+HeartbeatSig[1..];Reject(()=>Verify(tampered,heartbeat,key,HeartbeatNow),"tampered signature");
        foreach(var field in Digests.Where(recovery.ContainsKey))
        {
            var changed=Clone(recovery);changed[field]=HashText("different-synthetic-"+field);
            Altered(recovery,changed,seed,key,RecoveryNow);
        }
        var shifted=Clone(heartbeat);shifted["initial_lease_receipt_sha256"]=HashText("different-initial");
        shifted["prior_effective_lease_receipt_sha256"]=shifted["initial_lease_receipt_sha256"]!.DeepClone();
        Altered(heartbeat,shifted,seed,key,HeartbeatNow);
        foreach(var field in Ids.Append("next_lease_id"))
        {
            var changed=Clone(recovery);changed[field]="40000000-0000-4000-8000-000000000099";
            Altered(recovery,changed,seed,key,RecoveryNow);
        }
        Action<JsonObject>[] changes=[
            x=>x["approval_id"]="10000000-0000-4000-8000-000000000009",x=>x["capability_id"]="10000000-0000-4000-8000-000000000008",
            x=>x["executor_id"]="other-synthetic-worker",x=>x["expires_unix_ms"]=RecoveryExpiry-1,
            x=>x["continuation_index"]=3,x=>x["next_lease_expires_unix_ms"]=RecoveryNext-1];
        foreach(var change in changes){var x=Clone(recovery);change(x);Altered(recovery,x,seed,key,RecoveryNow);}
        var other=Clone(heartbeat);other["worker_key_id"]="wk-"+new string('b',40);
        Reject(()=>Verify(Sign(other,seed),other,key,HeartbeatNow),"derived registered public identity required");
    }
    private static void Altered(JsonObject expected,JsonObject changed,byte[] seed,byte[] key,long now)
    {
        var proof=Sign(changed,seed);var payload=Unsigned(changed);
        SmokeAssert.True(Ed25519.Verify(Convert.FromHexString(Text(proof,"signature")),0,key,0,payload,0,payload.Length),"valid synthetic signature on different scope");
        Reject(()=>Verify(proof,expected,key,now),"actually signed altered expected continuation mismatch");
    }
}
