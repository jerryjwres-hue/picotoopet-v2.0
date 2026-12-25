using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>The existing worker's exclusive prepared-project slot and fresh reservation gate.
/// No renderer/client/key is constructed here. Until a real measured local provider is installed
/// in the host, prepared work is held. Injected callbacks are only the isolated test seam.
/// A successful typed ReservationWitness response, never GET/history or caller metadata,
/// must be the actual acceptance callback when the paired provider is connected.</summary>
internal static class PreparedDirectorHostBridge
{
    private const string TaskType="production.prepared-director-project.v1";
    private const string ReservationReceiptSchema="picotoopet.prepared-director-shot-reservation/1";
    private const int EnvelopeLimit=64<<10;
    private const long MaximumUnixMs=253402300799999L;
    private static readonly string[] TaskFields=["revision_digest","approval_id","capability_id","accepted_witness_sha256","shot_count","planned_frames"];
    private static readonly string[] HandoffFields=[.. TaskFields,"task_id"];
    private static readonly string[] ResponseFields=["reservation_receipt_sha256","state","hold_reason","can_post","can_publish"];
    private static readonly string[] ExecutionIds=["project_task_id","shot_task_id","lease_id","project_attempt_id","run_id"];

    internal static async Task<string> DispatchSlotAsync(ProductionSubmissionJournal journal,IReadOnlyList<TaskRecord> tasks,
        PreparedDirectorProjectRevision? selectedRevision,byte[]? localHandoff,
        Func<PreparedDirectorProjectRevision,TaskRecord,ProductionSubmissionJournal.GpuLease,CancellationToken,Task>? producer,
        Func<ProductionSubmission,ProductionSubmissionJournal.GpuLease,CancellationToken,Task>? recover,
        Action requireCurrentSession,Func<bool> stop,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(requireCurrentSession);ArgumentNullException.ThrowIfNull(stop);
        ct.ThrowIfCancellationRequested();
        var pending=journal.Pending(pruneSettled:false);
        var preparedPending=pending.Any(static item=>item.IsPreparedDirector);
        // Established legacy-only recovery retains priority, including over a selected project.
        if(pending.Count>0 && !preparedPending)return "NotPrepared";
        var protectedTasks=tasks.Where(static task=>task.TaskType==TaskType).ToArray();
        if(!preparedPending && !protectedTasks.Any(static task=>task.Status!="Completed"))return "NotPrepared";
        if(selectedRevision is null || localHandoff is null)
            return preparedPending || selectedRevision is not null || localHandoff is not null?"Held":"HeldUnselected";
        if(stop())return "Held";
        // Pending ambiguity is global, not a reason to pick the first row or use a legacy executor.
        if(preparedPending && (pending.Count!=1 || recover is null))return "Held";
        if(!preparedPending && producer is null)return "Held";

        TaskRecord? task;
        try{task=MatchSelected(protectedTasks,selectedRevision,localHandoff,preparedPending);}
        catch(InvalidDataException){return "Held";}
        if(task is null || tasks.Count(item=>item.TaskId==task.TaskId)!=1)return "Held";
        if(preparedPending && !MatchesPending(pending[0],task,selectedRevision))return "Held";
        requireCurrentSession();ct.ThrowIfCancellationRequested();
        if(stop())return "Held";
        using var gpu=journal.AcquireGpu();
        // The same shared GPU file lease, followed by the same journal lock order, fences all
        // supported executors. Never keep journal.lock while awaiting a provider or recovery.
        var current=journal.Pending(pruneSettled:false);
        if(!current.SequenceEqual(pending))return "Held";
        requireCurrentSession();ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        if(stop())return "Held";
        if(preparedPending)
            await recover!(pending[0],gpu,ct).ConfigureAwait(false);
        else
            await producer!(selectedRevision,task,gpu,ct).ConfigureAwait(false);
        return "Handled";
    }

    private static TaskRecord? MatchSelected(TaskRecord[] tasks,PreparedDirectorProjectRevision revision,byte[] handoff,bool recovery)
    {
        using var local=PreparedDirectorJson.Parse(handoff,EnvelopeLimit);
        var root=local.RootElement;PreparedDirectorJson.Exact(root,HandoffFields);
        var id=PreparedDirectorJson.Text(root,"task_id");Require(PreparedDirectorJournalPolicy.IsId(id));
        var candidates=tasks.Where(item=>item.TaskId==id).ToArray();
        if(candidates.Length!=1)return null;
        var task=candidates[0];
        Require(task.ResourceTag=="prepared-director" && task.Priority==100 && task.MaxAttempts==1
            && task.TimeoutSeconds==86400 && task.ParentTaskId is null && task.ProjectId is null
            && (task.Status=="Queued" && !recovery && task.AttemptCount==0
                || task.Status=="Running" && task.AttemptCount==1
                || recovery && task.Status=="Completed" && task.AttemptCount==1));
        Require(task.Payload.ValueKind==JsonValueKind.Object);
        using var document=PreparedDirectorJson.Parse(Encoding.UTF8.GetBytes(task.Payload.GetRawText()),EnvelopeLimit);
        var body=document.RootElement;PreparedDirectorJson.Exact(body,TaskFields);
        Require(PreparedDirectorJson.Hash(body,"revision_digest")==revision.CanonicalDigest
            && NonzeroDigest(body,"accepted_witness_sha256")
            && PreparedDirectorJournalPolicy.IsId(PreparedDirectorJson.Text(body,"approval_id"))
            && PreparedDirectorJournalPolicy.IsId(PreparedDirectorJson.Text(body,"capability_id"))
            && PreparedDirectorJson.Integer(body,"shot_count",1,36)==revision.Shots.Count
            && PreparedDirectorJson.Integer(body,"planned_frames",1,2880)==revision.PlannedFrames);
        var exact=JsonNode.Parse(body.GetRawText())!.AsObject();exact["task_id"]=id;
        Require(CanonicalJson.Serialize(exact).AsSpan().SequenceEqual(CanonicalJson.Serialize(JsonNode.Parse(root.GetRawText())!)));
        return task;
    }

    private static bool MatchesPending(ProductionSubmission pending,TaskRecord task,PreparedDirectorProjectRevision revision)
        =>pending.IsPreparedDirector && pending.JobId==task.TaskId && pending.PlanDigest==revision.CanonicalDigest
            && pending.PreparedDirector is { } state
            && revision.Shots.Count(shot=>shot.Recipe.RequestId==state.RequestId && shot.Recipe.RecipeSha256==state.RecipeSha256
                && shot.Recipe.DispatcherFingerprint==state.DispatcherFingerprint && shot.Recipe.Frames==state.Frames)==1;

    internal static async Task<ProductionSubmission?> SubmitFreshPreparedAsync(ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,PreparedDirectorBoundGraph graph,byte[] exactExpectedUnsigned,
        byte[] signedReservation,byte[] registeredPublicKey,Func<CancellationToken,Task<byte[]>>? requireMeasuredScope,
        Func<byte[],CancellationToken,Task<byte[]>> acceptFreshReservation,
        Func<ProductionSubmission,JsonObject,CancellationToken,Task<string>> send,
        Action requireCurrentSession,Func<bool> stop,Func<long> nowUnixMs,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(gpu);ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(acceptFreshReservation);ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(requireCurrentSession);ArgumentNullException.ThrowIfNull(stop);ArgumentNullException.ThrowIfNull(nowUnixMs);
        if(requireMeasuredScope is null)return null; // No simulated runtime/recipe/material measurement.
        var expected=Freeze(exactExpectedUnsigned,EnvelopeLimit);var signed=Freeze(signedReservation,EnvelopeLimit);
        var key=Freeze(registeredPublicKey,32);Require(key.Length==32);
        var payload=PreparedDirectorReservationWitnessEncoding.UnsignedPayload(expected);
        var prefix=Encoding.UTF8.GetBytes(PreparedDirectorReservationWitnessEncoding.SchemaId+"\n");
        Require(payload.AsSpan().StartsWith(prefix));
        var scope=JsonNode.Parse(payload.AsSpan(prefix.Length))!.AsObject();
        var canonicalExpected=CanonicalJson.Serialize(scope);
        using var signedDocument=PreparedDirectorJson.Parse(signed,EnvelopeLimit);
        var witness=scope.DeepClone().AsObject();
        witness["signature"]=PreparedDirectorJson.Text(signedDocument.RootElement,"signature");
        var canonicalSigned=CanonicalJson.Serialize(witness);
        var job=Text(scope,"project_task_id");var shot=Text(scope,"shot_task_id");
        var frames=scope["frames"]!.GetValue<int>();var attempt=scope["shot_attempt"]!.GetValue<int>();

        void Guard()
        {
            ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);requireCurrentSession();
            Require(!stop());ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        }
        void RequirePrior(ProductionSubmission? prior)
        {
            Require(journal.Pending(pruneSettled:false).Count==0 && journal.Read(job,shot)==prior);
            if(attempt==1){Require(prior is null);return;}
            Require(prior is {IsPreparedDirector:true,Phase:"Settled"} && prior.PreparedDirector is {Attempt:1,Terminal.Outcome:"known_failure"});
            var state=prior!.PreparedDirector!;
            Require(prior.JobId==job && prior.TaskId==shot && prior.PlanDigest==Text(scope,"revision_digest")
                && prior.GraphDigest==graph.GraphDigest && state.RequestId==Text(scope,"request_id")
                && state.RecipeSha256==Text(scope,"recipe_sha256") && state.DispatcherFingerprint==Text(scope,"dispatcher_fingerprint")
                && state.Frames==frames && state.ApprovalSha256==Text(scope,"approval_scope_sha256")
                && state.Terminal!.CoreReceiptSha256==Text(scope,"previous_terminal_receipt_sha256")
                && state.ReservationSha256==Text(scope,"previous_reservation_receipt_sha256")
                && state.RunId==Text(scope,"previous_run_id") && prior.PromptId==Text(scope,"previous_prompt_id"));
        }
        async Task MeasureCurrentAsync(CancellationToken cancellationToken)
        {
            Guard();
            var measured=Freeze(await requireMeasuredScope!(cancellationToken).ConfigureAwait(false),EnvelopeLimit);
            Require(PreparedDirectorReservationWitnessEncoding.UnsignedPayload(measured).AsSpan().SequenceEqual(payload));
            Guard();
        }

        Guard();
        PreparedDirectorReservationWitnessEncoding.VerifyExact(signed,canonicalExpected,key,nowUnixMs());
        // A real stock graph is also required before consuming any fresh nonce. A forged
        // graph object, matching digest but wrong template, or different selected stock graph is not enough.
        Require(graph.GraphDigest==Text(scope,"graph_sha256"));
        _=PreparedDirectorGraphBinding.RequireExactStockShape(graph.CopyGraph(),Guid.ParseExact(shot,"D"),frames,graph.GraphDigest);
        var prior=journal.Read(job,shot);RequirePrior(prior);
        await MeasureCurrentAsync(ct).ConfigureAwait(false);
        PreparedDirectorReservationWitnessEncoding.VerifyExact(signed,canonicalExpected,key,nowUnixMs());
        RequirePrior(prior);Guard();
        // Exactly one fresh acceptance attempt. A lost reply does not grant permission,
        // reissue the challenge, or create any possibly submitted local marker.
        var response=await acceptFreshReservation((byte[])canonicalSigned.Clone(),ct).ConfigureAwait(false);
        Guard();
        var now=nowUnixMs();
        var receipt=ValidateFreshReceipt(Freeze(response,EnvelopeLimit),scope,canonicalExpected,canonicalSigned,key,now);
        // Prior authority and measured identity still have to be current after the response.
        await MeasureCurrentAsync(ct).ConfigureAwait(false);
        RequireTime(receipt.ReservedAt,receipt.Cutoff,nowUnixMs());
        RequirePrior(prior);Guard();
        var previous=prior is null?null:new PreparedDirectorPreviousFailure(prior.PromptId!,prior.PreparedDirector!);
        var state=new PreparedDirectorSubmissionState(Text(scope,"request_id"),Text(scope,"recipe_sha256"),
            Text(scope,"dispatcher_fingerprint"),frames,attempt,Text(scope,"run_id"),receipt.Sha256,
            Text(scope,"lease_token_sha256"),Text(scope,"approval_scope_sha256"),Text(scope,"claim_witness_sha256"),
            DateTimeOffset.FromUnixTimeMilliseconds(receipt.Cutoff),null,previous);
        var marker=new ProductionSubmission(job,shot,Text(scope,"revision_digest"),graph.GraphDigest,"Prepared",null,
            Renderer:ProductionSubmission.PreparedDirectorRenderer,PreparedDirector:state);
        marker=journal.CompareAndSavePreparedDirector(prior,marker,gpu);
        // This is the existing durable one-POST boundary. Once Submitting exists, uncertainty
        // survives stop/timeout/exception. It can be reconciled only by original exact observation.
        return await PreparedDirectorSubmissionFlow.SubmitOnceAsync(journal,gpu,marker,graph,
            (prepared,_)=>{Guard();RequireTime(receipt.ReservedAt,receipt.Cutoff,nowUnixMs());return Task.FromResult(prepared);},
            (submitting,bound,cancellationToken)=>
            {
                Guard();RequireTime(receipt.ReservedAt,receipt.Cutoff,nowUnixMs());
                var pending=journal.Pending(pruneSettled:false);
                Require(pending.Count==1 && pending[0]==submitting);
                Guard();
                return send(submitting,bound,cancellationToken);
            },()=>DateTimeOffset.FromUnixTimeMilliseconds(RequireTime(receipt.ReservedAt,receipt.Cutoff,nowUnixMs())),ct).ConfigureAwait(false);
    }

    private static AcceptedReceipt ValidateFreshReceipt(byte[] raw,JsonObject scope,byte[] expected,byte[] signed,byte[] key,long now)
    {
        using var doc=PreparedDirectorJson.Parse(raw,EnvelopeLimit);
        var root=doc.RootElement;
        var id=PreparedDirectorJson.Text(root,"reservation_id");
        Require(PreparedDirectorJournalPolicy.IsId(id) && !ExecutionIds.Any(field=>Text(scope,field)==id)
            && (scope["previous_run_id"] is null || Text(scope,"previous_run_id")!=id));
        var reservedAt=UnixMs(root,"reserved_at_unix_ms");var cutoff=UnixMs(root,"reservation_expires_unix_ms");
        RequireTime(reservedAt,cutoff,now);
        Require(cutoff-reservedAt<=120000L);
        PreparedDirectorReservationWitnessEncoding.VerifyExact(signed,expected,key,reservedAt);
        var immutable=scope.DeepClone().AsObject();
        immutable.Remove("schema");immutable.Remove("nonce");immutable.Remove("expires_unix_ms");
        immutable["reservation_id"]=id;immutable["reservation_witness_sha256"]=PreparedDirectorJson.Digest(signed);
        immutable["reserved_at_unix_ms"]=reservedAt;immutable["reservation_expires_unix_ms"]=cutoff;
        PreparedDirectorJson.Exact(root,[.. immutable.Select(static field=>field.Key),.. ResponseFields]);
        Require(PreparedDirectorJson.Text(root,"state")=="RESERVED_AWAITING_RENDERER"
            && root.GetProperty("hold_reason").ValueKind==JsonValueKind.Null
            && root.GetProperty("can_post").ValueKind==JsonValueKind.True
            && root.GetProperty("can_publish").ValueKind==JsonValueKind.False);
        var actualSha=PreparedDirectorJson.Text(root,"reservation_receipt_sha256");
        var actual=JsonNode.Parse(raw)!.AsObject();
        foreach(var field in ResponseFields)actual.Remove(field);
        Require(CanonicalJson.Serialize(actual).AsSpan().SequenceEqual(CanonicalJson.Serialize(immutable)));
        immutable["schema"]=ReservationReceiptSchema;
        Require(PreparedDirectorJson.Digest(CanonicalJson.Serialize(immutable))==actualSha
            && (scope["previous_reservation_receipt_sha256"] is null || (actualSha!=Text(scope,"previous_reservation_receipt_sha256")
                && actualSha!=Text(scope,"previous_terminal_receipt_sha256"))));
        return new(actualSha,reservedAt,cutoff);
    }

    private static bool NonzeroDigest(JsonElement root,string name)=>PreparedDirectorJson.Hash(root,name).Any(static c=>c!='0');
    private static string Text(JsonObject value,string field)=>value[field]!.GetValue<string>();
    private static byte[] Freeze(byte[] value,int limit)
    {ArgumentNullException.ThrowIfNull(value);Require(value.Length is >0 && value.Length<=limit);return (byte[])value.Clone();}
    private static long UnixMs(JsonElement root,string field)
    {
        Require(root.TryGetProperty(field,out var value) && value.ValueKind==JsonValueKind.Number
            && value.TryGetInt64(out _) && value.GetInt64() is >0 and <=MaximumUnixMs);
        return value.GetInt64();
    }
    private static long RequireTime(long reservedAt,long cutoff,long now)
    {Require(now is >0 and <=MaximumUnixMs && now>=reservedAt && now<cutoff);return now;}
    private static void Require(bool condition)
    {if(!condition)throw new InvalidDataException("MEDIA_PREPARED_DIRECTOR_FRESH_SCOPE_INVALID");}
    private sealed record AcceptedReceipt(string Sha256,long ReservedAt,long Cutoff);
}
