using System.Buffers.Binary;
using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Metadata and closed graph evidence only: no project IO, model, renderer or device.</summary>
internal static class PreparedDirectorNativeSmokeTests
{
    private const string Direction = "A synthetic test action from left to right.";
    private static readonly Guid TaskId = Guid.Parse("12345678-1234-4abc-8def-1234567890ab");
    private static MethodInfo? _parse;
    private static MethodInfo? _bind;

    internal static void Run()
    {
        var assembly = typeof(CanonicalJson).Assembly;
        var project = assembly.GetType("PicotooPet.Desktop.Core.Contracts.PreparedDirectorProjectRevision");
        SmokeAssert.True(project is not null, "PREPARED_DIRECTOR_NATIVE_RED: contract absent");
        _parse = project!.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, null, [typeof(byte[])], null)
            ?? throw new InvalidOperationException("PREPARED_DIRECTOR_NATIVE_RED: parser absent");
        CheckProjectContract();
        var binder = assembly.GetType("PicotooPet.Desktop.Core.Production.PreparedDirectorGraphBinding");
        SmokeAssert.True(binder is not null, "PREPARED_DIRECTOR_NATIVE_RED: graph binder absent");
        _bind = binder!.GetMethod("Bind", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("PREPARED_DIRECTOR_NATIVE_RED: graph bind absent");
        CheckGraphBindings();
        CheckBindingRejections();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));
    private static byte[] Raw(JsonNode node) => CanonicalJson.Serialize(node);
    private static object Parse(byte[] raw) => _parse!.Invoke(null, [raw])!;
    private static object Parse(JsonObject raw) => Parse(Raw(raw));
    private static object Property(object value, string key) => value.GetType().GetProperty(key,
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(value)!;
    private static object[] Members(object value, string key) => ((IEnumerable)Property(value, key)).Cast<object>().ToArray();
    private static JsonObject RecipeOf(JsonObject project, int index = 0) => project["shots"]![index]!["recipe"]!.AsObject();

    private static void Reject(Action action, string test)
    {
        try { action(); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { return; }
        throw new InvalidOperationException("Prepared director accepted invalid input: " + test);
    }

    // Same synthetic 19/28/36-shot fixture factory as the independently written Python Core test.
    internal static JsonObject Revision(int count = 19)
    {
        var shots = new JsonArray();
        var cursor = 0;
        (string Type, int Frames, string[] Roles)[] types =
        [ ("first",49,["guide"]), ("first",97,["guide"]), ("first",121,["guide"]),
          ("first-last",121,["guide","end_guide"]), ("audio",65,["guide","voice"]) ];
        for (var index = 0; index < count; index++)
        {
            var id = $"Q{index+1:00}";
            var length = 60 + index % 3 * 10;
            var mode = types[index % types.Length];
            var materials = new JsonArray();
            foreach (var role in mode.Roles)
                materials.Add(new JsonObject { ["role"] = role, ["sha256"] = Hash($"material:{id}:{role}"),
                    ["bytes"] = role == "voice" ? 132044 : 40242 + index });
            shots.Add(new JsonObject {
                ["shot_id"] = id, ["ordinal"] = index + 1, ["start_frame"] = cursor, ["end_frame"] = cursor + length,
                ["recipe"] = new JsonObject {
                    ["schema"] = "picotoopet.local-director-shot/1", ["request_id"] = $"synthetic-{count}-{id.ToLowerInvariant()}-r1",
                    ["recipe_sha256"] = Hash($"recipe:{count}:{id}"), ["recipe_bytes"] = 1512 + index,
                    ["dispatcher_fingerprint"] = Hash($"dispatch:{count}:{id}"), ["direction_sha256"] = Hash($"direction:{count}:{id}"),
                    ["seed"] = index == 0 ? ulong.MaxValue : (ulong)(index + 31), ["type"] = mode.Type,
                    ["frames"] = mode.Frames, ["materials"] = materials } });
            cursor += length;
        }
        return new JsonObject { ["schema"] = "picotoopet.prepared-director-project/1", ["producer_profile"] = "production.prepared-director-comfyui.v1",
            ["project_key"] = $"synthetic-{count}", ["subject_key"] = "pet:synthetic", ["plan_sha256"] = Hash($"authored-plan:{count}"),
            ["plan_bytes"] = 19041, ["fps"] = 24, ["planned_frames"] = cursor, ["shots"] = shots };
    }

    private static void CheckProjectContract()
    {
        foreach (var count in new[] { 19, 28, 36 })
        {
            var raw = Revision(count);
            var result = Parse(raw);
            var digest = Hash(Raw(raw));
            SmokeAssert.Equal(digest, (string)Property(result, "CanonicalDigest"), "project canonical SHA");
            SmokeAssert.True(JsonNode.DeepEquals(raw, JsonSerializer.SerializeToNode(result, result.GetType())), "exact typed JSON metadata");
            SmokeAssert.Equal(digest, (string)Property(Parse(Encoding.UTF8.GetBytes(raw.ToJsonString(new() { WriteIndented = true }))), "CanonicalDigest"), "key order/whitespace neutral");
            SmokeAssert.True(Property(result,"Shots") is IList { IsReadOnly: true }, "project shot collection immutable");
            var shots = Members(result, "Shots");
            SmokeAssert.Equal(count, shots.Length, "complete project row count");
            var recipe = Property(shots[0], "Recipe");
            SmokeAssert.Equal(ulong.MaxValue, (ulong)Property(recipe, "Seed"), "uint64 seed retained exactly");
            SmokeAssert.Equal(49, (int)Property(recipe, "Frames"), "producer budget separate");
            SmokeAssert.Equal(60, (int)Property(shots[0], "EndFrame"), "authored interval separate");
            SmokeAssert.True(Property(recipe,"Materials") is IList { IsReadOnly: true }, "recipe materials immutable");
            SmokeAssert.Equal(raw["planned_frames"]!.GetValue<int>(), (int)Property(shots[^1],"EndFrame"), "all authored frames included");
        }
        SmokeAssert.Equal("148fddacdf5a232a32124cff02726c4ff03773b8963edca48408c86782e57d01",
            (string)Property(Parse(Revision()), "CanonicalDigest"), "independent Python golden project SHA");
        // Python strict JSON accepts lexical -0 as value zero; the typed canonical identity normalizes it.
        var zero = Revision(1); RecipeOf(zero)["seed"] = 0UL;
        var zeroCanonical = (string)Property(Parse(zero), "CanonicalDigest");
        var negativeZero = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Raw(zero))
            .Replace("\"seed\":0", "\"seed\":-0", StringComparison.Ordinal)
            .Replace("\"start_frame\":0", "\"start_frame\":-0", StringComparison.Ordinal));
        SmokeAssert.Equal(zeroCanonical,(string)Property(Parse(negativeZero),"CanonicalDigest"),"negative-zero value parity with Python");
        var baseline = (string)Property(Parse(Revision()), "CanonicalDigest");
        Action<JsonObject>[] identityChanges =
        [ p=>p["plan_sha256"]=Hash("new plan"), p=>RecipeOf(p)["recipe_sha256"]=Hash("new recipe"),
          p=>RecipeOf(p)["request_id"]="synthetic-revision-two", p=>RecipeOf(p)["seed"]=ulong.MaxValue-1,
          p=>RecipeOf(p)["dispatcher_fingerprint"]=Hash("new dispatch"), p=>RecipeOf(p)["direction_sha256"]=Hash("new direction"),
          p=>RecipeOf(p)["materials"]![0]!["sha256"]=Hash("new material"), p=>RecipeOf(p)["materials"]![0]!["bytes"]=300,
          p=>RecipeOf(p)["frames"]=97 ];
        foreach (var mutate in identityChanges)
        {
            var changed = Revision(); mutate(changed);
            SmokeAssert.True((string)Property(Parse(changed), "CanonicalDigest") != baseline, "changed selected data changes identity");
        }
        (string, Action<JsonObject>)[] bad =
        [ ("schema",p=>p["schema"]="bad"), ("renderer",p=>p["producer_profile"]="production.comfyui.v1"),
          ("fps bool",p=>p["fps"]=true), ("fps float",p=>p["fps"]=JsonNode.Parse("24.0")), ("fps string",p=>p["fps"]="24"), ("fps other",p=>p["fps"]=25),
          ("hash uppercase",p=>p["plan_sha256"]=new string('A',64)), ("hash newline",p=>p["plan_sha256"]=new string('a',64)+"\n"),
          ("plan empty",p=>p["plan_bytes"]=0), ("plan too large",p=>p["plan_bytes"]=1048577), ("plan bool",p=>p["plan_bytes"]=true),
          ("unsafe project",p=>p["project_key"]="../synthetic"), ("project newline",p=>p["project_key"]="synthetic\n"),
          ("subject alias",p=>p["subject_key"]="pet:UPPER"), ("subject newline",p=>p["subject_key"]="pet:synthetic\n"),
          ("frame limit",p=>p["planned_frames"]=2881), ("frame closure",p=>p["planned_frames"]=70), ("empty shots",p=>p["shots"]=new JsonArray()),
          ("caller consent",p=>p["approved"]=true), ("private path",p=>p["source_path"]="C:/synthetic/plan.json"),
          ("shot alias",p=>p["shots"]![1]!["shot_id"]="q01"), ("duplicate shot",p=>p["shots"]![1]!["shot_id"]="Q01"),
          ("shot newline",p=>p["shots"]![0]!["shot_id"]="Q01\n"), ("ordinal bool",p=>p["shots"]![0]!["ordinal"]=true),
          ("ordinal wrong",p=>p["shots"]![0]!["ordinal"]=2), ("range overlap",p=>p["shots"]![1]!["start_frame"]=59),
          ("range gap",p=>p["shots"]![1]!["start_frame"]=61), ("range empty",p=>p["shots"]![0]!["end_frame"]=0),
          ("seed signed",p=>RecipeOf(p)["seed"]=-1), ("seed overflow",p=>RecipeOf(p)["seed"]=JsonNode.Parse("18446744073709551616")),
          ("seed bool",p=>RecipeOf(p)["seed"]=true), ("seed float",p=>RecipeOf(p)["seed"]=JsonNode.Parse("1.0")), ("seed string",p=>RecipeOf(p)["seed"]="1"),
          ("request newline",p=>RecipeOf(p)["request_id"]="bad\n"), ("request case",p=>RecipeOf(p)["request_id"]="UPPER"),
          ("request duplicate",p=>RecipeOf(p,1)["request_id"]=RecipeOf(p)["request_id"]!.DeepClone()),
          ("recipe duplicate",p=>RecipeOf(p,1)["recipe_sha256"]=RecipeOf(p)["recipe_sha256"]!.DeepClone()),
          ("fingerprint duplicate",p=>RecipeOf(p,1)["dispatcher_fingerprint"]=RecipeOf(p)["dispatcher_fingerprint"]!.DeepClone()),
          ("recipe oversized",p=>RecipeOf(p)["recipe_bytes"]=16385), ("unknown type",p=>RecipeOf(p)["type"]="arbitrary"),
          ("wrong first",p=>RecipeOf(p)["frames"]=65), ("wrong end",p=>RecipeOf(p,3)["frames"]=97), ("wrong voice",p=>RecipeOf(p,4)["frames"]=121),
          ("missing voice",p=>RecipeOf(p,4)["materials"]!.AsArray().RemoveAt(1)),
          ("role order",p=>RecipeOf(p,3)["materials"]![0]!["role"]="end_guide"),
          ("wrong role",p=>RecipeOf(p,3)["materials"]![1]!["role"]="voice"),
          ("guide oversized",p=>RecipeOf(p)["materials"]![0]!["bytes"]=(24<<20)+1),
          ("voice oversized",p=>RecipeOf(p,4)["materials"]![1]!["bytes"]=(4<<20)+1),
          ("material bool",p=>RecipeOf(p)["materials"]![0]!["bytes"]=true),
          ("material path",p=>RecipeOf(p)["materials"]![0]!["path"]="C:/synthetic/file.png"),
          ("caller graph",p=>RecipeOf(p)["graph"]=new JsonObject()), ("unsupported style",p=>RecipeOf(p)["style_slot"]="A"),
          ("raw prompt",p=>RecipeOf(p)["direction"]="Not metadata") ];
        foreach (var (name, mutate) in bad) { var changed = Revision(); mutate(changed); Reject(()=>Parse(changed),name); }
        Reject(()=>Parse(Revision(37)),"too many shots");
        var json = Encoding.UTF8.GetString(Raw(Revision()));
        foreach (var raw in new[] {
            Encoding.UTF8.GetBytes(json.Replace("\"fps\":24", "\"fps\":24,\"fps\":24", StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(json.Replace("\"role\":\"guide\"", "\"role\":\"guide\",\"role\":\"guide\"", StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(json.Replace("\"fps\":24", "\"fps\":NaN", StringComparison.Ordinal)),
            Encoding.UTF8.GetBytes(json + new string(' ',128<<10)), Encoding.UTF8.GetBytes("[]"), new byte[] { 0xff }, Encoding.UTF8.GetBytes("{} {}") })
            Reject(()=>Parse(raw),"invalid raw JSON");
    }

    // A 24-byte PNG header only, never an image asset. RIFF buffer is silent structural metadata only.
    private static byte[] PngHeader(int width = 320, int height = 320)
    {
        byte[] header = [137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,0,0,0,0,0,0];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16),width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20),height);
        return header;
    }

    private static byte[] SilentRiffHeaderBuffer()
    {
        // Exactly 65000 zero PCM16 slots; no sound/file/device is produced or opened.
        var bytes = new byte[130044];
        "RIFF"u8.CopyTo(bytes); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4),130036);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8)); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16),16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20),1); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22),1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24),24000); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28),48000);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32),2); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34),16);
        "data"u8.CopyTo(bytes.AsSpan(36)); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40),130000);
        return bytes;
    }

    // Test-only reuse of the exact closed synthetic stock fixture for prepared wire mocks.
    internal static (PreparedDirectorProjectRevision Revision, PreparedDirectorBoundGraph Graph) MakeRendererFixture(string mode,int frames,Guid task)
    {
        var fixture=MakeBinding(mode,frames);
        var revision=PreparedDirectorProjectRevision.Parse(CanonicalJson.Serialize(fixture.Project));
        return (revision,PreparedDirectorGraphBinding.Bind(revision.Shots[0].Recipe,fixture.Original,fixture.Materials,task));
    }

    internal sealed record BindingCase(JsonObject Project, byte[] Original, Dictionary<string, byte[]> Materials);
    internal static BindingCase MakeBinding(string type, int frames, string direction = Direction,
        Action<JsonObject>? changeOriginal = null, Action<Dictionary<string,byte[]>>? changeMaterial = null)
    {
        var material = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["guide"] = PngHeader() };
        string? secondary = type == "first-last" ? "end_guide" : type == "audio" ? "voice" : null;
        if (secondary is not null) material.Add(secondary, type == "audio" ? SilentRiffHeaderBuffer() : PngHeader(321));
        changeMaterial?.Invoke(material);
        var original = new JsonObject { ["schema"]="picotoopet.local-director-shot/1",["request_id"]="synthetic-binding-r1",
            ["shot_name"]="Synthetic shot",["type"]=type,["guide"]="C:/synthetic/guide.png",["guide_sha256"]=Hash(material["guide"]),
            ["direction"]="\u2003"+direction+"\u001f",["frames"]=frames,["seed"]=ulong.MaxValue };
        if (type == "first-last") { original["end_guide"]="C:/synthetic/end.png"; original["end_sha256"]=Hash(material["end_guide"]); }
        if (type == "audio") { original["voice"]="C:/synthetic/voice.wav"; original["voice_sha256"]=Hash(material["voice"]); }
        changeOriginal?.Invoke(original);
        var raw = Raw(original);
        var fingerprintObject = new JsonObject { ["kind"]=type == "audio" ? "a2v" : "i2v",["shot"]="",["label"]="Synthetic shot",
            ["seed-requested"]=ulong.MaxValue,["count"]=1,["first_frames"]=type == "first" ? frames : 49,
            ["inputs"]=new JsonArray(JsonValue.Create(Hash(material["guide"])), secondary is null ? null : JsonValue.Create(Hash(material[secondary])),JsonValue.Create(direction)) };
        var pins = new JsonArray();
        foreach (var (role, bytes) in material) pins.Add(new JsonObject { ["role"]=role,["sha256"]=Hash(bytes),["bytes"]=bytes.Length });
        var project = Revision(1);
        project["shots"]![0]!["recipe"] = new JsonObject { ["schema"]="picotoopet.local-director-shot/1",["request_id"]="synthetic-binding-r1",
            ["recipe_sha256"]=Hash(raw),["recipe_bytes"]=raw.Length,["dispatcher_fingerprint"]=Hash(Raw(fingerprintObject)),
            ["direction_sha256"]=Hash(direction),["seed"]=ulong.MaxValue,["type"]=type,["frames"]=frames,["materials"]=pins };
        return new(project,raw,material);
    }

    private static object Bind(BindingCase fixture, Guid? task = null) => _bind!.Invoke(null,
        [Property(Members(Parse(fixture.Project),"Shots")[0],"Recipe"), fixture.Original,fixture.Materials,task ?? TaskId])!;
    private static JsonObject CopyGraph(object bound) => (JsonObject)bound.GetType().GetMethod("CopyGraph",BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(bound,null)!;
    private static JsonNode Input(JsonObject graph, string id, string field) => graph[id]!["inputs"]![field]!;
    private static void CheckGraphBindings()
    {
        // Independently computed from technical stock variants with synthetic role aliases and fixed fake task identity.
        (string Type,int Frames,int Nodes,string Fingerprint,string GraphSha)[] expected = [
            ("first",49,25,"b52cb1f17ec84d0a49647ee909c3057dfacd5c3288430911ac22b172b3114601","5d48a51050d3ca087adfe75b33cdfa8703afb73484225700d7b575468611213b"),
            ("first",97,25,"64024d7a02a4a70f4bf94215c77530ea5d6d078c5f71f1bbbd8618506c476ffb","b744ac7b51495842331cb5814795c045d8f170446136171bf5faacd86a95461d"),
            ("first",121,25,"3f34768a35c99e775d3cfdc48b36faef6a6dbf0f83979b8bec2bf490cfb207ef","3094ac5b7239b0ee01bf84cf5ed4029d49db7c2c4263f66986ef16d1ea592b12"),
            ("first-last",121,29,"d7313cf5c9af999df2ee9775ae781558cc577373c9b4b874b365d6e087ed1b07","2fd2f12daaa33ed3b5b2ea67a00f8e57c010e6818ef234d609191f5e67f80806"),
            ("audio",65,27,"098fd8439a62d7cd77396cde755c617ed3580dc0c46bb7dd910a1b4aa935ffd2","232de3b682dbc35fb2b0bc89c4a1b34b4b386a375d7862183b8388f10c13e425") ];
        foreach (var (type,frames,nodes,fp,sha) in expected)
        {
            var fixture = MakeBinding(type,frames);
            SmokeAssert.Equal(fp,RecipeOf(fixture.Project)["dispatcher_fingerprint"]!.GetValue<string>(),"independent portable dispatcher fingerprint");
            var bound = Bind(fixture); var graph = CopyGraph(bound);
            SmokeAssert.Equal(nodes, graph.Count,"stock variant nodes");
            SmokeAssert.Equal(576,Input(graph,"8","width").GetValue<int>(),"stock width");
            SmokeAssert.Equal(1024,Input(graph,"8","height").GetValue<int>(),"stock height");
            SmokeAssert.Equal(frames,Input(graph,"8","length").GetValue<int>(),"exact renderer frames");
            SmokeAssert.Equal(24d,Input(graph,"41","fps").GetValue<double>(),"stock output FPS");
            SmokeAssert.Equal(ulong.MaxValue,Input(graph,"33","noise_seed").GetValue<ulong>(),"exact uint64 noise seed");
            SmokeAssert.Equal("new-anchor.png",Input(graph,"10","image").GetValue<string>(),"guide alias only");
            SmokeAssert.Equal("candidate/"+TaskId.ToString("D"),Input(graph,"42","filename_prefix").GetValue<string>(),"task-scoped output namespace");
            SmokeAssert.Equal(sha,(string)Property(bound,"GraphDigest"),"independent full technical graph SHA including model/wires/settings");
            SmokeAssert.Equal(sha,Hash(Raw(graph)),"real returned graph matches digest");
            if (type == "first-last")
            {
                SmokeAssert.Equal("new-ending.png",Input(graph,"20","image").GetValue<string>(),"end alias");
                SmokeAssert.Equal(-1,Input(graph,"23","frame_idx").GetValue<int>(),"last anchor at real tail");
            }
            if (type == "audio")
            {
                SmokeAssert.Equal("new-line.wav",Input(graph,"60","audio").GetValue<string>(),"original voice alias");
                SmokeAssert.Equal("60",Input(graph,"41","audio")[0]!.GetValue<string>(),"same original voice into output");
                SmokeAssert.Equal(0d,Input(graph,"62","value").GetValue<double>(),"zero audio latent noise");
                SmokeAssert.True(!graph.ContainsKey("40"),"no synthesized audio decode branch");
            }
            else SmokeAssert.True(!graph["41"]!["inputs"]!.AsObject().ContainsKey("audio"),"visual-only graph outputs no audio track");
            var differentTask = Bind(fixture,Guid.Parse("fedcba98-7654-4abc-8def-1234567890ab"));
            SmokeAssert.True((string)Property(differentTask,"GraphDigest") != sha,"distinct task graph recovery namespace");
            graph["10"]!["inputs"]!["image"] = "untrusted.png";
            fixture.Materials["guide"][0]=0;
            SmokeAssert.Equal(sha,Hash(Raw(CopyGraph(bound))),"immutable returned graph independent of mutable inputs and copies");
        }
    }

    private static void CheckBindingRejections()
    {
        // Every rejected case is real byte/contract mismatch, recomputed pins for malformed input when appropriate.
        var f = MakeBinding("first",49); f.Original[0]=0; Reject(()=>Bind(f),"changed recipe bytes");
        f = MakeBinding("first",49); f.Materials["guide"][0]=0; Reject(()=>Bind(f),"changed guide bytes");
        f = MakeBinding("first",49); f.Materials.Add("voice",[0]); Reject(()=>Bind(f),"unexpected role");
        f = MakeBinding("first-last",121); f.Materials.Remove("end_guide"); Reject(()=>Bind(f),"missing end role");
        f = MakeBinding("audio",65); f.Materials["voice"][44]=1; Reject(()=>Bind(f),"changed voice bytes");
        f = MakeBinding("first",49); RecipeOf(f.Project)["dispatcher_fingerprint"]=Hash("wrong"); Reject(()=>Bind(f),"wrong portable fingerprint");
        f = MakeBinding("first",49); RecipeOf(f.Project)["direction_sha256"]=Hash("wrong"); Reject(()=>Bind(f),"wrong normalized direction pin");
        f = MakeBinding("first",49); Reject(()=>Bind(f,Guid.Empty),"nil task identity");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["seed"]=2UL)),"recipe seed mismatch even when raw hash matches");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r.Remove("seed"))),"no random seed fallback");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["frames"]=97)),"recipe frame mismatch");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["request_id"]="synthetic-other-r1")),"recipe request mismatch");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["type"]="audio")),"recipe type mismatch");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["guide_sha256"]=Hash("wrong"))),"declared guide pin mismatch");
        Reject(()=>Bind(MakeBinding("first-last",121,changeOriginal:r=>r["end_sha256"]=Hash("wrong"))),"declared end pin mismatch");
        Reject(()=>Bind(MakeBinding("audio",65,changeOriginal:r=>r["voice_sha256"]=Hash("wrong"))),"declared voice pin mismatch");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["guide"]="https://synthetic.invalid/guide.png")),"no external source path");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["guide"]="C:/synthetic/../guide.png")),"no path traversal");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["style_slot"]="A")),"no silent style downgrade");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["model"]="other.bin")),"no arbitrary model");
        Reject(()=>Bind(MakeBinding("first",49,changeOriginal:r=>r["graph"]=new JsonObject())),"no arbitrary graph");
        Reject(()=>Bind(MakeBinding("first",49,direction:"A synthetic https://example.invalid scene")),"no URL direction");
        Reject(()=>Bind(MakeBinding("first",49,direction:"abc\0defghijkl")),"no NUL direction");
        Reject(()=>Bind(MakeBinding("first",49,changeMaterial:m=>m["guide"]=PngHeader(159,320))),"PNG dimensions bounded even with valid hashes");
        Reject(()=>Bind(MakeBinding("first",49,changeMaterial:m=>m["guide"][0]=0)),"PNG signature required even with valid hashes");
        Reject(()=>Bind(MakeBinding("audio",65,changeMaterial:m=>m["voice"][22]=2)),"WAV mono required even with valid hashes");
        Reject(()=>Bind(MakeBinding("audio",65,changeMaterial:m=>m["voice"][24]=0)),"WAV exact rate required");
        Reject(()=>Bind(MakeBinding("audio",65,changeMaterial:m=>m["voice"][40]=0)),"WAV exact sample count required");
        Reject(()=>Bind(MakeBinding("audio",65,changeMaterial:m=>m["voice"]=m["voice"][..^2])),"WAV truncated data rejected");
        f = MakeBinding("first",49);
        var duplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(f.Original).Replace("\"frames\":49","\"frames\":49,\"frames\":49",StringComparison.Ordinal));
        RecipeOf(f.Project)["recipe_sha256"]=Hash(duplicate); RecipeOf(f.Project)["recipe_bytes"]=duplicate.Length;
        Reject(()=>Bind(f with { Original=duplicate }),"duplicate original fields even when digest matches");
    }
}
