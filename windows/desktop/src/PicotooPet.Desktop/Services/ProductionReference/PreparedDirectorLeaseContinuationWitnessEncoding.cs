using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Pure continuation signature contract. Requires independently authenticated
/// current owner/capability, prior effective receipt and historical terminal scope.
/// No lease, bearer, signer, nonce consumption, renderer or POST is created here.
/// A continuation never changes an original one-shot reservation expiry.</summary>
internal static class PreparedDirectorLeaseContinuationWitnessEncoding
{
    internal const string SchemaId="picotoopet.prepared-director-project-lease-continuation/1";
    private const int EnvelopeLimit=64<<10;
    private const long UnixMsMax=253402300799999L;
    private const long MaximumFreshnessMs=30000L;
    private const long EffectiveLeaseLimitMs=120000L;
    private static readonly string[] HeartbeatFields=[
        "schema","mode","nonce","expires_unix_ms","project_task_id","revision_digest","approval_id","approval_scope_sha256",
        "capability_id","worker_key_id","executor_id","producer_profile","build_sha256","renderer_contract_sha256","runtime_manifest_sha256",
        "accepted_witness_sha256","shot_mapping_sha256","claim_witness_sha256","project_attempt_id","initial_lease_receipt_sha256",
        "prior_effective_lease_receipt_sha256","prior_lease_id","prior_lease_token_sha256","prior_effective_lease_expires_unix_ms",
        "continuation_index","next_lease_id","next_lease_expires_unix_ms"];
    private static readonly string[] RecoveryFields=[.. HeartbeatFields,"settled_terminal_receipt_sha256"];
    private static readonly string[] HeartbeatSignedFields=[.. HeartbeatFields,"signature"];
    private static readonly string[] RecoverySignedFields=[.. RecoveryFields,"signature"];

    internal static byte[] UnsignedPayload(byte[] rawUnsigned)=>Parse(rawUnsigned,false).Payload;
    internal static byte[] SignedPayload(byte[] rawSigned)=>Parse(rawSigned,true).Payload;

    internal static void VerifyExact(byte[] rawSigned,byte[] exactExpectedUnsigned,byte[] registeredPublicKey,long nowUnixMs)
    {
        var actual=Parse(rawSigned,true);
        var expected=Parse(exactExpectedUnsigned,false);
        if(nowUnixMs is <1 or >UnixMsMax || actual.Expiry<=nowUnixMs || actual.Expiry-nowUnixMs>MaximumFreshnessMs
            || actual.NextExpiry<=nowUnixMs || actual.NextExpiry-nowUnixMs>EffectiveLeaseLimitMs)
            throw Invalid();
        // The challenge's own freshness and the prior effective lease horizon are distinct.
        // Heartbeat is live-only under the same identity. Recovery is only after expiry and
        // must be tied to an independently verified positive historical terminal receipt.
        if(actual.Heartbeat? nowUnixMs>=actual.PriorExpiry : nowUnixMs<actual.PriorExpiry)
            throw Invalid();
        if(!CryptographicOperations.FixedTimeEquals(actual.Payload,expected.Payload)) throw Invalid();
        if(registeredPublicKey is null || registeredPublicKey.Length!=32) throw Invalid();
        var key=(byte[])registeredPublicKey.Clone();
        if(key.All(static b=>b==0) || actual.WorkerKeyId!="wk-"+PreparedDirectorJson.Digest(key)[..40])
            throw Invalid();
        if(!Ed25519.Verify(actual.Signature!,0,key,0,actual.Payload,0,actual.Payload.Length))
            throw Invalid();
    }

    private static Encoded Parse(byte[] raw,bool signed)
    {
        if(raw is null)throw Invalid();
        using var document=PreparedDirectorJson.Parse(raw,EnvelopeLimit);
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw Invalid();
        var mode=PreparedDirectorJson.Text(root,"mode");
        if(mode is not ("heartbeat" or "recover_after_terminal"))throw Invalid();
        var heartbeat=mode=="heartbeat";
        PreparedDirectorJson.Exact(root,heartbeat
            ? signed?HeartbeatSignedFields:HeartbeatFields
            : signed?RecoverySignedFields:RecoveryFields);
        if(PreparedDirectorJson.Text(root,"schema")!=SchemaId
            || PreparedDirectorJson.Text(root,"producer_profile")!=PreparedDirectorProjectRevision.ProducerProfileId)
            throw Invalid();
        var expiry=UnixMs(root,"expires_unix_ms");
        var priorExpiry=UnixMs(root,"prior_effective_lease_expires_unix_ms");
        var nextExpiry=UnixMs(root,"next_lease_expires_unix_ms");
        if(expiry>nextExpiry || nextExpiry<=priorExpiry
            || (heartbeat ? expiry>priorExpiry || nextExpiry-priorExpiry>EffectiveLeaseLimitMs : expiry<=priorExpiry))
            throw Invalid();

        var keyId=PreparedDirectorJson.Text(root,"worker_key_id");
        if(keyId.Length!=43 || !keyId.StartsWith("wk-",StringComparison.Ordinal) || !keyId[3..].All(IsLowerHex))
            throw Invalid();
        var executor=PreparedDirectorJson.Text(root,"executor_id");
        if(executor.Length is <1 or >120 || !executor.All(static c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))
            throw Invalid();
        var projectTask=CanonicalId(root,"project_task_id");
        var projectAttempt=CanonicalId(root,"project_attempt_id");
        var priorLease=CanonicalId(root,"prior_lease_id");
        var nextLease=CanonicalId(root,"next_lease_id");
        var ids=new HashSet<string>(StringComparer.Ordinal){projectTask,projectAttempt,priorLease};
        if(ids.Count!=3 || (heartbeat ? nextLease!=priorLease : !ids.Add(nextLease)))throw Invalid();
        var index=PreparedDirectorJson.Integer(root,"continuation_index",1,2048);
        var initialReceipt=NonzeroHex(root,"initial_lease_receipt_sha256",64);
        var priorReceipt=NonzeroHex(root,"prior_effective_lease_receipt_sha256",64);
        if((index==1)!=(priorReceipt==initialReceipt))throw Invalid();

        var value=new JsonObject
        {
            ["schema"]=SchemaId,["mode"]=mode,["nonce"]=NonzeroHex(root,"nonce",64),["expires_unix_ms"]=expiry,
            ["project_task_id"]=projectTask,["revision_digest"]=NonzeroHex(root,"revision_digest",64),
            ["approval_id"]=CanonicalId(root,"approval_id"),["approval_scope_sha256"]=NonzeroHex(root,"approval_scope_sha256",64),
            ["capability_id"]=CanonicalId(root,"capability_id"),["worker_key_id"]=keyId,["executor_id"]=executor,
            ["producer_profile"]=PreparedDirectorProjectRevision.ProducerProfileId,
            ["build_sha256"]=NonzeroHex(root,"build_sha256",64),
            ["renderer_contract_sha256"]=NonzeroHex(root,"renderer_contract_sha256",64),
            ["runtime_manifest_sha256"]=NonzeroHex(root,"runtime_manifest_sha256",64),
            ["accepted_witness_sha256"]=NonzeroHex(root,"accepted_witness_sha256",64),
            ["shot_mapping_sha256"]=NonzeroHex(root,"shot_mapping_sha256",64),
            ["claim_witness_sha256"]=NonzeroHex(root,"claim_witness_sha256",64),
            ["project_attempt_id"]=projectAttempt,["initial_lease_receipt_sha256"]=initialReceipt,
            ["prior_effective_lease_receipt_sha256"]=priorReceipt,["prior_lease_id"]=priorLease,
            ["prior_lease_token_sha256"]=NonzeroHex(root,"prior_lease_token_sha256",64),
            ["prior_effective_lease_expires_unix_ms"]=priorExpiry,["continuation_index"]=index,
            ["next_lease_id"]=nextLease,["next_lease_expires_unix_ms"]=nextExpiry,
        };
        if(!heartbeat)value["settled_terminal_receipt_sha256"]=NonzeroHex(root,"settled_terminal_receipt_sha256",64);
        byte[]? signature=signed?Convert.FromHexString(NonzeroHex(root,"signature",128)):null;
        var prefix=Encoding.UTF8.GetBytes(SchemaId+"\n");
        var canonical=CanonicalJson.Serialize(value);
        return new Encoded([.. prefix,.. canonical],expiry,priorExpiry,nextExpiry,heartbeat,keyId,signature);
    }

    private static long UnixMs(JsonElement root,string field)
    {
        var element=root.GetProperty(field);
        if(element.ValueKind!=JsonValueKind.Number || !element.TryGetInt64(out var value) || value is <1 or >UnixMsMax)
            throw Invalid();
        return value;
    }
    private static string NonzeroHex(JsonElement root,string field,int length)
    {
        var value=PreparedDirectorJson.Text(root,field);
        if(value.Length!=length || !value.All(IsLowerHex) || value.All(static c=>c=='0'))throw Invalid();
        return value;
    }
    private static bool IsLowerHex(char value)=>value is >= '0' and <= '9' or >= 'a' and <= 'f';
    private static string CanonicalId(JsonElement root,string field)
    {
        var value=PreparedDirectorJson.Text(root,field);
        if(!Guid.TryParseExact(value,"D",out var id)||id==Guid.Empty||id.ToString("D")!=value)throw Invalid();
        return value;
    }
    private static InvalidDataException Invalid()=>new("PREPARED_DIRECTOR_CONTINUATION_INVALID_OR_STALE");
    private sealed record Encoded(byte[] Payload,long Expiry,long PriorExpiry,long NextExpiry,bool Heartbeat,string WorkerKeyId,byte[]? Signature);
}
