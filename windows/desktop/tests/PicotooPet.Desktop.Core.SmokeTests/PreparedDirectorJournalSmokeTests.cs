using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Real isolated temp journal and injected synthetic transport only. No actual network or renderer.</summary>
internal static class PreparedDirectorJournalSmokeTests
{
    private const string Renderer="production.prepared-director-comfyui.v1";
    private const string Job="10000000-0000-4000-8000-000000000001";
    private const string Shot="10000000-0000-4000-8000-000000000002";
    private const string RunOne="10000000-0000-4000-8000-000000000003";
    private const string RunTwo="10000000-0000-4000-8000-000000000004";
    private const string PromptOne=RunOne;
    private const string ForeignPrompt="10000000-0000-4000-8000-000000000005";
    private const string PromptTwo=RunTwo;
    private static readonly DateTimeOffset Now=new(2026,1,1,0,0,0,TimeSpan.Zero);
    private static MethodInfo? _cas;
    private static MethodInfo? _submit;
    private static MethodInfo? _reconcile;

    internal static async Task RunAsync()
    {
        var type=typeof(ProductionSubmissionJournal).Assembly.GetType("PicotooPet.Desktop.Core.Production.PreparedDirectorSubmissionFlow");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_JOURNAL_RED: flow absent");
        _cas=typeof(ProductionSubmissionJournal).GetMethod("CompareAndSavePreparedDirector",BindingFlags.Instance|BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PREPARED_DIRECTOR_JOURNAL_RED: CAS absent");
        _submit=type!.GetMethod("SubmitOnceAsync",BindingFlags.Static|BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PREPARED_DIRECTOR_JOURNAL_RED: submit absent");
        _reconcile=type.GetMethod("ReconcilePromptAsync",BindingFlags.Static|BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PREPARED_DIRECTOR_JOURNAL_RED: reconcile absent");
        var temp=Path.GetFullPath(Path.GetTempPath());
        var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp) && !Directory.Exists(root),"isolated new temp journal");
        Directory.CreateDirectory(root);
        try
        {
            await CheckCasAndLegacyAsync(root).ConfigureAwait(false);
            await CheckSubmitAndRetryAsync(root).ConfigureAwait(false);
            await CheckLostReplyAsync(root).ConfigureAwait(false);
            await CheckExpiredAndMalformedAsync(root).ConfigureAwait(false);
            await CheckForeignPromptAsync(root).ConfigureAwait(false);
        }
        finally
        {
            // The target is precisely the fresh path created above, never DefaultRoot or a caller-selected directory.
            if(Directory.Exists(root) && Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                && Path.GetFileName(root).StartsWith("PicotooPet-R9-synthetic-",StringComparison.Ordinal)
                && (File.GetAttributes(root)&FileAttributes.ReparsePoint)==0) Directory.Delete(root,recursive:true);
        }
    }

    private static string Hash(string value)=>ProductionSubmissionJournal.Hash(value);
    private static PreparedDirectorBoundGraph Graph()=>new(new JsonObject{["1"]=new JsonObject{["class_type"]="SyntheticNoRenderer",["inputs"]=new JsonObject()}});
    private static ProductionSubmission From(JsonObject json)=>json.Deserialize<ProductionSubmission>()!;
    private static JsonObject To(ProductionSubmission marker)=>JsonSerializer.SerializeToNode(marker)!.AsObject();
    private static ProductionSubmission Edit(ProductionSubmission marker,Action<JsonObject> change)
    {var json=To(marker);change(json);return From(json);}
    private static JsonObject State(JsonObject marker)=>marker["PreparedDirector"]!.AsObject();
    private static ProductionSubmission Prepared(PreparedDirectorBoundGraph graph, int attempt=1, ProductionSubmission? prior=null)
    {
        var marker=To(new ProductionSubmission(Job,Shot,Hash("revision"),graph.GraphDigest,"Prepared",null,Renderer:Renderer));
        marker["PreparedDirector"]=new JsonObject{
            ["RequestId"]="synthetic-request-r1",["RecipeSha256"]=Hash("recipe"),["DispatcherFingerprint"]=Hash("fingerprint"),
            ["Frames"]=49,["Attempt"]=attempt,["RunId"]=attempt==1?RunOne:RunTwo,
            ["ReservationSha256"]=Hash("reservation-"+attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ["LeaseSha256"]=Hash("lease"),["ApprovalSha256"]=Hash("approval"),["ProducerProofSha256"]=Hash("producer-proof"),
            ["ExpiresAtUtc"]=JsonValue.Create(Now.AddMinutes(5)),["Terminal"]=null,
            ["PreviousFailure"]=prior is null?null:new JsonObject{["PromptId"]=prior.PromptId,["State"]=State(To(prior)).DeepClone()}};
        return From(marker);
    }
    private static ProductionSubmission Submitted(ProductionSubmission marker,string prompt)=>marker with{Phase="Submitted",PromptId=prompt};
    private static ProductionSubmission Settled(ProductionSubmission submitted,bool success)
    {
        return Edit(submitted with{Phase="Settled"},json=>State(json)["Terminal"]=new JsonObject{
            ["Outcome"]=success?"succeeded":"known_failure",["HistorySha256"]=Hash("terminal-history-"+submitted.PromptId),
            ["CoreReceiptSha256"]=Hash("core-accepted-terminal-"+submitted.PromptId),
            ["FailureCode"]=success?null:"COMFY_EXECUTION_FAILED", ["OutputSha256"]=success?Hash("measured-output"):null,
            ["OutputBytes"]=success?JsonValue.Create(100000L):null,["OutputWidth"]=success?JsonValue.Create(576):null,
            ["OutputHeight"]=success?JsonValue.Create(1024):null,["OutputFrames"]=success?JsonValue.Create(49):null,
            ["OutputFps"]=success?JsonValue.Create(24):null,["OutputMimeType"]=success?"video/mp4":null});
    }
    private static ProductionSubmission Cas(ProductionSubmissionJournal journal,ProductionSubmission? expected,ProductionSubmission next,ProductionSubmissionJournal.GpuLease gpu)
        =>(ProductionSubmission)_cas!.Invoke(journal,[expected,next,gpu])!;
    private static Task<ProductionSubmission> Send(ProductionSubmissionJournal j,ProductionSubmissionJournal.GpuLease gpu,ProductionSubmission p,PreparedDirectorBoundGraph graph,
        Func<ProductionSubmission,CancellationToken,Task<ProductionSubmission>> proof,Func<ProductionSubmission,JsonObject,CancellationToken,Task<string>> send,
        Func<DateTimeOffset>? now=null,CancellationToken ct=default)
        =>(Task<ProductionSubmission>)_submit!.Invoke(null,[j,gpu,p,graph,proof,send,now??(()=>Now),ct])!;
    private static Task<ProductionSubmission> Find(ProductionSubmissionJournal j,ProductionSubmissionJournal.GpuLease gpu,ProductionSubmission p,
        Func<ProductionSubmission,CancellationToken,Task<ProductionSubmission?>> find)
        =>(Task<ProductionSubmission>)_reconcile!.Invoke(null,[j,gpu,p,find,CancellationToken.None])!;
    private static Task<ProductionSubmission> ExactProof(ProductionSubmission p,CancellationToken ct)
    {ct.ThrowIfCancellationRequested();return Task.FromResult(p);}
    private static void Reject(Action action,string test)
    {
        try{action();}catch(ProductionWorkerException){return;}catch(TargetInvocationException e) when(e.InnerException is ProductionWorkerException or InvalidDataException or ObjectDisposedException){return;}
        throw new InvalidOperationException("Journal accepted invalid transition: "+test);
    }
    private static async Task RejectAsync(Func<Task> action,string test)
    {
        try{await action().ConfigureAwait(false);}catch(ProductionWorkerException){return;}catch(InvalidDataException){return;}catch(ObjectDisposedException){return;}
        catch(TargetInvocationException e) when(e.InnerException is ProductionWorkerException or InvalidDataException or ObjectDisposedException){return;}
        throw new InvalidOperationException("Journal accepted invalid async transition: "+test);
    }
    private static string FilePath(string dir,ProductionSubmission marker)=>Path.Combine(dir,Hash(marker.JobId+"\n"+marker.TaskId)+".submission.json");
    private static void Same(ProductionSubmissionJournal j,ProductionSubmission value,string reason)=>SmokeAssert.Equal(value,j.Read(value.JobId,value.TaskId),reason);

    private sealed class NeverLegacy : IComfyPromptReconciler
    {
        public Task<string?> FindExactAsync(string graphDigest,CancellationToken ct)=>throw new InvalidOperationException("old 8188 recovery touched new marker");
        public Task<bool> IsFinishedAsync(string promptId,CancellationToken ct)=>throw new InvalidOperationException("old 8188 completion touched new marker");
    }
    private static async Task CheckCasAndLegacyAsync(string root)
    {
        var dir=Path.Combine(root,"cas");var j=new ProductionSubmissionJournal(dir);var graph=Graph();var p=Prepared(graph);
        using(var gpu=j.AcquireGpu())
        {
            var old=new ProductionSubmission("legacy-job","legacy-task",Hash("old plan"),Hash("old graph"),"Prepared",null);
            j.Save(old);Same(j,old,"legacy read/write unchanged");
            var raw=JsonNode.Parse(File.ReadAllBytes(FilePath(dir,old)))!.AsObject();
            SmokeAssert.Equal(9,raw.Count,"valid legacy record exact original nine fields");
            SmokeAssert.True(!raw.ContainsKey("PreparedDirector")&&!raw.ContainsKey("Renderer"),"legacy bytes omit new fields");
            Reject(()=>Cas(j,null,p,gpu),"existing old pending blocks new");
            j.Save(old with{Phase="Settled"});
            Reject(()=>j.Save(p),"public legacy Save cannot create prepared marker");
            Reject(()=>Cas(j,null,p with{Phase="Submitting"},gpu),"no initial marker after possible POST");
            Reject(()=>Cas(j,null,Edit(p,x=>State(x)["Attempt"]=2),gpu),"no first marker at attempt2");
            Reject(()=>Cas(j,null,Edit(p,x=>State(x)["RunId"]=Guid.Empty.ToString("D")),gpu),"nil run identity");
            var other=new ProductionSubmissionJournal(Path.Combine(root,"other"));using(var wrong=other.AcquireGpu())
                Reject(()=>Cas(j,null,p,wrong),"wrong journal lease");
            using(var disposable=other.AcquireGpu()){disposable.Dispose();Reject(()=>Cas(other,null,p,disposable),"disposed lease");}
            SmokeAssert.Equal(p,Cas(j,null,p,gpu),"actual prepared marker");Same(j,p,"prepared persisted");
            SmokeAssert.Equal(1,j.Pending().Count,"new marker in original global pending list");
            Reject(()=>Cas(j,null,p,gpu),"no stale null CAS");
            Reject(()=>j.Save(new ProductionSubmission(Job,Shot,p.PlanDigest,p.GraphDigest,"Settled",null)),"legacy Save cannot overwrite new marker");
            var otherShot=p with{TaskId="10000000-0000-4000-8000-000000000007"};
            Reject(()=>Cas(j,null,otherShot,gpu),"new pending prevents another attempt");
            Reject(()=>Cas(j,p,p with{Phase="Submitted",PromptId=PromptOne},gpu),"cannot skip durable Submitting");
            Reject(()=>Cas(j,p,Edit(p with{Phase="Submitting"},x=>State(x)["LeaseSha256"]=Hash("other lease")),gpu),"proof mutation during intent");
            Reject(()=>Cas(j,p,p with{Phase="Submitting",GraphDigest=Hash("other graph")},gpu),"graph mutation during intent");
            Same(j,p,"failed CAS did not alter marker");
            // Malformed duplicate new journal fields must fail closed, not parse as legacy or clear uncertainty.
            var path=FilePath(dir,p);var exact=File.ReadAllBytes(path);var text=System.Text.Encoding.UTF8.GetString(exact);
            var changed=text.Replace("\"Attempt\":1","\"Attempt\":1,\"Attempt\":2",StringComparison.Ordinal);
            SmokeAssert.True(changed!=text,"duplicate test actually mutated file");File.WriteAllText(path,changed);
            Reject(()=>j.Read(Job,Shot),"duplicate raw prepared state field");File.WriteAllBytes(path,exact);Same(j,p,"restored synthetic original");
            // Public direct terminal recovery must also fail before any legacy read or settle.
            await RejectAsync(()=>ProductionPendingRecovery.ReconcileTerminalAsync(j,new NeverLegacy(),p),"direct old recovery refuses new Prepared").ConfigureAwait(false);
            Same(j,p,"direct recovery preserved Prepared");
            var submitting=p with{Phase="Submitting"};Cas(j,p,submitting,gpu);
            await RejectAsync(()=>ProductionPendingRecovery.ReconcileTerminalAsync(j,new NeverLegacy(),submitting),"direct old recovery refuses new Submitting").ConfigureAwait(false);
            Same(j,submitting,"direct recovery preserved Submitting");
            Reject(()=>Cas(j,submitting,Submitted(submitting,ForeignPrompt),gpu),"direct CAS refuses foreign canonical prompt");
            Same(j,submitting,"foreign prompt cannot overwrite possible submission");
            p=Submitted(submitting,PromptOne);Cas(j,submitting,p,gpu);
            await RejectAsync(()=>ProductionPendingRecovery.ReconcileTerminalAsync(j,new NeverLegacy(),p),"direct old recovery refuses new Submitted").ConfigureAwait(false);
            Same(j,p,"direct recovery preserved Submitted");
        }
        // Actual existing global recovery must refuse to ask old Core or the old loopback reconciler about a new profile.
        var recovery=new ProductionPendingRecovery(j,new NeverLegacy(),(_,_)=>throw new InvalidOperationException("old Core job read for new marker"));
        var blocked=await recovery.ReconcileAsync().ConfigureAwait(false);
        SmokeAssert.True(blocked.HasPending && blocked.RecoverableJobId is null && !blocked.RecoverableIsLtx,"new pending blocks old worker dispatch");
        Same(j,p,"global recovery preserved new marker");
    }

    private static async Task CheckSubmitAndRetryAsync(string root)
    {
        var dir=Path.Combine(root,"retry");var j=new ProductionSubmissionJournal(dir);var graph=Graph();var p=Prepared(graph);var sends=0;
        using var gpu=j.AcquireGpu();Cas(j,null,p,gpu);
        Task<string> ObserveSend(ProductionSubmission submitting,JsonObject sent,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();sends++;
            SmokeAssert.Equal("Submitting",submitting.Phase,"durable Submitting visible before external call");Same(j,submitting,"actual journal written before send");
            SmokeAssert.Equal(p.GraphDigest,ProductionSubmissionJournal.GraphDigest(sent),"exact proven graph sent");
            return Task.FromResult(sends==1?PromptOne:PromptTwo);
        }
        var sent=await Send(j,gpu,p,graph,ExactProof,ObserveSend).ConfigureAwait(false);
        SmokeAssert.Equal(Submitted(p,PromptOne),sent,"single returned prompt bound");Same(j,sent,"submitted persisted");
        await RejectAsync(()=>Send(j,gpu,p,graph,ExactProof,ObserveSend),"old prepared state cannot send again").ConfigureAwait(false);
        SmokeAssert.Equal(1,sends,"exactly one send before settle");
        var failure=Settled(sent,false);
        Reject(()=>Cas(j,sent,Edit(failure,x=>State(x)["Terminal"]!["FailureCode"]="LEASE_EXPIRED"),gpu),"timeout is not confirmed failure");
        Reject(()=>Cas(j,sent,Edit(failure,x=>State(x)["Terminal"]!["CoreReceiptSha256"]=""),gpu),"missing accepted Core receipt");
        Reject(()=>Cas(j,sent,failure with{PromptId=PromptTwo},gpu),"terminal for wrong prompt");
        Cas(j,sent,failure,gpu);Same(j,failure,"positive named terminal failure persisted");
        SmokeAssert.Equal(0,j.Pending().Count,"settled failure not automatic pending work");
        var next=Prepared(graph,2,failure);
        Reject(()=>Cas(j,failure,Edit(next,x=>State(x)["PreviousFailure"]=null),gpu),"retry without preserved failure");
        Reject(()=>Cas(j,failure,Edit(next,x=>State(x)["PreviousFailure"]!["State"]!["Terminal"]!["CoreReceiptSha256"]=Hash("fake accepted")),gpu),"changed previous receipt");
        Reject(()=>Cas(j,failure,Edit(next,x=>State(x)["RunId"]=RunOne),gpu),"retry cannot reuse old process/run");
        Reject(()=>Cas(j,failure,Edit(next,x=>State(x)["ReservationSha256"]=State(To(failure))["ReservationSha256"]!.DeepClone()),gpu),"retry requires new reservation");
        Reject(()=>Cas(j,failure,Edit(next,x=>State(x)["DispatcherFingerprint"]=Hash("other recipe")),gpu),"retry cannot change fingerprint");
        Reject(()=>Cas(j,failure,Edit(next,x=>State(x)["ApprovalSha256"]=Hash("other owner approval")),gpu),"retry cannot change the immutable project approval");
        Cas(j,failure,next,gpu);Same(j,next,"attempt2 preserves exact prior failure");
        var second=await Send(j,gpu,next,graph,ExactProof,ObserveSend).ConfigureAwait(false);
        SmokeAssert.Equal(2,sends,"one send per known approved attempt");
        var success=Settled(second,true);
        Reject(()=>Cas(j,second,Edit(success,x=>State(x)["Terminal"]!["OutputFrames"]=97),gpu),"result frame budget mismatch");
        Reject(()=>Cas(j,second,Edit(success,x=>State(x)["Terminal"]!["OutputMimeType"]="video/webm"),gpu),"wrong native result type");
        Cas(j,second,success,gpu);Same(j,success,"accepted success preserved");
        Reject(()=>Cas(j,success,next,gpu),"success cannot be retried");
        // Positive first-attempt success also cannot be replaced by a second attempt.
        var successDir=Path.Combine(root,"success-first");var k=new ProductionSubmissionJournal(successDir);using(var lk=k.AcquireGpu())
        {
            Cas(k,null,p,lk);var submitting=p with{Phase="Submitting"};Cas(k,p,submitting,lk);var done=Submitted(submitting,PromptOne);Cas(k,submitting,done,lk);
            var firstSuccess=Settled(done,true);Cas(k,done,firstSuccess,lk);
            Reject(()=>Cas(k,firstSuccess,Prepared(graph,2,firstSuccess),lk),"first success cannot be a retry receipt");
        }
        // Even a second positively confirmed failure cannot authorize a third attempt.
        k=new ProductionSubmissionJournal(Path.Combine(root,"second-failure"));using(var lk=k.AcquireGpu())
        {
            Cas(k,null,p,lk);var a=p with{Phase="Submitting"};Cas(k,p,a,lk);var b=Submitted(a,PromptOne);Cas(k,a,b,lk);
            var f=Settled(b,false);Cas(k,b,f,lk);var r=Prepared(graph,2,f);Cas(k,f,r,lk);
            var c=r with{Phase="Submitting"};Cas(k,r,c,lk);var d=Submitted(c,PromptTwo);Cas(k,c,d,lk);
            var terminal=Settled(d,false);Cas(k,d,terminal,lk);
            Reject(()=>Cas(k,terminal,Prepared(graph,3,terminal),lk),"no third attempt after known second failure");
            Reject(()=>Cas(k,terminal,r,lk),"no resetting second attempt");
        }
        // Legacy pruning does not remove a prepared-profile proof even if older than 128 valid legacy entries.
        File.SetLastWriteTimeUtc(FilePath(dir,success),Now.UtcDateTime);
        for(var index=0;index<129;index++)j.Save(new ProductionSubmission("old-settled",index.ToString(System.Globalization.CultureInfo.InvariantCulture),Hash("old plan"),Hash("old graph"),"Settled",null));
        SmokeAssert.Equal(0,j.Pending().Count,"nothing pending after all actual terminal markers");Same(j,success,"new durable result never pruned by legacy retention");
        SmokeAssert.Equal(129,Directory.GetFiles(dir,"*.submission.json").Length,"128 old settled markers and exact new result remain");
    }

    private static async Task CheckLostReplyAsync(string root)
    {
        var dir=Path.Combine(root,"lost");var j=new ProductionSubmissionJournal(dir);var graph=Graph();var p=Prepared(graph);var sends=0;
        Task<string> Lost(ProductionSubmission marker,JsonObject _,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();sends++;Same(j,marker,"intent persisted before lost response");throw new IOException("synthetic connection lost after possible send");}
        using(var gpu=j.AcquireGpu())
        {
            Cas(j,null,p,gpu);
            try{_ = await Send(j,gpu,p,graph,ExactProof,Lost).ConfigureAwait(false);throw new InvalidOperationException("expected lost response");}
            catch(IOException){ }
            Same(j,p with{Phase="Submitting"},"ambiguous send left durable uncertainty");
        }
        j=new ProductionSubmissionJournal(dir);using var restart=j.AcquireGpu();var pending=j.Read(Job,Shot)!;
        SmokeAssert.Equal(1,j.Pending().Count,"uncertainty survives reopened original journal");
        await RejectAsync(()=>Send(j,restart,p,graph,ExactProof,Lost),"restart never posts unresolved intent").ConfigureAwait(false);
        SmokeAssert.Equal(pending,await Find(j,restart,pending,(_,_)=>Task.FromResult<ProductionSubmission?>(null)).ConfigureAwait(false),"absent evidence preserves original intent");
        await RejectAsync(()=>Find(j,restart,pending,(_,_)=>Task.FromResult<ProductionSubmission?>(Edit(Submitted(pending,PromptOne),x=>State(x)["RunId"]=RunTwo))),"wrong owned run cannot reconcile").ConfigureAwait(false);
        await RejectAsync(()=>Find(j,restart,pending,(_,_)=>Task.FromResult<ProductionSubmission?>(Submitted(pending,PromptOne) with{GraphDigest=Hash("other graph")})),"wrong graph cannot reconcile").ConfigureAwait(false);
        await RejectAsync(()=>Find(j,restart,pending,(_,_)=>Task.FromResult<ProductionSubmission?>(Submitted(pending,ForeignPrompt))),"foreign canonical prompt cannot reconcile").ConfigureAwait(false);
        Same(j,pending,"mismatched recovery never rewrote intent");
        var resolved=await Find(j,restart,pending,(_,_)=>Task.FromResult<ProductionSubmission?>(Submitted(pending,PromptOne))).ConfigureAwait(false);
        Same(j,resolved,"same run and graph prompt observed without another post");
        SmokeAssert.Equal(1,sends,"lost response recovery never re-posted");
    }

    private static async Task CheckExpiredAndMalformedAsync(string root)
    {
        var graph=Graph();var p=Prepared(graph);var sends=0;
        Task<string> SendProbe(ProductionSubmission _,JsonObject __,CancellationToken ___){sends++;return Task.FromResult("malformed-prompt-id");}
        var j=new ProductionSubmissionJournal(Path.Combine(root,"expiry-before"));using(var gpu=j.AcquireGpu())
        {
            Cas(j,null,p,gpu);
            await RejectAsync(()=>Send(j,gpu,p,graph,ExactProof,SendProbe,()=>Now.AddMinutes(6)),"expired before intent").ConfigureAwait(false);Same(j,p,"expired before intent left Prepared");
            await RejectAsync(()=>Send(j,gpu,p,graph,(x,_)=>Task.FromResult(Edit(x,n=>State(n)["ProducerProofSha256"]=Hash("different proof"))),SendProbe),"live proof identity mismatch").ConfigureAwait(false);Same(j,p,"wrong proof left Prepared");
            var badGraph=new PreparedDirectorBoundGraph(new JsonObject{["other"]=1});
            await RejectAsync(()=>Send(j,gpu,p,badGraph,ExactProof,SendProbe),"unbound graph").ConfigureAwait(false);Same(j,p,"wrong graph left Prepared");
            var clocks=0;
            await RejectAsync(()=>Send(j,gpu,p,graph,ExactProof,SendProbe,()=>clocks++==0?Now:Now.AddMinutes(6)),"expired after durable intent").ConfigureAwait(false);
            Same(j,p with{Phase="Submitting"},"conservative ambiguity retained after expiry");
        }
        SmokeAssert.Equal(0,sends,"no post under expired or mismatch proof");
        j=new ProductionSubmissionJournal(Path.Combine(root,"malformed-return"));using(var gpu=j.AcquireGpu())
        {
            Cas(j,null,p,gpu);
            await RejectAsync(()=>Send(j,gpu,p,graph,ExactProof,SendProbe),"malformed response cannot bind").ConfigureAwait(false);
            Same(j,p with{Phase="Submitting"},"malformed reply retained possible submission");
        }
        SmokeAssert.Equal(1,sends,"malformed response spent at most one send");
        j=new ProductionSubmissionJournal(Path.Combine(root,"cancel"));using(var gpu=j.AcquireGpu())
        {
            Cas(j,null,p,gpu);
            using(var before=new CancellationTokenSource())
            {
                before.Cancel();try{_=await Send(j,gpu,p,graph,ExactProof,SendProbe,ct:before.Token).ConfigureAwait(false);throw new InvalidOperationException("expected cancellation");}
                catch(OperationCanceledException){ }
                Same(j,p,"cancel before intent not submitted");
            }
            using var after=new CancellationTokenSource();
            Task<string> CancelDuring(ProductionSubmission marker,JsonObject _,CancellationToken ct)
            {sends++;Same(j,marker,"intent persisted before canceled send");after.Cancel();ct.ThrowIfCancellationRequested();return Task.FromResult(PromptOne);}
            try{_=await Send(j,gpu,p,graph,ExactProof,CancelDuring,ct:after.Token).ConfigureAwait(false);throw new InvalidOperationException("expected cancellation after possible send");}
            catch(OperationCanceledException){ }
            Same(j,p with{Phase="Submitting"},"cancel during possible send retained uncertainty");
        }
        SmokeAssert.Equal(2,sends,"one malformed and one canceled send, no duplicate");
        // The same live GPU file lease must survive proof await and the immediate pre-send boundary.
        j=new ProductionSubmissionJournal(Path.Combine(root,"disposed-during-proof"));using(var gpu=j.AcquireGpu())
        {
            Cas(j,null,p,gpu);
            Task<ProductionSubmission> DisposeProof(ProductionSubmission marker,CancellationToken _)
            {gpu.Dispose();return Task.FromResult(marker);}
            await RejectAsync(()=>Send(j,gpu,p,graph,DisposeProof,SendProbe),"disposed while proof evaluated").ConfigureAwait(false);
            Same(j,p,"lease lost during proof preserved pre-intent marker");
        }
        j=new ProductionSubmissionJournal(Path.Combine(root,"disposed-before-post"));using(var gpu=j.AcquireGpu())
        {
            Cas(j,null,p,gpu); var clocks=0;
            DateTimeOffset DisposeAtSendBoundary()
            { if(++clocks==2){Same(j,p with{Phase="Submitting"},"clock callback after durable intent");gpu.Dispose();}return Now; }
            await RejectAsync(()=>Send(j,gpu,p,graph,ExactProof,SendProbe,DisposeAtSendBoundary),"lease released immediately before post").ConfigureAwait(false);
            SmokeAssert.True(clocks>=2,"pre-send clock callback exercised");
            Same(j,p with{Phase="Submitting"},"lease lost after intent retained conservative ambiguity");
        }
        SmokeAssert.Equal(2,sends,"lease disposal added no external send");
        j=new ProductionSubmissionJournal(Path.Combine(root,"new-other-pending"));using(var gpu=j.AcquireGpu())
        {
            Cas(j,null,p,gpu);var clocks=0;
            var other=new ProductionSubmission("legacy-other-job","legacy-other-task",Hash("old plan"),Hash("old graph"),"Submitting",null);
            DateTimeOffset IntroducePending()
            {
                if(++clocks==2){Same(j,p with{Phase="Submitting"},"global check after durable intent");j.Save(other);}
                return Now;
            }
            await RejectAsync(()=>Send(j,gpu,p,graph,ExactProof,SendProbe,IntroducePending),"unrelated new pending before send").ConfigureAwait(false);
            Same(j,p with{Phase="Submitting"},"own intent retained after global barrier");
            Same(j,other,"unrelated pending also left unchanged");
            SmokeAssert.Equal(2,j.Pending(pruneSettled:false).Count,"global barrier preserves both uncertain facts");
        }
        SmokeAssert.Equal(2,sends,"new unrelated pending added no external send");
    }
    private static async Task CheckForeignPromptAsync(string root)
    {
        var graph=Graph();var prepared=Prepared(graph);var submitting=prepared with{Phase="Submitting"};
        var dir=Path.Combine(root,"foreign-return");var journal=new ProductionSubmissionJournal(dir);
        using(var gpu=journal.AcquireGpu())
        {
            Cas(journal,null,prepared,gpu);var sends=0;
            Task<string> Foreign(ProductionSubmission marker,JsonObject _,CancellationToken __)
            {sends++;Same(journal,marker,"actual durable intent before foreign acknowledgement");return Task.FromResult(ForeignPrompt);}
            await RejectAsync(()=>Send(journal,gpu,prepared,graph,ExactProof,Foreign),"foreign canonical response cannot bind").ConfigureAwait(false);
            Same(journal,submitting,"foreign response retains uncertainty");
            await RejectAsync(()=>Send(journal,gpu,prepared,graph,ExactProof,Foreign),"foreign reply may not send again").ConfigureAwait(false);
            SmokeAssert.Equal(1,sends,"only one possible POST");
        }
        // A hypothetical older experimental prepared-profile marker with a different prompt
        // must not be normalized, pruned, retried or routed to old recovery. No such marker
        // was ever installed by this isolated synthetic slice.
        dir=Path.Combine(root,"old-experimental-foreign");journal=new ProductionSubmissionJournal(dir);
        using(var gpu=journal.AcquireGpu())
        {
            Cas(journal,null,prepared,gpu);Cas(journal,prepared,submitting,gpu);
            var valid=Submitted(submitting,PromptOne);Cas(journal,submitting,valid,gpu);Same(journal,valid,"actual valid persisted prompt alias");
            var old=valid with{PromptId=ForeignPrompt};var path=FilePath(dir,old);
            var original=File.ReadAllText(path);var mutated=original.Replace("\"PromptId\":\""+PromptOne+"\"","\"PromptId\":\""+ForeignPrompt+"\"",StringComparison.Ordinal);
            SmokeAssert.True(mutated!=original,"only actual persisted prompt identity mutated");
            var bytes=System.Text.Encoding.UTF8.GetBytes(mutated);File.WriteAllBytes(path,bytes);
            Reject(()=>journal.Read(Job,Shot),"old foreign prepared marker HOLD");
            Reject(()=>journal.Pending(),"old foreign prepared marker cannot permit other work");
            Reject(()=>Cas(journal,old,Settled(old,false),gpu),"old foreign marker cannot settle");
            SmokeAssert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes),"old uncertain marker retained byte exact");
        }
    }
}
