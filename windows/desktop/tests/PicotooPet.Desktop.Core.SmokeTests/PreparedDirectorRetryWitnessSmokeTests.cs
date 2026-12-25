using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Public synthetic closed attempt2 branch of existing reservation and terminal
/// signature domains; no actual retry, lease, owner grant, signer, renderer or media.</summary>
internal static class PreparedDirectorRetryWitnessSmokeTests
{
    private const string ContinuationSchema="picotoopet.prepared-director-project-lease-continuation/1";
    private const string OldReservation="0c0196f7f01b80c828b0286fa8efc3cfab60834aac07b5914a0824b475fb5e89";
    private const string OldFailureSigned="019bcd997acb3c0486b183c65037327b4c6fef179c958e5def7bc8639b82d4d6";
    private const string OldFailureReceipt="05edad879f75eb41ccb4869f1e89a8dd959050c213630dac4a6b3902cc99b7a8";
    private const string HeartbeatReceipt="1887b8c11b2a77c50f426c51249acb31f12855a3393daea7b6beb9f4ead3ef61";
    private const string RecoverySigned="efcf179ad47b7da0ba226500b9a107b6ef2d87bef991a86abe7bd083578eaff5";
    private const string NewTokenSha="06dcb600d5beaa7a4dbbbbda6b1247b2dfd5a68cd16312bd588783332f3dc57b";
    private const string NewReceipt="40b4ef94c30e9b99a62506241cf185ccd8b80d8c34dba7f82a796eaeec755da7";
    private const string ReservationPayloadSha="e03ab578a3b54d4b862b485f4d69cd52e73f24dcac0f7906ccac664a5a3428dd";
    private const string ReservationSig="974c557df672d85e513afd3b93db75c2818c8c054d720c0c69a65eaea0a071ce6aba637a9eac785ec0e664524b239990475c331d532ffb2a0edcff95a812fc06";
    private const string ReservationSigned="4067038035c70b93dea4e69820a626442cce22d6ded9885db2ec2a06e29b3c7f";
    private const string RetryReceipt="5cc1e91800b89ba846aca041ee0ad9bf075c03f1cda2c376f8494294fdb7ecf4";
    private const string TerminalPayloadSha="940bf4486fceb9d8f78629da2de4ea9796e2e595565de06e8736e134cccbd0b7";
    private const string TerminalSig="bc964db36141550036df892cb20a68c6d531b14c8d2aed484dcf4bce46f2d9c7c482c5a484160ccc4e5f0f32bdbf9bb9c5dff522c20b965210de4519c242740d";
    private const string TerminalSigned="08bc37b26e47a486be077771e0b443bd27724f71dae0d742a49920a8f0b5763a";
    private const long ReservationNow=1798157036000L,ReservationExpiry=1798157066000L,RetryCutoff=1798157155000L;
    private const long TerminalNow=1798157156000L,TerminalExpiry=1798157166000L;
    private static readonly string[] PriorFields=["previous_terminal_receipt_sha256","previous_reservation_receipt_sha256","previous_run_id","previous_prompt_id"];
    private static readonly string[] CurrentIds=["project_task_id","shot_task_id","lease_id","project_attempt_id","run_id","reservation_id"];
    private static readonly string[] PriorDigests=["previous_terminal_receipt_sha256","previous_reservation_receipt_sha256"];
    private static readonly string[] CopyScope=["project_task_id","revision_digest","approval_id","approval_scope_sha256","capability_id",
        "worker_key_id","executor_id","producer_profile","build_sha256","renderer_contract_sha256","runtime_manifest_sha256",
        "accepted_witness_sha256","shot_mapping_sha256","claim_witness_sha256","project_attempt_id"];
    private static readonly string[] OutputFields=["output_sha256","output_bytes","output_width","output_height","output_frames","output_fps","output_mime_type","media_probe_sha256"];

    internal static void Run()
    {
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        try
        {
            var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
            var prior=PreparedDirectorReservationWitnessSmokeTests.Fixture(seed);
            var (_,failure)=PreparedDirectorTerminalWitnessSmokeTests.Fixture(seed);
            // Existing attempt1 parity must actually remain supported, not merely a copied hash.
            var oldReservationSigned=Sign(prior,seed,PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(prior)));
            PreparedDirectorReservationWitnessEncoding.VerifyExact(Raw(oldReservationSigned),Raw(prior),key,1798156846000L);
            var oldTerminalPayload=PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(Raw(failure));
            var oldTerminalSigned=Sign(failure,seed,oldTerminalPayload);
            PreparedDirectorTerminalWitnessEncoding.VerifyExact(Raw(oldTerminalSigned),Raw(failure),key,1798156975000L);
            SmokeAssert.Equal("61367748c2c4ef22558480853a75db3f761d4e082a75a40676bafdbfc09f0559",Hash(Raw(oldReservationSigned)),"unchanged original reservation complete signed SHA");
            SmokeAssert.Equal(OldFailureSigned,Hash(Raw(oldTerminalSigned)),"unchanged original known failure signed proof");
            var retry=RetryFixture(prior,failure,oldTerminalSigned,seed,key);
            byte[] retryPayload;
            try{retryPayload=PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(retry));}
            catch(InvalidDataException){throw new InvalidOperationException("PREPARED_DIRECTOR_RETRY_RED: attempt2 reservation branch absent");}
            var signedRetry=CheckGolden(retry,retryPayload,seed,key,ReservationNow,false,2326,ReservationPayloadSha,ReservationSig,ReservationSigned);
            var terminal=RetryTerminal(retry,signedRetry);
            byte[] terminalPayload;
            try{terminalPayload=PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(Raw(terminal));}
            catch(InvalidDataException){throw new InvalidOperationException("PREPARED_DIRECTOR_RETRY_RED: attempt2 terminal branch absent");}
            _=CheckGolden(terminal,terminalPayload,seed,key,TerminalNow,true,3118,TerminalPayloadSha,TerminalSig,TerminalSigned);
            var secondFailure=Clone(terminal);foreach(var field in OutputFields)secondFailure.Remove(field);
            secondFailure["outcome"]="known_failure";secondFailure["failure_code"]="COMFY_EXECUTION_FAILED";
            Verify(Sign(secondFailure,seed,Unsigned(secondFailure,true)),secondFailure,key,TerminalNow,true);
            CheckStrict(prior,failure,retry,terminal,seed,key);
        }
        finally{CryptographicOperations.ZeroMemory(seed);}
    }
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string HashText(string value)=>Hash(Encoding.UTF8.GetBytes(value));
    private static JsonObject Clone(JsonObject value)=>value.DeepClone().AsObject();
    private static string Text(JsonObject value,string name)=>value[name]!.GetValue<string>();
    private static byte[] Unsigned(JsonObject value,bool terminal)=>terminal
        ?PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(Raw(value)):PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(value));
    private static void Verify(JsonObject signed,JsonObject expected,byte[] key,long now,bool terminal)
    {
        if(terminal)PreparedDirectorTerminalWitnessEncoding.VerifyExact(Raw(signed),Raw(expected),key,now);
        else PreparedDirectorReservationWitnessEncoding.VerifyExact(Raw(signed),Raw(expected),key,now);
    }
    private static JsonObject Sign(JsonObject unsigned,byte[] seed,byte[] payload)
    {
        var signature=new byte[64];Ed25519.Sign(seed,0,payload,0,payload.Length,signature,0);
        var result=Clone(unsigned);result["signature"]=Convert.ToHexStringLower(signature);return result;
    }
    private static void Reject(Action action,string reason)
    {
        try{action();}catch(InvalidDataException){return;}
        throw new InvalidOperationException("Retry codec admitted invalid evidence: "+reason);
    }

    private static JsonObject RetryFixture(JsonObject prior,JsonObject failure,JsonObject oldTerminalSigned,byte[] seed,byte[] key)
    {
        var failedReceipt=Clone(failure);failedReceipt.Remove("nonce");failedReceipt.Remove("expires_unix_ms");
        failedReceipt["schema"]="picotoopet.prepared-director-shot-terminal/1";failedReceipt["terminal_id"]="30000000-0000-4000-8000-000000000006";
        failedReceipt["settled_at_unix_ms"]=1798156975000L;failedReceipt["terminal_witness_sha256"]=Hash(Raw(oldTerminalSigned));
        var failedSha=Hash(Raw(failedReceipt));SmokeAssert.Equal(OldFailureReceipt,failedSha,"actual prior known-failure receipt canonical preimage");
        SmokeAssert.Equal(OldReservation,Text(failure,"reservation_receipt_sha256"),"actual prior reservation receipt");
        // Exact public synthetic recovery vector, independent of the concurrently tested continuation
        // codec. Uses only the published domain and synthetic seed. No live acceptance or token.
        var recovery=new JsonObject{["schema"]=ContinuationSchema,["mode"]="recover_after_terminal",["nonce"]=new string('b',64),
            ["expires_unix_ms"]=1798157065000L};
        foreach(var field in CopyScope)recovery[field]=prior[field]!.DeepClone();
        recovery["initial_lease_receipt_sha256"]=prior["lease_receipt_sha256"]!.DeepClone();recovery["prior_effective_lease_receipt_sha256"]=HeartbeatReceipt;
        recovery["prior_lease_id"]=prior["lease_id"]!.DeepClone();recovery["prior_lease_token_sha256"]=prior["lease_token_sha256"]!.DeepClone();
        recovery["prior_effective_lease_expires_unix_ms"]=1798157025000L;recovery["continuation_index"]=2;
        recovery["next_lease_id"]="30000000-0000-4000-8000-000000000005";recovery["next_lease_expires_unix_ms"]=RetryCutoff;
        recovery["settled_terminal_receipt_sha256"]=failedSha;
        var recoveryPayload=Encoding.UTF8.GetBytes(ContinuationSchema+"\n").Concat(Raw(recovery)).ToArray();
        var signedRecovery=Sign(recovery,seed,recoveryPayload);
        SmokeAssert.True(Ed25519.Verify(Convert.FromHexString(Text(signedRecovery,"signature")),0,key,0,recoveryPayload,0,recoveryPayload.Length),
            "actual public synthetic recovery signature");
        SmokeAssert.Equal(RecoverySigned,Hash(Raw(signedRecovery)),"independent failed-terminal recovery signed SHA");
        var newLease=Clone(recovery);newLease.Remove("nonce");newLease.Remove("expires_unix_ms");
        newLease["schema"]="picotoopet.prepared-director-project-lease-continuation-receipt/1";
        newLease["continuation_id"]="30000000-0000-4000-8000-000000000008";
        newLease["continuation_witness_sha256"]=Hash(Raw(signedRecovery));newLease["accepted_at_unix_ms"]=1798157035000L;
        newLease["effective_lease_token_sha256"]=HashText(new string('9',64)); // synthetic token hash only.
        SmokeAssert.Equal(NewTokenSha,Text(newLease,"effective_lease_token_sha256"),"synthetic new token hash");
        var newReceipt=Hash(Raw(newLease));SmokeAssert.Equal(NewReceipt,newReceipt,"actual new synthetic continuation receipt");
        var retry=Clone(prior);retry["shot_attempt"]=2;retry["lease_id"]=newLease["next_lease_id"]!.DeepClone();
        retry["lease_token_sha256"]=newLease["effective_lease_token_sha256"]!.DeepClone();
        retry["lease_receipt_sha256"]=newReceipt;retry["run_id"]="30000000-0000-4000-8000-000000000009";
        retry["nonce"]=new string('c',64);retry["expires_unix_ms"]=ReservationExpiry;
        retry["previous_terminal_receipt_sha256"]=failedSha;retry["previous_reservation_receipt_sha256"]=OldReservation;
        retry["previous_run_id"]=prior["run_id"]!.DeepClone();retry["previous_prompt_id"]=prior["run_id"]!.DeepClone();
        return retry;
    }

    private static JsonObject RetryTerminal(JsonObject retry,JsonObject signedRetry)
    {
        var receipt=Clone(retry);receipt.Remove("nonce");receipt.Remove("expires_unix_ms");
        receipt["schema"]="picotoopet.prepared-director-shot-reservation/1";
        receipt["reservation_id"]="30000000-0000-4000-8000-00000000000a";
        receipt["reservation_witness_sha256"]=Hash(Raw(signedRetry));receipt["reserved_at_unix_ms"]=ReservationNow;
        receipt["reservation_expires_unix_ms"]=RetryCutoff;
        var sha=Hash(Raw(receipt));SmokeAssert.Equal(RetryReceipt,sha,"exact canonical retry reservation receipt");
        var terminal=Clone(retry);terminal["schema"]="picotoopet.prepared-director-terminal-witness/1";
        terminal["nonce"]=new string('d',64);terminal["expires_unix_ms"]=TerminalExpiry;
        terminal["reservation_id"]=receipt["reservation_id"]!.DeepClone();
        terminal["reservation_witness_sha256"]=receipt["reservation_witness_sha256"]!.DeepClone();
        terminal["reservation_receipt_sha256"]=sha;terminal["prompt_id"]=retry["run_id"]!.DeepClone();
        terminal["submitted_journal_sha256"]=new string('5',64);terminal["history_sha256"]=new string('6',64);
        terminal["outcome"]="succeeded";terminal["output_sha256"]=new string('7',64);terminal["output_bytes"]=123457;
        terminal["output_width"]=576;terminal["output_height"]=1024;terminal["output_frames"]=49;terminal["output_fps"]=24;
        terminal["output_mime_type"]="video/mp4";terminal["media_probe_sha256"]=new string('8',64);
        return terminal;
    }
    private static JsonObject CheckGolden(JsonObject unsigned,byte[] payload,byte[] seed,byte[] key,long now,bool terminal,
        int length,string sha,string signature,string signedSha)
    {
        SmokeAssert.Equal(length,payload.Length,"independent retry payload bytes");
        SmokeAssert.Equal(sha,Hash(payload),"independent retry payload SHA");
        SmokeAssert.True(payload.AsSpan().StartsWith(Encoding.UTF8.GetBytes(Text(unsigned,"schema")+"\n")),"unchanged existing domain");
        var signed=Sign(unsigned,seed,payload);
        SmokeAssert.Equal(signature,Text(signed,"signature"),"actual synthetic Ed25519 retry signature");
        SmokeAssert.Equal(signedSha,Hash(Raw(signed)),"complete signed retry SHA");
        var extracted=terminal?PreparedDirectorTerminalWitnessEncoding.SignedPayload(Raw(signed)):PreparedDirectorReservationWitnessEncoding.SignedPayload(Raw(signed));
        SmokeAssert.True(extracted.AsSpan().SequenceEqual(payload),"exact retry canonical unsigned extraction");
        Verify(signed,unsigned,key,now,terminal);return signed;
    }
    private static void CheckStrict(JsonObject oldReservation,JsonObject oldTerminal,JsonObject retry,JsonObject terminal,byte[] seed,byte[] key)
    {
        foreach(var (original,second,isTerminal,now) in new[]{(oldReservation,retry,false,ReservationNow),(oldTerminal,terminal,true,TerminalNow)})
        {
            foreach(var field in PriorFields)
            {
                var missing=Clone(second);missing.Remove(field);Reject(()=>Unsigned(missing,isTerminal),"attempt2 requires "+field);
                var old=Clone(original);old[field]=second[field]!.DeepClone();Reject(()=>Unsigned(old,isTerminal),"attempt1 forbids "+field);
            }
            var all=Clone(original);foreach(var field in PriorFields)all[field]=second[field]!.DeepClone();
            Reject(()=>Unsigned(all,isTerminal),"attempt1 cannot carry retry scope");
            foreach(var invalid in new[]{JsonValue.Create(0)!,JsonValue.Create(1)!,JsonValue.Create(3)!,JsonValue.Create(true)!,JsonValue.Create("2")!,JsonNode.Parse("2.0")!,JsonNode.Parse("2e0")!})
            {var x=Clone(second);x["shot_attempt"]=invalid.DeepClone();Reject(()=>Unsigned(x,isTerminal),"strict shot attempt branch and max2");}
            foreach(var field in PriorDigests)
                foreach(var value in new[]{new string('0',64),new string('A',64),"short",new string('g',64)})
                {var x=Clone(second);x[field]=value;Reject(()=>Unsigned(x,isTerminal),"exact previous receipt digest "+field);}
            foreach(var bad in new[]{Guid.Empty.ToString("D"),"ABCDEF00-0000-4000-8000-000000000001","malformed"})
            {
                var x=Clone(second);x["previous_run_id"]=bad;x["previous_prompt_id"]=bad;
                Reject(()=>Unsigned(x,isTerminal),"strict canonical previous run/prompt alias");
            }
            var wrongAlias=Clone(second);wrongAlias["previous_prompt_id"]="40000000-0000-4000-8000-000000000099";
            Reject(()=>Unsigned(wrongAlias,isTerminal),"previous prompt cannot be different run");
            foreach(var field in CurrentIds.Where(second.ContainsKey))
            {
                var alias=Clone(second);alias["previous_run_id"]=second[field]!.DeepClone();alias["previous_prompt_id"]=alias["previous_run_id"]!.DeepClone();
                Reject(()=>Unsigned(alias,isTerminal),"prior run cannot alias current "+field);
            }
            var samePrior=Clone(second);samePrior["previous_terminal_receipt_sha256"]=samePrior["previous_reservation_receipt_sha256"]!.DeepClone();
            Reject(()=>Unsigned(samePrior,isTerminal),"two prior receipt domains must be distinct");
            if(isTerminal)
            {
                foreach(var field in PriorDigests)
                {
                    var alias=Clone(second);alias["reservation_receipt_sha256"]=alias[field]!.DeepClone();
                    Reject(()=>Unsigned(alias,true),"current reservation receipt cannot alias prior "+field);
                }
            }
            var extra=Clone(second);extra["previous_history"]=new JsonObject();Reject(()=>Unsigned(extra,isTerminal),"no caller-provided prior history");
            extra=Clone(second);extra["lease_token"]=new string('a',64);Reject(()=>Unsigned(extra,isTerminal),"no raw bearer");
            var raw=Encoding.UTF8.GetString(Raw(second));
            var duplicate=Encoding.UTF8.GetBytes(raw.Replace("\"shot_attempt\":2","\"shot_attempt\":2,\"shot_attempt\":2",StringComparison.Ordinal));
            Reject(()=>{_=isTerminal?PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(duplicate):PreparedDirectorReservationWitnessEncoding.UnsignedPayload(duplicate);},"duplicate retry attempt");
            var signed=Sign(second,seed,Unsigned(second,isTerminal));
            Verify(signed,second,key,now,isTerminal);
            var expired=second["expires_unix_ms"]!.GetValue<long>();
            Reject(()=>Verify(signed,second,key,expired,isTerminal),"retry signature still fresh exact nonce");
            // Valid signed but wrong prior or stable logical scope cannot satisfy independently
            // expected exact current retry even though the pure codec does not establish authority.
            foreach(var field in PriorDigests)
            {var x=Clone(second);x[field]=HashText("different-synthetic-"+field);Altered(second,x,seed,key,now,isTerminal);}
            var changedRun=Clone(second);changedRun["previous_run_id"]="40000000-0000-4000-8000-000000000099";
            changedRun["previous_prompt_id"]=changedRun["previous_run_id"]!.DeepClone();Altered(second,changedRun,seed,key,now,isTerminal);
            foreach(var field in new[]{"graph_sha256","recipe_sha256","dispatcher_fingerprint","approval_scope_sha256"})
            {var x=Clone(second);x[field]=HashText("different-synthetic-"+field);Altered(second,x,seed,key,now,isTerminal);}
        }
    }
    private static void Altered(JsonObject expected,JsonObject changed,byte[] seed,byte[] key,long now,bool terminal)
    {
        var payload=Unsigned(changed,terminal);var signed=Sign(changed,seed,payload);
        SmokeAssert.True(Ed25519.Verify(Convert.FromHexString(Text(signed,"signature")),0,key,0,payload,0,payload.Length),"valid synthetic signature on altered retry");
        Reject(()=>Verify(signed,expected,key,now,terminal),"exact independently expected retry mismatch");
    }
}
