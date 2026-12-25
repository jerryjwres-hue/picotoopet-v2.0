using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Private first failed observation only; never an allowlist, runtime readiness,
/// signing, or permission. No exception message, arbitrary raw response, or user material.</summary>
internal sealed class PreparedDirectorRuntimeGuardEvidence
{
    private static readonly HashSet<string> Stages=new(StringComparer.Ordinal)
    {
        "gpu_lease","process_identity","job_accounting","job_limits","job_adopt","child_table","child_identity",
        "endpoint_table","endpoint_tcp","endpoint_udp","endpoint_listener","endpoint_peer","listener_owner",
        "module_inventory","module_scope","interpreter_image","phase_transition","native_measurement","monitor_join"
    };
    private static readonly HashSet<string> Counters=new(StringComparer.Ordinal)
    {
        "process_id","job_active","job_total","job_limit_terminated","job_limit_flags","job_active_limit","observed_pid","observed_parent_pid",
        "module_count","endpoint_owner","endpoint_state","listener_count","expected_parent_pid"
    };
    private static readonly HashSet<string> Flags=new(StringComparer.Ordinal)
    {"endpoint_local_loopback","endpoint_remote_loopback","expected_image_observed","expected_dll_observed","identity_unavailable"};
    private readonly object _gate=new();
    private byte[]? _first;

    internal void Record(string stage,int hresult,JsonObject? measured)
    {
        lock(_gate)
        {
            if(_first is not null)return;
            Require(Stages.Contains(stage));
            var facts=measured is null?new JsonObject():measured.DeepClone().AsObject();
            var factBytes=CanonicalJson.Serialize(facts);
            using var document=PreparedDirectorJson.Parse(factBytes,16<<10);
            Require(document.RootElement.ValueKind==JsonValueKind.Object && facts.Count<=24);
            foreach(var property in document.RootElement.EnumerateObject())
            {
                var name=property.Name;var value=property.Value;
                if(Counters.Contains(name))
                    Require(value.ValueKind==JsonValueKind.Number && value.TryGetUInt32(out _));
                else if(name is "creation_filetime" or "observed_creation_filetime")
                    Require(value.ValueKind==JsonValueKind.Number && value.TryGetInt64(out var time) && time>0);
                else if(name is "endpoint_local_port" or "endpoint_remote_port")
                    Require(value.ValueKind==JsonValueKind.Number && value.TryGetInt32(out var port) && port is >=0 and <=65535);
                else if(Flags.Contains(name))Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False);
                else if(name is "observed_path" or "observed_basename")
                {
                    Require(value.ValueKind==JsonValueKind.String);
                    var identity=value.GetString()!;
                    Require(identity.Length>=1 && identity.Length<=(name=="observed_path"?4096:260)
                        && !identity.Any(static c=>char.IsControl(c))
                        && (name!="observed_basename" || !identity.Contains('/') && !identity.Contains('\\')));
                }
                else throw Invalid();
            }
            _first=CanonicalJson.Serialize(new JsonObject{["schema"]="picotoopet.prepared-director-guard-failure/1",
                ["stage"]=stage,["hresult"]=hresult,["facts"]=facts});
        }
    }

    internal JsonObject? CopyFirst()
    {lock(_gate)return _first is null?null:JsonNode.Parse(_first)!.AsObject();}

    // Only a bounded actually observed identity may be retained in the private diagnostic.
    internal static void AddIdentity(JsonObject facts,string field,string? value)
    {
        var maximum=field=="observed_path"?4096:260;
        if(value is null || value.Length<1 || value.Length>maximum || value.Any(static c=>char.IsControl(c))
            || field=="observed_basename" && (value.Contains('/') || value.Contains('\\')))
        {facts["identity_unavailable"]=true;return;}
        facts[field]=value;
    }
    private static void Require(bool condition){if(!condition)throw Invalid();}
    private static InvalidDataException Invalid()=>new("PREPARED_DIRECTOR_GUARD_EVIDENCE_INVALID");
}
