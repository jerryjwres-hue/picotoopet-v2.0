using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class KeyframePromptCrlfTests
{
    internal static async Task RunAsync()
    {
        foreach (var crlf in new[] { true, false })
        {
            var root = Path.Combine(Path.GetTempPath(), "c8b-crlf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                KeyframeResearchHttpEntryTests.MakePackage(root, crlf);
                var zip = Path.Combine(root, "synthetic.zip");
                var sha = FrozenKeyframeResearchPackage.Hash(File.ReadAllBytes(zip));
                var package = await FrozenKeyframeResearchPackage.ImportAsync(zip, Path.Combine(root, "cache"), sha,
                    FrozenKeyframeResearchPackage.C8BExperiment, CancellationToken.None);
                RecoveryTests.Assert(package.Sha256 == sha && FrozenKeyframeResearchPackage.Hash(File.ReadAllBytes(package.ZipPath)) == sha,
                    "original ZIP and authority unchanged");
                var task = package.Request.GetProperty("tasks")[0];
                var paths = new Dictionary<string, string> {
                    ["workflow"] = Path.Combine(package.Root, "workflows", "A_27183.json"),
                    ["positive_prompt"] = Path.Combine(package.Root, "prompts", "A.txt"),
                    ["negative_prompt"] = Path.Combine(package.Root, "prompts", "negative.txt"),
                    ["model:qwen.safetensors"] = Path.Combine(root, "comfy", "models", "diffusion_models", "qwen.safetensors"),
                };
                var input = Path.Combine(root, "comfy", "input");
                File.Copy(Path.Combine(package.Root, "assets", "C8B.png"), Path.Combine(input, "C8B.png"));
                using (var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(task, sha, package.ZipPath, paths, input, CancellationToken.None))
                    pins.RequireLive();
                // Even semantically equivalent newline changes in the extracted cache
                // must fail because its raw bytes no longer match the original ZIP.
                var original = File.ReadAllBytes(paths["positive_prompt"]);
                var text = Encoding.UTF8.GetString(original);
                var changedNewlines = crlf ? text.Replace("\r\n", "\n", StringComparison.Ordinal) : text.Replace("\n", "\r\n", StringComparison.Ordinal);
                File.WriteAllText(paths["positive_prompt"], changedNewlines, new UTF8Encoding(false));
                await Denied(async () => { using var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(task, sha, package.ZipPath, paths, input, CancellationToken.None); });
                File.WriteAllBytes(paths["positive_prompt"], original);
                foreach (var mutation in new[] { text + " ", text.Replace("retain", "CHANGE", StringComparison.Ordinal), text.Replace("\t", " ", StringComparison.Ordinal) })
                {
                    File.WriteAllText(paths["positive_prompt"], mutation, new UTF8Encoding(false));
                    await Denied(async () => { using var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(task, sha, package.ZipPath, paths, input, CancellationToken.None); });
                }
                File.WriteAllBytes(paths["positive_prompt"], Encoding.Unicode.GetBytes(text));
                await Denied(async () => { using var pins = await ProtectedWorkerSigningKey.PrepareKeyframeResearchFilesAsync(task, sha, package.ZipPath, paths, input, CancellationToken.None); });
                File.WriteAllBytes(paths["positive_prompt"], original);
                await FrozenKeyframeResearchPackage.ImportAsync(zip, Path.Combine(root, "cache"), sha,
                    FrozenKeyframeResearchPackage.C8BExperiment, CancellationToken.None);
                using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(package.Root, "PROMPT_HASHES.json")));
                RecoveryTests.Assert(receipt.RootElement.GetProperty("package_sha256").GetString() == sha,
                    "raw and normalized hash receipt bound to original ZIP");
                var measured = receipt.RootElement.GetProperty("prompts")[0];
                RecoveryTests.Assert(measured.GetProperty("raw_sha256").GetString() == FrozenKeyframeResearchPackage.Hash(original)
                    && measured.GetProperty("text_sha256").GetString() == task.GetProperty("positive_prompt_sha256").GetString(),
                    "receipt records exact raw bytes and frozen text hash");
                // A different archive hash is not sufficient to authorize changed prompt
                // content against the same frozen task/graph declaration.
                foreach (var mutation in new[] { text + " ", text.Replace("\t", " ", StringComparison.Ordinal),
                    text.Replace("retain", "CHANGE", StringComparison.Ordinal), text.Replace("\n", "\r", StringComparison.Ordinal) })
                {
                    var altered = Path.Combine(root, "altered.zip");
                    File.Copy(zip, altered, true);
                    using (var archive = ZipFile.Open(altered, ZipArchiveMode.Update))
                    {
                        archive.GetEntry("prompts/A.txt")!.Delete();
                        using var writer = new StreamWriter(archive.CreateEntry("prompts/A.txt").Open(), new UTF8Encoding(false));
                        writer.Write(mutation);
                    }
                    var changedSha = FrozenKeyframeResearchPackage.Hash(File.ReadAllBytes(altered));
                    await Denied(() => FrozenKeyframeResearchPackage.ImportAsync(altered, Path.Combine(root, "cache"), changedSha,
                        FrozenKeyframeResearchPackage.C8BExperiment, CancellationToken.None));
                }
                foreach (var invalidBytes in new[] { new byte[] { 0xc3, 0x28 }, Encoding.Unicode.GetBytes(text),
                    Encoding.UTF8.GetPreamble().Concat(original).ToArray() })
                {
                    var altered = Path.Combine(root, "invalid-encoding.zip");
                    File.Copy(zip, altered, true);
                    using (var archive = ZipFile.Open(altered, ZipArchiveMode.Update))
                    {
                        archive.GetEntry("prompts/A.txt")!.Delete();
                        using var stream = archive.CreateEntry("prompts/A.txt").Open();
                        stream.Write(invalidBytes);
                    }
                    var changedSha = FrozenKeyframeResearchPackage.Hash(File.ReadAllBytes(altered));
                    await Denied(() => FrozenKeyframeResearchPackage.ImportAsync(altered, Path.Combine(root, "cache"), changedSha,
                        FrozenKeyframeResearchPackage.C8BExperiment, CancellationToken.None));
                }
                try
                {
                    PicotooPet.Desktop.Core.Production.KeyframeResearchPromptHash.Measure("\uD800");
                    throw new InvalidOperationException("Unpaired surrogate was accepted");
                }
                catch (EncoderFallbackException) { }
                File.WriteAllText(Path.Combine(package.Root, "PROMPT_HASHES.json"), "{}");
                await Denied(() => FrozenKeyframeResearchPackage.ImportAsync(zip, Path.Combine(root, "cache"), sha,
                    FrozenKeyframeResearchPackage.C8BExperiment, CancellationToken.None));
            }
            finally { Directory.Delete(root, true); }
        }
        Console.WriteLine("C8B_CRLF_IMPORT_TO_SIGNING_PINS=PASS;LF=PASS;CACHE_TAMPER=DENIED");
    }
    private static async Task Denied(Func<Task> run)
    {
        try { await run(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.DecoderFallbackException or PicotooPet.Desktop.Core.Production.ProductionWorkerException) { return; }
        throw new InvalidOperationException("Tampered research input was accepted");
    }
}
