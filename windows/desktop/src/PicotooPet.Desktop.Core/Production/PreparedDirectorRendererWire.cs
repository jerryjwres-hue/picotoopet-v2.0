using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>Pure wire decisions for the exact owned prepared-director one-run stock renderer.
/// No client, network, filesystem, signer, authority, model or media operation. A descriptor
/// is never a measured video or accepted Core terminal receipt.</summary>
internal sealed record PreparedDirectorRendererObservation(string State,string? PromptId=null,
    string? HistorySha256=null,string? RelativeOutputPath=null,string? FailureCode=null);

internal static class PreparedDirectorRendererWire
{
    private const int ResponseLimit=8<<20;
    private const int AckLimit=64<<10;
    private const string InvalidCode="MEDIA_PREPARED_DIRECTOR_RENDERER_WIRE_INVALID";
    private static readonly string[] AckFields=["prompt_id","number","node_errors"];
    private static readonly string[] QueueFields=["queue_running","queue_pending"];
    private static readonly string[] ExtraFields=["client_id","create_time"];
    private static readonly string[] HistoryFields=["prompt","outputs","status","meta"];
    private static readonly string[] StatusFields=["status_str","completed","messages"];
    private static readonly string[] SimpleEventFields=["prompt_id","timestamp"];
    private static readonly string[] CachedEventFields=["prompt_id","timestamp","nodes"];
    private static readonly string[] ErrorEventFields=["prompt_id","timestamp","node_id","node_type","executed",
        "exception_message","exception_type","traceback","current_inputs","current_outputs"];
    private static readonly string[] InterruptedEventFields=["prompt_id","timestamp","node_id","node_type","executed"];
    private static readonly string[] NodeMetaFields=["node_id","display_node","parent_node","real_node_id"];
    private static readonly string[] SaveVideoFields=["images","animated"];
    private static readonly string[] FileFields=["filename","subfolder","type"];

    internal static JsonObject BuildPromptEnvelope(ProductionSubmission marker,JsonObject graph)
    {
        var state=Scope(marker,"Submitting");
        var exact=Stock(marker,graph);
        return new JsonObject{["prompt"]=exact,["prompt_id"]=state.RunId,["client_id"]=state.RunId};
    }

    internal static string BuildInputViewRoute(ProductionSubmission marker,JsonObject graph,string role)
    {
        _=Scope(marker,"Prepared");
        var exact=Stock(marker,graph);
        // Stock validation above reconstructs all node classes/inputs. Only these exact fixed
        // root aliases can be addressed, and only when that actual role occurs in the graph.
        return role switch
        {
            "guide" when exact.ContainsKey("10") => "view?type=input&filename=new-anchor.png&subfolder=",
            "end_guide" when exact.ContainsKey("20") => "view?type=input&filename=new-ending.png&subfolder=",
            "voice" when exact.ContainsKey("60") => "view?type=input&filename=new-line.wav&subfolder=",
            _=>throw Invalid(),
        };
    }

    internal static string ReadPromptId(ProductionSubmission marker,byte[] rawResponse)
    {
        var state=Scope(marker,"Submitting");
        using var document=Read(rawResponse,AckLimit);
        var root=document.RootElement;
        PreparedDirectorJson.Exact(root,AckFields);
        Require(PreparedDirectorJson.Text(root,"prompt_id")==state.RunId
            && PreparedDirectorJson.Integer(root,"number",0,0)==0
            && EmptyObject(root.GetProperty("node_errors")));
        return state.RunId;
    }

    internal static PreparedDirectorRendererObservation Observe(ProductionSubmission marker,byte[] queue,byte[] history)
    {
        var state=Scope(marker,"Submitting","Submitted");
        // Freeze once before parsing and hashing. Never return raw history, prompts, diagnostics,
        // paths or input data from the renderer. Hash the same bounded history bytes observed.
        var frozenHistory=Freeze(history,ResponseLimit);
        using var queueDocument=Read(queue,ResponseLimit);
        using var historyDocument=Read(frozenHistory,ResponseLimit);
        var q=queueDocument.RootElement;
        PreparedDirectorJson.Exact(q,QueueFields);
        var running=q.GetProperty("queue_running");var pending=q.GetProperty("queue_pending");
        Require(running.ValueKind==JsonValueKind.Array && pending.ValueKind==JsonValueKind.Array
            && running.GetArrayLength()+pending.GetArrayLength()<=1);
        var active=running.GetArrayLength()+pending.GetArrayLength()==1;
        if(active)
            _=PromptTuple(marker,running.GetArrayLength()==1?running[0]:pending[0],out _);
        var h=historyDocument.RootElement;
        Require(h.ValueKind==JsonValueKind.Object);
        if(EmptyObject(h))
            return active?new("Active",state.RunId):new("Unresolved");
        // This is GET history for exactly one known run, not a broad history scan.
        PreparedDirectorJson.Exact(h,state.RunId);
        var record=h.GetProperty(state.RunId);
        PreparedDirectorJson.Exact(record,HistoryFields);
        var graph=PromptTuple(marker,record.GetProperty("prompt"),out var createTime);
        var output=record.GetProperty("outputs");
        var meta=record.GetProperty("meta");
        Require(output.ValueKind==JsonValueKind.Object && meta.ValueKind==JsonValueKind.Object);
        var status=record.GetProperty("status");
        PreparedDirectorJson.Exact(status,StatusFields);
        var statusName=PreparedDirectorJson.Text(status,"status_str");
        Require(statusName is "success" or "error");
        var completed=status.GetProperty("completed");
        Require(completed.ValueKind is JsonValueKind.True or JsonValueKind.False
            && completed.GetBoolean()==(statusName=="success"));
        var terminal=TerminalEvent(status.GetProperty("messages"),graph,state.RunId,createTime);

        // Queue and history are separate observations, not one atomic server transaction.
        // Even two exact matches can overlap during completion. Never use that as terminal proof.
        if(active) return new("Unresolved");
        if(terminal is null) return new("Unresolved");
        if(statusName=="error")
        {
            if(terminal=="execution_interrupted") return new("Unresolved");
            Require(terminal=="execution_error");
            if(!EmptyObject(output) || !EmptyObject(meta)) return new("Unresolved");
            return new("KnownFailureEvidence",state.RunId,PreparedDirectorJson.Digest(frozenHistory),
                FailureCode:"COMFY_EXECUTION_FAILED");
        }
        Require(terminal=="execution_success");
        ValidateMeta(meta);
        var relative=ValidateOutput(marker,output);
        return new("OutputDescriptor",state.RunId,PreparedDirectorJson.Digest(frozenHistory),relative);
    }

    private static PreparedDirectorSubmissionState Scope(ProductionSubmission marker,params string[] phases)
    {
        ArgumentNullException.ThrowIfNull(marker);
        PreparedDirectorJournalPolicy.Validate(marker);
        Require(phases.Contains(marker.Phase,StringComparer.Ordinal));
        return marker.PreparedDirector!;
    }

    private static JsonObject Stock(ProductionSubmission marker,JsonObject graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return PreparedDirectorGraphBinding.RequireExactStockShape(graph,Guid.ParseExact(marker.TaskId,"D"),
            marker.PreparedDirector!.Frames,marker.GraphDigest);
    }

    private static JsonObject PromptTuple(ProductionSubmission marker,JsonElement tuple,out long createTime)
    {
        Require(tuple.ValueKind==JsonValueKind.Array && tuple.GetArrayLength()==5);
        var runId=marker.PreparedDirector!.RunId;
        Require(tuple[0].ValueKind==JsonValueKind.Number && tuple[0].TryGetInt32(out var number) && number==0
            && ScalarText(tuple[1])==runId && tuple[2].ValueKind==JsonValueKind.Object);
        var extra=tuple[3];
        PreparedDirectorJson.Exact(extra,ExtraFields);
        Require(PreparedDirectorJson.Text(extra,"client_id")==runId && PositiveUnixMs(extra.GetProperty("create_time")));
        createTime=extra.GetProperty("create_time").GetInt64();
        var targets=tuple[4];
        Require(targets.ValueKind==JsonValueKind.Array && targets.GetArrayLength()==1 && ScalarText(targets[0])=="42");
        // All nested duplicate keys are already rejected before this conversion.
        var graph=JsonNode.Parse(tuple[2].GetRawText())!.AsObject();
        return Stock(marker,graph);
    }

    private static string? TerminalEvent(JsonElement events,JsonObject graph,string runId,long createTime)
    {
        Require(events.ValueKind==JsonValueKind.Array && events.GetArrayLength()<=4);
        var started=false;var cached=false;string? terminal=null;var lastTime=createTime;
        foreach(var row in events.EnumerateArray())
        {
            Require(row.ValueKind==JsonValueKind.Array && row.GetArrayLength()==2);
            var name=ScalarText(row[0]);var body=row[1];
            // A terminal event must be last, and no duplicate or foreign earlier event is evidence.
            Require(terminal is null);
            switch(name)
            {
                case "execution_start":
                    PreparedDirectorJson.Exact(body,SimpleEventFields);
                    Require(!started && !cached);started=true;
                    break;
                case "execution_cached":
                    PreparedDirectorJson.Exact(body,CachedEventFields);
                    Require(started && !cached && EmptyArray(body.GetProperty("nodes")));cached=true;
                    break;
                case "execution_success":
                    PreparedDirectorJson.Exact(body,SimpleEventFields);terminal=name;
                    break;
                case "execution_error":
                    PreparedDirectorJson.Exact(body,ErrorEventFields);
                    ValidateErrorNode(body,graph);
                    Require(PreparedDirectorJson.Text(body,"exception_type").Length>0
                        && body.GetProperty("exception_message").ValueKind==JsonValueKind.String
                        && body.GetProperty("current_inputs").ValueKind==JsonValueKind.Object);
                    ValidateTextArray(body.GetProperty("traceback"));
                    ValidateNodeList(body.GetProperty("current_outputs"),graph);
                    terminal=name;break;
                case "execution_interrupted":
                    PreparedDirectorJson.Exact(body,InterruptedEventFields);
                    ValidateErrorNode(body,graph);terminal=name;
                    break;
                default:throw Invalid();
            }
            var timestamp=body.GetProperty("timestamp");
            Require(PreparedDirectorJson.Text(body,"prompt_id")==runId && PositiveUnixMs(timestamp) && timestamp.GetInt64()>=lastTime);
            lastTime=timestamp.GetInt64();
        }
        // Missing positive start/terminal remains unresolved; it is not a confirmed failure.
        return started?terminal:null;
    }

    private static void ValidateErrorNode(JsonElement body,JsonObject graph)
    {
        var nodeId=PreparedDirectorJson.Text(body,"node_id");
        Require(graph[nodeId] is JsonObject && graph[nodeId]!["class_type"]!.GetValue<string>()==PreparedDirectorJson.Text(body,"node_type"));
        ValidateNodeList(body.GetProperty("executed"),graph);
    }

    private static void ValidateNodeList(JsonElement array,JsonObject graph)
    {
        Require(array.ValueKind==JsonValueKind.Array && array.GetArrayLength()<=graph.Count);
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var element in array.EnumerateArray())
        {
            var id=ScalarText(element);Require(graph.ContainsKey(id) && ids.Add(id));
        }
    }

    private static void ValidateTextArray(JsonElement array)
    {
        Require(array.ValueKind==JsonValueKind.Array);
        foreach(var element in array.EnumerateArray()) Require(element.ValueKind==JsonValueKind.String);
    }

    private static void ValidateMeta(JsonElement meta)
    {
        // Supplemental stock SaveVideo node metadata may be omitted by a history snapshot.
        // If present it must describe the exact non-dynamic output node, not another graph.
        if(EmptyObject(meta)) return;
        PreparedDirectorJson.Exact(meta,"42");
        var node=meta.GetProperty("42");
        PreparedDirectorJson.Exact(node,NodeMetaFields);
        Require(PreparedDirectorJson.Text(node,"node_id")=="42" && PreparedDirectorJson.Text(node,"display_node")=="42"
            && PreparedDirectorJson.Text(node,"real_node_id")=="42" && node.GetProperty("parent_node").ValueKind==JsonValueKind.Null);
    }

    private static string ValidateOutput(ProductionSubmission marker,JsonElement output)
    {
        PreparedDirectorJson.Exact(output,"42");
        var node=output.GetProperty("42");
        PreparedDirectorJson.Exact(node,SaveVideoFields);
        var images=node.GetProperty("images");var animated=node.GetProperty("animated");
        Require(images.ValueKind==JsonValueKind.Array && images.GetArrayLength()==1
            && animated.ValueKind==JsonValueKind.Array && animated.GetArrayLength()==1
            && animated[0].ValueKind==JsonValueKind.True);
        PreparedDirectorJson.Exact(images[0],FileFields);
        var filename=marker.TaskId+"_00001_.mp4";
        Require(PreparedDirectorJson.Text(images[0],"filename")==filename
            && PreparedDirectorJson.Text(images[0],"subfolder")=="candidate"
            && PreparedDirectorJson.Text(images[0],"type")=="output");
        return "candidate/"+filename;
    }

    private static byte[] Freeze(byte[] raw,int limit)
    {
        ArgumentNullException.ThrowIfNull(raw);
        Require(raw.Length is >0 && raw.Length<=limit);
        return (byte[])raw.Clone();
    }
    private static JsonDocument Read(byte[] raw,int limit)
    {
        var document=PreparedDirectorJson.Parse(raw,limit);
        try{NoDuplicateFields(document.RootElement);return document;}
        catch{document.Dispose();throw;}
    }
    private static void NoDuplicateFields(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in value.EnumerateObject())
            {Require(names.Add(property.Name));NoDuplicateFields(property.Value);}
        }
        else if(value.ValueKind==JsonValueKind.Array)
            foreach(var child in value.EnumerateArray())NoDuplicateFields(child);
    }
    private static bool EmptyObject(JsonElement value)=>value.ValueKind==JsonValueKind.Object && !value.EnumerateObject().Any();
    private static bool EmptyArray(JsonElement value)=>value.ValueKind==JsonValueKind.Array && value.GetArrayLength()==0;
    private static bool PositiveUnixMs(JsonElement value)=>value.ValueKind==JsonValueKind.Number && value.TryGetInt64(out var time)
        && time is >0 and <=253402300799999L;
    private static string ScalarText(JsonElement value)
    {
        Require(value.ValueKind==JsonValueKind.String);
        return value.GetString()!;
    }
    private static void Require(bool condition)
    {if(!condition)throw Invalid();}
    private static InvalidDataException Invalid()=>new(InvalidCode);
}
