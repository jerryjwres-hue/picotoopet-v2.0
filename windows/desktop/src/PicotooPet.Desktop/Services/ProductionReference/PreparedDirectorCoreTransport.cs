using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

internal enum PreparedDirectorCoreOperation
{
    Preview,ReadRevision,AvailabilityChallenge,SubmitWitness,ReadSubmission,
    ClaimChallenge,ClaimWitness,ReadClaim,ReservationChallenge,ReservationWitness,ReadReservation,
    TerminalChallenge,TerminalWitness,ReadTerminal,ReadTerminalProof,
    ContinuationChallenge,ContinuationWitness,ReadContinuation,
}

internal sealed partial class CoreWorkerChallengeClient
{
    // The only production composition: existing authenticated HTTP session with its
    // no-redirect/no-cookie handler and existing current-session guard. No new credentials.
    internal Task<byte[]> RequestPreparedDirectorAsync(PreparedDirectorCoreOperation operation,string? revisionDigest,
        string? historicalReservationId,byte[]? body,string? currentLeaseToken,CancellationToken ct)
        =>PreparedDirectorCoreTransport.SendAsync(_http,_requireCurrentSession,operation,revisionDigest,historicalReservationId,
            body,currentLeaseToken,ct);
}

/// <summary>Closed prepared-profile transport. Raw bounded JSON is not an admission or receipt.
/// The internal fake-handler seam never accepts a caller endpoint/route; production only uses
/// CoreWorkerChallengeClient's existing private authenticated session.</summary>
internal static class PreparedDirectorCoreTransport
{
    private const string RootRoute="api/v1/production/prepared-projects";
    private const string LeaseHeader="X-Prepared-Director-Lease";
    private const int NormalLimit=64<<10;
    private const int PreviewLimit=128<<10;
    private const int AvailabilityLimit=160<<10;
    private const int ProofLimit=128<<10;
    private static readonly string[] AvailabilityFields=["revision_digest","approval_id","capability_id","worker_key_id","executor_id"];
    private static readonly string[] ClaimFields=["revision_digest","project_task_id","approval_id","capability_id","worker_key_id",
        "executor_id","accepted_witness_sha256","shot_mapping_sha256","graphs"];
    private static readonly string[] GraphFields=["shot_task_id","graph_sha256"];
    private static readonly string[] ReservationFields=["revision_digest","project_task_id","lease_id","project_attempt_id",
        "claim_witness_sha256","lease_receipt_sha256","shot_task_id","run_id","shot_attempt"];
    private static readonly string[] TerminalFields=["revision_digest","project_task_id","reservation_id","reservation_witness_sha256",
        "reservation_receipt_sha256","shot_task_id","run_id","prompt_id","submitted_journal_sha256","history_sha256","outcome"];
    private static readonly string[] TerminalSuccessFields=[.. TerminalFields,"output_sha256","output_bytes","output_width","output_height",
        "output_frames","output_fps","output_mime_type","media_probe_sha256"];
    private static readonly string[] TerminalFailureFields=[.. TerminalFields,"failure_code"];
    private static readonly string[] ContinuationFields=["mode","revision_digest","project_task_id","initial_lease_receipt_sha256",
        "prior_effective_lease_receipt_sha256","prior_effective_lease_expires_unix_ms","prior_lease_id","continuation_index"];
    private static readonly string[] ContinuationRecoveryFields=[.. ContinuationFields,"settled_terminal_receipt_sha256"];

    internal static async Task<byte[]> SendAsync(HttpClient client,Action requireCurrentSession,PreparedDirectorCoreOperation operation,
        string? revisionDigest,string? historicalReservationId,byte[]? body,string? currentLeaseToken,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);ArgumentNullException.ThrowIfNull(requireCurrentSession);
        ct.ThrowIfCancellationRequested();
        var uri=client.BaseAddress;
        Require(uri is {IsAbsoluteUri:true} && uri.Scheme is "http" or "https" && uri.UserInfo.Length==0
            && uri.Query.Length==0 && uri.Fragment.Length==0 && uri.AbsolutePath=="/");
        Require(client.DefaultRequestHeaders.Authorization is {Scheme:"Bearer",Parameter.Length:>0}
            && !client.DefaultRequestHeaders.Contains(LeaseHeader));
        var (method,suffix)=OperationRoute(operation);
        var preview=operation==PreparedDirectorCoreOperation.Preview;
        if(preview)Require(revisionDigest is null);
        else Require(IsDigest(revisionDigest));
        var route=RootRoute+(preview?"":"/"+revisionDigest)+suffix;
        if(historicalReservationId is not null)
        {
            Require(operation is PreparedDirectorCoreOperation.ReadReservation or PreparedDirectorCoreOperation.ReadTerminal
                or PreparedDirectorCoreOperation.ReadTerminalProof);
            Require(PreparedDirectorJournalPolicy.IsId(historicalReservationId));
            route+="?reservation_id="+historicalReservationId;
        }
        byte[]? frozenBody=null;
        if(method==HttpMethod.Get)
            Require(body is null && currentLeaseToken is null);
        else
        {
            var bodyLimit=preview?PreviewLimit:operation==PreparedDirectorCoreOperation.SubmitWitness?AvailabilityLimit:NormalLimit;
            Require(body is not null && body.Length>0 && body.Length<=bodyLimit);
            frozenBody=(byte[])body!.Clone();
            using var document=Parse(frozenBody,bodyLimit);
            var root=document.RootElement;
            if(preview)
            {
                Require(currentLeaseToken is null);
                _=PreparedDirectorProjectRevision.Parse(frozenBody);
            }
            else
            {
                Require(PreparedDirectorJson.Text(root,"revision_digest")==revisionDigest);
                ValidatePost(operation,root,frozenBody,currentLeaseToken);
            }
        }

        ct.ThrowIfCancellationRequested();requireCurrentSession();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var request=new HttpRequestMessage(method,route);
        if(frozenBody is not null)
        {
            request.Content=new ByteArrayContent(frozenBody);
            request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        }
        // Never attach a lease to default headers, a route, or a read/recovery/terminal request.
        // Every applicable operation already checked exact local header shape/mode.
        if(currentLeaseToken is not null && !request.Headers.TryAddWithoutValidation(LeaseHeader,currentLeaseToken))
            throw Invalid();
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token).ConfigureAwait(false);
        // No retry, fallback route, redirect interpretation or raw diagnostic body echo.
        Require(response.StatusCode==HttpStatusCode.OK
            && string.Equals(response.Content.Headers.ContentType?.MediaType,"application/json",StringComparison.OrdinalIgnoreCase));
        var responseLimit=operation switch
        {
            PreparedDirectorCoreOperation.AvailabilityChallenge=>AvailabilityLimit,
            PreparedDirectorCoreOperation.ReadTerminalProof=>ProofLimit,
            _=>NormalLimit,
        };
        if(response.Content.Headers.ContentLength is long length)Require(length>0 && length<=responseLimit);
        using var stream=await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var bytes=new MemoryStream();
        var buffer=new byte[4096];int read;
        while((read=await stream.ReadAsync(buffer,deadline.Token).ConfigureAwait(false))!=0)
        {
            Require(bytes.Length+read<=responseLimit);
            bytes.Write(buffer,0,read);
        }
        var result=bytes.ToArray();
        using(var document=Parse(result,responseLimit)) { }
        ct.ThrowIfCancellationRequested();requireCurrentSession();
        return result;
    }

    private static (HttpMethod Method,string Suffix) OperationRoute(PreparedDirectorCoreOperation operation)=>operation switch
    {
        PreparedDirectorCoreOperation.Preview=>(HttpMethod.Post,"/preview"),
        PreparedDirectorCoreOperation.ReadRevision=>(HttpMethod.Get,""),
        PreparedDirectorCoreOperation.AvailabilityChallenge=>(HttpMethod.Post,"/availability-challenge"),
        PreparedDirectorCoreOperation.SubmitWitness=>(HttpMethod.Post,"/submit-witness"),
        PreparedDirectorCoreOperation.ReadSubmission=>(HttpMethod.Get,"/submission"),
        PreparedDirectorCoreOperation.ClaimChallenge=>(HttpMethod.Post,"/claim-challenge"),
        PreparedDirectorCoreOperation.ClaimWitness=>(HttpMethod.Post,"/claim-witness"),
        PreparedDirectorCoreOperation.ReadClaim=>(HttpMethod.Get,"/claim"),
        PreparedDirectorCoreOperation.ReservationChallenge=>(HttpMethod.Post,"/reservation-challenge"),
        PreparedDirectorCoreOperation.ReservationWitness=>(HttpMethod.Post,"/reservation-witness"),
        PreparedDirectorCoreOperation.ReadReservation=>(HttpMethod.Get,"/reservation"),
        PreparedDirectorCoreOperation.TerminalChallenge=>(HttpMethod.Post,"/terminal-challenge"),
        PreparedDirectorCoreOperation.TerminalWitness=>(HttpMethod.Post,"/terminal-witness"),
        PreparedDirectorCoreOperation.ReadTerminal=>(HttpMethod.Get,"/terminal"),
        PreparedDirectorCoreOperation.ReadTerminalProof=>(HttpMethod.Get,"/terminal-proof"),
        PreparedDirectorCoreOperation.ContinuationChallenge=>(HttpMethod.Post,"/lease-continuation-challenge"),
        PreparedDirectorCoreOperation.ContinuationWitness=>(HttpMethod.Post,"/lease-continuation-witness"),
        PreparedDirectorCoreOperation.ReadContinuation=>(HttpMethod.Get,"/lease-continuation"),
        _=>throw Invalid(),
    };

    private static void ValidatePost(PreparedDirectorCoreOperation operation,JsonElement root,byte[] body,string? lease)
    {
        switch(operation)
        {
            case PreparedDirectorCoreOperation.AvailabilityChallenge:
                Require(lease is null);PreparedDirectorJson.Exact(root,AvailabilityFields);
                ValidateDeviceScope(root);break;
            case PreparedDirectorCoreOperation.SubmitWitness:
                Require(lease is null);_=PreparedDirectorAvailabilityWitnessEncoding.SignedPayload(body);break;
            case PreparedDirectorCoreOperation.ClaimChallenge:
                Require(lease is null);PreparedDirectorJson.Exact(root,ClaimFields);
                ValidateDeviceScope(root);var project=Id(root,"project_task_id");
                Digest(root,"accepted_witness_sha256");Digest(root,"shot_mapping_sha256");
                var graphs=root.GetProperty("graphs");
                Require(graphs.ValueKind==JsonValueKind.Array && graphs.GetArrayLength() is >=1 and <=36);
                var ids=new HashSet<string>(StringComparer.Ordinal){project};var hashes=new HashSet<string>(StringComparer.Ordinal);
                foreach(var graph in graphs.EnumerateArray())
                {
                    PreparedDirectorJson.Exact(graph,GraphFields);
                    Require(ids.Add(Id(graph,"shot_task_id")) && hashes.Add(Digest(graph,"graph_sha256")));
                }
                break;
            case PreparedDirectorCoreOperation.ClaimWitness:
                Require(lease is null);_=PreparedDirectorClaimWitnessEncoding.SignedPayload(body);break;
            case PreparedDirectorCoreOperation.ReservationChallenge:
                Require(IsDigest(lease));PreparedDirectorJson.Exact(root,ReservationFields);
                Require(new HashSet<string>(StringComparer.Ordinal){Id(root,"project_task_id"),Id(root,"lease_id"),Id(root,"project_attempt_id"),
                    Id(root,"shot_task_id"),Id(root,"run_id")}.Count==5);
                Digest(root,"claim_witness_sha256");Digest(root,"lease_receipt_sha256");
                _=PreparedDirectorJson.Integer(root,"shot_attempt",1,2);
                break;
            case PreparedDirectorCoreOperation.ReservationWitness:
                Require(IsDigest(lease));_=PreparedDirectorReservationWitnessEncoding.SignedPayload(body);
                Require(ProductionSubmissionJournal.Hash(lease!)==Digest(root,"lease_token_sha256"));
                break;
            case PreparedDirectorCoreOperation.TerminalChallenge:
                Require(lease is null);ValidateTerminalChallenge(root);break;
            case PreparedDirectorCoreOperation.TerminalWitness:
                Require(lease is null);_=PreparedDirectorTerminalWitnessEncoding.SignedPayload(body);break;
            case PreparedDirectorCoreOperation.ContinuationChallenge:
                ValidateContinuationChallenge(root,lease);break;
            case PreparedDirectorCoreOperation.ContinuationWitness:
                _=PreparedDirectorLeaseContinuationWitnessEncoding.SignedPayload(body);
                if(PreparedDirectorJson.Text(root,"mode")=="heartbeat")
                {
                    Require(IsDigest(lease));Require(ProductionSubmissionJournal.Hash(lease!)==Digest(root,"prior_lease_token_sha256"));
                }
                else Require(lease is null);
                break;
            default:throw Invalid();
        }
    }

    private static void ValidateDeviceScope(JsonElement root)
    {
        _=Id(root,"approval_id");_=Id(root,"capability_id");
        var keyId=PreparedDirectorJson.Text(root,"worker_key_id");
        var executor=PreparedDirectorJson.Text(root,"executor_id");
        Require(keyId.Length==43 && keyId.StartsWith("wk-",StringComparison.Ordinal) && keyId[3..].All(IsLowerHex)
            && executor.Length is >=1 and <=120 && executor.All(static c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'));
    }
    private static void ValidateTerminalChallenge(JsonElement root)
    {
        var success=PreparedDirectorJson.Text(root,"outcome");
        Require(success is "succeeded" or "known_failure");
        PreparedDirectorJson.Exact(root,success=="succeeded"?TerminalSuccessFields:TerminalFailureFields);
        var run=Id(root,"run_id");
        Require(new HashSet<string>(StringComparer.Ordinal){Id(root,"project_task_id"),Id(root,"reservation_id"),
            Id(root,"shot_task_id"),run}.Count==4 && Id(root,"prompt_id")==run);
        Digest(root,"reservation_witness_sha256");Digest(root,"reservation_receipt_sha256");
        Digest(root,"submitted_journal_sha256");Digest(root,"history_sha256");
        if(success=="known_failure")Require(PreparedDirectorJson.Text(root,"failure_code")=="COMFY_EXECUTION_FAILED");
        else
        {
            Digest(root,"output_sha256");Digest(root,"media_probe_sha256");
            _=PreparedDirectorJson.Integer(root,"output_bytes",1,134217727);
            _=PreparedDirectorJson.Integer(root,"output_width",576,576);_=PreparedDirectorJson.Integer(root,"output_height",1024,1024);
            Require(PreparedDirectorJson.Integer(root,"output_frames",49,121) is 49 or 65 or 97 or 121);
            _=PreparedDirectorJson.Integer(root,"output_fps",24,24);
            Require(PreparedDirectorJson.Text(root,"output_mime_type")=="video/mp4");
        }
    }
    private static void ValidateContinuationChallenge(JsonElement root,string? lease)
    {
        var mode=PreparedDirectorJson.Text(root,"mode");
        Require(mode is "heartbeat" or "recover_after_terminal");
        PreparedDirectorJson.Exact(root,mode=="heartbeat"?ContinuationFields:ContinuationRecoveryFields);
        Require(mode=="heartbeat"?IsDigest(lease):lease is null);
        Require(Id(root,"project_task_id")!=Id(root,"prior_lease_id"));
        var initial=Digest(root,"initial_lease_receipt_sha256");
        var prior=Digest(root,"prior_effective_lease_receipt_sha256");
        var index=PreparedDirectorJson.Integer(root,"continuation_index",1,2048);
        Require((index==1)==(initial==prior));
        var expiry=root.GetProperty("prior_effective_lease_expires_unix_ms");
        Require(expiry.ValueKind==JsonValueKind.Number && expiry.TryGetInt64(out var ms) && ms is >0 and <=253402300799999L);
        if(mode=="recover_after_terminal")Digest(root,"settled_terminal_receipt_sha256");
    }

    private static string Id(JsonElement root,string field)
    {
        var value=PreparedDirectorJson.Text(root,field);Require(PreparedDirectorJournalPolicy.IsId(value));return value;
    }
    private static string Digest(JsonElement root,string field)
    {
        var value=PreparedDirectorJson.Text(root,field);Require(IsDigest(value));return value;
    }
    private static bool IsDigest(string? value)=>value is {Length:64} && value.All(IsLowerHex) && value.Any(static c=>c!='0');
    private static bool IsLowerHex(char c)=>c is >= '0' and <= '9' or >= 'a' and <= 'f';
    private static JsonDocument Parse(byte[] raw,int limit)
    {
        try
        {
            var document=PreparedDirectorJson.Parse(raw,limit);
            try{Require(document.RootElement.ValueKind==JsonValueKind.Object);NoDuplicates(document.RootElement);return document;}
            catch{document.Dispose();throw;}
        }
        catch(Exception error)when(error is JsonException or InvalidDataException or InvalidOperationException)
        {throw Invalid();}
    }
    private static void NoDuplicates(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in value.EnumerateObject()){Require(seen.Add(property.Name));NoDuplicates(property.Value);}
        }
        else if(value.ValueKind==JsonValueKind.Array)
            foreach(var child in value.EnumerateArray())NoDuplicates(child);
    }
    private static void Require(bool condition)
    {if(!condition)throw Invalid();}
    private static InvalidDataException Invalid()=>new("PREPARED_DIRECTOR_CORE_TRANSPORT_INVALID");
}
