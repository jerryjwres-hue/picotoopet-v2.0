using System.Reflection;
using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Production;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class KeyframeResearchGateTests
{
    private static readonly string Plan = new('a', 64), TaskDigest = new('b', 64), Graph = new('c', 64), Package = new('d', 64);
    public static async Task RunAsync()
    {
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
        catch (Exception e) when (e is ProductionWorkerException or IOException or InvalidOperationException) { failed = true; }
        RecoveryTests.Assert(failed, "unsafe research submission must fail closed");
    }
}
