using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PicotooPet.Desktop.Core.Contracts;

/// <summary>Immutable reviewed metadata, not authority, a claim, or measured media.</summary>
public sealed class PreparedDirectorProjectRevision
{
    public const string SchemaId = "picotoopet.prepared-director-project/1";
    public const string ProducerProfileId = "production.prepared-director-comfyui.v1";

    private PreparedDirectorProjectRevision(string projectKey, string subjectKey, string planSha256,
        int planBytes, int fps, int plannedFrames, PreparedDirectorShot[] shots)
    {
        ProjectKey = projectKey; SubjectKey = subjectKey; PlanSha256 = planSha256;
        PlanBytes = planBytes; Fps = fps; PlannedFrames = plannedFrames; Shots = Array.AsReadOnly(shots);
        CanonicalDigest = PreparedDirectorJson.Digest(CanonicalJson.Serialize(JsonSerializer.SerializeToNode(this)!));
    }

    [JsonPropertyName("schema")] public string Schema { get; } = SchemaId;
    [JsonPropertyName("producer_profile")] public string ProducerProfile { get; } = ProducerProfileId;
    [JsonPropertyName("project_key")] public string ProjectKey { get; }
    [JsonPropertyName("subject_key")] public string SubjectKey { get; }
    [JsonPropertyName("plan_sha256")] public string PlanSha256 { get; }
    [JsonPropertyName("plan_bytes")] public int PlanBytes { get; }
    [JsonPropertyName("fps")] public int Fps { get; }
    [JsonPropertyName("planned_frames")] public int PlannedFrames { get; }
    [JsonPropertyName("shots")] public IReadOnlyList<PreparedDirectorShot> Shots { get; }
    [JsonIgnore] public string CanonicalDigest { get; }

    /// <summary>Strict raw protocol boundary matching the Core prepared project version.</summary>
    public static PreparedDirectorProjectRevision Parse(byte[] utf8Json)
    {
        using var document = PreparedDirectorJson.Parse(utf8Json, 128 << 10);
        var root = document.RootElement;
        PreparedDirectorJson.Exact(root, "schema", "producer_profile", "project_key", "subject_key", "plan_sha256",
            "plan_bytes", "fps", "planned_frames", "shots");
        PreparedDirectorJson.Require(PreparedDirectorJson.Text(root,"schema") == SchemaId
            && PreparedDirectorJson.Text(root,"producer_profile") == ProducerProfileId,
            "PREPARED_DIRECTOR_PROJECT_PROFILE_INVALID");
        var project = PreparedDirectorJson.Id(root, "project_key", 1, 80);
        var subject = PreparedDirectorJson.Text(root, "subject_key");
        PreparedDirectorJson.Require(subject.StartsWith("pet:",StringComparison.Ordinal)
            && subject.Length is >= 6 and <= 68 && PreparedDirectorJson.LowerAlnum(subject[4])
            && subject[5..].All(static c=>PreparedDirectorJson.LowerAlnum(c)||c=='-'),
            "PREPARED_DIRECTOR_SUBJECT_INVALID");
        var plan = PreparedDirectorJson.Hash(root,"plan_sha256");
        var planBytes = PreparedDirectorJson.Integer(root,"plan_bytes",1,1 << 20);
        var fps = PreparedDirectorJson.Integer(root,"fps",24,24);
        var plannedFrames = PreparedDirectorJson.Integer(root,"planned_frames",1,2880);
        var array = root.GetProperty("shots");
        PreparedDirectorJson.Require(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() is >= 1 and <= 36,
            "PREPARED_DIRECTOR_SHOTS_INVALID");
        var shots = new List<PreparedDirectorShot>();
        var shotIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requests = new HashSet<string>(StringComparer.Ordinal);
        var recipes = new HashSet<string>(StringComparer.Ordinal);
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        var cursor = 0;
        foreach (var item in array.EnumerateArray())
        {
            PreparedDirectorJson.Exact(item,"shot_id","ordinal","start_frame","end_frame","recipe");
            var id = PreparedDirectorJson.Id(item,"shot_id",1,80);
            var ordinal = PreparedDirectorJson.Integer(item,"ordinal",1,36);
            var start = PreparedDirectorJson.Integer(item,"start_frame",0,2879);
            var end = PreparedDirectorJson.Integer(item,"end_frame",1,2880);
            var recipe = PreparedDirectorRecipe.Parse(item.GetProperty("recipe"));
            PreparedDirectorJson.Require(ordinal == shots.Count+1 && start == cursor && end > start
                && shotIds.Add(id) && requests.Add(recipe.RequestId) && recipes.Add(recipe.RecipeSha256)
                && fingerprints.Add(recipe.DispatcherFingerprint), "PREPARED_DIRECTOR_SHOT_IDENTITY_INVALID");
            shots.Add(new PreparedDirectorShot(id,ordinal,start,end,recipe));
            cursor = end;
        }
        PreparedDirectorJson.Require(cursor == plannedFrames,"PREPARED_DIRECTOR_TIMELINE_MISMATCH");
        return new PreparedDirectorProjectRevision(project,subject,plan,planBytes,fps,plannedFrames,[.. shots]);
    }
}

public sealed class PreparedDirectorShot
{
    internal PreparedDirectorShot(string id,int ordinal,int start,int end,PreparedDirectorRecipe recipe)
    { ShotId=id; Ordinal=ordinal; StartFrame=start; EndFrame=end; Recipe=recipe; }
    [JsonPropertyName("shot_id")] public string ShotId { get; }
    [JsonPropertyName("ordinal")] public int Ordinal { get; }
    [JsonPropertyName("start_frame")] public int StartFrame { get; }
    [JsonPropertyName("end_frame")] public int EndFrame { get; }
    [JsonPropertyName("recipe")] public PreparedDirectorRecipe Recipe { get; }
}

public sealed class PreparedDirectorRecipe
{
    public const string SchemaId = "picotoopet.local-director-shot/1";
    private PreparedDirectorRecipe(string requestId,string recipeSha256,int recipeBytes,string dispatcherFingerprint,
        string directionSha256,ulong seed,string type,int frames, PreparedDirectorMaterial[] materials)
    {
        RequestId=requestId; RecipeSha256=recipeSha256; RecipeBytes=recipeBytes; DispatcherFingerprint=dispatcherFingerprint;
        DirectionSha256=directionSha256; Seed=seed; Type=type; Frames=frames; Materials=Array.AsReadOnly(materials);
    }
    [JsonPropertyName("schema")] public string Schema { get; } = SchemaId;
    [JsonPropertyName("request_id")] public string RequestId { get; }
    [JsonPropertyName("recipe_sha256")] public string RecipeSha256 { get; }
    [JsonPropertyName("recipe_bytes")] public int RecipeBytes { get; }
    [JsonPropertyName("dispatcher_fingerprint")] public string DispatcherFingerprint { get; }
    [JsonPropertyName("direction_sha256")] public string DirectionSha256 { get; }
    [JsonPropertyName("seed")] public ulong Seed { get; }
    [JsonPropertyName("type")] public string Type { get; }
    [JsonPropertyName("frames")] public int Frames { get; }
    [JsonPropertyName("materials")] public IReadOnlyList<PreparedDirectorMaterial> Materials { get; }

    internal static PreparedDirectorRecipe Parse(JsonElement root)
    {
        PreparedDirectorJson.Exact(root,"schema","request_id","recipe_sha256","recipe_bytes",
            "dispatcher_fingerprint","direction_sha256","seed","type","frames","materials");
        PreparedDirectorJson.Require(PreparedDirectorJson.Text(root,"schema")==SchemaId,"PREPARED_DIRECTOR_RECIPE_SCHEMA_INVALID");
        var request = PreparedDirectorJson.Id(root,"request_id",3,97,lowercase:true);
        var recipe = PreparedDirectorJson.Hash(root,"recipe_sha256");
        var bytes = PreparedDirectorJson.Integer(root,"recipe_bytes",1,16384);
        var fingerprint = PreparedDirectorJson.Hash(root,"dispatcher_fingerprint");
        var direction = PreparedDirectorJson.Hash(root,"direction_sha256");
        var seed = PreparedDirectorJson.Unsigned(root,"seed");
        var type = PreparedDirectorJson.Text(root,"type");
        var frames = PreparedDirectorJson.Integer(root,"frames",1,121);
        string[] roles = type switch
        {
            "first" when frames is 49 or 97 or 121 => ["guide"],
            "first-last" when frames==121 => ["guide","end_guide"],
            "audio" when frames==65 => ["guide","voice"],
            _ => throw new InvalidDataException("PREPARED_DIRECTOR_TEMPLATE_INVALID"),
        };
        var array = root.GetProperty("materials");
        PreparedDirectorJson.Require(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() == roles.Length,
            "PREPARED_DIRECTOR_MATERIAL_ROLES_INVALID");
        var pins = new List<PreparedDirectorMaterial>();
        foreach (var item in array.EnumerateArray())
        {
            var role = roles[pins.Count];
            PreparedDirectorJson.Exact(item,"role","sha256","bytes");
            PreparedDirectorJson.Require(PreparedDirectorJson.Text(item,"role")==role,"PREPARED_DIRECTOR_MATERIAL_ROLES_INVALID");
            pins.Add(new PreparedDirectorMaterial(role,PreparedDirectorJson.Hash(item,"sha256"),
                PreparedDirectorJson.Integer(item,"bytes",1,role=="voice" ? 4<<20 : 24<<20)));
        }
        return new PreparedDirectorRecipe(request,recipe,bytes,fingerprint,direction,seed,type,frames,[.. pins]);
    }
}

public sealed class PreparedDirectorMaterial
{
    internal PreparedDirectorMaterial(string role,string sha256,int bytes) { Role=role; Sha256=sha256; Bytes=bytes; }
    [JsonPropertyName("role")] public string Role { get; }
    [JsonPropertyName("sha256")] public string Sha256 { get; }
    [JsonPropertyName("bytes")] public int Bytes { get; }
}

/// <summary>Strict internal raw JSON readers. No coercion or property ambiguity.</summary>
internal static class PreparedDirectorJson
{
    internal static void Require(bool condition,string code)
    { if (!condition) throw new InvalidDataException(code); }
    internal static string Digest(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    internal static JsonDocument Parse(byte[] bytes,int max)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        Require(bytes.Length>0 && bytes.Length<=max,"PREPARED_DIRECTOR_JSON_SIZE_INVALID");
        // Copy the supplied data once: JsonDocument may retain the backing memory.
        var frozen=(byte[])bytes.Clone();
        try
        {
            _=new UTF8Encoding(false,true).GetCharCount(frozen);
            return JsonDocument.Parse(frozen,new JsonDocumentOptions { MaxDepth=12, CommentHandling=JsonCommentHandling.Disallow, AllowTrailingCommas=false });
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        { throw new InvalidDataException("PREPARED_DIRECTOR_JSON_INVALID",error); }
    }

    internal static void Exact(JsonElement root,params string[] fields)
    {
        Require(root.ValueKind==JsonValueKind.Object,"PREPARED_DIRECTOR_JSON_OBJECT_REQUIRED");
        var expected=new HashSet<string>(fields,StringComparer.Ordinal);
        try
        {
            foreach (var property in root.EnumerateObject())
                Require(expected.Remove(property.Name),"PREPARED_DIRECTOR_JSON_FIELD_INVALID");
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        { throw new InvalidDataException("PREPARED_DIRECTOR_JSON_FIELD_INVALID",error); }
        Require(expected.Count==0,"PREPARED_DIRECTOR_JSON_FIELD_MISSING");
    }

    internal static string Text(JsonElement root,string key)
    {
        Require(root.TryGetProperty(key,out var element) && element.ValueKind==JsonValueKind.String,
            "PREPARED_DIRECTOR_JSON_STRING_REQUIRED");
        try { return element.GetString()!; }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        { throw new InvalidDataException("PREPARED_DIRECTOR_JSON_STRING_INVALID",error); }
    }

    internal static int Integer(JsonElement root,string key,int min,int max)
    {
        Require(root.TryGetProperty(key,out var element) && element.ValueKind==JsonValueKind.Number,
            "PREPARED_DIRECTOR_JSON_INTEGER_REQUIRED");
        Require(element.TryGetInt32(out var value) && value>=min && value<=max,
            "PREPARED_DIRECTOR_JSON_INTEGER_RANGE_INVALID");
        return value;
    }
    internal static ulong Unsigned(JsonElement root,string key)
    {
        Require(root.TryGetProperty(key,out var element) && element.ValueKind==JsonValueKind.Number,
            "PREPARED_DIRECTOR_JSON_UINT64_REQUIRED");
        // Python's strict integer decoder accepts lexical -0 as value zero.
        if (element.GetRawText()=="-0") return 0;
        Require(element.TryGetUInt64(out var value),"PREPARED_DIRECTOR_JSON_UINT64_RANGE_INVALID");
        return value;
    }
    internal static string Hash(JsonElement root,string key)
    {
        var value=Text(root,key);
        Require(value.Length==64 && value.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'),
            "PREPARED_DIRECTOR_SHA256_INVALID");
        return value;
    }
    internal static bool LowerAlnum(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'z';
    internal static string Id(JsonElement root,string key,int min,int max,bool lowercase=false)
    {
        var value=Text(root,key);
        bool Alnum(char c)=>LowerAlnum(c)||(!lowercase && c is >= 'A' and <= 'Z');
        Require(value.Length>=min && value.Length<=max && Alnum(value[0])
            && value.All(c=>Alnum(c)||c is '_' or '-' or '.'),"PREPARED_DIRECTOR_ID_INVALID");
        return value;
    }
}
