using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Verified stock graph metadata + isolated temp journal + mock renderer JSON only. No client, socket, renderer, media file or device.</summary>
internal static class PreparedDirectorRendererWireSmokeTests
{
    private const string Job="20000000-0000-4000-8000-000000000001";
    private const string Shot="20000000-0000-4000-8000-00000000000b";
    private const string RunId="30000000-0000-4000-8000-000000000003";
    private const string Other="30000000-0000-4000-8000-000000000099";
    private static readonly DateTimeOffset Now=new(2026,1,1,0,0,0,TimeSpan.Zero);
    private static MethodInfo? _envelope;
    private static MethodInfo? _route;
    private static MethodInfo? _promptId;
    private static MethodInfo? _observe;

    internal static async Task RunAsync()
    {
        var type=typeof(ProductionSubmissionJournal).Assembly.GetType("PicotooPet.Desktop.Core.Production.PreparedDirectorRendererWire");
        SmokeAssert.True(type is not null,"PREPARED_DIRECTOR_RENDERER_WIRE_RED: adapter absent");
        const BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
        _envelope=type!.GetMethod("BuildPromptEnvelope",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_RENDERER_WIRE_RED: envelope absent");
        _route=type.GetMethod("BuildInputViewRoute",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_RENDERER_WIRE_RED: root alias absent");
        _promptId=type.GetMethod("ReadPromptId",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_RENDERER_WIRE_RED: prompt identity absent");
        _observe=type.GetMethod("Observe",flags)??throw new InvalidOperationException("PREPARED_DIRECTOR_RENDERER_WIRE_RED: observation absent");

        var (prepared,graph)=Fixture("first",49);
        CheckEnvelopeAndAliases(prepared,graph);
        CheckObservations(prepared,graph);
        await CheckOneSendAndRecoveryAsync(prepared,graph).ConfigureAwait(false);
    }

    private static string Hash(string value)=>ProductionSubmissionJournal.Hash(value);
    private static string BytesSha(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Raw(JsonNode value)=>CanonicalJson.Serialize(value);
    private static JsonObject Clone(JsonObject value)=>value.DeepClone().AsObject();
    private static (ProductionSubmission Marker,PreparedDirectorBoundGraph Graph) Fixture(string mode,int frames)
    {
        // Reuse actual admitted synthetic closed-stock binder, not arbitrary caller-authored graph.
        var (revision,bound)=PreparedDirectorNativeSmokeTests.MakeRendererFixture(mode,frames,Guid.Parse(Shot));
        var recipe=revision.Shots[0].Recipe;
        var state=new PreparedDirectorSubmissionState(recipe.RequestId,recipe.RecipeSha256,recipe.DispatcherFingerprint,
            recipe.Frames,1,RunId,Hash("mock-reservation-receipt"),Hash("mock-lease-token-sha"),Hash("mock-owner-scope"),
            Hash("mock-accepted-claim"),Now.AddSeconds(120),null,null);
        var marker=new ProductionSubmission(Job,Shot,revision.CanonicalDigest,bound.GraphDigest,"Prepared",null,
            Renderer:ProductionSubmission.PreparedDirectorRenderer,PreparedDirector:state);
        return (marker,bound);
    }
    private static JsonObject Envelope(ProductionSubmission marker,JsonObject graph)
        =>(JsonObject)_envelope!.Invoke(null,[marker,graph])!;
    private static string Route(ProductionSubmission marker,JsonObject graph,string role)
        =>(string)_route!.Invoke(null,[marker,graph,role])!;
    private static string Response(ProductionSubmission marker,JsonObject raw)
        =>(string)_promptId!.Invoke(null,[marker,Raw(raw)])!;
    private static object Observe(ProductionSubmission marker,JsonObject queue,JsonObject history)
        =>ObserveRaw(marker,Raw(queue),Raw(history));
    private static object ObserveRaw(ProductionSubmission marker,byte[] queue,byte[] history)
        =>_observe!.Invoke(null,[marker,queue,history])!;
    private static string? Value(object result,string name)=>(string?)result.GetType().GetProperty(name)!.GetValue(result);
    private static string State(object result)=>Value(result,"State")!;
    private static void Reject(Action action,string test)
    {
        try{action();}
        catch(TargetInvocationException e) when(e.InnerException is ProductionWorkerException or InvalidDataException){return;}
        catch(ProductionWorkerException){return;}
        catch(InvalidDataException){return;}
        throw new InvalidOperationException("Prepared renderer accepted invalid evidence: "+test);
    }
    internal static JsonObject ResponseJson()=>new(){["prompt_id"]=RunId,["number"]=0,["node_errors"]=new JsonObject()};
    // Installed server serializes queue/history prompt tuples as first five entries, sensitive sixth removed.
    private static JsonArray Tuple(JsonObject graph,string prompt=RunId,string client=RunId)
        =>new(JsonValue.Create(0),JsonValue.Create(prompt),graph.DeepClone(),
            new JsonObject{["client_id"]=client,["create_time"]=1798156845000L},new JsonArray(JsonValue.Create("42")));
    internal static JsonObject Queue(JsonArray? running=null,JsonArray? pending=null)
        =>new(){["queue_running"]=running??new JsonArray(),["queue_pending"]=pending??new JsonArray()};
    internal static JsonObject Active(JsonObject graph)=>Queue(new JsonArray(Tuple(graph)));
    private static JsonArray Event(string name,string prompt=RunId)=>new(JsonValue.Create(name),
        new JsonObject{["prompt_id"]=prompt,["timestamp"]=name=="execution_success"?1798156847000L:1798156846000L});
    private static JsonArray Cached()=>new(JsonValue.Create("execution_cached"),
        new JsonObject{["prompt_id"]=RunId,["timestamp"]=1798156846001L,["nodes"]=new JsonArray()});
    private static JsonArray ErrorEvent()=>new(JsonValue.Create("execution_error"),new JsonObject{
        ["prompt_id"]=RunId,["timestamp"]=1798156847000L,["node_id"]="42",["node_type"]="SaveVideo",
        ["executed"]=new JsonArray(),["exception_message"]="synthetic error (not a diagnostic to transmit)",
        ["exception_type"]="SyntheticError",["traceback"]=new JsonArray(),["current_inputs"]=new JsonObject(),["current_outputs"]=new JsonArray()});
    private static JsonArray Interrupted()=>new(JsonValue.Create("execution_interrupted"),new JsonObject{
        ["prompt_id"]=RunId,["timestamp"]=1798156847000L,["node_id"]="42",["node_type"]="SaveVideo",["executed"]=new JsonArray()});
    private static string Filename=>Shot+"_00001_.mp4";
    private static JsonObject Output()=>new(){["42"]=new JsonObject{
        ["images"]=new JsonArray(new JsonObject{["filename"]=Filename,["subfolder"]="candidate",["type"]="output"}),
        ["animated"]=new JsonArray(JsonValue.Create(true))}};
    internal static JsonObject History(JsonObject graph,bool success,JsonArray? events=null,JsonObject? outputs=null)
        =>new(){[RunId]=new JsonObject{
            ["prompt"]=Tuple(graph),["outputs"]=outputs??(success?Output():new JsonObject()),["meta"]=new JsonObject(),
            ["status"]=new JsonObject{["status_str"]=success?"success":"error",["completed"]=success,
                ["messages"]=events??new JsonArray(Event("execution_start"),Cached(),success?Event("execution_success"):ErrorEvent())}}};
    private static JsonObject Record(JsonObject value)=>value[RunId]!.AsObject();
    private static JsonObject Status(JsonObject value)=>Record(value)["status"]!.AsObject();
    private static JsonObject ResultFile(JsonObject value)=>Record(value)["outputs"]!["42"]!["images"]![0]!.AsObject();

    private static void CheckEnvelopeAndAliases(ProductionSubmission p,PreparedDirectorBoundGraph bound)
    {
        var g=bound.CopyGraph();var s=p with{Phase="Submitting"};
        var env=Envelope(s,g);
        SmokeAssert.Equal(3,env.Count,"only prompt/prompt_id/client_id fields, no lease/extra_data/URL");
        SmokeAssert.Equal(RunId,env["prompt_id"]!.GetValue<string>(),"explicit canonical run prompt ID");
        SmokeAssert.Equal(RunId,env["client_id"]!.GetValue<string>(),"explicit owned run client ID");
        SmokeAssert.True(JsonNode.DeepEquals(g,env["prompt"]),"exact bound stock graph");
        env["prompt"]!["42"]!["inputs"]!["filename_prefix"]="candidate/changed";
        SmokeAssert.Equal(p.GraphDigest,ProductionSubmissionJournal.GraphDigest(g),"envelope deep clone cannot mutate bound graph");
        Reject(()=>Envelope(p,g),"no send envelope before durable Submitting");
        var changed=Clone(g);changed["42"]!["inputs"]!["filename_prefix"]="candidate/changed";
        Reject(()=>Envelope(s,changed),"unbound graph rejected");
        var forged=s with{GraphDigest=ProductionSubmissionJournal.GraphDigest(changed)};
        Reject(()=>Envelope(forged,changed),"matching forged digest cannot alter fixed stock output prefix");
        var foreignNode=Clone(g);foreignNode["99"]=new JsonObject{["class_type"]="SyntheticUnknown",["inputs"]=new JsonObject()};
        Reject(()=>Envelope(s with{GraphDigest=ProductionSubmissionJournal.GraphDigest(foreignNode)},foreignNode),"matching forged digest cannot add arbitrary graph node");
        Reject(()=>Observe(forged,Active(changed),new JsonObject()),"history/queue cannot elevate altered graph with matching forged digest");
        Reject(()=>Envelope(s with{Renderer=null},g),"old profile not routed to prepared transport");
        SmokeAssert.Equal(RunId,Response(s,ResponseJson()),"actual response ID matches run");
        foreach(var changedResponse in new[]{
            new JsonObject{["prompt_id"]=Other,["number"]=0,["node_errors"]=new JsonObject()},
            new JsonObject{["prompt_id"]=RunId,["number"]=1,["node_errors"]=new JsonObject()},
            new JsonObject{["prompt_id"]=RunId,["number"]=0,["node_errors"]=new JsonObject{["42"]="synthetic"}},
            new JsonObject{["prompt_id"]=RunId,["number"]=0,["node_errors"]=new JsonObject(),["extra"]="unknown"}})
            Reject(()=>Response(s,changedResponse),"wrong/ambiguous response remains Submitting");
        Reject(()=>Response(p,ResponseJson()),"response not admitted before pending intent");
        var dupResponse=Encoding.UTF8.GetBytes("{\"prompt_id\":\""+RunId+"\",\"prompt_id\":\""+RunId+"\",\"number\":0,\"node_errors\":{}}");
        Reject(()=>_promptId!.Invoke(null,[s,dupResponse]),"duplicate raw POST acknowledgment remains uncertain");
        SmokeAssert.Equal("view?type=input&filename=new-anchor.png&subfolder=",Route(p,g,"guide"),"exact root guide alias");
        Reject(()=>Route(p,g,"end_guide"),"role absent in first-only graph");
        Reject(()=>Route(p,g,"voice"),"role absent in first-only graph");
        Reject(()=>Route(p,g,"../new-anchor.png"),"no arbitrary alias");
        Reject(()=>Route(p,changed,"guide"),"no view on changed graph");
        var (end,eg)=Fixture("first-last",121);var (audio,ag)=Fixture("audio",65);
        SmokeAssert.Equal("view?type=input&filename=new-ending.png&subfolder=",Route(end,eg.CopyGraph(),"end_guide"),"exact root end alias");
        SmokeAssert.Equal("view?type=input&filename=new-line.wav&subfolder=",Route(audio,ag.CopyGraph(),"voice"),"exact root existing voice alias");
        Reject(()=>Route(end,eg.CopyGraph(),"voice"),"no unexpected voice");
        Reject(()=>Route(audio,ag.CopyGraph(),"end_guide"),"no unexpected end image");
    }

    private static void CheckObservations(ProductionSubmission p,PreparedDirectorBoundGraph bound)
    {
        var g=bound.CopyGraph();var s=p with{Phase="Submitting"};var submitted=s with{Phase="Submitted",PromptId=RunId};
        var absent=Observe(s,Queue(),new JsonObject());
        SmokeAssert.Equal("Unresolved",State(absent),"no history/idle queue remains unknown, no retry");
        var active=Observe(s,Active(g),new JsonObject());
        SmokeAssert.Equal("Active",State(active),"exact observed original queue run");
        SmokeAssert.Equal(RunId,Value(active,"PromptId"),"exact run ID");
        var h=History(g,true);
        // Actual stock SaveVideo history can include this supplemental node metadata.
        Record(h)["meta"]=new JsonObject{["42"]=new JsonObject{["node_id"]="42",["display_node"]="42",["parent_node"]=null,["real_node_id"]="42"}};
        var descriptor=Observe(submitted,Queue(),h);
        SmokeAssert.Equal("OutputDescriptor",State(descriptor),"not terminal success: descriptor requires actual measured media");
        SmokeAssert.Equal("candidate/"+Filename,Value(descriptor,"RelativeOutputPath"),"exact private run output descriptor");
        SmokeAssert.Equal(BytesSha(Raw(h)),Value(descriptor,"HistorySha256"),"actual observed raw history SHA, no raw content exposed");
        SmokeAssert.Equal("OutputDescriptor",State(Observe(submitted,Queue(),History(g,true))),"legacy empty informational meta does not confer or remove output authority");
        var failed=History(g,false);var evidence=Observe(submitted,Queue(),failed);
        SmokeAssert.Equal("KnownFailureEvidence",State(evidence),"known actual exact execution_error event without outputs");
        SmokeAssert.Equal("COMFY_EXECUTION_FAILED",Value(evidence,"FailureCode"),"fixed normalized error, no private diagnostic");
        SmokeAssert.Equal(BytesSha(Raw(failed)),Value(evidence,"HistorySha256"),"exact raw failed history SHA");
        SmokeAssert.True(Value(evidence,"RelativeOutputPath") is null,"no output on known failure");

        SmokeAssert.Equal("Unresolved",State(Observe(s,Active(g),h)),"non-atomic queue/history overlap not terminal");
        SmokeAssert.Equal("Unresolved",State(Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),Cached(),Interrupted())))),"interrupted never known failure");
        SmokeAssert.Equal("Unresolved",State(Observe(s,Queue(),History(g,false,outputs:Output()))),"partial output on error remains HOLD");
        SmokeAssert.Equal("Unresolved",State(Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),Cached())))),"missing positive execution_error remains HOLD");
        SmokeAssert.Equal("Unresolved",State(Observe(s,Queue(),History(g,false,new JsonArray(ErrorEvent())))),"missing positive prior execution_start remains HOLD");
        Reject(()=>Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start",Other),ErrorEvent()))),"foreign prior start invalidates known failure");
        Reject(()=>Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),Event("execution_start"),ErrorEvent()))),"duplicate prior start invalidates known failure");
        Reject(()=>Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),Event("unknown_terminal"),ErrorEvent()))),"unknown/conflicting prior event invalidates known failure");
        var foreignError=ErrorEvent();foreignError[1]!["node_id"]="99";Reject(()=>Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),foreignError))),"known failure requires an actual graph node");
        var wrongType=ErrorEvent();wrongType[1]!["node_type"]="Unknown";Reject(()=>Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),wrongType))),"known failure node type must match bound graph");
        var beforeStart=ErrorEvent();beforeStart[1]!["timestamp"]=1798156845999L;Reject(()=>Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),beforeStart))),"terminal before start is contradictory");
        var beforeCreate=Event("execution_start");beforeCreate[1]!["timestamp"]=1798156844999L;Reject(()=>Observe(s,Queue(),History(g,false,new JsonArray(beforeCreate,ErrorEvent()))),"start before exact tuple creation is contradictory");
        var tied=ErrorEvent();tied[1]!["timestamp"]=1798156846000L;SmokeAssert.Equal("KnownFailureEvidence",State(Observe(s,Queue(),History(g,false,new JsonArray(Event("execution_start"),tied)))),"equal positive event times remain valid");

        Reject(()=>Observe(s,Queue(new JsonArray(Tuple(g),Tuple(g))),new JsonObject()),"duplicate same ID not idempotent");
        Reject(()=>Observe(s,Queue(new JsonArray(Tuple(g,Other,Other))),new JsonObject()),"foreign queue run even same graph");
        Reject(()=>Observe(s,Queue(new JsonArray(Tuple(g,RunId,Other))),new JsonObject()),"wrong client ownership");
        var different=Clone(g);different["42"]!["inputs"]!["filename_prefix"]="candidate/foreign";
        Reject(()=>Observe(s,Active(different),new JsonObject()),"changed graph via server mutation");
        Reject(()=>Observe(s,Queue(),History(different,true)),"history changed graph");
        Reject(()=>Observe(submitted with{PromptId=Other},Queue(),h),"old submitted foreign prompt ID");
        Reject(()=>Observe(p,Queue(),h),"prepared marker cannot claim observed run");

        (string,Action<JsonObject>)[] bad=[
            ("wrong output filename",x=>ResultFile(x)["filename"]=Other+"_00001_.mp4"),
            ("duplicate-output counter",x=>ResultFile(x)["filename"]=Shot+"_00002_.mp4"),
            ("wrong subfolder",x=>ResultFile(x)["subfolder"]="../candidate"),
            ("wrong output type",x=>ResultFile(x)["type"]="temp"),
            ("wrong output format",x=>ResultFile(x)["filename"]=Shot+"_00001_.webm"),
            ("not animated",x=>Record(x)["outputs"]!["42"]!["animated"]=new JsonArray(JsonValue.Create(false))),
            ("extra output node",x=>Record(x)["outputs"]!["43"]=new JsonObject()),
            ("wrong output key",x=>{var o=Record(x)["outputs"]!["42"]!.AsObject();o["videos"]=o["images"]!.DeepClone();o.Remove("images");}),
            ("contradict status",x=>Status(x)["completed"]=false),
            ("wrong event identity",x=>Status(x)["messages"]![2]![1]!["prompt_id"]=Other),
            ("duplicate terminal event",x=>Status(x)["messages"]!.AsArray().Add(Event("execution_success"))),
            ("conflicting terminal event",x=>Status(x)["messages"]!.AsArray().Add(ErrorEvent())),
            ("foreign history meta",x=>Record(x)["meta"]!["42"]!["real_node_id"]="99"),
            ("foreign meta node",x=>Record(x)["meta"]!["99"]=new JsonObject()),
            ("wrong history client",x=>Record(x)["prompt"]![3]!["client_id"]=Other),
            ("wrong history output list",x=>Record(x)["prompt"]![4]=new JsonArray(JsonValue.Create("41")))];
        foreach(var (name,change) in bad){var x=Clone(h);change(x);Reject(()=>Observe(s,Queue(),x),name);}
        var raw=Encoding.UTF8.GetString(Raw(h));
        Reject(()=>ObserveRaw(s,Raw(Queue()),Encoding.UTF8.GetBytes(raw.Replace("\"completed\":true","\"completed\":true,\"completed\":true",StringComparison.Ordinal))),"duplicate nested history field");
        Reject(()=>ObserveRaw(s,Encoding.UTF8.GetBytes("{\"queue_running\":[],\"queue_running\":[],\"queue_pending\":[]}"),Raw(new JsonObject())),"duplicate queue field");
        Reject(()=>ObserveRaw(s,[0xff],Raw(h)),"malformed queue UTF8");
        Reject(()=>ObserveRaw(s,Raw(Queue()),Encoding.UTF8.GetBytes("{}"+new string(' ',8<<20))),"history response exceeds bounded transport");
    }

    private static async Task CheckOneSendAndRecoveryAsync(ProductionSubmission prepared,PreparedDirectorBoundGraph graph)
    {
        var temp=Path.GetFullPath(Path.GetTempPath());
        var root=Path.GetFullPath(Path.Combine(temp,"PicotooPet-R9-wire-synthetic-"+Guid.NewGuid().ToString("N")));
        SmokeAssert.True(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(temp)&&!Directory.Exists(root),"new isolated temp journal only");
        Directory.CreateDirectory(root);
        try
        {
            var journal=new ProductionSubmissionJournal(Path.Combine(root,"one-post"));
            using(var gpu=journal.AcquireGpu())
            {
                _=journal.CompareAndSavePreparedDirector(null,prepared,gpu);
                var sends=0;
                var final=await PreparedDirectorSubmissionFlow.SubmitOnceAsync(journal,gpu,prepared,graph,
                    (p,_)=>Task.FromResult(p),(p,g,_)=>
                    {
                        sends++;
                        SmokeAssert.Equal("Submitting",journal.Read(p.JobId,p.TaskId)!.Phase,"durable intent before mocked POST");
                        var envelope=Envelope(p,g);
                        SmokeAssert.Equal(RunId,envelope["prompt_id"]!.GetValue<string>(),"same reserved run sent once");
                        return Task.FromResult(Response(p,ResponseJson()));
                    },()=>Now,CancellationToken.None).ConfigureAwait(false);
                SmokeAssert.Equal(1,sends,"one mock POST");
                SmokeAssert.Equal("Submitted",final.Phase,"exact actual response mock persists Submitted");
                SmokeAssert.Equal(RunId,final.PromptId,"prompt alias exact run");
            }
            var lost=new ProductionSubmissionJournal(Path.Combine(root,"lost"));
            using(var gpu=lost.AcquireGpu())
            {
                _=lost.CompareAndSavePreparedDirector(null,prepared,gpu);
                var sends=0;
                try
                {
                    _=await PreparedDirectorSubmissionFlow.SubmitOnceAsync(lost,gpu,prepared,graph,
                        (p,_)=>Task.FromResult(p),(p,g,_)=>
                        {
                            sends++;Envelope(p,g);
                            throw new IOException("synthetic lost reply, not an execution failure");
                        },()=>Now,CancellationToken.None).ConfigureAwait(false);
                    throw new InvalidOperationException("Expected mocked lost reply");
                }
                catch(IOException){}
                var submitting=lost.Read(prepared.JobId,prepared.TaskId)!;
                SmokeAssert.Equal("Submitting",submitting.Phase,"lost response retains uncertain original run");
                var still=await PreparedDirectorSubmissionFlow.ReconcilePromptAsync(lost,gpu,submitting,
                    (p,_)=>{var o=Observe(p,Queue(),new JsonObject());return Task.FromResult<ProductionSubmission?>(State(o)=="Active"?(p with{Phase="Submitted",PromptId=Value(o,"PromptId")}):null);},
                    CancellationToken.None).ConfigureAwait(false);
                SmokeAssert.Equal(submitting,still,"absence never new POST");
                var recovered=await PreparedDirectorSubmissionFlow.ReconcilePromptAsync(lost,gpu,submitting,
                    (p,_)=>{var o=Observe(p,Active(graph.CopyGraph()),new JsonObject());return Task.FromResult<ProductionSubmission?>(State(o)=="Active"?(p with{Phase="Submitted",PromptId=Value(o,"PromptId")}):null);},
                    CancellationToken.None).ConfigureAwait(false);
                SmokeAssert.Equal("Submitted",recovered.Phase,"exact original run observed on read-only mock queue");
                SmokeAssert.Equal(RunId,recovered.PromptId,"actual reserved run identity retained");
                SmokeAssert.Equal(1,sends,"no resend even absent history and recovered same run");
            }
        }
        finally
        {
            if(Directory.Exists(root)&&Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temp)
                &&Path.GetFileName(root).StartsWith("PicotooPet-R9-wire-synthetic-",StringComparison.Ordinal)
                &&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)Directory.Delete(root,recursive:true);
        }
    }
}
