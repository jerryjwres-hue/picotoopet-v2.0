using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Existing P0 slot and one-shot fresh reservation seam. Actual temp journal/stock graph,
/// in-memory Core handler, public synthetic signatures; no real runtime, key, lease or GPU work.</summary>
internal static class PreparedDirectorHostBridgeSmokeTests
{
    private const string TypeId="production.prepared-director-project.v1";
    private const string Job="20000000-0000-4000-8000-000000000001";
    private const string Shot="20000000-0000-4000-8000-00000000000b";
    private const string RunId="30000000-0000-4000-8000-000000000003";
    private const long Now=1798156845000L,Cutoff=Now+119999L;
    private static readonly string FakeLease=new('8',64);
    private static readonly string[] PayloadFields=["revision_digest","approval_id","capability_id","accepted_witness_sha256"];
    private static MethodInfo? _slot,_fresh;

    internal static async Task RunAsync()
    {
        _slot=typeof(P0MediaWorkerHost).GetMethod("DispatchPreparedDirectorSlotAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_slot is not null,"PREPARED_DIRECTOR_HOST_BRIDGE_RED: existing host slot absent");
        var type=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorHostBridge");
        _fresh=type?.GetMethod("SubmitFreshPreparedAsync",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(_fresh is not null,"PREPARED_DIRECTOR_HOST_BRIDGE_RED: fresh authority gate absent");
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
        var temp=Path.GetFullPath(Path.GetTempPath());
        var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-host-bridge-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp)&&!Directory.Exists(root),"isolated new temp journal");
        Directory.CreateDirectory(root);
        try
        {
            var fixture=PreparedDirectorCompletionSmokeTests.Make(seed,key);
            var (revision,graph)=PreparedDirectorNativeSmokeTests.MakeRendererFixture("first",49,Guid.Parse(Shot));
            SmokeAssert.Equal(fixture.Prepared.GraphDigest,graph.GraphDigest,"actual stock graph fixture");
            SmokeAssert.Equal(fixture.Prepared.PlanDigest,revision.CanonicalDigest,"explicit synthetic selected revision");
            await CheckHostAsync(root,fixture,revision).ConfigureAwait(false);
            await CheckFreshAsync(root,fixture,graph,seed,key).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            if(Directory.Exists(root)&&Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                &&Path.GetFileName(root).StartsWith("PicotooPet-R9-host-bridge-synthetic-",StringComparison.Ordinal)
                &&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }

    private static byte[] Raw(JsonNode node)=>CanonicalJson.Serialize(node);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Pin(string s)=>ProductionSubmissionJournal.Hash("synthetic-host-"+s);
    private static JsonObject Clone(JsonObject value)=>value.DeepClone().AsObject();
    private static string Text(JsonObject value,string field)=>value[field]!.GetValue<string>();
    private static void Same(ProductionSubmissionJournal journal,ProductionSubmission marker,string reason)
        =>SmokeAssert.Equal(marker,journal.Read(marker.JobId,marker.TaskId),reason);
    private static JsonObject Edit(byte[] raw,Action<JsonObject> edit)
    {var value=JsonNode.Parse(raw)!.AsObject();edit(value);return value;}

    private static TaskRecord TaskFor(PreparedDirectorProjectRevision revision,JsonObject reserved,string status="Queued",string taskId=Job)
    {
        var payload=new JsonObject();
        foreach(var field in PayloadFields)payload[field]=reserved[field]!.DeepClone();
        payload["shot_count"]=revision.Shots.Count;payload["planned_frames"]=revision.PlannedFrames;
        var time=DateTimeOffset.FromUnixTimeMilliseconds(Now);
        return new(taskId,null,null,TypeId,status,100,"prepared-director",JsonSerializer.SerializeToElement(payload),
            status=="Queued"?0:1,1,86400,time,time,null,null);
    }
    private static byte[] Handoff(TaskRecord task)
    {
        // Explicitly selected local synthetic handoff, not a new queue or authority.
        var value=JsonNode.Parse(task.Payload.GetRawText())!.AsObject();value["task_id"]=task.TaskId;return Raw(value);
    }

    private static Task<string> Slot(ProductionSubmissionJournal journal,IReadOnlyList<TaskRecord> tasks,
        PreparedDirectorProjectRevision? selected,byte[]? handoff,
        Func<PreparedDirectorProjectRevision,TaskRecord,ProductionSubmissionJournal.GpuLease,CancellationToken,Task>? producer,
        Func<ProductionSubmission,ProductionSubmissionJournal.GpuLease,CancellationToken,Task>? recover,
        Action session,Func<bool> stop,CancellationToken ct=default)
        =>(Task<string>)_slot!.Invoke(null,[journal,tasks,selected,handoff,producer,recover,session,stop,ct])!;

    private static async Task CheckHostAsync(string root,PreparedDirectorCompletionSmokeTests.Fixture f,PreparedDirectorProjectRevision revision)
    {
        var exact=TaskFor(revision,f.Reservation);var handoff=Handoff(exact);
        var legacy=exact with{TaskType="video.creative",ResourceTag="legacy",TaskId="40000000-0000-4000-8000-000000000001"};
        var journal=new ProductionSubmissionJournal(Path.Combine(root,"host-slot"));
        var runs=0;var recoveries=0;var guardCalls=0;
        Action current=()=>guardCalls++;
        Task Produce(PreparedDirectorProjectRevision selected,TaskRecord task,ProductionSubmissionJournal.GpuLease gpu,CancellationToken _)
        {
            runs++;gpu.RequireOwnedBy(journal);
            SmokeAssert.Equal(revision.CanonicalDigest,selected.CanonicalDigest,"exact local selected revision");
            SmokeAssert.Equal(Job,task.TaskId,"exact stable task");
            SmokeAssert.Equal(0,journal.Pending(pruneSettled:false).Count,"fresh slot sole global pending barrier");
            // The existing global GPU lock is actually held, not a mock boolean.
            try{using var wrong=journal.AcquireGpu();throw new InvalidOperationException("second GPU lease unexpectedly acquired");}
            catch(ProductionWorkerException){}
            return Task.CompletedTask;
        }
        Task Recover(ProductionSubmission marker,ProductionSubmissionJournal.GpuLease gpu,CancellationToken _)
        {
            recoveries++;gpu.RequireOwnedBy(journal);Same(journal,marker,"actual exact original pending marker");
            SmokeAssert.Equal("Submitting",marker.Phase,"read-only possible POST recovery priority");
            return Task.CompletedTask;
        }
        SmokeAssert.Equal("NotPrepared",await Slot(journal,[legacy],null,null,Produce,Recover,current,()=>false).ConfigureAwait(false),"old normal path unchanged");
        SmokeAssert.Equal("HeldUnselected",await Slot(journal,[legacy,exact],null,null,Produce,Recover,current,()=>false).ConfigureAwait(false),
            "unselected protected queue stays held; unrelated old slot may proceed without pending barrier");
        SmokeAssert.Equal("Held",await Slot(journal,[exact],revision,handoff,null,Recover,current,()=>false).ConfigureAwait(false),
            "runtime/producer deliberately absent, no actual authority");
        SmokeAssert.Equal("Held",await Slot(journal,[exact],revision,handoff,Produce,Recover,current,()=>true).ConfigureAwait(false),"explicit stop denies selected work");
        var foreignRevision=PreparedDirectorProjectRevision.Parse(Raw(PreparedDirectorNativeSmokeTests.Revision(19)));
        SmokeAssert.Equal("Held",await Slot(journal,[exact],foreignRevision,handoff,Produce,Recover,current,()=>false).ConfigureAwait(false),"selected revision digest mismatch");
        var wrongHandoff=Raw(Edit(handoff,x=>x["task_id"]="40000000-0000-4000-8000-000000000002"));
        SmokeAssert.Equal("Held",await Slot(journal,[exact],revision,wrongHandoff,Produce,Recover,current,()=>false).ConfigureAwait(false),"stable handoff mismatch");
        var wrongPayload=JsonSerializer.SerializeToElement(Edit(Raw(JsonNode.Parse(exact.Payload.GetRawText())!),x=>x["shot_count"]=999));
        SmokeAssert.Equal("Held",await Slot(journal,[exact with{Payload=wrongPayload}],revision,handoff,Produce,Recover,current,()=>false).ConfigureAwait(false),"local shot count vs Core task mismatch");
        var foreign=exact with{ResourceTag="other"};
        SmokeAssert.Equal("Held",await Slot(journal,[foreign],revision,handoff,Produce,Recover,current,()=>false).ConfigureAwait(false),"protected task with invalid role never legacy fallback");
        SmokeAssert.Equal("Held",await Slot(journal,[exact,exact],revision,handoff,Produce,Recover,current,()=>false).ConfigureAwait(false),"duplicate stable task ambiguous");
        try
        {
            _=await Slot(journal,[exact],revision,handoff,Produce,Recover,()=>throw new ProductionWorkerException("CORE_CHALLENGE_SESSION_CHANGED"),()=>false).ConfigureAwait(false);
            throw new InvalidOperationException("expected current session failure");
        }
        catch(ProductionWorkerException){}
        SmokeAssert.Equal(0,runs,"unselected/malformed/runtime absent/stop never invokes fresh producer");
        SmokeAssert.Equal(0,recoveries,"no absent journal recovery");
        var beforeGuard=guardCalls;
        SmokeAssert.Equal("Handled",await Slot(journal,[exact,legacy],revision,handoff,Produce,Recover,current,()=>false).ConfigureAwait(false),"one exclusive exact prepared slot");
        SmokeAssert.Equal(1,runs,"exact selected invocation once");
        SmokeAssert.True(guardCalls>beforeGuard,"existing session guard checked");
        var running=TaskFor(revision,f.Reservation,"Running");
        SmokeAssert.Equal("Handled",await Slot(journal,[running],revision,Handoff(running),Produce,Recover,current,()=>false).ConfigureAwait(false),"current running project can continue ordered selection");
        SmokeAssert.Equal(2,runs,"running continuation uses same exclusive existing slot");
        using(var gpu=journal.AcquireGpu())
        {
            _=journal.CompareAndSavePreparedDirector(null,f.Prepared,gpu);
            _=journal.CompareAndSavePreparedDirector(f.Prepared,f.Prepared with{Phase="Submitting"},gpu);
        }
        SmokeAssert.Equal("Handled",await Slot(journal,[running,legacy],revision,Handoff(running),Produce,Recover,current,()=>false).ConfigureAwait(false),
            "exact pending marker read-only recovery before any fresh/legacy producer");
        SmokeAssert.Equal(1,recoveries,"one recovery only");SmokeAssert.Equal(2,runs,"pending never fresh");
        SmokeAssert.Equal("Held",await Slot(journal,[running],null,null,Produce,Recover,current,()=>false).ConfigureAwait(false),
            "unknown local prepared pending is global HOLD not fallback");
        var oldMarker=new ProductionSubmission("legacy-job","legacy-shot",Pin("old-plan"),Pin("old-graph"),"Submitting",null);
        journal.Save(oldMarker);
        SmokeAssert.Equal("Held",await Slot(journal,[running],revision,Handoff(running),Produce,Recover,current,()=>false).ConfigureAwait(false),"mixed pending barrier");
        SmokeAssert.Equal(1,recoveries,"mixed pending never picks arbitrary recoverable job");
        SmokeAssert.Equal(2,runs,"mixed pending never sends");
        var legacyOnly=new ProductionSubmissionJournal(Path.Combine(root,"legacy-only"));legacyOnly.Save(oldMarker);
        SmokeAssert.Equal("NotPrepared",await Slot(legacyOnly,[exact,legacy],revision,handoff,Produce,Recover,current,()=>false).ConfigureAwait(false),
            "old only pending returns to established old recovery, not new prepared slot");
    }

    private static JsonObject Sign(JsonObject value,byte[] seed)
    {
        var payload=PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(value));
        var signature=new byte[64];Ed25519.Sign(seed,0,payload,0,payload.Length,signature,0);
        var result=Clone(value);result["signature"]=Convert.ToHexStringLower(signature);return result;
    }
    private static Task<ProductionSubmission?> Fresh(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        PreparedDirectorBoundGraph graph,byte[] expected,byte[] signed,byte[] key,
        Func<CancellationToken,Task<byte[]>>? measuredScope,
        Func<byte[],CancellationToken,Task<byte[]>> accept,
        Func<ProductionSubmission,JsonObject,CancellationToken,Task<string>> mockSend,
        Action session,Func<bool> stop,Func<long> now)
        =>(Task<ProductionSubmission?>)_fresh!.Invoke(null,[journal,gpu,graph,expected,signed,key,measuredScope,accept,mockSend,session,stop,now,CancellationToken.None])!;

    private static async Task HeldAsync(Func<Task<ProductionSubmission?>> action,string reason)
    {
        try
        {
            var result=await action().ConfigureAwait(false);
            SmokeAssert.True(result is null,"invalid fresh authority returned submission: "+reason);
        }
        catch(InvalidDataException){ }catch(ProductionWorkerException){ }catch(ObjectDisposedException){ }
        catch(TargetInvocationException error)when(error.InnerException is InvalidDataException or ProductionWorkerException or ObjectDisposedException){ }
    }
    private static void ReceiptHash(JsonObject response)
    {
        var canonical=Clone(response);
        foreach(var field in new[]{"reservation_receipt_sha256","state","hold_reason","can_post","can_publish"})canonical.Remove(field);
        canonical["schema"]="picotoopet.prepared-director-shot-reservation/1";
        response["reservation_receipt_sha256"]=Hash(Raw(canonical));
    }

    private static async Task CheckFreshAsync(string root,PreparedDirectorCompletionSmokeTests.Fixture fixture,PreparedDirectorBoundGraph graph,
        byte[] seed,byte[] key)
    {
        var reservation=Clone(fixture.Reservation);
        reservation["lease_token_sha256"]=ProductionSubmissionJournal.Hash(FakeLease); // actual synthetic header hash only.
        var expected=Raw(reservation);var signed=Raw(Sign(reservation,seed));
        PreparedDirectorReservationWitnessEncoding.VerifyExact(signed,expected,key,Now);
        var response=Clone(reservation);response.Remove("schema");response.Remove("nonce");response.Remove("expires_unix_ms");
        response["reservation_id"]="30000000-0000-4000-8000-000000000004";
        response["reservation_witness_sha256"]=Hash(signed);
        response["reserved_at_unix_ms"]=Now-1;response["reservation_expires_unix_ms"]=Cutoff;
        response["state"]="RESERVED_AWAITING_RENDERER";response["hold_reason"]=null;
        response["can_post"]=true;response["can_publish"]=false;ReceiptHash(response);
        var noPost=Clone(response);noPost["can_post"]=false; // current no-post or replay shape, same immutable receipt.
        var receiptSha=Text(response,"reservation_receipt_sha256");SmokeAssert.Equal(receiptSha,Text(noPost,"reservation_receipt_sha256"),"dynamic post projection not hash identity");
        using var handler=new FakeCoreHandler(signed,response);
        using var client=new HttpClient(handler,disposeHandler:false){BaseAddress=new Uri("https://synthetic.invalid/"),Timeout=Timeout.InfiniteTimeSpan};
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer","synthetic-device-only");
        var sends=0;var measurements=0;var currentChecks=0;var sessionValid=true;
        Action current=()=>{currentChecks++;if(!sessionValid)throw new ProductionWorkerException("CORE_CHALLENGE_SESSION_CHANGED");};
        Task<byte[]> Measured(CancellationToken _){measurements++;return Task.FromResult((byte[])expected.Clone());}
        // The fake authority is reached by the actual typed ReservationWitness route, not by
        // passing arbitrary can_post bytes or a historical GET into the submission method.
        Task<byte[]> AcceptFresh(byte[] witness,CancellationToken ct)
            =>PreparedDirectorCoreTransport.SendAsync(client,current,PreparedDirectorCoreOperation.ReservationWitness,
                Text(reservation,"revision_digest"),null,witness,FakeLease,ct);
        async Task Negative(string name,JsonObject coreResponse,Func<CancellationToken,Task<byte[]>>? measuredScope,
            Func<bool> stop,Func<long> clock,int expectedCalls,bool lose=false,Action? after=null,bool allowPrepared=false,bool releaseDuringMeasurement=false,PreparedDirectorBoundGraph? alternativeGraph=null)
        {
            // Independent synthetic fixture per scenario. No actual reuse of a reservation nonce or
            // true response in one journal, and one active shared GPU lease at a time.
            var journal=new ProductionSubmissionJournal(Path.Combine(root,name));using var gpu=journal.AcquireGpu();
            handler.Response=coreResponse;handler.After=after;handler.LoseReply=lose;
            var calls=handler.Calls;var priorSends=sends;
            var provider=measuredScope;
            if(releaseDuringMeasurement)provider=ct=>{gpu.Dispose();return measuredScope!(ct);};
            Task<string> ForbiddenSend(ProductionSubmission _,JsonObject __,CancellationToken ___)
            {sends++;throw new InvalidOperationException("unsafe mock renderer POST");}
            if(lose)
            {
                try{_=await Fresh(journal,gpu,alternativeGraph??graph,expected,signed,key,provider,AcceptFresh,ForbiddenSend,current,stop,clock).ConfigureAwait(false);}
                catch(IOException){}catch(HttpRequestException){}catch(ProductionWorkerException){}
            }
            else await HeldAsync(()=>Fresh(journal,gpu,alternativeGraph??graph,expected,signed,key,provider,AcceptFresh,ForbiddenSend,current,stop,clock),name).ConfigureAwait(false);
            SmokeAssert.Equal(calls+expectedCalls,handler.Calls,"exact fresh Core call count: "+name);
            SmokeAssert.Equal(priorSends,sends,"no mock renderer POST: "+name);
            var marker=journal.Read(Job,Shot);
            SmokeAssert.True(marker is null || allowPrepared && marker.Phase=="Prepared","invalid authority never writes possible-POST intent: "+name);
            handler.After=null;handler.LoseReply=false;sessionValid=true;
        }
        await Negative("runtime-absent",response,null,()=>false,()=>Now,0).ConfigureAwait(false);
        await Negative("stop-before",response,Measured,()=>true,()=>Now,0).ConfigureAwait(false);
        Task<byte[]> WrongMeasured(CancellationToken _)=>Task.FromResult(Raw(Edit(expected,x=>x["runtime_manifest_sha256"]=Pin("wrong-runtime"))));
        await Negative("wrong-measured",response,WrongMeasured,()=>false,()=>Now,0).ConfigureAwait(false);
        Task<byte[]> WrongApproval(CancellationToken _)=>Task.FromResult(Raw(Edit(expected,x=>x["approval_scope_sha256"]=Pin("wrong-approval"))));
        await Negative("wrong-approval",response,WrongApproval,()=>false,()=>Now,0).ConfigureAwait(false);
        var (_,wrongGraph)=PreparedDirectorNativeSmokeTests.MakeRendererFixture("first",97,Guid.Parse(Shot));
        await Negative("wrong-bound-graph",response,Measured,()=>false,()=>Now,0,alternativeGraph:wrongGraph).ConfigureAwait(false);
        await Negative("released-gpu",response,Measured,()=>false,()=>Now,0,releaseDuringMeasurement:true).ConfigureAwait(false);
        await Negative("no-post-or-replay",noPost,Measured,()=>false,()=>Now,1).ConfigureAwait(false);
        var foreign=Clone(response);foreign["runtime_manifest_sha256"]=Pin("different-core-runtime");ReceiptHash(foreign);
        await Negative("foreign-receipt",foreign,Measured,()=>false,()=>Now,1).ConfigureAwait(false);
        var excessive=Clone(response);excessive["reservation_expires_unix_ms"]=Cutoff+1;ReceiptHash(excessive);
        await Negative("excessive-cutoff",excessive,Measured,()=>false,()=>Now,1).ConfigureAwait(false);
        var held=Clone(response);held["hold_reason"]="LEASE_EXPIRED";
        await Negative("held-response",held,Measured,()=>false,()=>Now,1).ConfigureAwait(false);
        await Negative("lost-receipt",response,Measured,()=>false,()=>Now,1,lose:true).ConfigureAwait(false);
        var stopAfter=false;
        await Negative("stop-after",response,Measured,()=>stopAfter,()=>Now,1,after:()=>stopAfter=true).ConfigureAwait(false);
        await Negative("session-after",response,Measured,()=>false,()=>Now,1,after:()=>sessionValid=false).ConfigureAwait(false);
        var clock=Now;
        await Negative("cutoff-after",response,Measured,()=>false,()=>clock,1,after:()=>clock=Cutoff).ConfigureAwait(false);
        clock=Now;
        await Negative("clock-before-reserved-at",response,Measured,()=>false,()=>clock,1,after:()=>clock=Now-2).ConfigureAwait(false);
        var rechecks=0;var scopeChanged=false;
        Task<byte[]> ChangedMeasured(CancellationToken _)
        {rechecks++;return Task.FromResult(!scopeChanged?(byte[])expected.Clone():Raw(Edit(expected,x=>x["capability_id"]="40000000-0000-4000-8000-000000000099")));}
        await Negative("changed-current-scope",response,ChangedMeasured,()=>false,()=>Now,1,after:()=>scopeChanged=true,allowPrepared:true).ConfigureAwait(false);
        SmokeAssert.True(rechecks>=2,"actual current capability/runtime scope recheck exercised");
        SmokeAssert.Equal(0,sends,"all negative fixture cases preserve no possible POST");

        handler.Response=response;
        var acceptedJournal=new ProductionSubmissionJournal(Path.Combine(root,"exact-fresh"));
        using var acceptedGpu=acceptedJournal.AcquireGpu();
        Task<string> ExactSend(ProductionSubmission marker,JsonObject stock,CancellationToken _)
        {
            sends++;Same(acceptedJournal,marker,"actual exact durable Submitting before synthetic renderer");
            SmokeAssert.Equal(receiptSha,marker.PreparedDirector!.ReservationSha256,"exact fresh receipt persisted");
            var envelope=PreparedDirectorRendererWire.BuildPromptEnvelope(marker,stock);
            return Task.FromResult(PreparedDirectorRendererWire.ReadPromptId(marker,Raw(PreparedDirectorRendererWireSmokeTests.ResponseJson())));
        }
        var priorMeasurements=measurements;var accepted=await Fresh(acceptedJournal,acceptedGpu,graph,expected,signed,key,Measured,AcceptFresh,ExactSend,current,()=>false,()=>Now).ConfigureAwait(false);
        SmokeAssert.True(accepted is not null && accepted.Phase=="Submitted","exact fresh positive receipt + independently current scope gives one synthetic POST");
        Same(acceptedJournal,accepted!,"actual exact Submitted persisted");SmokeAssert.Equal(1,sends,"one mock renderer call total");
        SmokeAssert.True(measurements>=priorMeasurements+2 && currentChecks>0,"measured scope and existing session rechecked");
        var calls=handler.Calls;await HeldAsync(()=>Fresh(acceptedJournal,acceptedGpu,graph,expected,signed,key,Measured,AcceptFresh,ExactSend,current,()=>false,()=>Now),
            "already submitted cannot repeat fresh authority").ConfigureAwait(false);
        SmokeAssert.Equal(calls,handler.Calls,"existing pending blocks another reservation callback");SmokeAssert.Equal(1,sends,"no duplicate mock renderer POST");
    }

    private sealed class FakeCoreHandler(byte[] signed,JsonObject response) : HttpMessageHandler
    {
        internal JsonObject Response{get;set;}=response;
        internal bool LoseReply{get;set;}
        internal Action? After{get;set;}
        internal int Calls{get;private set;}
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            SmokeAssert.Equal(HttpMethod.Post,request.Method,"fresh reservation acceptance exact method");
            SmokeAssert.True(request.RequestUri!.AbsolutePath.EndsWith("/reservation-witness",StringComparison.Ordinal),"fresh route not history GET/replay");
            SmokeAssert.Equal(FakeLease,request.Headers.GetValues("X-Prepared-Director-Lease").Single(),"exact raw synthetic lease only per request");
            SmokeAssert.True((await request.Content!.ReadAsByteArrayAsync(ct).ConfigureAwait(false)).AsSpan().SequenceEqual(signed),"exact current signed reservation");
            if(LoseReply)throw new IOException("synthetic lost fresh reply");
            After?.Invoke();var content=new ByteArrayContent(Raw(Response));content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            return new(HttpStatusCode.OK){Content=content};
        }
    }
}
