using System.Text.Json;
namespace PicotooPet.Desktop.Diagnostics;

internal static class WebSocketReadinessStageSmoke
{
    private static async Task Main()
    {
        var directory = Directory.CreateTempSubdirectory("picotoo-ws-readiness-").FullName;
        try
        {
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
            await AssertTimeoutAsync(directory, pending, pending, "websocket_connect").ConfigureAwait(false);
            await AssertTimeoutAsync(directory, Task.CompletedTask, pending, "websocket_first_pong").ConfigureAwait(false);
            await Program.WaitForWebSocketReadinessAsync(Task.CompletedTask, Task.CompletedTask,
                NewContext(), TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
            Console.WriteLine("DIAGNOSTIC_WEBSOCKET_READINESS_STAGE_SELF_TEST=PASS");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static DiagnosticFailureContext NewContext()
    {
        var context = new DiagnosticFailureContext(new Uri("http://127.0.0.1:18766"));
        context.EnterStage("websocket_connect");
        return context;
    }

    private static async Task AssertTimeoutAsync(string directory, Task online, Task firstPong, string expectedStage)
    {
        var context = NewContext();
        var output = Path.Combine(directory, expectedStage + ".json");
        try
        {
            await Program.WaitForWebSocketReadinessAsync(
                online, firstPong, context, TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            await context.TryWriteAsync(output, exception).ConfigureAwait(false);
            var sidecar = Directory.GetFiles(directory, expectedStage + ".json.failure-context.*.json").Single();
            using var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(sidecar).ConfigureAwait(false));
            var root = evidence.RootElement;
            if (root.GetProperty("schema_version").GetString() != "diagnostic_failure_context.v1"
                || root.GetProperty("stage").GetString() != expectedStage
                || root.GetProperty("request_uri").GetString() != "ws://127.0.0.1:18766/api/v1/events"
                || root.GetProperty("submitted_cpu_tasks").GetInt32() != 0
                || root.GetProperty("completed_cpu_events").GetInt32() != 0
                || root.GetProperty("websocket_ping_samples").GetInt64() != 0
                || root.GetProperty("exceptions")[0].GetProperty("type").GetString() != "System.TimeoutException")
            {
                throw new InvalidOperationException($"Expected stage-specific timeout evidence for {expectedStage}, got {root.GetProperty("stage").GetString()}.");
            }
            return;
        }
        throw new InvalidOperationException($"Expected readiness timeout for {expectedStage}.");
    }
}
