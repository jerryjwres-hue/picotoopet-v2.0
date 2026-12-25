using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>Pure bound graph. No renderer, IO capability, credentials, claim, or approval.</summary>
internal sealed class PreparedDirectorBoundGraph
{
    private readonly byte[] _canonical;
    internal PreparedDirectorBoundGraph(JsonObject graph)
    {
        _canonical=CanonicalJson.Serialize(graph);
        GraphDigest=PreparedDirectorJson.Digest(_canonical);
    }
    internal string GraphDigest { get; }
    internal JsonObject CopyGraph()=>JsonNode.Parse(_canonical)!.AsObject();
}

/// <summary>Closed stock LTX technical graph; this stage binds bytes/metadata only, never dispatches.</summary>
internal static class PreparedDirectorGraphBinding
{
    private const string VisualNegative="watermarks, screen text, unmotivated camera jitter, broken continuity, detached contact, distorted features";
    private const string AudioNegative="frozen shut lips, ventriloquist, unrelated chewing, mouth always open, out of sync, teeth that morph, head moving out of frame, talking to lens, different woman, new pet, cuts, camera pan, baked subtitles or text";
    private const string AudioSuffix=" Matte graphic-free clothing. No lettering, no captions in picture; timing follows the supplied waveform.";
    private static readonly string[] OriginalFields=["schema","request_id","shot_name","type","guide","guide_sha256","direction","frames","seed"];

    internal static PreparedDirectorBoundGraph Bind(PreparedDirectorRecipe expected, byte[] originalRecipeJson,
        IReadOnlyDictionary<string,byte[]> roleBytes,Guid taskId)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(originalRecipeJson);
        ArgumentNullException.ThrowIfNull(roleBytes);
        PreparedDirectorJson.Require(taskId!=Guid.Empty,"PREPARED_DIRECTOR_TASK_ID_INVALID");
        PreparedDirectorJson.Require(originalRecipeJson.Length==expected.RecipeBytes && originalRecipeJson.Length is >0 and <=16384,
            "PREPARED_DIRECTOR_RECIPE_BYTES_CHANGED");
        // Recipe hash and parse use exactly the same immutable local copy. No path is reopened here.
        var recipeBytes=(byte[])originalRecipeJson.Clone();
        PreparedDirectorJson.Require(PreparedDirectorJson.Digest(recipeBytes)==expected.RecipeSha256,"PREPARED_DIRECTOR_RECIPE_BYTES_CHANGED");
        using var recipeDocument=PreparedDirectorJson.Parse(recipeBytes,16384);
        var root=recipeDocument.RootElement;
        string[] exact=expected.Type switch
        {
            "first" => OriginalFields,
            "first-last" => [.. OriginalFields,"end_guide","end_sha256"],
            "audio" => [.. OriginalFields,"voice","voice_sha256"],
            _=>throw new InvalidDataException("PREPARED_DIRECTOR_TEMPLATE_INVALID"),
        };
        PreparedDirectorJson.Exact(root,exact);
        PreparedDirectorJson.Require(PreparedDirectorJson.Text(root,"schema")==expected.Schema
            && PreparedDirectorJson.Id(root,"request_id",3,97,lowercase:true)==expected.RequestId
            && PreparedDirectorJson.Text(root,"type")==expected.Type
            && PreparedDirectorJson.Integer(root,"frames",1,121)==expected.Frames
            && PreparedDirectorJson.Unsigned(root,"seed")==expected.Seed,
            "PREPARED_DIRECTOR_RECIPE_IDENTITY_MISMATCH");
        var label=PreparedDirectorJson.Text(root,"shot_name");
        PreparedDirectorJson.Require(label.Length is >=1 and <=72 && label.All(static c=>char.IsAsciiLetterOrDigit(c)||c is ' ' or '-'),
            "PREPARED_DIRECTOR_RECIPE_LABEL_INVALID");
        var direction=NormalizeDirection(PreparedDirectorJson.Text(root,"direction"));
        PreparedDirectorJson.Require(PreparedDirectorJson.Digest(Encoding.UTF8.GetBytes(direction))==expected.DirectionSha256,
            "PREPARED_DIRECTOR_DIRECTION_MISMATCH");
        var expectedRoles=new HashSet<string>(expected.Materials.Select(static pin=>pin.Role),StringComparer.Ordinal);
        PreparedDirectorJson.Require(roleBytes.Count==expectedRoles.Count && expectedRoles.SetEquals(roleBytes.Keys),
            "PREPARED_DIRECTOR_MATERIAL_ROLES_INVALID");
        foreach (var pin in expected.Materials)
        {
            var field=pin.Role switch { "guide"=>"guide_sha256", "end_guide"=>"end_sha256", "voice"=>"voice_sha256",
                _=>throw new InvalidDataException("PREPARED_DIRECTOR_MATERIAL_ROLES_INVALID") };
            RequireOrdinaryLocalPath(PreparedDirectorJson.Text(root,pin.Role),pin.Role=="voice" ? ".wav" : ".png");
            PreparedDirectorJson.Require(PreparedDirectorJson.Hash(root,field)==pin.Sha256,
                "PREPARED_DIRECTOR_DECLARED_MATERIAL_MISMATCH");
            if (!roleBytes.TryGetValue(pin.Role,out var bytes) || bytes is null || bytes.Length!=pin.Bytes)
                throw new InvalidDataException("PREPARED_DIRECTOR_MATERIAL_BYTES_MISMATCH");
            // Bounded copy: verify header and digest on the same bytes. These are never returned or interpreted as media.
            var frozen=(byte[])bytes.Clone();
            PreparedDirectorJson.Require(PreparedDirectorJson.Digest(frozen)==pin.Sha256,"PREPARED_DIRECTOR_MATERIAL_BYTES_MISMATCH");
            if (pin.Role=="voice") RequirePcmShape(frozen);
            else RequirePngHeader(frozen);
        }
        var fingerprint=new JsonObject
        {
            ["kind"]=expected.Type=="audio"?"a2v":"i2v",["shot"]="",["label"]=label,
            ["seed-requested"]=expected.Seed,["count"]=1,["first_frames"]=expected.Type=="first"?expected.Frames:49,
            ["inputs"]=new JsonArray(JsonValue.Create(expected.Materials[0].Sha256),
                expected.Materials.Count==1?null:JsonValue.Create(expected.Materials[1].Sha256),JsonValue.Create(direction)),
        };
        PreparedDirectorJson.Require(PreparedDirectorJson.Digest(CanonicalJson.Serialize(fingerprint))==expected.DispatcherFingerprint,
            "PREPARED_DIRECTOR_DISPATCH_FINGERPRINT_MISMATCH");
        return new PreparedDirectorBoundGraph(BuildGraph(expected.Type,expected.Frames,expected.Seed,direction,taskId));
    }

    private static string NormalizeDirection(string raw)
    {
        // Match Python str.strip's whitespace set exactly, including the four C0 separators.
        static bool Whitespace(char c) => c is >= '\u0009' and <= '\u000d' or >= '\u001c' and <= '\u0020'
            or '\u0085' or '\u00a0' or '\u1680' or >= '\u2000' and <= '\u200a'
            or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000';
        PreparedDirectorJson.Require(!raw.Any(static c=>c<='\u0008')
            && !raw.Contains("http://",StringComparison.OrdinalIgnoreCase)
            && !raw.Contains("https://",StringComparison.OrdinalIgnoreCase)
            && !raw.Contains("file://",StringComparison.OrdinalIgnoreCase),"PREPARED_DIRECTOR_DIRECTION_INVALID");
        var first=0;var end=raw.Length;
        while(first<end && Whitespace(raw[first])) first++;
        while(end>first && Whitespace(raw[end-1])) end--;
        var trimmed=raw[first..end];
        try { _=new UTF8Encoding(false,true).GetByteCount(trimmed); }
        catch (EncoderFallbackException error) { throw new InvalidDataException("PREPARED_DIRECTOR_DIRECTION_INVALID",error); }
        var runes=0; foreach(var _ in trimmed.EnumerateRunes()) runes++;
        PreparedDirectorJson.Require(runes is >=8 and <=1900,"PREPARED_DIRECTOR_DIRECTION_INVALID");
        return trimmed;
    }

    // Validate original path syntax only; a later explicit selection must pin an ordinary local file under its approved root.
    // These strings never enter the graph or its canonical digest except through the original recipe's byte SHA.
    private static void RequireOrdinaryLocalPath(string path,string extension)
    {
        PreparedDirectorJson.Require(path.Length is >=4 and <=1024 && char.IsAsciiLetter(path[0])
            && path[1]==':' && path[2] is '/' or '\\'
            && !path.AsSpan(2).Contains(':') && !path.Any(static c=>c<' ' || c is '<' or '>' or '\u0022' or '|' or '?' or '*'),
            "PREPARED_DIRECTOR_LOCAL_PATH_INVALID");
        var parts=path[3..].Replace('\\','/').Split('/');
        PreparedDirectorJson.Require(parts.All(static p=>p.Length>0 && p is not ("." or "..")
            && !p.EndsWith(' ') && !p.EndsWith('.') && !DeviceAlias(p))
            && parts[^1].Length>extension.Length && parts[^1].EndsWith(extension,StringComparison.OrdinalIgnoreCase),
            "PREPARED_DIRECTOR_LOCAL_PATH_INVALID");
    }

    private static bool DeviceAlias(string part)
    {
        var dot=part.IndexOf('.');
        var name=(dot<0?part:part[..dot]).ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || name.Length==4 && (name.StartsWith("COM",StringComparison.Ordinal)||name.StartsWith("LPT",StringComparison.Ordinal))
                && name[3] is >= '1' and <= '9';
    }

    private static void RequirePngHeader(ReadOnlySpan<byte> data)
    {
        // Only bounded header shape; a full decode/selected local path and rights proof are separate future gates.
        ReadOnlySpan<byte> signature=[137,80,78,71,13,10,26,10];
        PreparedDirectorJson.Require(data.Length>=24 && data[..8].SequenceEqual(signature)
            && BinaryPrimitives.ReadUInt32BigEndian(data[8..])==13 && data[12..16].SequenceEqual("IHDR"u8),
            "PREPARED_DIRECTOR_PNG_HEADER_INVALID");
        var width=BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
        var height=BinaryPrimitives.ReadUInt32BigEndian(data[20..]);
        PreparedDirectorJson.Require(width is >=160 and <=4096 && height is >=160 and <=4096 && (ulong)width*height<=9000000,
            "PREPARED_DIRECTOR_PNG_GEOMETRY_INVALID");
    }
    private static void RequirePcmShape(ReadOnlySpan<byte> data)
    {
        // Exact currently validated ordinary source shape; no resampling, generating, padding or device output.
        PreparedDirectorJson.Require(data.Length==130044 && data[..4].SequenceEqual("RIFF"u8)
            && BinaryPrimitives.ReadUInt32LittleEndian(data[4..])==130036 && data[8..16].SequenceEqual("WAVEfmt "u8)
            && BinaryPrimitives.ReadUInt32LittleEndian(data[16..])==16
            && BinaryPrimitives.ReadUInt16LittleEndian(data[20..])==1 && BinaryPrimitives.ReadUInt16LittleEndian(data[22..])==1
            && BinaryPrimitives.ReadUInt32LittleEndian(data[24..])==24000 && BinaryPrimitives.ReadUInt32LittleEndian(data[28..])==48000
            && BinaryPrimitives.ReadUInt16LittleEndian(data[32..])==2 && BinaryPrimitives.ReadUInt16LittleEndian(data[34..])==16
            && data[36..40].SequenceEqual("data"u8) && BinaryPrimitives.ReadUInt32LittleEndian(data[40..])==130000,
            "PREPARED_DIRECTOR_PCM_SHAPE_INVALID");
    }

    // Generic technical stock parameters only; every permitted mutation derives exclusively from the already verified metadata.
    // Literal decimal JSON encodings preserve the portable canonical graph convention (e.g. 24.0, 1.0).
    private const string StockFirst = """
    {
      "1":{"class_type":"UNETLoader","inputs":{"unet_name":"ltx-2.5-22b-distilled-transformer-bf16.safetensors","weight_dtype":"fp8_e4m3fn"}},
      "2":{"class_type":"CLIPLoader","inputs":{"clip_name":"gemma4-12b-with-proj-ltx-2.5-bf16.safetensors","type":"ltxv","device":"default"}},
      "3":{"class_type":"VAELoader","inputs":{"vae_name":"ltx-2.5-video-vae-bf16.safetensors"}},
      "4":{"class_type":"VAELoader","inputs":{"vae_name":"ltx-2.5-audio-vae-bf16.safetensors"}},
      "5":{"class_type":"CLIPTextEncode","inputs":{"clip":["2",0],"text":""}},
      "6":{"class_type":"CLIPTextEncode","inputs":{"clip":["2",0],"text":""}},
      "7":{"class_type":"LTXVConditioning","inputs":{"positive":["5",0],"negative":["6",0],"frame_rate":24.0}},
      "8":{"class_type":"EmptyLTXVLatentVideo","inputs":{"width":576,"height":1024,"length":49,"batch_size":1}},
      "10":{"class_type":"LoadImage","inputs":{"image":"new-anchor.png"}},
      "11":{"class_type":"ImageScale","inputs":{"image":["10",0],"upscale_method":"lanczos","width":576,"height":1024,"crop":"center"}},
      "12":{"class_type":"LTXVPreprocess","inputs":{"image":["11",0],"img_compression":18}},
      "13":{"class_type":"LTXVAddGuide","inputs":{"positive":["7",0],"negative":["7",1],"vae":["3",0],"latent":["8",0],"image":["12",0],"frame_idx":0,"strength":0.96}},
      "30":{"class_type":"LTXVEmptyLatentAudio","inputs":{"frames_number":49,"frame_rate":24,"batch_size":1,"audio_vae":["4",0]}},
      "31":{"class_type":"LTXVConcatAVLatent","inputs":{"video_latent":["13",2],"audio_latent":["30",0]}},
      "32":{"class_type":"LTXVDualCFGGuider","inputs":{"model":["1",0],"positive":["13",0],"negative":["13",1],"video_cfg":1.0,"audio_cfg":1.0}},
      "33":{"class_type":"RandomNoise","inputs":{"noise_seed":0}},
      "34":{"class_type":"SamplerEulerAncestral","inputs":{"eta":0.0,"s_noise":1.0}},
      "35":{"class_type":"ManualSigmas","inputs":{"sigmas":"1.0, 0.99375, 0.9875, 0.98125, 0.975, 0.909375, 0.725, 0.421875, 0.0"}},
      "36":{"class_type":"SamplerCustomAdvanced","inputs":{"noise":["33",0],"guider":["32",0],"sampler":["34",0],"sigmas":["35",0],"latent_image":["31",0]}},
      "37":{"class_type":"LTXVSeparateAVLatent","inputs":{"av_latent":["36",1]}},
      "38":{"class_type":"LTXVCropGuides","inputs":{"positive":["13",0],"negative":["13",1],"latent":["37",0]}},
      "39":{"class_type":"VAEDecodeTiled","inputs":{"samples":["38",2],"vae":["3",0],"tile_size":512,"overlap":64,"temporal_size":64,"temporal_overlap":16}},
      "40":{"class_type":"LTXVAudioVAEDecode","inputs":{"samples":["37",1],"audio_vae":["4",0]}},
      "41":{"class_type":"CreateVideo","inputs":{"images":["39",0],"fps":24.0}},
      "42":{"class_type":"SaveVideo","inputs":{"video":["41",0],"filename_prefix":"","format":"auto","codec":"auto"}}
    }
    """;
    private const string EndNodes = """
    {
      "20":{"class_type":"LoadImage","inputs":{"image":"new-ending.png"}},
      "21":{"class_type":"ImageScale","inputs":{"image":["20",0],"upscale_method":"lanczos","width":576,"height":1024,"crop":"center"}},
      "22":{"class_type":"LTXVPreprocess","inputs":{"image":["21",0],"img_compression":18}},
      "23":{"class_type":"LTXVAddGuide","inputs":{"positive":["13",0],"negative":["13",1],"vae":["3",0],"latent":["13",2],"image":["22",0],"frame_idx":-1,"strength":1.0}}
    }
    """;
    private const string AudioNodes = """
    {
      "60":{"class_type":"LoadAudio","inputs":{"audio":"new-line.wav"}},
      "61":{"class_type":"LTXVAudioVAEEncode","inputs":{"audio":["60",0],"audio_vae":["4",0]}},
      "62":{"class_type":"SolidMask","inputs":{"value":0.0,"width":1024,"height":1024}},
      "63":{"class_type":"SetLatentNoiseMask","inputs":{"samples":["61",0],"mask":["62",0]}}
    }
    """;
    // The pure wire boundary must not elevate a caller-invented graph+digest to stock status.
    // Rebuild the one permitted graph shape with this same template, not a second renderer or
    // independent graph compiler. An exact digest/shape still conveys no execution authority.
    internal static JsonObject RequireExactStockShape(JsonObject graph,Guid taskId,int frames,string graphDigest)
    {
        var actual=CanonicalJson.Serialize(graph);
        PreparedDirectorJson.Require(PreparedDirectorJson.Digest(actual)==graphDigest,"PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
        using var document=PreparedDirectorJson.Parse(actual,64<<10);
        var value=document.RootElement;
        PreparedDirectorJson.Require(taskId!=Guid.Empty && value.ValueKind==System.Text.Json.JsonValueKind.Object,
            "PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
        var hasEnd=value.TryGetProperty("20",out _);var hasAudio=value.TryGetProperty("60",out _);
        PreparedDirectorJson.Require(!hasEnd || !hasAudio,"PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
        var mode=hasEnd?"first-last":hasAudio?"audio":"first";
        PreparedDirectorJson.Require(mode switch{"first"=>frames is 49 or 97 or 121,"first-last"=>frames==121,"audio"=>frames==65,_=>false},
            "PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
        if (!value.TryGetProperty("5",out var positive) || positive.ValueKind!=System.Text.Json.JsonValueKind.Object
            || !positive.TryGetProperty("inputs",out var positiveInputs) || positiveInputs.ValueKind!=System.Text.Json.JsonValueKind.Object
            || !value.TryGetProperty("33",out var noise) || noise.ValueKind!=System.Text.Json.JsonValueKind.Object
            || !noise.TryGetProperty("inputs",out var noiseInputs) || noiseInputs.ValueKind!=System.Text.Json.JsonValueKind.Object)
            throw new InvalidDataException("PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
        var direction=PreparedDirectorJson.Text(positiveInputs,"text");
        if (hasAudio)
        {
            PreparedDirectorJson.Require(direction.EndsWith(AudioSuffix,StringComparison.Ordinal),"PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
            direction=direction[..^AudioSuffix.Length];
        }
        PreparedDirectorJson.Require(NormalizeDirection(direction)==direction,"PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
        var seed=PreparedDirectorJson.Unsigned(noiseInputs,"noise_seed");
        var exact=BuildGraph(mode,frames,seed,direction,taskId);
        PreparedDirectorJson.Require(CanonicalJson.Serialize(exact).AsSpan().SequenceEqual(actual),"PREPARED_DIRECTOR_WIRE_GRAPH_MISMATCH");
        return exact;
    }

    // Deterministic technical template contract only. No source media, job, or permission.
    private static readonly (string Mode,int Frames)[] ReadinessVariants=[("first",49),("first",97),("first",121),("first-last",121),("audio",65)];
    private static JsonObject[] ReadinessGraphs()=>ReadinessVariants.Select(static v=>
        BuildGraph(v.Mode,v.Frames,0,"Synthetic technical stock profile",Guid.Parse("30000000-0000-4000-8000-000000000099"))).ToArray();
    internal static IReadOnlyList<string> RequiredStockNodeClasses()=>ReadinessGraphs()
        .SelectMany(static g=>g.Select(static n=>n.Value!["class_type"]!.GetValue<string>()))
        .Distinct(StringComparer.Ordinal).OrderBy(static n=>n,StringComparer.Ordinal).ToArray();
    internal static string RendererContractSha256()=>PreparedDirectorJson.Digest(CanonicalJson.Serialize(
        new JsonArray(ReadinessGraphs().Select(static g=>(JsonNode?)g).ToArray())));
    private static JsonObject BuildGraph(string mode,int frames,ulong seed,string direction,Guid taskId)
    {
        var graph=JsonNode.Parse(StockFirst)!.AsObject();
        JsonObject Inputs(string node)=>graph[node]!["inputs"]!.AsObject();
        static JsonArray Link(string node,int output)=>new(JsonValue.Create(node),JsonValue.Create(output));
        void AddNodes(string fixedJson)
        {
            foreach(var node in JsonNode.Parse(fixedJson)!.AsObject()) graph.Add(node.Key,node.Value!.DeepClone());
        }
        Inputs("5")["text"]=mode=="audio"?direction+AudioSuffix:direction;
        Inputs("6")["text"]=mode=="audio"?AudioNegative:VisualNegative;
        Inputs("8")["length"]=frames;
        Inputs("30")["frames_number"]=frames;
        Inputs("33")["noise_seed"]=seed;
        Inputs("42")["filename_prefix"]="candidate/"+taskId.ToString("D");
        if (mode=="first-last")
        {
            AddNodes(EndNodes);
            Inputs("13")["strength"]=JsonNode.Parse("0.97");
            Inputs("31")["video_latent"]=Link("23",2);
            foreach(var id in new[]{"32","38"})
            {
                Inputs(id)["positive"]=Link("23",0); Inputs(id)["negative"]=Link("23",1);
            }
        }
        else if (mode=="audio")
        {
            AddNodes(AudioNodes);
            Inputs("13")["strength"]=JsonNode.Parse("0.92");
            graph.Remove("30"); graph.Remove("40");
            Inputs("31")["audio_latent"]=Link("63",0);
            Inputs("41")["audio"]=Link("60",0);
        }
        else if (frames!=49) Inputs("13")["strength"]=JsonNode.Parse("0.92");
        return graph;
    }
}
