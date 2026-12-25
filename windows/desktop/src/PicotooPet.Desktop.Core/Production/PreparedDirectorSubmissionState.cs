namespace PicotooPet.Desktop.Core.Production;

/// <summary>Local-only attempt evidence. Hashes identify verified facts; no credential, permission, or Core wire schema.</summary>
public sealed record PreparedDirectorSubmissionState(string RequestId,string RecipeSha256,string DispatcherFingerprint,
    int Frames,int Attempt,string RunId,string ReservationSha256,string LeaseSha256,string ApprovalSha256,
    string ProducerProofSha256,DateTimeOffset ExpiresAtUtc,PreparedDirectorTerminalProof? Terminal,
    PreparedDirectorPreviousFailure? PreviousFailure);

/// <summary>Bound terminal witness and accepted Core receipt identity, with measured result metadata only.</summary>
public sealed record PreparedDirectorTerminalProof(string Outcome,string HistorySha256,string CoreReceiptSha256,
    string? FailureCode,string? OutputSha256,long? OutputBytes,int? OutputWidth,int? OutputHeight,
    int? OutputFrames,int? OutputFps,string? OutputMimeType);

/// <summary>Immutable first-attempt failure retained in the same logical shot marker.</summary>
public sealed record PreparedDirectorPreviousFailure(string PromptId,PreparedDirectorSubmissionState State);

internal static class PreparedDirectorJournalPolicy
{
    internal static void Require(bool condition,string code="MEDIA_PREPARED_DIRECTOR_JOURNAL_INVALID")
    { if(!condition) throw new ProductionWorkerException(code); }
    internal static bool IsId(string? value)=>Guid.TryParseExact(value,"D",out var id) && id!=Guid.Empty && id.ToString("D")==value;
    private static bool IsDigest(string? value)=>value is {Length:64} && value.Any(static c=>c!='0')
        && value.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool IdChar(char c)=>c is >= '0' and <= '9' or >= 'a' and <= 'z';
    private static bool RequestId(string? value)=>value is {Length:>=3 and <=97} && IdChar(value[0])
        && value.All(static c=>IdChar(c)||c is '.' or '_' or '-');

    internal static void Validate(ProductionSubmission marker)
    {
        Require(marker.IsPreparedDirector && IsId(marker.JobId) && IsId(marker.TaskId) && marker.JobId!=marker.TaskId
            && IsDigest(marker.PlanDigest) && IsDigest(marker.GraphDigest) && marker.FailureCode is null
            && marker.PreviousPromptId is null && marker.PreviousTaskUpdatedAtUtc is null && marker.VendorStartFrameAssetId is null
            && marker.RejectionEvidenceSha256 is null && marker.RejectionEvidenceKind is null
            && marker.Phase is "Prepared" or "Submitting" or "Submitted" or "Settled");
        var state=marker.PreparedDirector ?? throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_JOURNAL_INVALID");
        ValidateAttempt(state);
        switch(marker.Phase)
        {
            case "Prepared" or "Submitting": Require(marker.PromptId is null && state.Terminal is null);break;
            case "Submitted": Require(marker.PromptId==state.RunId && state.Terminal is null);break;
            case "Settled": Require(marker.PromptId==state.RunId && state.Terminal is not null);break;
        }
        if(state.Terminal is not null) ValidateTerminal(state.Terminal,state.Frames);
        if(state.Attempt==1) Require(state.PreviousFailure is null);
        else
        {
            var prior=state.PreviousFailure ?? throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_JOURNAL_INVALID");
            var previous=prior.State ?? throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_JOURNAL_INVALID");
            Require(previous.Attempt==1 && previous.PreviousFailure is null && prior.PromptId==previous.RunId);
            ValidateAttempt(previous);
            Require(previous.Terminal is { Outcome:"known_failure" } && SameLogicalRecipe(previous,state)
                && state.ApprovalSha256==previous.ApprovalSha256
                && state.RunId!=previous.RunId && state.ReservationSha256!=previous.ReservationSha256
                && marker.PromptId!=prior.PromptId);
            ValidateTerminal(previous.Terminal!,previous.Frames);
        }
    }

    private static void ValidateAttempt(PreparedDirectorSubmissionState state)
    {
        Require(RequestId(state.RequestId) && IsDigest(state.RecipeSha256) && IsDigest(state.DispatcherFingerprint)
            && state.Frames is 49 or 65 or 97 or 121 && state.Attempt is 1 or 2 && IsId(state.RunId)
            && IsDigest(state.ReservationSha256) && IsDigest(state.LeaseSha256) && IsDigest(state.ApprovalSha256)
            && IsDigest(state.ProducerProofSha256) && state.ExpiresAtUtc.Offset==TimeSpan.Zero
            && state.ExpiresAtUtc>DateTimeOffset.UnixEpoch);
    }
    private static void ValidateTerminal(PreparedDirectorTerminalProof result,int frames)
    {
        Require(IsDigest(result.HistorySha256) && IsDigest(result.CoreReceiptSha256));
        if(result.Outcome=="known_failure")
            Require(result.FailureCode=="COMFY_EXECUTION_FAILED" && result.OutputSha256 is null && result.OutputBytes is null
                && result.OutputWidth is null && result.OutputHeight is null && result.OutputFrames is null
                && result.OutputFps is null && result.OutputMimeType is null);
        else
            Require(result.Outcome=="succeeded" && result.FailureCode is null && IsDigest(result.OutputSha256)
                && result.OutputBytes is >0 and <134217728L && result.OutputWidth==576 && result.OutputHeight==1024
                && result.OutputFrames==frames && result.OutputFps==24 && result.OutputMimeType=="video/mp4");
    }
    private static bool SameLogicalRecipe(PreparedDirectorSubmissionState a,PreparedDirectorSubmissionState b)
        =>a.RequestId==b.RequestId && a.RecipeSha256==b.RecipeSha256 && a.DispatcherFingerprint==b.DispatcherFingerprint && a.Frames==b.Frames;

    internal static void ValidateTransition(ProductionSubmission? current,ProductionSubmission next)
    {
        Validate(next);
        if(current is null)
        {
            Require(next.Phase=="Prepared" && next.PreparedDirector!.Attempt==1,"MEDIA_PREPARED_DIRECTOR_TRANSITION_INVALID");
            return;
        }
        Validate(current);
        const string invalid="MEDIA_PREPARED_DIRECTOR_TRANSITION_INVALID";
        Require(current.JobId==next.JobId && current.TaskId==next.TaskId && current.PlanDigest==next.PlanDigest
            && current.GraphDigest==next.GraphDigest && SameLogicalRecipe(current.PreparedDirector!,next.PreparedDirector!),invalid);
        var priorState=current.PreparedDirector!; var nextState=next.PreparedDirector!;
        switch(current.Phase)
        {
            case "Prepared":
                Require(next==(current with {Phase="Submitting"}),invalid);break;
            case "Submitting":
                Require(next==(current with {Phase="Submitted",PromptId=next.PromptId}),invalid);break;
            case "Submitted":
                Require(next==(current with {Phase="Settled",PreparedDirector=(priorState with {Terminal=nextState.Terminal})}),invalid);break;
            case "Settled":
                Require(priorState.Attempt==1 && priorState.Terminal is {Outcome:"known_failure"} && next.Phase=="Prepared"
                    && nextState.Attempt==2 && nextState.PreviousFailure==new PreparedDirectorPreviousFailure(current.PromptId!,priorState),invalid);break;
            default:throw new ProductionWorkerException(invalid);
        }
    }
}
