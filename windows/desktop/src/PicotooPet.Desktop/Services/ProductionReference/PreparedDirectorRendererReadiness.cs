using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Services.ProductionReference;

// These are actual installed source response shapes, not an attestation or authority. Raw
// responses (including argv) are never retained. Only the exact closed graph classes are queried.
internal static class PreparedDirectorRendererReadiness
{
    private const int Limit=256<<10;
    private static readonly string[] StatsFields=["os","ram_total","ram_free","comfyui_version","required_frontend_version",
        "installed_templates_version","required_templates_version","comfy_package_versions","python_version","pytorch_version",
        "embedded_python","deploy_environment","argv"];
    private static readonly string[] DeviceFields=["name","type","index","vram_total","vram_free","torch_vram_total","torch_vram_free"];
    internal static IReadOnlyList<string> RequiredStockNodes()=>PreparedDirectorGraphBinding.RequiredStockNodeClasses();

    private static JsonDocument Parse(byte[] raw)
    {
        var document=PreparedDirectorJson.Parse(raw,Limit);
        try{FinalVideoQaMediaProbe.RejectDuplicates(document.RootElement);return document;}catch{document.Dispose();throw;}
    }
    internal static JsonObject MeasureSystemStats(byte[] raw)
    {
        using var document=Parse(raw);var root=document.RootElement;PreparedDirectorJson.Exact(root,"system","devices");
        var system=root.GetProperty("system");PreparedDirectorJson.Exact(system,StatsFields);
        var python=PreparedDirectorJson.Text(system,"python_version");
        Require(PreparedDirectorJson.Text(system,"os")=="win32" && PreparedDirectorJson.Text(system,"comfyui_version")=="0.45.6"
            && (python=="3.13.12" || python.StartsWith("3.13.12 ",StringComparison.Ordinal))
            && PreparedDirectorJson.Text(system,"pytorch_version")=="2.10.0+cu130"
            && system.GetProperty("embedded_python").ValueKind==JsonValueKind.False
            && PreparedDirectorJson.Text(system,"deploy_environment")=="local-git");
        Require(system.GetProperty("argv").ValueKind==JsonValueKind.Array);
        var ram=Bound(system,"ram_total",1,1L<<50);_=Bound(system,"ram_free",0,ram);
        var devices=root.GetProperty("devices");Require(devices.ValueKind==JsonValueKind.Array && devices.GetArrayLength()==1);
        var primary=devices[0];PreparedDirectorJson.Exact(primary,DeviceFields);
        Require(PreparedDirectorJson.Text(primary,"type")=="cuda" && Bound(primary,"index",0,0)==0);
        Require(PreparedDirectorJson.Text(primary,"name").Length is >=1 and <=256);
        var total=Bound(primary,"vram_total",1,1L<<40);var free=Bound(primary,"vram_free",0,total);
        var torchTotal=Bound(primary,"torch_vram_total",0,total);var torchFree=Bound(primary,"torch_vram_free",0,torchTotal);
        return new JsonObject{["os"]="win32",["comfyui_version"]="0.45.6",["python_version"]="3.13.12",
            ["pytorch_version"]="2.10.0+cu130",["device_type"]="cuda",["device_index"]=0,["vram_total"]=total,
            ["vram_free"]=free,["torch_vram_total"]=torchTotal,["torch_vram_free"]=torchFree};
    }
    internal static void RequireIdleQueue(byte[] raw)
    {
        using var document=Parse(raw);var root=document.RootElement;PreparedDirectorJson.Exact(root,"queue_running","queue_pending");
        foreach(var field in root.EnumerateObject())Require(field.Value.ValueKind==JsonValueKind.Array && field.Value.GetArrayLength()==0);
    }
    internal static void RequireStockNodeInfo(string nodeClass,byte[] raw)
    {
        Require(RequiredStockNodes().Contains(nodeClass,StringComparer.Ordinal));
        using var document=Parse(raw);var root=document.RootElement;PreparedDirectorJson.Exact(root,nodeClass);
        var info=root.GetProperty(nodeClass);Require(info.ValueKind==JsonValueKind.Object && PreparedDirectorJson.Text(info,"name")==nodeClass
            && (!info.TryGetProperty("api_node",out var api)||api.ValueKind is JsonValueKind.False or JsonValueKind.Null));
        var input=info.GetProperty("input");Require(input.ValueKind==JsonValueKind.Object);
        var required=input.GetProperty("required");Require(required.ValueKind==JsonValueKind.Object && info.GetProperty("output").ValueKind==JsonValueKind.Array);
        switch(nodeClass)
        {
            case "UNETLoader":
                RequireChoice(required,"unet_name","ltx-2.5-22b-distilled-transformer-bf16.safetensors");
                RequireChoice(required,"weight_dtype","fp8_e4m3fn");break;
            case "CLIPLoader":
                RequireChoice(required,"clip_name","gemma4-12b-with-proj-ltx-2.5-bf16.safetensors");
                RequireChoice(required,"type","ltxv");
                if(required.TryGetProperty("device",out _))RequireChoice(required,"device","default");
                else RequireChoice(input.GetProperty("optional"),"device","default");break;
            case "VAELoader":
                RequireChoice(required,"vae_name","ltx-2.5-video-vae-bf16.safetensors");
                RequireChoice(required,"vae_name","ltx-2.5-audio-vae-bf16.safetensors");break;
        }
    }
    private static void RequireChoice(JsonElement inputs,string name,string expected)
    {
        var tuple=inputs.GetProperty(name);Require(tuple.ValueKind==JsonValueKind.Array && tuple.GetArrayLength() is >=1 and <=2);
        var choices=tuple[0];
        if(choices.ValueKind==JsonValueKind.String)
        {
            Require(choices.GetString()=="COMBO" && tuple.GetArrayLength()==2 && tuple[1].ValueKind==JsonValueKind.Object);
            choices=tuple[1].GetProperty("options");
        }
        Require(choices.ValueKind==JsonValueKind.Array && choices.GetArrayLength() is >=1 and <=10000
            && choices.EnumerateArray().All(static item=>item.ValueKind==JsonValueKind.String)
            && choices.EnumerateArray().Any(item=>item.GetString()==expected));
    }
    private static long Bound(JsonElement parent,string field,long min,long max)
    {
        var value=parent.GetProperty(field);Require(value.ValueKind==JsonValueKind.Number && value.TryGetInt64(out _) && value.GetInt64()>=min && value.GetInt64()<=max);
        return value.GetInt64();
    }
    private static void Require(bool condition){if(!condition)throw new InvalidDataException("PREPARED_DIRECTOR_RENDERER_READINESS_UNVERIFIED");}
}
