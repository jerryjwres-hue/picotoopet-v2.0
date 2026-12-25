using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Local exact terminal reconciliation gate with injected authority callbacks.
/// No endpoint, signer, renderer, file/media probe, or new submission capability. A future
/// real caller must provide authenticated retained receipt/context and actual measured media;
/// a historical recovery must retrieve or durably retain the exact original signed witness.</summary>
internal static class PreparedDirectorTerminalCompletion
{
    private const int EnvelopeLimit=64<<10;
    private const int ObservationLimit=8<<20;
    private const long MaximumUnixMs=253402300799999L;
    private const long FreshnessMs=30000L;
    private const string ReservationReceiptSchema="picotoopet.prepared-director-shot-reservation/1";
    private const string TerminalReceiptSchema="picotoopet.prepared-director-shot-terminal/1";
    private static readonly string[] OutputFields=["output_sha256","output_bytes","output_width","output_height",
        "output_frames","output_fps","output_mime_type","media_probe_sha256"];
    private static readonly string[] TerminalOnlyFields=["nonce","expires_unix_ms","reservation_receipt_sha256",
        "prompt_id","submitted_journal_sha256","history_sha256","outcome","failure_code",.. OutputFields];
    private static readonly string[] ResponseOnlyFields=["terminal_receipt_sha256","state","hold_reason","can_continue","can_post","can_publish"];
    private static readonly string[] ExecutionIds=["project_task_id","shot_task_id","lease_id","project_attempt_id","run_id","reservation_id"];

    internal static async Task<ProductionSubmission> SettleObservedAsync(ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,ProductionSubmission expectedSubmitted,byte[] queue,byte[] history,
        byte[] signedTerminal,byte[] exactExpectedUnsigned,byte[] exactReservationReceipt,byte[] registeredPublicKey,
        byte[]? independentlyMeasuredOutput,Func<long> nowUnixMs,Func<byte[],CancellationToken,Task<byte[]>> acceptTerminal,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(nowUnixMs);ArgumentNullException.ThrowIfNull(acceptTerminal);
        ct.ThrowIfCancellationRequested();
        var evidence=Prepare(journal,gpu,expectedSubmitted,queue,history,signedTerminal,exactExpectedUnsigned,
            exactReservationReceipt,registeredPublicKey,independentlyMeasuredOutput,nowUnixMs(),historical:false,ct);
        BeforeAuthority(journal,gpu,expectedSubmitted,evidence,ct);
        RequireFresh(evidence.Expiry,evidence.ReservedAt,nowUnixMs());ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        // Give the authenticated caller only a separate immutable-in-this-gate canonical envelope.
        // If response is lost/cancelled, preserve Submitted; do not manufacture terminal state.
        var response=await acceptTerminal((byte[])evidence.SignedWitness.Clone(),ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        return CommitAccepted(journal,gpu,expectedSubmitted,evidence,response,nowUnixMs(),historical:false,ct);
    }

    internal static async Task<ProductionSubmission> RecoverAcceptedAsync(ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,ProductionSubmission expectedSubmitted,byte[] queue,byte[] history,
        byte[] originalSignedTerminal,byte[] exactExpectedUnsigned,byte[] exactReservationReceipt,byte[] registeredPublicKey,
        byte[]? independentlyMeasuredOutput,Func<long> nowUnixMs,Func<string,CancellationToken,Task<byte[]>> readAccepted,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(nowUnixMs);ArgumentNullException.ThrowIfNull(readAccepted);
        ct.ThrowIfCancellationRequested();
        var evidence=Prepare(journal,gpu,expectedSubmitted,queue,history,originalSignedTerminal,exactExpectedUnsigned,
            exactReservationReceipt,registeredPublicKey,independentlyMeasuredOutput,nowUnixMs(),historical:true,ct);
        BeforeAuthority(journal,gpu,expectedSubmitted,evidence,ct);
        var lookupTime=nowUnixMs();Require(ValidTime(lookupTime) && lookupTime>=evidence.ReservedAt);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        // Only an already-accepted exact immutable receipt lookup, never a fresh nonce, signature,
        // terminal submit or renderer POST. Signature freshness is checked at actual accepted time.
        var response=await readAccepted(evidence.WitnessSha256,ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        return CommitAccepted(journal,gpu,expectedSubmitted,evidence,response,nowUnixMs(),historical:true,ct);
    }

    private static Evidence Prepare(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        ProductionSubmission marker,byte[] queue,byte[] history,byte[] signedTerminal,byte[] exactExpectedUnsigned,
        byte[] exactReservationReceipt,byte[] registeredPublicKey,byte[]? measuredOutput,long now,bool historical,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(gpu);ArgumentNullException.ThrowIfNull(marker);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        PreparedDirectorJournalPolicy.Validate(marker);
        Require(marker.Phase=="Submitted");
        Require(ValidTime(now));
        // Snapshot supplied bytes before asynchronous authority operations. The pure codec and
        // observation parser also enforce their own strict raw bounds/shape and signature.
        var signedBytes=Freeze(signedTerminal,EnvelopeLimit);
        var expectedBytes=Freeze(exactExpectedUnsigned,EnvelopeLimit);
        var reservationBytes=Freeze(exactReservationReceipt,EnvelopeLimit);
        var key=Freeze(registeredPublicKey,32);Require(key.Length==32);
        var frozenQueue=Freeze(queue,ObservationLimit);var frozenHistory=Freeze(history,ObservationLimit);
        var measured=measuredOutput is null?null:Freeze(measuredOutput,EnvelopeLimit);
        using var expectedDoc=PreparedDirectorJson.Parse(expectedBytes,EnvelopeLimit);
        var expectedRoot=expectedDoc.RootElement;
        Require(expectedRoot.ValueKind==JsonValueKind.Object);
        var expiry=UnixMs(expectedRoot,"expires_unix_ms");
        // For historical lookup only, authenticate the original signature/domain at a time
        // inside its signed window before looking up anything. This alone is NOT acceptance.
        // Actual recorded settled_at must independently satisfy the original freshness at commit.
        PreparedDirectorTerminalWitnessEncoding.VerifyExact(signedBytes,expectedBytes,key,historical?expiry-1:now);
        var payload=PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(expectedBytes);
        var prefix=Encoding.UTF8.GetBytes(PreparedDirectorTerminalWitnessEncoding.SchemaId+"\n");
        Require(payload.AsSpan().StartsWith(prefix));
        var scope=JsonNode.Parse(payload.AsSpan(prefix.Length))!.AsObject();
        var canonicalExpected=CanonicalJson.Serialize(scope);

        var checkpoint=journal.ReadSubmittedCheckpointSha256(marker,gpu);
        var state=marker.PreparedDirector!;
        Require(Text(scope,"project_task_id")==marker.JobId && Text(scope,"shot_task_id")==marker.TaskId
            && Text(scope,"revision_digest")==marker.PlanDigest && Text(scope,"graph_sha256")==marker.GraphDigest
            && Text(scope,"request_id")==state.RequestId && Text(scope,"recipe_sha256")==state.RecipeSha256
            && Text(scope,"dispatcher_fingerprint")==state.DispatcherFingerprint && scope["frames"]!.GetValue<int>()==state.Frames
            && scope["shot_attempt"]!.GetValue<int>()==state.Attempt && Text(scope,"run_id")==state.RunId
            && Text(scope,"prompt_id")==marker.PromptId && Text(scope,"reservation_receipt_sha256")==state.ReservationSha256
            && Text(scope,"lease_token_sha256")==state.LeaseSha256 && Text(scope,"approval_scope_sha256")==state.ApprovalSha256
            && Text(scope,"claim_witness_sha256")==state.ProducerProofSha256
            && Text(scope,"submitted_journal_sha256")==checkpoint);
        // The current reservation receipt is not proof of the actual first failed attempt.
        // Both fresh and history-only completion must bind those four signed facts to the
        // immutable PreviousFailure retained by the existing local journal. Its policy has
        // already verified known_failure, same logical recipe/graph and immutable approval.
        if(state.Attempt==2)
        {
            var prior=state.PreviousFailure!;var previous=prior.State;
            Require(previous.Terminal is {Outcome:"known_failure"} knownFailure
                && Text(scope,"previous_terminal_receipt_sha256")==knownFailure.CoreReceiptSha256
                && Text(scope,"previous_reservation_receipt_sha256")==previous.ReservationSha256
                && Text(scope,"previous_run_id")==previous.RunId
                && Text(scope,"previous_prompt_id")==prior.PromptId);
        }
        var reservedAt=ValidateReservation(reservationBytes,scope,state);
        Require(now>=reservedAt);

        var observation=PreparedDirectorRendererWire.Observe(marker,frozenQueue,frozenHistory);
        Require(observation.PromptId==state.RunId && observation.HistorySha256==Text(scope,"history_sha256"));
        var success=Text(scope,"outcome")=="succeeded";
        if(success)
        {
            Require(observation.State=="OutputDescriptor" && observation.RelativeOutputPath is not null && measured is not null);
            ValidateMeasured(measured!,scope);
        }
        else Require(observation.State=="KnownFailureEvidence" && observation.FailureCode=="COMFY_EXECUTION_FAILED"
            && measured is null);
        using var signedDoc=PreparedDirectorJson.Parse(signedBytes,EnvelopeLimit);
        var witness=scope.DeepClone().AsObject();witness["signature"]=PreparedDirectorJson.Text(signedDoc.RootElement,"signature");
        var canonicalSigned=CanonicalJson.Serialize(witness);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        return new(scope,canonicalExpected,canonicalSigned,PreparedDirectorJson.Digest(canonicalSigned),key,checkpoint,expiry,reservedAt);
    }

    private static long ValidateReservation(byte[] raw,JsonObject scope,PreparedDirectorSubmissionState state)
    {
        // Local retained canonical immutable receipt preimage, not a new authority token or
        // the transport response (which intentionally omits the schema hash-domain field).
        Require(PreparedDirectorJson.Digest(raw)==state.ReservationSha256);
        using var doc=PreparedDirectorJson.Parse(raw,EnvelopeLimit);
        var root=doc.RootElement;Require(root.ValueKind==JsonValueKind.Object);
        var reservedAt=UnixMs(root,"reserved_at_unix_ms");
        var cutoff=UnixMs(root,"reservation_expires_unix_ms");
        Require(reservedAt<cutoff && cutoff==state.ExpiresAtUtc.ToUnixTimeMilliseconds());
        var expected=scope.DeepClone().AsObject();
        foreach(var field in TerminalOnlyFields)expected.Remove(field);
        expected["schema"]=ReservationReceiptSchema;
        expected["reserved_at_unix_ms"]=reservedAt;expected["reservation_expires_unix_ms"]=cutoff;
        PreparedDirectorJson.Exact(root,expected.Select(static x=>x.Key).ToArray());
        // All prior scope, IDs, witness digest, genuine original cutoff and canonical bytes
        // must agree. An opaque receipt digest alone is not enough to substitute old scope.
        Require(raw.AsSpan().SequenceEqual(CanonicalJson.Serialize(expected)));
        return reservedAt;
    }

    private static void ValidateMeasured(byte[] raw,JsonObject scope)
    {
        using var doc=PreparedDirectorJson.Parse(raw,EnvelopeLimit);
        PreparedDirectorJson.Exact(doc.RootElement,OutputFields);
        // Typed canonical terminal media shape has already passed strict integer/geometry/
        // bounds validation. Require an exact independent snapshot of all these metadata.
        var expected=new JsonObject();
        foreach(var field in OutputFields)expected[field]=scope[field]!.DeepClone();
        var actual=JsonNode.Parse(raw)!.AsObject();
        Require(CanonicalJson.Serialize(actual).AsSpan().SequenceEqual(CanonicalJson.Serialize(expected)));
    }

    private static void BeforeAuthority(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        ProductionSubmission marker,Evidence evidence,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        Require(journal.ReadSubmittedCheckpointSha256(marker,gpu)==evidence.Checkpoint);
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
    }

    private static ProductionSubmission CommitAccepted(ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,ProductionSubmission marker,Evidence evidence,byte[] response,long now,
        bool historical,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);Require(ValidTime(now) && now>=evidence.ReservedAt);
        var proof=ValidateReceipt(Freeze(response,EnvelopeLimit),evidence,now,historical);
        var settled=marker with{Phase="Settled",PreparedDirector=(marker.PreparedDirector! with{Terminal=proof})};
        ct.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
        return journal.CompareAndSettlePreparedDirector(marker,settled,evidence.Checkpoint,gpu);
    }

    private static PreparedDirectorTerminalProof ValidateReceipt(byte[] raw,Evidence evidence,long now,bool historical)
    {
        var scope=evidence.Scope;
        using var doc=PreparedDirectorJson.Parse(raw,EnvelopeLimit);
        var root=doc.RootElement;Require(root.ValueKind==JsonValueKind.Object);
        var terminalId=PreparedDirectorJson.Text(root,"terminal_id");
        Require(PreparedDirectorJournalPolicy.IsId(terminalId) && !ExecutionIds.Any(field=>Text(scope,field)==terminalId));
        var settledAt=UnixMs(root,"settled_at_unix_ms");
        Require(settledAt>=evidence.ReservedAt && (!historical || settledAt<=now));
        // Current Core accepted time, not current client time, is the verification time for an
        // authenticated historical acceptance. The old nonce is never refreshed or reposted.
        PreparedDirectorTerminalWitnessEncoding.VerifyExact(evidence.SignedWitness,evidence.ExpectedUnsigned,evidence.Key,settledAt);
        var expected=scope.DeepClone().AsObject();
        expected.Remove("schema");expected.Remove("nonce");expected.Remove("expires_unix_ms");
        expected["terminal_id"]=terminalId;expected["terminal_witness_sha256"]=evidence.WitnessSha256;
        expected["settled_at_unix_ms"]=settledAt;
        PreparedDirectorJson.Exact(root,[.. expected.Select(static x=>x.Key),.. ResponseOnlyFields]);
        var success=Text(scope,"outcome")=="succeeded";
        Require(PreparedDirectorJson.Text(root,"state")== (success?"TERMINAL_SUCCEEDED":"TERMINAL_KNOWN_FAILURE")
            && root.GetProperty("can_continue").ValueKind==JsonValueKind.False
            && root.GetProperty("can_post").ValueKind==JsonValueKind.False
            && root.GetProperty("can_publish").ValueKind==JsonValueKind.False);
        var hold=root.GetProperty("hold_reason");
        Require(hold.ValueKind==JsonValueKind.Null || hold.ValueKind==JsonValueKind.String && hold.GetString() is (
            "LEASE_EXPIRED" or "OWNER_REVOKED" or "OWNER_APPROVAL_EXPIRED" or "OWNER_SCOPE_UNAVAILABLE"
            or "PRODUCER_CAPABILITY_UNAVAILABLE" or "LEASE_CLOCK_REGRESSION" or "RESERVATION_CLOCK_REGRESSION" or "TERMINAL_CLOCK_REGRESSION"));
        var actual=JsonNode.Parse(raw)!.AsObject();
        var actualReceiptSha=PreparedDirectorJson.Text(root,"terminal_receipt_sha256");
        foreach(var field in ResponseOnlyFields)actual.Remove(field);
        Require(CanonicalJson.Serialize(actual).AsSpan().SequenceEqual(CanonicalJson.Serialize(expected)));
        // Core's actual response has no schema field; the hash preimage has the exact domain.
        expected["schema"]=TerminalReceiptSchema;
        Require(PreparedDirectorJson.Digest(CanonicalJson.Serialize(expected))==actualReceiptSha);
        return success
            ?new("succeeded",Text(scope,"history_sha256"),actualReceiptSha,null,Text(scope,"output_sha256"),
                scope["output_bytes"]!.GetValue<long>(),scope["output_width"]!.GetValue<int>(),scope["output_height"]!.GetValue<int>(),
                scope["output_frames"]!.GetValue<int>(),scope["output_fps"]!.GetValue<int>(),Text(scope,"output_mime_type"))
            :new("known_failure",Text(scope,"history_sha256"),actualReceiptSha,"COMFY_EXECUTION_FAILED",null,null,null,null,null,null,null);
    }

    private static byte[] Freeze(byte[] value,int limit)
    {
        ArgumentNullException.ThrowIfNull(value);Require(value.Length is >0 && value.Length<=limit);
        return (byte[])value.Clone();
    }
    private static string Text(JsonObject value,string name)=>value[name]!.GetValue<string>();
    private static long UnixMs(JsonElement root,string name)
    {
        Require(root.TryGetProperty(name,out var element) && element.ValueKind==JsonValueKind.Number
            && element.TryGetInt64(out _) && ValidTime(element.GetInt64()));
        return element.GetInt64();
    }
    private static bool ValidTime(long value)=>value is >0 and <=MaximumUnixMs;
    private static void RequireFresh(long expiry,long reservedAt,long now)=>Require(ValidTime(now) && now>=reservedAt && expiry>now && expiry-now<=FreshnessMs);
    private static void Require(bool condition)
    {if(!condition)throw new InvalidDataException("PREPARED_DIRECTOR_COMPLETION_EVIDENCE_INVALID");}
    private sealed record Evidence(JsonObject Scope,byte[] ExpectedUnsigned,byte[] SignedWitness,string WitnessSha256,
        byte[] Key,string Checkpoint,long Expiry,long ReservedAt);
}
