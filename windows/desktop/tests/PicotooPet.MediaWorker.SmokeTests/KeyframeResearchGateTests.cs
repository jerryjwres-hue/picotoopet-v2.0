using System.Reflection;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using System.IO.Compression;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class KeyframeResearchGateTests
{
    private static readonly string Plan = new('a', 64), TaskDigest = new('b', 64), Graph = new('c', 64), Package = new('d', 64);
    public static async Task RunAsync()
    {
        // 00. Selection is a strict subset of the sealed story, never an
        //     implicit truncation of the original three-shot grant.
        using var selectionShots = JsonDocument.Parse("""
            [{"shot_id":"S01","order":1},{"shot_id":"S02","order":2},{"shot_id":"S03","order":3}]
            """);
        var sealedShots = selectionShots.RootElement.EnumerateArray().ToArray();
        using var originalSource = JsonDocument.Parse("{}");
        RecoveryTests.Assert(FrozenKeyframeResearchPackage.SelectWaitingTasks(originalSource.RootElement, sealedShots)
            .SequenceEqual(new[] { "S01", "S02", "S03" }), "original round retains all shots");
        using var selectedSource = JsonDocument.Parse("""
            {"selection":{"shot_id":"S02","order":2,"candidate_id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}
            """);
        RecoveryTests.Assert(FrozenKeyframeResearchPackage.SelectWaitingTasks(selectedSource.RootElement, sealedShots)
            .SequenceEqual(new[] { "S02" }), "selection admits exactly one original shot");
        using var wrongSelection = JsonDocument.Parse("""
            {"selection":{"shot_id":"S02","order":1,"candidate_id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}
            """);
        await Denied(() => {
            FrozenKeyframeResearchPackage.SelectWaitingTasks(wrongSelection.RootElement, sealedShots);
            return Task.CompletedTask;
        });

        // 01. Native and portable separators describe the same frozen parent;
        //     never accept traversal, absolute paths, case changes or other roots.
        const string parent = "PicotooPet_Research/CPU";
        foreach (var valid in new[] { parent, @"PicotooPet_Research\CPU" })
            RecoveryTests.Assert(KeyframeResearchPngCollector.MatchesOutputParent(valid, parent),
                "exact native or portable output parent must match");
        foreach (var invalid in new string?[] { null, "", @"C:\PicotooPet_Research\CPU",
            @"\\server\PicotooPet_Research\CPU", @"..\PicotooPet_Research\CPU",
            @"PicotooPet_Research\..\CPU", @"PicotooPet_Research\\CPU",
            "PicotooPet_Research/CPU/", "PicotooPet_Research/cpu", "PicotooPet_Research/other" })
            RecoveryTests.Assert(!KeyframeResearchPngCollector.MatchesOutputParent(invalid, parent),
                "different or unsafe output parent must fail closed");
        // 02. Narrow runtime graph equivalence: one valid LoadImage cache
        //     annotation is allowed; every other frozen parameter stays exact.
        const string assetSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        using var frozenDoc = JsonDocument.Parse("""
            {"100":{"class_type":"LoadImage","inputs":{"image":"C8B.png"}},
             "25":{"class_type":"KSampler","inputs":{"seed":27183,"steps":4}},
             "27":{"class_type":"SaveImage","inputs":{"filename_prefix":"PicotooPet_Research/CPU/A_27183"}}}
            """);
        var expectedGraph = frozenDoc.RootElement;
        JsonObject Observed() => JsonNode.Parse(expectedGraph.GetRawText())!.AsObject();
        JsonArray Marker(string hash) => new(JsonValue.Create(hash));
        var validGraph = Observed();
        validGraph["100"]!["is_changed"] = Marker(assetSha);
        var unchanged = validGraph.ToJsonString();
        RecoveryTests.Assert(KeyframeResearchPngCollector.MatchesFrozenGraph(Observed(), expectedGraph, assetSha)
            && KeyframeResearchPngCollector.MatchesFrozenGraph(validGraph, expectedGraph, assetSha),
            "exact and hash-bound runtime graph accepted");
        RecoveryTests.Assert(validGraph.ToJsonString() == unchanged, "comparison never rewrites observed evidence");
        void RejectGraph(Action<JsonObject> mutate)
        {
            var candidate = validGraph.DeepClone().AsObject();
            mutate(candidate);
            RecoveryTests.Assert(!KeyframeResearchPngCollector.MatchesFrozenGraph(candidate, expectedGraph, assetSha),
                "unexpected graph difference must remain denied");
        }
        RejectGraph(g => g["100"]!["is_changed"] = Marker(new string('b', 64)));
        RejectGraph(g => g["100"]!["is_changed"] = assetSha);
        RejectGraph(g => g["100"]!["is_changed"] = new JsonArray(JsonValue.Create(assetSha), JsonValue.Create(assetSha)));
        RejectGraph(g => g["100"]!["is_changed"] = null);
        RejectGraph(g => g["100"]!["is_changed"] = new JsonArray());
        RejectGraph(g => g["25"]!["is_changed"] = Marker(assetSha));
        RejectGraph(g => g["100"]!["inputs"]!["is_changed"] = Marker(assetSha));
        RejectGraph(g => g["100"]!["inputs"]!["image"] = "other.png");
        RejectGraph(g => g["25"]!["inputs"]!["seed"] = 59321);
        RejectGraph(g => g["25"]!["inputs"]!["steps"] = 5);
        RejectGraph(g => g["27"]!["inputs"]!["filename_prefix"] = "PicotooPet_Research/CPU/B_27183");
        RejectGraph(g => g["100"]!["class_type"] = "OtherLoader");
        RejectGraph(g => g.Remove("27"));
        RejectGraph(g => g["99"] = new JsonObject { ["class_type"] = "OtherNode", ["inputs"] = new JsonObject() });
        RecoveryTests.Assert(!KeyframeResearchPngCollector.MatchesFrozenGraph(validGraph, expectedGraph, new string('b', 64))
            && !KeyframeResearchPngCollector.MatchesFrozenGraph(validGraph, expectedGraph, new string('0', 64)),
            "cache marker never supplies its own trusted asset digest");
        // 03. Each B LoadImage annotation binds its own role hash. A valid
        //     character hash must not authenticate a different scene or style.
        using var waitingDoc = JsonDocument.Parse("""
            {"100":{"class_type":"LoadImage","inputs":{"image":"character.png"}},
             "110":{"class_type":"LoadImage","inputs":{"image":"scene.png"}},
             "120":{"class_type":"LoadImage","inputs":{"image":"style.png"}},
             "27":{"class_type":"SaveImage","inputs":{"filename_prefix":"PicotooPet_Research/waiting/shot"}}}
            """);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["character.png"] = new string('a', 64),
            ["scene.png"] = new string('b', 64),
            ["style.png"] = new string('c', 64),
        };
        var waitingObserved = JsonNode.Parse(waitingDoc.RootElement.GetRawText())!.AsObject();
        waitingObserved["100"]!["is_changed"] = Marker(aliases["character.png"]);
        waitingObserved["110"]!["is_changed"] = Marker(aliases["scene.png"]);
        waitingObserved["120"]!["is_changed"] = Marker(aliases["style.png"]);
        RecoveryTests.Assert(KeyframeResearchPngCollector.MatchesWaitingGraph(waitingObserved, waitingDoc.RootElement, aliases),
            "three independent role annotations accepted");
        // The text-lock variant has two image annotations, no fake style image.
        var twoGraph = JsonNode.Parse(waitingDoc.RootElement.GetRawText())!.AsObject();
        twoGraph.Remove("120");
        var twoObserved = waitingObserved.DeepClone().AsObject();
        twoObserved.Remove("120");
        var twoAliases = new Dictionary<string, string>(aliases, StringComparer.Ordinal);
        twoAliases.Remove("style.png");
        RecoveryTests.Assert(KeyframeResearchPngCollector.MatchesWaitingGraph(twoObserved,
            JsonSerializer.SerializeToElement(twoGraph), twoAliases), "two image role annotations accepted");
        twoObserved["110"]!["is_changed"] = Marker(aliases["character.png"]);
        RecoveryTests.Assert(!KeyframeResearchPngCollector.MatchesWaitingGraph(twoObserved,
            JsonSerializer.SerializeToElement(twoGraph), twoAliases), "two image role substitution denied");
        waitingObserved["110"]!["is_changed"] = Marker(aliases["character.png"]);
        RecoveryTests.Assert(!KeyframeResearchPngCollector.MatchesWaitingGraph(waitingObserved, waitingDoc.RootElement, aliases),
            "role substitution must remain denied");
        await EncodingAndInputPinsAsync();
        var type = typeof(ProductionSubmissionJournal).Assembly.GetType("PicotooPet.Desktop.Core.Production.KeyframeResearchSubmissionGate");
        RecoveryTests.Assert(type is not null, "Missing keyframe research shared GPU and Journal gate");
        var method = type!.GetMethod("SubmitOnceAsync", BindingFlags.Public | BindingFlags.Static)!;
        foreach (var mode in new[] { "hold", "allow_ltx_batch" })
        {
            var root = Path.Combine(Path.GetTempPath(), "keyframe-auth-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var gatePath = Path.Combine(root, "three-shot-acceptance.json");
                var gate = "{\"schema_version\":\"1.0\",\"mode\":\"" + mode + "\"}";
                File.WriteAllText(gatePath, gate);
                var journal = new ProductionSubmissionJournal(root);
                var calls = 0;
                Func<CancellationToken, Task<JsonElement>> check = _ => Task.FromResult(Permit());
                Func<CancellationToken, Task<string>> post = _ =>
                {
                    calls++;
                    var excluded = false;
                    try { using var other = new ProductionSubmissionJournal(root).AcquireGpu(); }
                    catch (ProductionWorkerException) { excluded = true; }
                    RecoveryTests.Assert(excluded, "other renderers must share GPU exclusion");
                    return Task.FromResult("cpu-only-prompt");
                };
                Func<string, CancellationToken, Task> commit = (_, _) => Task.CompletedTask;
                async Task Run(string task = "A_27183", Func<CancellationToken, Task<JsonElement>>? authority = null,
                    Func<CancellationToken, Task<string>>? submit = null,
                    Func<string, CancellationToken, Task>? finish = null) =>
                    await (Task)method.Invoke(null, [journal, "research-job", task, Plan, TaskDigest, Graph, Package,
                        authority ?? check, submit ?? post, finish ?? commit, CancellationToken.None])!;
                await Run();
                RecoveryTests.Assert(calls == 1, "exactly one POST callback");
                await Denied(() => Run());
                RecoveryTests.Assert(calls == 1, "settled task cannot POST again");
                await Denied(() => Run("B_27183", _ => Task.FromResult(Permit(task: "wrong-task"))));
                await Denied(() => Run("B_27183", _ => Task.FromResult(Permit(task: "B_27183", expired: true))));
                RecoveryTests.Assert(calls == 1, "bad or expired authority cannot POST");
                await Denied(() => Run("B_27183", _ => Task.FromResult(Permit(task: "B_27183")),
                    _ => throw new IOException("unknown POST outcome")));
                RecoveryTests.Assert(journal.Pending().Count == 1, "unknown POST leaves durable uncertainty");
                await Denied(() => Run("A_59321"));
                RecoveryTests.Assert(calls == 1, "uncertainty blocks following tasks");
                RecoveryTests.Assert(File.ReadAllText(gatePath) == gate, "existing HOLD/LTX permit must stay byte-identical");
            }
            finally { Directory.Delete(root, true); }
        }
        Console.WriteLine("KEYFRAME_RESEARCH_CPU_GATE=PASS");
    }

    private static async Task EncodingAndInputPinsAsync()
    {
        var vector = JsonNode.Parse(File.ReadAllText("windows/desktop/tests/PicotooPet.MediaWorker.SmokeTests/WorkerWitnessV11Vectors/vectors.json"))!;
        var witness = vector["cases"]![0]!["witness"]!.DeepClone();
        witness["schema_version"] = "research.keyframe.worker_witness.v1";
        witness["task_id"] = "A_27183"; witness["task_digest"] = TaskDigest; witness["package_sha256"] = Package;
        var body = JsonSerializer.SerializeToElement(witness);
        var encoded = WorkerWitnessEncoding.KeyframePayload(body);
        RecoveryTests.Assert(Encoding.UTF8.GetString(encoded).StartsWith("picotoopet.research.keyframe.worker_witness.v1\n", StringComparison.Ordinal), "separate signature domain");
        await Denied(() => { WorkerWitnessEncoding.Payload(body); return Task.CompletedTask; });
        await Denied(() => { WorkerWitnessEncoding.LtxPayload(body); return Task.CompletedTask; });

        // A B witness has one task/shot and three distinct reference roles.
        var waiting = witness.DeepClone().AsObject();
        var template = waiting["references"]![0]!.DeepClone();
        var three = new JsonArray();
        foreach (var role in new[] { "character", "scene", "style" })
        {
            var reference = template.DeepClone();
            reference["shot_id"] = waiting["task_id"]!.GetValue<string>();
            reference["asset_id"] = role + ".png";
            reference["source_relative_path"] = "assets/" + role + ".png";
            reference["snapshot_relative_path"] = "PicotooPet/research/" + role + ".png";
            three.Add(reference);
        }
        waiting["references"] = three;
        _ = WorkerWitnessEncoding.KeyframePayload(JsonSerializer.SerializeToElement(waiting));
        var two = waiting.DeepClone().AsObject();
        two["references"]!.AsArray().RemoveAt(2);
        _ = WorkerWitnessEncoding.KeyframePayload(JsonSerializer.SerializeToElement(two));
        three[1]!["asset_id"] = three[0]!["asset_id"]!.GetValue<string>();
        await Denied(() => { WorkerWitnessEncoding.KeyframePayload(JsonSerializer.SerializeToElement(waiting)); return Task.CompletedTask; });

        var root = Path.Combine(Path.GetTempPath(), "research-file-pins-" + Guid.NewGuid().ToString("N"));
        var input = Path.Combine(root, "input"); var models = Path.Combine(root, "models", "diffusion_models");
        Directory.CreateDirectory(input); Directory.CreateDirectory(models);
        try
        {
            string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            var model = Path.Combine(models, "qwen.safetensors"); File.WriteAllText(model, "CPU-MODEL");
            File.WriteAllText(Path.Combine(input, "C8B.png"), "CPU-REF");
            var graph = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = "qwen.safetensors" } },
                ["4"] = new { class_type = "TextEncodeQwenImageEditPlus", inputs = new { prompt = "POS" } },
                ["5"] = new { class_type = "TextEncodeQwenImageEditPlus", inputs = new { prompt = "NEG" } },
                ["100"] = new { class_type = "LoadImage", inputs = new { image = "C8B.png" } },
                ["25"] = new { class_type = "KSampler", inputs = new { seed = 27183, steps = 4, cfg = 1.0, denoise = 1.0, sampler_name = "euler", scheduler = "simple" } },
                ["27"] = new { class_type = "SaveImage", inputs = new { filename_prefix = "PicotooPet_Research/CPU/A_27183" } },
            });
            var paths = new Dictionary<string, string> { ["model:qwen.safetensors"] = model };
            foreach (var (key, value) in new[] { ("workflow", graph), ("positive_prompt", "POS"), ("negative_prompt", "NEG") })
            { paths[key] = Path.Combine(root, key + ".txt"); File.WriteAllText(paths[key], value); }
            var package = Path.Combine(root, "package.zip");
            var task = JsonSerializer.SerializeToElement(new
            {
                task_id = "A_27183", task_type = "gen.keyframe", seed = 27183,
                workflow_sha256 = Hash(graph), positive_prompt_sha256 = Hash("POS"), negative_prompt_sha256 = Hash("NEG"),
                model_sha256 = new Dictionary<string, string> { ["qwen.safetensors"] = Hash("CPU-MODEL") },
                assets = new[] { new { name = "C8B.png", sha256 = Hash("CPU-REF"), bytes = 7 } },
            });
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                void Add(string name, string text)
                { using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(text); }
                Add("tasks/A_27183.json", JsonSerializer.Serialize(new { task_id = "A_27183", seed = 27183,
                    workflow_sha256 = Hash(graph), positive_prompt_sha256 = Hash("POS"), negative_prompt_sha256 = Hash("NEG"), asset_sha256 = Hash("CPU-REF"),
                    positive_prompt_file = "prompts/positive.txt", controls = new { negative_prompt_file = "prompts/negative.txt" } }));
                Add("workflows/A_27183.json", graph); Add("assets/C8B.png", "CPU-REF");
                Add("prompts/positive.txt", "POS"); Add("prompts/negative.txt", "NEG");
                Add("MODEL_IDENTITIES.json", JsonSerializer.Serialize(new[] { new { path = "qwen.safetensors", sha256 = Hash("CPU-MODEL") } }));
            }
            var packageHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(package)));
            using (var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(task, packageHash, package, paths, input, CancellationToken.None))
            {
                pins.RequireLive();
                RecoveryTests.Assert(File.ReadAllText(model) == "CPU-MODEL", "renderer retains read access to pinned weights");
                await Denied(() => { File.WriteAllText(model, "changed"); return Task.CompletedTask; });
                await Denied(() => { Directory.Move(Path.Combine(root, "models"), Path.Combine(root, "moved")); return Task.CompletedTask; });
            }
            // Re-declaring external files cannot relabel the original approved ZIP.
            var relabeled = JsonNode.Parse(task.GetRawText())!;
            var alteredGraph = graph.Replace("POS", "CHANGED", StringComparison.Ordinal);
            relabeled["positive_prompt_sha256"] = Hash("CHANGED");
            relabeled["workflow_sha256"] = Hash(alteredGraph);
            File.WriteAllText(paths["positive_prompt"], "CHANGED"); File.WriteAllText(paths["workflow"], alteredGraph);
            await Denied(async () => { using var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(
                JsonSerializer.SerializeToElement(relabeled), packageHash, package, paths, input, CancellationToken.None); });
            File.WriteAllText(paths["positive_prompt"], "POS"); File.WriteAllText(paths["workflow"], graph);
            File.WriteAllText(model, "changed");
            await Denied(async () => { using var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(task, packageHash, package, paths, input, CancellationToken.None); });
        }
        finally { Directory.Delete(root, true); }
    }

    private static JsonElement Permit(string task = "A_27183", bool expired = false) => JsonSerializer.SerializeToElement(new
    {
        job_id = "research-job", task_id = task, plan_digest = Plan, task_digest = TaskDigest,
        lease_expires_at = DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 1),
        output_relative_path = $"research/keyframes/{Package}/{task}.png",
    });

    private static async Task Denied(Func<Task> operation)
    {
        var failed = false;
        try { await operation(); }
        catch (Exception e) when (e is ProductionWorkerException or IOException or InvalidDataException
            or UnauthorizedAccessException or InvalidOperationException) { failed = true; }
        RecoveryTests.Assert(failed, "unsafe research submission must fail closed");
    }
}
