using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>One actual temp journal, closed stock wire, public synthetic proof and injected mock Core.
/// No actual endpoint, private key, lease, authority, renderer, media bytes/device or production.</summary>
internal static class PreparedDirectorCompletionSmokeTests
{
    private const string Job="20000000-0000-4000-8000-000000000001";
    private const string Shot="20000000-0000-4000-8000-00000000000b";
    private const string RunId="30000000-0000-4000-8000-000000000003";
    private const string ReservationId="30000000-0000-4000-8000-000000000004";
    private const string TerminalId="30000000-0000-4000-8000-000000000005";
    private const string TerminalSchema="picotoopet.prepared-director-terminal-witness/1";
    private const string ReceiptSchema="picotoopet.prepared-director-shot-terminal/1";
    private const long SubmitTime=1798156845000L, Cutoff=SubmitTime+120000L, Now=Cutoff+10000L, Expiry=Now+10000L;
    private static readonly string[] OutputFields=["output_sha256","output_bytes","output_width","output_height",
        "output_frames","output_fps","output_mime_type","media_probe_sha256"];
    private static readonly string[] RemovedWitnessFields=["nonce","expires_unix_ms","signature"];
    private static readonly string[] RemovedReceiptFields=["terminal_receipt_sha256","state","hold_reason","can_continue","can_post","can_publish"];
    private static MethodInfo? _checkpoint,_settle,_recover;

    private static void InitializeFlow()
    {
        var type=typeof(ProductionExecutionService).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorTerminalCompletion");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_COMPLETION_RED: flow absent");
        _settle=type!.GetMethod("SettleObservedAsync",BindingFlags.NonPublic|BindingFlags.Static)
            ??throw new InvalidOperationException("PREPARED_DIRECTOR_COMPLETION_RED: settlement absent");
        _recover=type.GetMethod("RecoverAcceptedAsync",BindingFlags.NonPublic|BindingFlags.Static)
            ??throw new InvalidOperationException("PREPARED_DIRECTOR_COMPLETION_RED: historical read recovery absent");
        _checkpoint=typeof(ProductionSubmissionJournal).GetMethod("ReadSubmittedCheckpointSha256",BindingFlags.NonPublic|BindingFlags.Instance)
            ??throw new InvalidOperationException("PREPARED_DIRECTOR_COMPLETION_RED: checkpoint absent");
    }

    internal static async Task RunAsync()
    {
        InitializeFlow();
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
        var temp=Path.GetFullPath(Path.GetTempPath());
        var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-completion-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp)&&!Directory.Exists(root),"isolated new temp journal");
        Directory.CreateDirectory(root);
        try
        {
            var fixture=Make(seed,key);
            await SuccessWithRecoveryAsync(Path.Combine(root,"success"),fixture,seed,key).ConfigureAwait(false);
            await KnownFailureAsync(Path.Combine(root,"failure"),fixture,seed,key).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            if(Directory.Exists(root)&&Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                &&Path.GetFileName(root).StartsWith("PicotooPet-R9-completion-synthetic-",StringComparison.Ordinal)
                &&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }

    internal sealed record Fixture(ProductionSubmission Prepared,PreparedDirectorBoundGraph Graph,JsonObject Reservation,JsonObject ReservationReceipt);
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Pin(string label)=>ProductionSubmissionJournal.Hash("public-synthetic-mock-"+label);
    private static JsonObject Clone(JsonObject value)=>value.DeepClone().AsObject();
    private static string Text(JsonObject value,string field)=>value[field]!.GetValue<string>();
    private static void Same(ProductionSubmissionJournal journal,ProductionSubmission marker,string reason)
        =>SmokeAssert.Equal(marker,journal.Read(marker.JobId,marker.TaskId),reason);
    private static string PathFor(string root,ProductionSubmission marker)
        =>Path.Combine(root,ProductionSubmissionJournal.Hash(marker.JobId+"\n"+marker.TaskId)+".submission.json");
    private static string Checkpoint(ProductionSubmissionJournal journal,ProductionSubmission marker,ProductionSubmissionJournal.GpuLease gpu)
        =>(string)_checkpoint!.Invoke(journal,[marker,gpu])!;
    private static Task<ProductionSubmission> Settle(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,Fixture fixture,
        ProductionSubmission marker,byte[] queue,byte[] history,JsonObject signed,JsonObject expected,byte[] key,JsonObject? measured,
        Func<byte[],CancellationToken,Task<byte[]>> accept,Func<long>? now=null,CancellationToken ct=default)
        =>SettleRaw(journal,gpu,marker,queue,history,Raw(signed),Raw(expected),Raw(fixture.ReservationReceipt),key,
            measured is null?null:Raw(measured),accept,now??(()=>Now),ct);
    private static Task<ProductionSubmission> SettleRaw(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        ProductionSubmission marker,byte[] queue,byte[] history,byte[] signed,byte[] expected,byte[] reservation,byte[] key,byte[]? measured,
        Func<byte[],CancellationToken,Task<byte[]>> accept,Func<long> now,CancellationToken ct)
        =>(Task<ProductionSubmission>)_settle!.Invoke(null,[journal,gpu,marker,queue,history,signed,expected,reservation,key,measured,now,accept,ct])!;
    private static Task<ProductionSubmission> Recover(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,Fixture fixture,
        ProductionSubmission marker,byte[] queue,byte[] history,byte[] originalSigned,JsonObject expected,byte[] key,JsonObject? measured,
        Func<string,CancellationToken,Task<byte[]>> readAccepted,Func<long>? now=null,CancellationToken ct=default)
        =>(Task<ProductionSubmission>)_recover!.Invoke(null,[journal,gpu,marker,queue,history,originalSigned,Raw(expected),Raw(fixture.ReservationReceipt),key,
            measured is null?null:Raw(measured),now??(()=>Expiry+60000L),readAccepted,ct])!;
    private static void Reject(Action action,string reason)
    {
        try{action();}
        catch(ProductionWorkerException){return;}catch(InvalidDataException){return;}catch(ObjectDisposedException){return;}
        catch(TargetInvocationException e)when(e.InnerException is ProductionWorkerException or InvalidDataException or ObjectDisposedException){return;}
        throw new InvalidOperationException("Completion admitted invalid evidence: "+reason);
    }
    private static async Task RejectAsync(Func<Task> action,string reason)
    {
        try{await action().ConfigureAwait(false);}
        catch(ProductionWorkerException){return;}catch(InvalidDataException){return;}catch(ObjectDisposedException){return;}
        catch(TargetInvocationException e)when(e.InnerException is ProductionWorkerException or InvalidDataException or ObjectDisposedException){return;}
        throw new InvalidOperationException("Completion admitted invalid async evidence: "+reason);
    }
    private static JsonObject Sign(JsonObject unsigned,byte[] payload,byte[] seed)
    {
        var signature=new byte[64];Ed25519.Sign(seed,0,payload,0,payload.Length,signature,0);
        var result=Clone(unsigned);result["signature"]=Convert.ToHexStringLower(signature);return result;
    }
    private static JsonObject SignTerminal(JsonObject value,byte[] seed)
        =>Sign(value,PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(Raw(value)),seed);

    internal static Fixture Make(byte[] seed,byte[] key)
    {
        var (revision,graph)=PreparedDirectorNativeSmokeTests.MakeRendererFixture("first",49,Guid.Parse(Shot));
        var shot=revision.Shots[0];var recipe=shot.Recipe;
        // These opaque preceding authority pins are deliberately synthetic mock context.
        // The actual stock recipe/graph/revision and actual signed synthetic reservation agree.
        var reservation=new JsonObject
        {
            ["schema"]=PreparedDirectorReservationWitnessEncoding.SchemaId,["nonce"]=Pin("reserve-nonce"),
            ["expires_unix_ms"]=SubmitTime+10000L,["project_task_id"]=Job,["revision_digest"]=revision.CanonicalDigest,
            ["approval_id"]="10000000-0000-4000-8000-000000000001",["approval_scope_sha256"]=Pin("approval"),
            ["capability_id"]="10000000-0000-4000-8000-000000000002",["worker_key_id"]="wk-"+Hash(key)[..40],
            ["executor_id"]="synthetic-worker",["producer_profile"]=PreparedDirectorProjectRevision.ProducerProfileId,
            ["build_sha256"]=Pin("build"),["renderer_contract_sha256"]=Pin("static"),["runtime_manifest_sha256"]=Pin("runtime"),
            ["accepted_witness_sha256"]=Pin("accepted-availability"),["shot_mapping_sha256"]=Pin("mapping"),
            ["claim_witness_sha256"]=Pin("claim"),["lease_receipt_sha256"]=Pin("lease"),
            ["lease_id"]="30000000-0000-4000-8000-000000000001",["project_attempt_id"]="30000000-0000-4000-8000-000000000002",
            ["lease_token_sha256"]=Pin("token"),["shot_task_id"]=Shot,["shot_id"]=shot.ShotId,["ordinal"]=shot.Ordinal,
            ["request_id"]=recipe.RequestId,["recipe_sha256"]=recipe.RecipeSha256,["dispatcher_fingerprint"]=recipe.DispatcherFingerprint,
            ["graph_sha256"]=graph.GraphDigest,["frames"]=recipe.Frames,["shot_attempt"]=1,["run_id"]=RunId,
        };
        var signed=Sign(reservation,PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(reservation)),seed);
        PreparedDirectorReservationWitnessEncoding.VerifyExact(Raw(signed),Raw(reservation),key,SubmitTime);
        var receipt=Clone(reservation);receipt.Remove("nonce");receipt.Remove("expires_unix_ms");
        receipt["schema"]="picotoopet.prepared-director-shot-reservation/1";receipt["reservation_id"]=ReservationId;
        receipt["reservation_witness_sha256"]=Hash(Raw(signed));receipt["reserved_at_unix_ms"]=SubmitTime-1;
        receipt["reservation_expires_unix_ms"]=Cutoff;
        var state=new PreparedDirectorSubmissionState(recipe.RequestId,recipe.RecipeSha256,recipe.DispatcherFingerprint,recipe.Frames,
            1,RunId,Hash(Raw(receipt)),Text(reservation,"lease_token_sha256"),Text(reservation,"approval_scope_sha256"),
            Text(reservation,"claim_witness_sha256"),DateTimeOffset.FromUnixTimeMilliseconds(Cutoff),null,null);
        var prepared=new ProductionSubmission(Job,Shot,revision.CanonicalDigest,graph.GraphDigest,"Prepared",null,
            Renderer:ProductionSubmission.PreparedDirectorRenderer,PreparedDirector:state);
        return new(prepared,graph,reservation,receipt);
    }

    private static JsonObject ExpectedTerminal(Fixture f,string checkpoint,byte[] history,bool success,long terminalExpiry=Expiry)
    {
        var terminal=Clone(f.Reservation);terminal["schema"]=TerminalSchema;terminal["nonce"]=Pin(success?"success-nonce":"failure-nonce");
        terminal["expires_unix_ms"]=terminalExpiry;terminal["reservation_id"]=Text(f.ReservationReceipt,"reservation_id");
        terminal["reservation_witness_sha256"]=Text(f.ReservationReceipt,"reservation_witness_sha256");
        terminal["reservation_receipt_sha256"]=Hash(Raw(f.ReservationReceipt));terminal["prompt_id"]=Text(f.Reservation,"run_id");
        terminal["submitted_journal_sha256"]=checkpoint;terminal["history_sha256"]=Hash(history);
        terminal["outcome"]=success?"succeeded":"known_failure";
        if(success)
        {
            // Synthetic independent probe facts only. No output file, decoding, audio or media authority.
            terminal["output_sha256"]=Pin("output");terminal["output_bytes"]=123456;terminal["output_width"]=576;
            terminal["output_height"]=1024;terminal["output_frames"]=49;terminal["output_fps"]=24;
            terminal["output_mime_type"]="video/mp4";terminal["media_probe_sha256"]=Pin("measured-probe");
        }
        else terminal["failure_code"]="COMFY_EXECUTION_FAILED";
        return terminal;
    }
    private static JsonObject Measured(JsonObject expected)
    {
        var value=new JsonObject();foreach(var field in OutputFields)value[field]=expected[field]!.DeepClone();return value;
    }
    private static void RehashReceipt(JsonObject receipt)
    {
        var immutable=Clone(receipt);foreach(var field in RemovedReceiptFields)immutable.Remove(field);
        immutable["schema"]=ReceiptSchema;
        receipt["terminal_receipt_sha256"]=Hash(Raw(immutable));
    }
    private static JsonObject Receipt(JsonObject signed,long acceptedAt=Now+1,string acceptedId=TerminalId)
    {
        var receipt=Clone(signed);foreach(var field in RemovedWitnessFields)receipt.Remove(field);
        receipt.Remove("schema");receipt["terminal_id"]=acceptedId;receipt["terminal_witness_sha256"]=Hash(Raw(signed));
        receipt["settled_at_unix_ms"]=acceptedAt;receipt["state"]=Text(signed,"outcome")=="succeeded"?"TERMINAL_SUCCEEDED":"TERMINAL_KNOWN_FAILURE";
        receipt["hold_reason"]="LEASE_EXPIRED";receipt["can_continue"]=false;receipt["can_post"]=false;receipt["can_publish"]=false;
        RehashReceipt(receipt);return receipt;
    }
    private static async Task SuccessWithRecoveryAsync(string root,Fixture f,byte[] seed,byte[] key)
    {
        var journal=new ProductionSubmissionJournal(root);using var gpu=journal.AcquireGpu();
        var prepared=f.Prepared;var sends=0;var accepted=0;
        _=journal.CompareAndSavePreparedDirector(null,prepared,gpu);
        Reject(()=>Checkpoint(journal,prepared,gpu),"no Submitted checkpoint before durable submission");
        Task<ProductionSubmission> Authority(ProductionSubmission marker,CancellationToken _)=>Task.FromResult(marker);
        Task<string> LoseReply(ProductionSubmission marker,JsonObject graph,CancellationToken _)
        {
            sends++;Same(journal,marker,"durable Submitting before single mock POST");
            var envelope=PreparedDirectorRendererWire.BuildPromptEnvelope(marker,graph);
            SmokeAssert.Equal(RunId,Text(envelope,"prompt_id"),"owned exact run");
            throw new IOException("synthetic lost POST reply");
        }
        await RejectAsync(()=>PreparedDirectorSubmissionFlow.SubmitOnceAsync(journal,gpu,prepared,f.Graph,Authority,LoseReply,
            ()=>DateTimeOffset.FromUnixTimeMilliseconds(Cutoff),CancellationToken.None),"original cutoff is not send permission").ConfigureAwait(false);
        SmokeAssert.Equal(0,sends,"expired original cutoff makes zero sends");Same(journal,prepared,"pre-intent unchanged");
        try
        {
            _=await PreparedDirectorSubmissionFlow.SubmitOnceAsync(journal,gpu,prepared,f.Graph,Authority,LoseReply,
                ()=>DateTimeOffset.FromUnixTimeMilliseconds(SubmitTime),CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException("expected mock lost reply");
        }
        catch(IOException){}
        var submitting=journal.Read(Job,Shot)!;SmokeAssert.Equal("Submitting",submitting.Phase,"lost reply durable uncertainty");
        Reject(()=>Checkpoint(journal,submitting,gpu),"only exact durable Submitted gets checkpoint");
        var empty=Raw(PreparedDirectorRendererWireSmokeTests.Queue());var missing=Raw(new JsonObject());
        var still=await PreparedDirectorSubmissionFlow.ReconcilePromptAsync(journal,gpu,submitting,(marker,_)=>
        {
            var observed=PreparedDirectorRendererWire.Observe(marker,empty,missing);
            SmokeAssert.Equal("Unresolved",observed.State,"absent queue/history is not failure or retry");
            return Task.FromResult<ProductionSubmission?>(null);
        },CancellationToken.None).ConfigureAwait(false);
        SmokeAssert.Equal(submitting,still,"unknown remains original intent");
        var active=Raw(PreparedDirectorRendererWireSmokeTests.Active(f.Graph.CopyGraph()));
        var submitted=await PreparedDirectorSubmissionFlow.ReconcilePromptAsync(journal,gpu,submitting,(marker,_)=>
        {
            var observed=PreparedDirectorRendererWire.Observe(marker,active,missing);
            SmokeAssert.Equal("Active",observed.State,"exact original run recovery");
            return Task.FromResult<ProductionSubmission?>(marker with{Phase="Submitted",PromptId=observed.PromptId});
        },CancellationToken.None).ConfigureAwait(false);
        SmokeAssert.Equal(1,sends,"read-only recovery did not repost");
        var path=PathFor(root,submitted);var original=File.ReadAllBytes(path);
        var checkpoint=Checkpoint(journal,submitted,gpu);
        SmokeAssert.Equal(Hash(original),checkpoint,"checkpoint exact persisted bytes, not serialization");
        var history=Raw(PreparedDirectorRendererWireSmokeTests.History(f.Graph.CopyGraph(),true));
        var expected=ExpectedTerminal(f,checkpoint,history,true);var signed=SignTerminal(expected,seed);var measured=Measured(expected);
        var receipt=Receipt(signed);
        SmokeAssert.True(Now>Cutoff,"historical terminal reconciliation after original POST cutoff");
        Task<byte[]> Accept(byte[] witness,CancellationToken _)
        {
            accepted++;Same(journal,submitted,"mock authenticated Core receipt only after exact Submitted");
            SmokeAssert.True(witness.AsSpan().SequenceEqual(Raw(signed)),"exact signed terminal witness sent");
            // The Core callback can acquire the journal lock; it must never be held across the callback.
            SmokeAssert.Equal(checkpoint,Checkpoint(journal,submitted,gpu),"no journal lock across callback");
            return Task.FromResult(Raw(receipt));
        }
        await RejectAsync(()=>Settle(journal,gpu,f,submitting,empty,history,signed,expected,key,measured,Accept),"no terminal signing/settlement from Submitting").ConfigureAwait(false);
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,active,history,signed,expected,key,measured,Accept),"active/history overlap unresolved").ConfigureAwait(false);
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,missing,signed,expected,key,measured,Accept),"absent history unresolved").ConfigureAwait(false);
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,null,Accept),"descriptor without independent output facts").ConfigureAwait(false);
        var wrongMeasure=Clone(measured);wrongMeasure["media_probe_sha256"]=Pin("wrong-probe");
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,wrongMeasure,Accept),"probe mismatch").ConfigureAwait(false);
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,measured,Accept,()=>Expiry),"fresh terminal challenge still required").ConfigureAwait(false);
        foreach(var field in new[]{"submitted_journal_sha256","history_sha256","reservation_receipt_sha256","lease_token_sha256","approval_scope_sha256","claim_witness_sha256","graph_sha256","recipe_sha256"})
        {
            var altered=Clone(expected);altered[field]=Pin("wrong-"+field);
            await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,SignTerminal(altered,seed),altered,key,measured,Accept),"valid signature with wrong local "+field).ConfigureAwait(false);
        }
        var wrongReservation=Clone(f.ReservationReceipt);wrongReservation["reservation_id"]="30000000-0000-4000-8000-000000000099";
        await RejectAsync(()=>Settle(journal,gpu,f with{ReservationReceipt=wrongReservation},submitted,empty,history,signed,expected,key,measured,Accept),"retained reservation receipt bytes changed").ConfigureAwait(false);
        var amendedCutoff=Clone(f.ReservationReceipt);amendedCutoff["reservation_expires_unix_ms"]=Cutoff+120000L;
        await RejectAsync(()=>Settle(journal,gpu,f with{ReservationReceipt=amendedCutoff},submitted,empty,history,signed,expected,key,measured,Accept),"original one-shot cutoff never extends").ConfigureAwait(false);
        var foreignReservation=Clone(expected);foreignReservation["reservation_id"]="30000000-0000-4000-8000-000000000099";
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,SignTerminal(foreignReservation,seed),foreignReservation,key,measured,Accept),"valid signed but foreign reservation ID").ConfigureAwait(false);
        var foreignWitness=Clone(expected);foreignWitness["reservation_witness_sha256"]=Pin("foreign-original-reservation-witness");
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,SignTerminal(foreignWitness,seed),foreignWitness,key,measured,Accept),"valid signed but foreign prior witness").ConfigureAwait(false);
        // Use an internally valid short challenge window around the original reservation time.
        // A rolled-back local clock must not trigger a fresh acceptance or historical lookup.
        var oldWindow=Clone(expected);oldWindow["expires_unix_ms"]=SubmitTime+10000L;
        var oldSigned=SignTerminal(oldWindow,seed);
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,oldSigned,oldWindow,key,measured,Accept,()=>SubmitTime-2),
            "fresh local clock before retained original reservation").ConfigureAwait(false);
        var clockReads=0;
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,oldSigned,oldWindow,key,measured,Accept,
            ()=>clockReads++==0?SubmitTime:SubmitTime-2),"final fresh clock regression before callback").ConfigureAwait(false);
        SmokeAssert.True(clockReads>=2,"final pre-callback clock actually exercised");
        var oldLookupCalls=0;
        Task<byte[]> OldLookup(string _,CancellationToken __){oldLookupCalls++;throw new InvalidOperationException("unexpected historical read");}
        await RejectAsync(()=>Recover(journal,gpu,f,submitted,empty,history,Raw(oldSigned),oldWindow,key,measured,OldLookup,()=>SubmitTime-2),
            "historical read local clock before original reservation").ConfigureAwait(false);
        var historicalClockReads=0;
        await RejectAsync(()=>Recover(journal,gpu,f,submitted,empty,history,Raw(oldSigned),oldWindow,key,measured,OldLookup,
            ()=>historicalClockReads++==0?SubmitTime:SubmitTime-2),"historical lookup final clock regression").ConfigureAwait(false);
        SmokeAssert.True(historicalClockReads>=2 && oldLookupCalls==0,"historical pre-lookup clock checked without actual read");
        SmokeAssert.Equal(0,accepted,"invalid evidence never reaches mock Core");
        Same(journal,submitted,"all invalid evidence retains original Submitted");
        SmokeAssert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(original),"unaccepted proof never changes persisted bytes");
        // A lost terminal acceptance response does not imply failure or allow another POST.
        try
        {
            _=await Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,measured,(_,_)=>throw new IOException("synthetic lost Core terminal receipt")).ConfigureAwait(false);
            throw new InvalidOperationException("expected lost terminal receipt");
        }
        catch(IOException){}
        Same(journal,submitted,"lost Core receipt remains Submitted");
        foreach(var mutation in new Action<JsonObject>[]
        {
            x=>x["terminal_witness_sha256"]=Pin("foreign-witness"),x=>x["history_sha256"]=Pin("foreign-history"),
            x=>x["terminal_id"]=RunId,x=>x["output_bytes"]=123457,x=>x["settled_at_unix_ms"]=Expiry,
            x=>x["settled_at_unix_ms"]=SubmitTime-2,x=>x["schema"]=ReceiptSchema,
            x=>x["state"]="TERMINAL_KNOWN_FAILURE",x=>x["can_post"]=true,
        })
        {
            var wrong=Clone(receipt);mutation(wrong);RehashReceipt(wrong);
            await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,measured,(_,_)=>Task.FromResult(Raw(wrong))),"mismatched self-consistent mock Core receipt").ConfigureAwait(false);
        }
        var broken=Clone(receipt);broken["terminal_receipt_sha256"]=Pin("bad-receipt");
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,measured,(_,_)=>Task.FromResult(Raw(broken))),"invalid receipt digest").ConfigureAwait(false);
        using(var cancelled=new CancellationTokenSource())
        {
            Task<byte[]> CancelAfterReply(byte[] witness,CancellationToken ct)
            {var result=Accept(witness,ct);cancelled.Cancel();return result;}
            try
            {
                _=await Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,measured,CancelAfterReply,ct:cancelled.Token).ConfigureAwait(false);
                throw new InvalidOperationException("expected cancellation before terminal CAS");
            }
            catch(OperationCanceledException){}
            Same(journal,submitted,"cancelled acceptance retained Submitted");
            SmokeAssert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(original),"cancelled acceptance preserves exact marker bytes");
        }
        // Same semantic marker with changed bytes is NOT the signed Submitted checkpoint.
        Task<byte[]> RewriteDuringAcceptance(byte[] witness,CancellationToken ct)
        {
            var result=Accept(witness,ct);File.AppendAllText(path," ");return result;
        }
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,measured,RewriteDuringAcceptance),"raw journal changed while callback in flight").ConfigureAwait(false);
        Same(journal,submitted,"changed bytes not overwritten by settlement");
        SmokeAssert.True(!File.ReadAllBytes(path).AsSpan().SequenceEqual(original),"actual changed raw checkpoint retained");
        File.WriteAllBytes(path,original); // restore ONLY this isolated synthetic fixture for the next exact test.
        Task<byte[]> LoseLease(byte[] witness,CancellationToken ct)
        {var result=Accept(witness,ct);gpu.Dispose();return result;}
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,measured,LoseLease),"released GPU lease cannot commit").ConfigureAwait(false);
        Same(journal,submitted,"released lease preserves Submitted");
        var reopened=new ProductionSubmissionJournal(root);
        using var resumed=reopened.AcquireGpu(); // previous lease already disposed; new instance models restart.
        // The original public synthetic signed envelope is retained. Real caller restoration must
        // use bounded durable bytes or authenticated Core retrieval of that exact accepted proof.
        var originalSigned=Raw(signed);var originalWitnessSha=Hash(originalSigned);var historicalReads=0;
        SmokeAssert.True(Expiry+60000L>Expiry,"read-only recovery is after the original nonce expired");
        var priorFreshCalls=accepted;
        await RejectAsync(()=>Settle(reopened,resumed,f,submitted,empty,history,signed,expected,key,measured,Accept,()=>Expiry+60000L),
            "expired original nonce never goes through fresh acceptance").ConfigureAwait(false);
        SmokeAssert.Equal(priorFreshCalls,accepted,"expired fresh path cannot invoke acceptance callback");
        Task<byte[]> ReadAccepted(string witnessSha,CancellationToken _)
        {
            historicalReads++;SmokeAssert.Equal(originalWitnessSha,witnessSha,"exact immutable accepted witness lookup, not new POST");
            Same(reopened,submitted,"read-only accepted history still exact Submitted");
            SmokeAssert.Equal(checkpoint,Checkpoint(reopened,submitted,resumed),"same durable checkpoint after restart");
            return Task.FromResult(Raw(receipt));
        }
        var absentReads=historicalReads;
        await RejectAsync(()=>Recover(reopened,resumed,f,submitted,empty,history,[],expected,key,measured,ReadAccepted),
            "no original signed proof cannot recover").ConfigureAwait(false);
        var wrongKey=(byte[])key.Clone();wrongKey[0]^=1;
        await RejectAsync(()=>Recover(reopened,resumed,f,submitted,empty,history,originalSigned,expected,wrongKey,measured,ReadAccepted),
            "wrong original registered signature cannot query accepted history").ConfigureAwait(false);
        SmokeAssert.Equal(absentReads,historicalReads,"no read before exact original proof authentication");
        await RejectAsync(()=>Recover(reopened,resumed,f,submitted,empty,history,originalSigned,expected,key,measured,(_,_)=>Task.FromResult(Array.Empty<byte>())),
            "absent accepted historical receipt remains Submitted").ConfigureAwait(false);
        var wrongAccepted=Clone(receipt);wrongAccepted["terminal_witness_sha256"]=Pin("different-accepted-witness");RehashReceipt(wrongAccepted);
        await RejectAsync(()=>Recover(reopened,resumed,f,submitted,empty,history,originalSigned,expected,key,measured,(_,_)=>Task.FromResult(Raw(wrongAccepted))),
            "historical receipt for another signed witness rejected").ConfigureAwait(false);
        var lateAccepted=Clone(receipt);lateAccepted["settled_at_unix_ms"]=Expiry;RehashReceipt(lateAccepted);
        await RejectAsync(()=>Recover(reopened,resumed,f,submitted,empty,history,originalSigned,expected,key,measured,(_,_)=>Task.FromResult(Raw(lateAccepted))),
            "historically accepted timestamp cannot be at original expiry").ConfigureAwait(false);
        var prematureAccepted=Clone(receipt);prematureAccepted["settled_at_unix_ms"]=Expiry-30001L;RehashReceipt(prematureAccepted);
        await RejectAsync(()=>Recover(reopened,resumed,f,submitted,empty,history,originalSigned,expected,key,measured,(_,_)=>Task.FromResult(Raw(prematureAccepted))),
            "historical acceptance before original challenge freshness window rejected").ConfigureAwait(false);
        Same(reopened,submitted,"all incomplete accepted history retains exact Submitted");
        var settled=await Recover(reopened,resumed,f,submitted,empty,history,originalSigned,expected,key,measured,ReadAccepted).ConfigureAwait(false);
        SmokeAssert.Equal("Settled",settled.Phase,"only exact historical authenticated acceptance settles");
        var proof=settled.PreparedDirector!.Terminal!;
        SmokeAssert.Equal("succeeded",proof.Outcome,"exact accepted success");SmokeAssert.Equal(Hash(history),proof.HistorySha256,"observed history");
        SmokeAssert.Equal(Text(receipt,"terminal_receipt_sha256"),proof.CoreReceiptSha256,"accepted Core immutable receipt");
        SmokeAssert.Equal(Text(measured,"output_sha256"),proof.OutputSha256,"independent synthetic measured output bound");
        Same(reopened,settled,"settled actual journal persisted");SmokeAssert.Equal(1,sends,"all terminal recovery never rePOSTed");
        var previous=historicalReads;await RejectAsync(()=>Recover(reopened,resumed,f,submitted,empty,history,originalSigned,expected,key,measured,ReadAccepted),
            "stale Submitted cannot settle twice").ConfigureAwait(false);
        SmokeAssert.Equal(previous,historicalReads,"settled replay cannot query Core again");
    }

    private static async Task<(ProductionSubmission Marker,byte[] RawMarker)> KnownFailureAsync(string root,Fixture f,byte[] seed,byte[] key)
    {
        var journal=new ProductionSubmissionJournal(root);using var gpu=journal.AcquireGpu();var prepared=f.Prepared;
        _=journal.CompareAndSavePreparedDirector(null,prepared,gpu);
        var sends=0;
        var submitted=await PreparedDirectorSubmissionFlow.SubmitOnceAsync(journal,gpu,prepared,f.Graph,(p,_)=>Task.FromResult(p),
            (p,g,_)=>{sends++;var envelope=PreparedDirectorRendererWire.BuildPromptEnvelope(p,g);SmokeAssert.Equal(RunId,Text(envelope,"prompt_id"),"exact one-shot envelope");return Task.FromResult(PreparedDirectorRendererWire.ReadPromptId(p,Raw(PreparedDirectorRendererWireSmokeTests.ResponseJson())));},
            ()=>DateTimeOffset.FromUnixTimeMilliseconds(SubmitTime),CancellationToken.None).ConfigureAwait(false);
        var history=Raw(PreparedDirectorRendererWireSmokeTests.History(f.Graph.CopyGraph(),false));var empty=Raw(PreparedDirectorRendererWireSmokeTests.Queue());
        var expected=ExpectedTerminal(f,Checkpoint(journal,submitted,gpu),history,false);var signed=SignTerminal(expected,seed);var receipt=Receipt(signed);
        var calls=0;Task<byte[]> Accept(byte[] witness,CancellationToken _)
        {calls++;SmokeAssert.True(witness.AsSpan().SequenceEqual(Raw(signed)),"exact signed known failure");return Task.FromResult(Raw(receipt));}
        var fakeOutput=Measured(ExpectedTerminal(f,Checkpoint(journal,submitted,gpu),history,true));
        await RejectAsync(()=>Settle(journal,gpu,f,submitted,empty,history,signed,expected,key,fakeOutput,Accept),"known failure cannot carry output").ConfigureAwait(false);
        SmokeAssert.Equal(0,calls,"mixed failure/output never reaches Core");
        var mutableQueue=(byte[])empty.Clone();var mutableHistory=(byte[])history.Clone();var mutableSigned=Raw(signed);
        var mutableExpected=Raw(expected);var mutableReservation=Raw(f.ReservationReceipt);var mutableKey=(byte[])key.Clone();
        Task<byte[]> MutateCallerInputs(byte[] witness,CancellationToken ct)
        {
            var result=Accept(witness,ct);
            // The already verified original snapshot must not quietly change because a caller
            // mutates arrays while the mock authority request is in flight.
            Array.Fill(mutableQueue,(byte)255);Array.Fill(mutableHistory,(byte)255);Array.Fill(mutableSigned,(byte)255);
            Array.Fill(mutableExpected,(byte)255);Array.Fill(mutableReservation,(byte)255);Array.Fill(mutableKey,(byte)255);
            Array.Fill(witness,(byte)255); // callback receives its own disposable bytes
            return result;
        }
        var settled=await SettleRaw(journal,gpu,submitted,mutableQueue,mutableHistory,mutableSigned,mutableExpected,mutableReservation,mutableKey,
            null,MutateCallerInputs,()=>Now,CancellationToken.None).ConfigureAwait(false);
        SmokeAssert.Equal("Settled",settled.Phase,"positive exact known failure settled");
        var proof=settled.PreparedDirector!.Terminal!;SmokeAssert.Equal("known_failure",proof.Outcome,"actual execution_error evidence");
        SmokeAssert.Equal("COMFY_EXECUTION_FAILED",proof.FailureCode,"only exact known failure");
        SmokeAssert.True(proof.OutputSha256 is null && proof.OutputBytes is null,"no fake failed output");
        SmokeAssert.Equal(Text(receipt,"terminal_receipt_sha256"),proof.CoreReceiptSha256,"accepted failure receipt");
        Same(journal,settled,"durable failure retained");SmokeAssert.Equal(1,sends,"no retry during historical reconciliation");SmokeAssert.Equal(1,calls,"one accepted exact failure");
        return (settled,File.ReadAllBytes(PathFor(root,settled)));
    }

    internal static async Task RunRetryBindingAsync()
    {
        InitializeFlow();
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
        var temp=Path.GetFullPath(Path.GetTempPath());
        var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-retry-binding-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp)&&!Directory.Exists(root),"isolated synthetic retry binding journal");
        Directory.CreateDirectory(root);
        try
        {
            var initial=Make(seed,key);
            // Obtain actual persisted first known-failure marker through previous verified mock completion.
            var (previous,bytes)=await KnownFailureAsync(Path.Combine(root,"prior"),initial,seed,key).ConfigureAwait(false);
            // Each isolated copied synthetic marker is deliberately identical. No product journal, live
            // lease or renderer. First mismatch is the genuine RED for the old local completion gate.
            await RetryBindingCaseAsync(Path.Combine(root,"wrong-terminal"),initial,previous,bytes,seed,key,"terminal").ConfigureAwait(false);
            await RetryBindingCaseAsync(Path.Combine(root,"wrong-reservation"),initial,previous,bytes,seed,key,"reservation").ConfigureAwait(false);
            await RetryBindingCaseAsync(Path.Combine(root,"wrong-run"),initial,previous,bytes,seed,key,"run").ConfigureAwait(false);
            await RetryBindingCaseAsync(Path.Combine(root,"exact"),initial,previous,bytes,seed,key,"exact").ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            if(Directory.Exists(root)&&Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                &&Path.GetFileName(root).StartsWith("PicotooPet-R9-retry-binding-synthetic-",StringComparison.Ordinal)
                &&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }

    private static async Task RetryBindingCaseAsync(string root,Fixture initial,ProductionSubmission previous,byte[] previousBytes,
        byte[] seed,byte[] key,string variant)
    {
        const long retrySubmit=1798157035000L,retryCutoff=retrySubmit+120000L,retryNow=retryCutoff+10000L,retryExpiry=retryNow+10000L;
        const string newRun="30000000-0000-4000-8000-000000000009",newReservationId="30000000-0000-4000-8000-00000000000a";
        const string newTerminalId="30000000-0000-4000-8000-00000000000b";
        var prior=previous.PreparedDirector!;
        SmokeAssert.Equal("known_failure",prior.Terminal!.Outcome,"actual retained positive previous failure");
        var reservation=Clone(initial.Reservation);reservation["shot_attempt"]=2;
        reservation["nonce"]=Pin("retry-reservation-nonce");reservation["expires_unix_ms"]=retrySubmit+10000L;
        reservation["run_id"]=newRun;reservation["lease_id"]="30000000-0000-4000-8000-000000000008";
        reservation["lease_token_sha256"]=Pin("retry-effective-token");reservation["lease_receipt_sha256"]=Pin("retry-effective-receipt");
        reservation["previous_terminal_receipt_sha256"]=variant=="terminal"?Pin("foreign-prior-terminal"):prior.Terminal!.CoreReceiptSha256;
        reservation["previous_reservation_receipt_sha256"]=variant=="reservation"?Pin("foreign-prior-reservation"):prior.ReservationSha256;
        reservation["previous_run_id"]=variant=="run"?"40000000-0000-4000-8000-000000000099":prior.RunId;
        reservation["previous_prompt_id"]=reservation["previous_run_id"]!.DeepClone();
        var signedReserve=Sign(reservation,PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(reservation)),seed);
        PreparedDirectorReservationWitnessEncoding.VerifyExact(Raw(signedReserve),Raw(reservation),key,retrySubmit);
        var reserveReceipt=Clone(reservation);reserveReceipt.Remove("nonce");reserveReceipt.Remove("expires_unix_ms");
        reserveReceipt["schema"]="picotoopet.prepared-director-shot-reservation/1";reserveReceipt["reservation_id"]=newReservationId;
        reserveReceipt["reservation_witness_sha256"]=Hash(Raw(signedReserve));reserveReceipt["reserved_at_unix_ms"]=retrySubmit-1;
        reserveReceipt["reservation_expires_unix_ms"]=retryCutoff;
        // Current reservation is strictly self-consistent, but negative cases do not describe the
        // exact previous failure actually retained in the local journal. A mere current receipt/signature
        // is not sufficient to permit terminal acceptance of such a mismatched historical marker.
        var state=prior with{Attempt=2,RunId=newRun,ReservationSha256=Hash(Raw(reserveReceipt)),
            LeaseSha256=Text(reservation,"lease_token_sha256"),ExpiresAtUtc=DateTimeOffset.FromUnixTimeMilliseconds(retryCutoff),
            Terminal=null,PreviousFailure=new PreparedDirectorPreviousFailure(previous.PromptId!,prior)};
        var prepared=previous with{Phase="Prepared",PromptId=null,PreparedDirector=state};
        var fixture=new Fixture(prepared,initial.Graph,reservation,reserveReceipt);
        var journal=new ProductionSubmissionJournal(root);using var gpu=journal.AcquireGpu();
        var file=PathFor(root,previous);SmokeAssert.True(!File.Exists(file),"fresh temp journal copy only");
        File.WriteAllBytes(file,previousBytes);Same(journal,previous,"prior failed terminal raw marker re-opened intact");
        _=journal.CompareAndSavePreparedDirector(previous,prepared,gpu);
        var sends=0;
        var submitted=await PreparedDirectorSubmissionFlow.SubmitOnceAsync(journal,gpu,prepared,initial.Graph,(m,_)=>Task.FromResult(m),
            (m,g,_)=>{sends++;var envelope=PreparedDirectorRendererWire.BuildPromptEnvelope(m,g);SmokeAssert.Equal(newRun,Text(envelope,"prompt_id"),"retry uses a distinct mock run");
                var ack=new JsonObject{["prompt_id"]=newRun,["number"]=0,["node_errors"]=new JsonObject()};
                return Task.FromResult(PreparedDirectorRendererWire.ReadPromptId(m,Raw(ack)));},
            ()=>DateTimeOffset.FromUnixTimeMilliseconds(retrySubmit),CancellationToken.None).ConfigureAwait(false);
        SmokeAssert.Equal(1,sends,"one mock retry only; no real POST");
        SmokeAssert.Equal(prior,submitted.PreparedDirector!.PreviousFailure!.State,"exact previous local failure retained");
        var before=File.ReadAllBytes(file);var checkpoint=Checkpoint(journal,submitted,gpu);
        SmokeAssert.Equal(Hash(before),checkpoint,"retry actual local Submitted checkpoint");
        var oldHistory=PreparedDirectorRendererWireSmokeTests.History(initial.Graph.CopyGraph(),true);
        var record=oldHistory[RunId]!.DeepClone().AsObject();
        record["prompt"]![1]=newRun;record["prompt"]![3]!["client_id"]=newRun;record["prompt"]![3]!["create_time"]=retrySubmit;
        var events=record["status"]!["messages"]!.AsArray();
        for(var index=0;index<events.Count;index++)
        {events[index]![1]!["prompt_id"]=newRun;events[index]![1]!["timestamp"]=retrySubmit+1000+index;}
        var history=Raw(new JsonObject{[newRun]=record});var empty=Raw(PreparedDirectorRendererWireSmokeTests.Queue());
        var expected=ExpectedTerminal(fixture,checkpoint,history,true,retryExpiry);var signed=SignTerminal(expected,seed);
        PreparedDirectorTerminalWitnessEncoding.VerifyExact(Raw(signed),Raw(expected),key,retryNow);
        var measured=Measured(expected);var receipt=Receipt(signed,retryNow+1,newTerminalId);var calls=0;
        Task<byte[]> Accept(byte[] witness,CancellationToken _)
        {
            calls++;Same(journal,submitted,"exact durable retry Submitted before mock terminal acceptance");
            SmokeAssert.True(witness.AsSpan().SequenceEqual(Raw(signed)),"exact signed retry witness");
            return Task.FromResult(Raw(receipt));
        }
        if(variant=="exact")
        {
            var settled=await Settle(journal,gpu,fixture,submitted,empty,history,signed,expected,key,measured,Accept,()=>retryNow).ConfigureAwait(false);
            SmokeAssert.Equal("Settled",settled.Phase,"exact prior failure scope permits mock second terminal acceptance");
            SmokeAssert.Equal(prior,settled.PreparedDirector!.PreviousFailure!.State,"original prior proof remains immutable");
            SmokeAssert.Equal(Text(receipt,"terminal_receipt_sha256"),settled.PreparedDirector!.Terminal!.CoreReceiptSha256,"exact accepted second terminal");
            SmokeAssert.Equal(1,calls,"only exact second terminal reaches Core");
            return;
        }
        // Old gate currently accepts this fully signed but locally mismatched previous scope.
        // The strict completion fix must reject before the callback and preserve raw Submitted.
        try
        {
            _=await Settle(journal,gpu,fixture,submitted,empty,history,signed,expected,key,measured,Accept,()=>retryNow).ConfigureAwait(false);
        }
        catch(InvalidDataException)
        {
            SmokeAssert.Equal(0,calls,"mismatched previous failure never reaches mock Core");
            Same(journal,submitted,"mismatched prior remains original retry Submitted");
            SmokeAssert.True(File.ReadAllBytes(file).AsSpan().SequenceEqual(before),"mismatched prior never rewrites exact marker");
            return;
        }
        throw new InvalidOperationException("PREPARED_DIRECTOR_RETRY_COMPLETION_RED: previous failure mismatch accepted");
    }
}
