using System.Net;
using System.Net.Http.Headers;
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

/// <summary>Closed typed prepared Core transport contract. Fake in-memory HttpMessageHandler only:
/// no socket, real device token/key, owner approval, lease issuance, media, renderer or production.</summary>
internal static class PreparedDirectorCoreTransportSmokeTests
{
    private const string BasePath="/api/v1/production/prepared-projects";
    private const string Digest="148fddacdf5a232a32124cff02726c4ff03773b8963edca48408c86782e57d01";
    private const string HistoryId="30000000-0000-4000-8000-000000000004";
    private const string LeaseHeader="X-Prepared-Director-Lease";
    private const string FakeDevice="synthetic-device-transport-only";
    private static readonly string FakeLease=new('8',64);
    private static readonly string[] AvailabilityKeys=["revision_digest","approval_id","capability_id","worker_key_id","executor_id"];
    private static readonly string[] ClaimKeys=["revision_digest","project_task_id","approval_id","capability_id","worker_key_id","executor_id","accepted_witness_sha256","shot_mapping_sha256"];
    private static readonly string[] ReservationKeys=["revision_digest","project_task_id","lease_id","project_attempt_id","claim_witness_sha256","lease_receipt_sha256","shot_task_id","run_id","shot_attempt"];
    private static readonly string[] TerminalKeys=["revision_digest","project_task_id","reservation_id","reservation_witness_sha256","reservation_receipt_sha256","shot_task_id","run_id","prompt_id","submitted_journal_sha256","history_sha256","outcome"];
    private static readonly string[] OutputKeys=["output_sha256","output_bytes","output_width","output_height","output_frames","output_fps","output_mime_type","media_probe_sha256"];
    private static readonly string[] ContinuationKeys=["mode","revision_digest","project_task_id","initial_lease_receipt_sha256","prior_effective_lease_receipt_sha256","prior_effective_lease_expires_unix_ms","prior_lease_id","continuation_index"];
    private static MethodInfo? _send;
    private static Type? _operations;
    private static readonly byte[] Response=Encoding.UTF8.GetBytes("{\"synthetic\":true}");

    private sealed record RouteCase(string Op,string Method,string Suffix,byte[]? Body=null,string? Lease=null,string? HistoricalId=null,bool IsPreview=false);
    private sealed record Seen(string Method,string Path,string? Authorization,string? Lease,string? ContentType,byte[]? Body);

    internal static async Task RunAsync()
    {
        var assembly=typeof(ProductionExecutionService).Assembly;
        var type=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorCoreTransport");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_CORE_TRANSPORT_RED: adapter absent");
        _operations=assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorCoreOperation")
            ??throw new InvalidOperationException("PREPARED_DIRECTOR_CORE_TRANSPORT_RED: closed operation absent");
        _send=type!.GetMethod("SendAsync",BindingFlags.NonPublic|BindingFlags.Static)
            ??throw new InvalidOperationException("PREPARED_DIRECTOR_CORE_TRANSPORT_RED: send absent");
        SmokeAssert.True(_operations.IsEnum && !Enum.GetNames(_operations).Any(x=>x.Contains("OwnerApprove",StringComparison.OrdinalIgnoreCase)),
            "device transport cannot issue direct owner approval");
        var seed=Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var key=new byte[32];Ed25519.GeneratePublicKey(seed,0,key,0);
        try
        {
            var routes=Fixtures(seed,key);
            using var handler=new RecordingHandler();
            using var client=Client(handler);
            var guards=0;Action current=()=>guards++;
            foreach(var route in routes)
            {
                var before=handler.Calls;var priorGuards=guards;
                var actual=await Send(client,current,route).ConfigureAwait(false);
                SmokeAssert.True(actual.AsSpan().SequenceEqual(Response),"bounded raw response unchanged (not authority)");
                SmokeAssert.Equal(before+1,handler.Calls,"one exact fake request, no automatic retries");
                SmokeAssert.True(guards>=priorGuards+2,"existing current session guard before/after transport");
                var seen=handler.Last!;
                SmokeAssert.Equal(route.Method,seen.Method,"fixed exact request verb");
                SmokeAssert.Equal(BasePath+(route.IsPreview?"":"/"+Digest)+route.Suffix,seen.Path,"closed Core route");
                SmokeAssert.Equal("Bearer "+FakeDevice,seen.Authorization,"same existing device transport credential (synthetic only)");
                SmokeAssert.Equal(route.Lease,seen.Lease,"strict per-request raw lease header only");
                if(route.Body is null)SmokeAssert.True(seen.Body is null,"read-only request has no body");
                else
                {
                    SmokeAssert.Equal("application/json",seen.ContentType,"raw canonical JSON request");
                    SmokeAssert.True(seen.Body!.AsSpan().SequenceEqual(route.Body),"exact supplied request bytes frozen");
                }
                SmokeAssert.True(!client.DefaultRequestHeaders.Contains(LeaseHeader),"no durable/default lease header");
            }
            await RejectRequestsAsync(routes,handler,client,current).ConfigureAwait(false);
            await RejectResponsesAndSessionAsync(routes,handler,client,current).ConfigureAwait(false);
        }
        finally{CryptographicOperations.ZeroMemory(seed);}
    }

    private static HttpClient Client(RecordingHandler handler)
    {
        // Fake handler intercepts every request, never any real network.
        var client=new HttpClient(handler,disposeHandler:false){BaseAddress=new Uri("https://synthetic.invalid/"),Timeout=Timeout.InfiniteTimeSpan};
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",FakeDevice);
        return client;
    }
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static JsonObject Clone(JsonObject value)=>value.DeepClone().AsObject();
    private static JsonObject Pick(JsonObject source,IEnumerable<string> fields)
    {
        var result=new JsonObject();foreach(var field in fields)result[field]=source[field]!.DeepClone();return result;
    }
    private static byte[] Signed(JsonObject unsigned,byte[] payload,byte[] seed)
    {
        var sig=new byte[64];Ed25519.Sign(seed,0,payload,0,payload.Length,sig,0);
        var value=Clone(unsigned);value["signature"]=Convert.ToHexStringLower(sig);return Raw(value);
    }

    private static RouteCase[] Fixtures(byte[] seed,byte[] key)
    {
        var preview=PreparedDirectorNativeSmokeTests.Revision(19);
        var availability=PreparedDirectorAvailabilitySmokeTests.Fixture();
        var claim=PreparedDirectorClaimWitnessSmokeTests.Fixture(seed);
        var reservation=PreparedDirectorReservationWitnessSmokeTests.Fixture(seed);
        var (terminal,failure)=PreparedDirectorTerminalWitnessSmokeTests.Fixture(seed);
        var (heartbeat,recovery)=PreparedDirectorLeaseContinuationSmokeTests.Fixture(seed,key);
        var claimChallenge=Pick(claim,ClaimKeys);var graphs=new JsonArray();
        foreach(var row in claim["shots"]!.AsArray())graphs.Add(new JsonObject
        {["shot_task_id"]=row!["shot_task_id"]!.DeepClone(),["graph_sha256"]=row["graph_sha256"]!.DeepClone()});
        claimChallenge["graphs"]=graphs;
        var retryChallenge=Pick(reservation,ReservationKeys);retryChallenge["shot_attempt"]=2;
        retryChallenge["run_id"]="30000000-0000-4000-8000-000000000009";
        var recoveryChallenge=Pick(recovery,ContinuationKeys.Append("settled_terminal_receipt_sha256"));
        // Same existing real pure synthetic fixtures; no real signature/key access or claimed lease.
        return [
            new("Preview","POST","/preview",Raw(preview),IsPreview:true),
            new("ReadRevision","GET",""),
            new("AvailabilityChallenge","POST","/availability-challenge",Raw(Pick(availability,AvailabilityKeys))),
            new("SubmitWitness","POST","/submit-witness",Signed(availability,PreparedDirectorAvailabilityWitnessEncoding.UnsignedPayload(Raw(availability)),seed)),
            new("ReadSubmission","GET","/submission"),
            new("ClaimChallenge","POST","/claim-challenge",Raw(claimChallenge)),
            new("ClaimWitness","POST","/claim-witness",Signed(claim,PreparedDirectorClaimWitnessEncoding.UnsignedPayload(Raw(claim)),seed)),
            new("ReadClaim","GET","/claim"),
            new("ReservationChallenge","POST","/reservation-challenge",Raw(Pick(reservation,ReservationKeys)),FakeLease),
            new("ReservationChallenge","POST","/reservation-challenge",Raw(retryChallenge),FakeLease),
            new("ReservationWitness","POST","/reservation-witness",Signed(reservation,PreparedDirectorReservationWitnessEncoding.UnsignedPayload(Raw(reservation)),seed),FakeLease),
            new("ReadReservation","GET","/reservation"),
            new("ReadReservation","GET","/reservation?reservation_id="+HistoryId,HistoricalId:HistoryId),
            new("TerminalChallenge","POST","/terminal-challenge",Raw(Pick(terminal,TerminalKeys.Concat(OutputKeys)))),
            new("TerminalChallenge","POST","/terminal-challenge",Raw(Pick(failure,TerminalKeys.Append("failure_code")))),
            new("TerminalWitness","POST","/terminal-witness",Signed(terminal,PreparedDirectorTerminalWitnessEncoding.UnsignedPayload(Raw(terminal)),seed)),
            new("ReadTerminal","GET","/terminal"),
            new("ReadTerminal","GET","/terminal?reservation_id="+HistoryId,HistoricalId:HistoryId),
            new("ReadTerminalProof","GET","/terminal-proof"),
            new("ReadTerminalProof","GET","/terminal-proof?reservation_id="+HistoryId,HistoricalId:HistoryId),
            new("ContinuationChallenge","POST","/lease-continuation-challenge",Raw(Pick(heartbeat,ContinuationKeys)),FakeLease),
            new("ContinuationChallenge","POST","/lease-continuation-challenge",Raw(recoveryChallenge)),
            new("ContinuationWitness","POST","/lease-continuation-witness",Signed(heartbeat,PreparedDirectorLeaseContinuationWitnessEncoding.UnsignedPayload(Raw(heartbeat)),seed),FakeLease),
            new("ContinuationWitness","POST","/lease-continuation-witness",Signed(recovery,PreparedDirectorLeaseContinuationWitnessEncoding.UnsignedPayload(Raw(recovery)),seed)),
            new("ReadContinuation","GET","/lease-continuation"),
        ];
    }

    private static Task<byte[]> Send(HttpClient client,Action current,RouteCase route,CancellationToken ct=default)
        =>SendRaw(client,current,Enum.Parse(_operations!,route.Op),route.IsPreview?null:Digest,route.HistoricalId,route.Body,route.Lease,ct);
    private static Task<byte[]> SendRaw(HttpClient client,Action current,object operation,string? digest,string? reservation,
        byte[]? body,string? lease,CancellationToken ct=default)
        =>(Task<byte[]>)_send!.Invoke(null,[client,current,operation,digest,reservation,body,lease,ct])!;
    private static async Task RejectAsync(Func<Task> action,string reason)
    {
        try{await action().ConfigureAwait(false);}
        catch(InvalidDataException){return;}catch(ProductionWorkerException){return;}
        catch(TargetInvocationException e)when(e.InnerException is InvalidDataException or ProductionWorkerException){return;}
        throw new InvalidOperationException("Prepared Core transport accepted invalid request/response: "+reason);
    }
    private static byte[] Edit(byte[] source,Action<JsonObject> mutate)
    {var obj=JsonNode.Parse(source)!.AsObject();mutate(obj);return Raw(obj);}
    private static RouteCase Find(RouteCase[] values,string op,Func<RouteCase,bool>? predicate=null)
        =>values.First(x=>x.Op==op && (predicate is null||predicate(x)));

    private static async Task RejectRequestsAsync(RouteCase[] routes,RecordingHandler handler,HttpClient client,Action current)
    {
        var before=handler.Calls;
        var availability=Find(routes,"AvailabilityChallenge");var claim=Find(routes,"ClaimChallenge");
        var reserve=Find(routes,"ReservationChallenge");var terminal=Find(routes,"TerminalChallenge");
        var heartbeat=Find(routes,"ContinuationChallenge",x=>x.Lease is not null);
        var recovery=Find(routes,"ContinuationChallenge",x=>x.Lease is null);
        var history=Find(routes,"ReadTerminalProof",x=>x.HistoricalId is not null);
        var read=Find(routes,"ReadClaim");var preview=Find(routes,"Preview");
        var availOp=Enum.Parse(_operations!,availability.Op);
        foreach(var bad in new[]{null,"../../other",new string('A',64),new string('0',64),"https://synthetic.invalid"})
            await RejectAsync(()=>SendRaw(client,current,availOp,bad,null,availability.Body,null),"strict canonical revision digest").ConfigureAwait(false);
        await RejectAsync(()=>SendRaw(client,current,Enum.ToObject(_operations!,999),Digest,null,null,null),"unknown operation denied").ConfigureAwait(false);
        await RejectAsync(()=>SendRaw(client,current,Enum.Parse(_operations!,"Preview"),Digest,null,preview.Body,null),"preview has no digest path").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,availability with{Body=Edit(availability.Body!,x=>x["revision_digest"]=new string('a',64))}),"route/body revision mismatch").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,availability with{Body=Edit(availability.Body!,x=>x["endpoint"]="https://synthetic.invalid/foreign")}),"no body arbitrary route or extra field").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,availability with{Body=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(availability.Body!).Replace("\"revision_digest\":","\"revision_digest\":\""+Digest+"\",\"revision_digest\":",StringComparison.Ordinal))}),"duplicate JSON field denied").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,claim with{Body=Edit(claim.Body!,x=>x["graphs"]![0]!["graph_sha256"]=new string('0',64))}),"graph digest zero").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,claim with{Body=Edit(claim.Body!,x=>x["graphs"]!.AsArray().Add(x["graphs"]![0]!.DeepClone()))}),"duplicate shot graph identity").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,reserve with{Lease=null}),"reservation raw lease required").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,reserve with{Lease=new string('A',64)}),"strict raw token shape").ConfigureAwait(false);
        var signedReserve=Find(routes,"ReservationWitness");
        await RejectAsync(()=>Send(client,current,signedReserve with{Lease=new string('9',64)}),"exact signed reservation bearer hash mismatch").ConfigureAwait(false);
        var signedHeartbeat=Find(routes,"ContinuationWitness",x=>x.Lease is not null);
        await RejectAsync(()=>Send(client,current,signedHeartbeat with{Lease=new string('9',64)}),"exact signed heartbeat bearer hash mismatch").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,reserve with{Body=Edit(reserve.Body!,x=>x["lease_token"]=FakeLease)}),"raw bearer never request body").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,reserve with{Body=Edit(reserve.Body!,x=>x["shot_attempt"]=3)}),"max2 reservation challenge").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,terminal with{Lease=FakeLease}),"terminal never carries bearer").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,terminal with{Body=Edit(terminal.Body!,x=>x["failure_code"]="COMFY_EXECUTION_FAILED")}),"exclusive terminal outcome").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,heartbeat with{Lease=null}),"heartbeat requires same current bearer").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,recovery with{Lease=FakeLease}),"recover denies old bearer").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,read with{Lease=FakeLease}),"read-only no bearer header").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,read with{Body=Raw(new JsonObject())}),"GET no body").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,read with{HistoricalId=HistoryId}),"historical filter only exact scoped read routes").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,history with{HistoricalId="../foreign"}),"strict canonical historical UUID, no arbitrary query").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,history with{HistoricalId=Guid.Empty.ToString("D")}),"nonzero historical UUID").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,availability with{Body=Encoding.UTF8.GetBytes("{}"+new string(' ',64<<10))}),"bounded challenge body").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,preview with{Body=Encoding.UTF8.GetBytes("{}"+new string(' ',128<<10))}),"bounded preview body").ConfigureAwait(false);
        var submit=Find(routes,"SubmitWitness");
        await RejectAsync(()=>Send(client,current,submit with{Body=Encoding.UTF8.GetBytes("{}"+new string(' ',160<<10))}),"bounded availability signed body").ConfigureAwait(false);
        await RejectAsync(()=>Send(client,current,submit with{Body=Edit(submit.Body!,x=>x.Remove("signature"))}),"signed operation requires exact signed shape").ConfigureAwait(false);
        client.DefaultRequestHeaders.TryAddWithoutValidation(LeaseHeader,FakeLease);
        await RejectAsync(()=>Send(client,current,read),"no default lease header leakage").ConfigureAwait(false);
        client.DefaultRequestHeaders.Remove(LeaseHeader);
        using(var wrong=new HttpClient(handler,disposeHandler:false){BaseAddress=new Uri("https://synthetic.invalid/prefix/")})
            await RejectAsync(()=>Send(wrong,current,read),"no invalid existing session base prefix").ConfigureAwait(false);
        using(var cts=new CancellationTokenSource())
        {
            cts.Cancel();
            try{_=await Send(client,current,read,cts.Token).ConfigureAwait(false);throw new InvalidOperationException("expected pre-request cancellation");}
            catch(OperationCanceledException){}
        }
        SmokeAssert.Equal(before,handler.Calls,"all malformed requests rejected before fake transport");
    }

    private static async Task RejectResponsesAndSessionAsync(RouteCase[] routes,RecordingHandler handler,HttpClient client,Action current)
    {
        var read=Find(routes,"ReadClaim");var availability=Find(routes,"AvailabilityChallenge");var proof=Find(routes,"ReadTerminalProof");
        // Actual raw response budgets differ per operation; existing generic 16KiB cap must
        // not truncate valid prepared availability/terminal-proof, and other routes retain64KiB.
        var large=Encoding.UTF8.GetBytes("{}"+new string(' ',100<<10));
        handler.Reply=()=>JsonResponse(new StreamContent(new NonSeekableMemory(large)));
        var response=await Send(client,current,availability).ConfigureAwait(false);
        SmokeAssert.True(response.AsSpan().SequenceEqual(large),"availability bounded larger response admitted");
        response=await Send(client,current,proof).ConfigureAwait(false);
        SmokeAssert.True(response.AsSpan().SequenceEqual(large),"terminal-proof bounded larger nested response admitted");
        var prior=handler.Calls;
        await RejectAsync(()=>Send(client,current,read),"stream exceeds ordinary response limit even without content length").ConfigureAwait(false);
        SmokeAssert.Equal(prior+1,handler.Calls,"oversize response never retries");
        handler.Reply=()=>JsonResponse(new ByteArrayContent(Encoding.UTF8.GetBytes("{\"a\":{\"b\":1,\"b\":2}}")));
        prior=handler.Calls;await RejectAsync(()=>Send(client,current,read),"duplicate nested raw response denied").ConfigureAwait(false);
        SmokeAssert.Equal(prior+1,handler.Calls,"malformed response never retries");
        handler.Reply=()=>JsonResponse(new ByteArrayContent([0xff]));
        await RejectAsync(()=>Send(client,current,read),"malformed raw UTF8 response").ConfigureAwait(false);
        handler.Reply=()=>new(HttpStatusCode.OK){Content=new StringContent("{}",Encoding.UTF8,"text/html")};
        await RejectAsync(()=>Send(client,current,read),"non-JSON content type cannot be receipt").ConfigureAwait(false);
        handler.Reply=()=>new(HttpStatusCode.Found){Headers={Location=new Uri("https://synthetic.invalid/foreign")},Content=new ByteArrayContent(Response)};
        prior=handler.Calls;await RejectAsync(()=>Send(client,current,read),"redirect not accepted").ConfigureAwait(false);
        SmokeAssert.Equal(prior+1,handler.Calls,"no redirected/alternate request");
        handler.Reply=()=>new(HttpStatusCode.Conflict){Content=new ByteArrayContent(Encoding.UTF8.GetBytes("{\"error\":\"synthetic private error\"}"))};
        prior=handler.Calls;await RejectAsync(()=>Send(client,current,read),"non200 not an accepted receipt").ConfigureAwait(false);
        SmokeAssert.Equal(prior+1,handler.Calls,"status failure no retry");
        handler.Reply=()=>JsonResponse(new ByteArrayContent(Response));
        var guards=0;Action changed=()=>{if(++guards>1)throw new ProductionWorkerException("CORE_CHALLENGE_SESSION_CHANGED");};
        prior=handler.Calls;await RejectAsync(()=>Send(client,changed,read),"existing session changed after response").ConfigureAwait(false);
        SmokeAssert.Equal(prior+1,handler.Calls,"session-change response no retry");
        SmokeAssert.True(guards>=2,"after-response guard actually exercised");
        // Mutating caller-owned body while fake handler runs cannot alter bytes already admitted.
        var stable=(byte[])availability.Body!.Clone();var mutable=(byte[])stable.Clone();
        handler.BeforeRead=()=>Array.Fill(mutable,(byte)255);
        try
        {
            _=await Send(client,current,availability with{Body=mutable}).ConfigureAwait(false);
            SmokeAssert.True(handler.Last!.Body!.AsSpan().SequenceEqual(stable),"immutable accepted request snapshot");
        }
        finally{handler.BeforeRead=null;}
    }

    private static HttpResponseMessage JsonResponse(HttpContent content)
    {
        content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK){Content=content};
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        internal int Calls{get;private set;}
        internal Seen? Last{get;private set;}
        internal Func<HttpResponseMessage> Reply{get;set;}=()=>JsonResponse(new ByteArrayContent(Response));
        internal Action? BeforeRead{get;set;}
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Calls++;BeforeRead?.Invoke();
            var body=request.Content is null?null:await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var lease=request.Headers.TryGetValues(LeaseHeader,out var values)?values.Single():null;
            Last=new(request.Method.Method,request.RequestUri!.PathAndQuery,request.Headers.Authorization?.ToString(),lease,
                request.Content?.Headers.ContentType?.MediaType,body);
            return Reply();
        }
    }
    private sealed class NonSeekableMemory(byte[] bytes) : MemoryStream(bytes,writable:false)
    {
        public override bool CanSeek=>false;
        public override long Length=>throw new NotSupportedException();
    }
}
