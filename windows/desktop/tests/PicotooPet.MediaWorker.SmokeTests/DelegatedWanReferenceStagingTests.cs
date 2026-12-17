using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class DelegatedWanReferenceStagingTests
{
    internal static async Task RunAsync()
    {
        var workspace = Directory.CreateTempSubdirectory("picotoo-delegated-wan-stage-").FullName;
        try
        {
            var job = Guid.NewGuid().ToString("D");
            var creative = Guid.NewGuid().ToString("D");
            var creativeDigest = new string('a', 64);
            var plan = new string('b', 64);
            var kit = new string('c', 64);
            var motion = new string('d', 64);
            var workflow = new string('e', 64);
            var shots = new[] { "S01", "S02", "S03" };
            var png = shots.Select((_, i) => Png((byte)(i + 50))).ToArray();
            var hashes = png.Select(x => Sha(x)).ToArray();
            var research = Path.Combine(workspace, "research");
            var input = Directory.CreateDirectory(Path.Combine(workspace, "input")).FullName;
            var source = new
            {
                creative_package_id = creative, creative_package_sha256 = creativeDigest,
                kit_digest = kit, motion_digest = motion,
            };
            var scope = JsonSerializer.SerializeToNode(new
            {
                schema_version = "waiting.keyframe.draft.scope.v1", policy = "dynamic-pet-waiting-v1.0.0",
                source, width = 864, height = 1536,
                shots = shots.Select((id, i) => new { shot_id = id, order = i + 1 }).ToArray(),
            })!.AsObject();
            var scopeDigest = ProductionSubmissionJournal.GraphDigest(scope);
            scope["scope_digest"] = scopeDigest;
            var archive = Path.Combine(workspace, "original.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "WAITING_DRAFT_SCOPE.json", new { scope });
                foreach (var shot in shots)
                    WriteEntry(zip, "tasks/" + shot + ".json", new { task_id = shot, workflow_sha256 = workflow });
            }
            var bundle = Sha(File.ReadAllBytes(archive));
            var cache = Directory.CreateDirectory(Path.Combine(research, "packages", bundle)).FullName;
            File.Move(archive, Path.Combine(cache, "original.zip"));
            var output = Directory.CreateDirectory(Path.Combine(research, "keyframes", bundle)).FullName;
            for (var i = 0; i < shots.Length; i++)
            {
                var shot = shots[i];
                File.WriteAllBytes(Path.Combine(output, shot + ".png"), png[i]);
                File.WriteAllText(Path.Combine(output, shot + ".json"), JsonSerializer.Serialize(new
                {
                    schema_version = "research.keyframe.png.v1", job_id = job, task_id = shot,
                    package_sha256 = bundle, prompt_id = "prompt-" + shot, workflow_sha256 = workflow,
                    png_sha256 = hashes[i], png_bytes = png[i].LongLength, width = 864, height = 1536,
                    output_relative_path = $"research/keyframes/{bundle}/{shot}.png",
                }));
            }
            File.WriteAllText(Path.Combine(output, "keyframe-candidates.json"), JsonSerializer.Serialize(new
            {
                schema = "picotoo.waiting-keyframe-output-candidates.v1", renderer = "flux2.still.864x1536.v1",
                source_output_profile = "video.vertical.v1", creative_package_id = creative,
                creative_package_sha256 = creativeDigest, keyframe_kit_digest = kit, motion_digest = motion,
                bundle_sha256 = bundle, job_id = job, review_status = "PENDING_HUMAN_REVIEW",
                reference_approved = false, production_authorized = false, auto_retry = false,
                shots = shots.Select((shot, i) => new
                {
                    shot_id = shot, order = i + 1, prompt_id = "prompt-" + shot, prepared_graph_sha256 = workflow,
                    selected_reference = (string?)null,
                    candidates = new[] { new { output_relative_path = shot + ".png", sha256 = hashes[i],
                        bytes = png[i].LongLength, width = 864, height = 1536, format = "png",
                        visual_review = "UNREVIEWED", embedded_prompt_graph_verified = true,
                        approval_status = "PENDING_HUMAN_REVIEW" } },
                }).ToArray(),
            }));
            JsonElement Core(string? wrongPrompt = null) => JsonSerializer.SerializeToElement(new
            {
                job_id = job, plan_digest = plan, package_sha256 = bundle, scope_digest = scopeDigest,
                waiting_draft = true, status = "NeedsHuman", approval_status = "Approved", approval_expired = true,
                candidate_status = "PENDING_HUMAN_REVIEW",
                tasks = shots.Select((shot, i) => new
                {
                    task_id = shot, status = "Succeeded", attempt_count = 1, output_sha256 = hashes[i],
                    prompt_id = wrongPrompt is not null && i == 2 ? wrongPrompt : "prompt-" + shot,
                }).ToArray(),
            });

            await RejectAsync(() => DelegatedWanReferenceStaging.StageAsync(job, bundle, new string('f', 64), Core(), research, input, default));
            await RejectAsync(() => DelegatedWanReferenceStaging.StageAsync(job, bundle, plan, Core("unbound"), research, input, default));
            File.WriteAllBytes(Path.Combine(output, "S03.png"), png[1]);
            await RejectAsync(() => DelegatedWanReferenceStaging.StageAsync(job, bundle, plan, Core(), research, input, default));
            Must(!Directory.Exists(Path.Combine(input, "PicotooPet")), "no managed files before all three pins verify");
            File.WriteAllBytes(Path.Combine(output, "S03.png"), png[2]);

            var result = await DelegatedWanReferenceStaging.StageAsync(job, bundle, plan, Core(), research, input, default);
            var replay = await DelegatedWanReferenceStaging.StageAsync(job, bundle, plan, Core(), research, input, default);
            var json = DelegatedWanReferenceStaging.Serialize(result);
            Must(json == DelegatedWanReferenceStaging.Serialize(replay), "exact stage replay changed");
            using var parsed = JsonDocument.Parse(json);
            var root = parsed.RootElement;
            Must(root.EnumerateObject().Count() == 6 && root.GetProperty("schema_version").GetString() == "delegated_wan_staged.v1"
                && root.GetProperty("research_job_id").GetString() == job
                && root.GetProperty("creative_package_id").GetString() == creative
                && root.GetProperty("creative_package_digest").GetString() == creativeDigest
                && root.GetProperty("bundle_sha256").GetString() == bundle
                && root.GetProperty("snapshots").GetArrayLength() == 3, "bounded receipt identity");
            for (var i = 0; i < shots.Length; i++)
            {
                var row = root.GetProperty("snapshots")[i];
                var expected = $"PicotooPet/references/{hashes[i]}/{shots[i]}.png";
                Must(row.EnumerateObject().Count() == 4 && row.GetProperty("shot_id").GetString() == shots[i]
                    && row.GetProperty("input_relative_path").GetString() == expected
                    && row.GetProperty("sha256").GetString() == hashes[i]
                    && row.GetProperty("bytes").GetInt64() == png[i].LongLength
                    && File.ReadAllBytes(Path.Combine(input, expected.Replace('/', Path.DirectorySeparatorChar))).SequenceEqual(png[i]),
                    "staged bytes must be original and content addressed");
            }
            Console.WriteLine("DELEGATED_WAN_REFERENCE_STAGING=PASS; SYNTHETIC_ONLY; GPU_POST=0");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static void WriteEntry(ZipArchive zip, string name, object value)
    {
        using var stream = zip.CreateEntry(name).Open();
        JsonSerializer.Serialize(stream, value);
    }

    private static byte[] Png(byte first)
    {
        var bytes = new byte[864 * 1536 * 4];
        bytes[0] = first;
        bytes[3] = 255;
        var image = BitmapSource.Create(864, 1536, 96, 96, PixelFormats.Bgra32, null, bytes, 864 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var result = new MemoryStream();
        encoder.Save(result);
        return result.ToArray();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Must(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("unverified source was accepted for staging");
    }
}
