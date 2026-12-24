using System.Reflection;
using PicotooPet.Desktop.ViewModels;

namespace PicotooPet.Desktop.Core.SmokeTests;

internal static class LocalEditorialStartupSmokeTests
{
    public static void Run()
    {
        var program = typeof(FilmStudioPageViewModel).Assembly.GetType("PicotooPet.Desktop.Program")
            ?? throw new InvalidOperationException("Formal desktop entry absent");
        var classify = program.GetMethod("ClassifyLaunch", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_STARTUP_RED: formal launch selector absent");

        void Check(string expected, params string[] args)
        {
            var actual = classify.Invoke(null, [args])?.ToString();
            SmokeAssert.Equal(expected, actual, "Native launch mode for " + string.Join(" ", args));
        }

        Check("Production");
        Check("ReviewOnly", "--local-editorial-review");
        Check("Invalid", "--LOCAL-EDITORIAL-REVIEW");
        Check("Invalid", "--local-editorial-revie");
        Check("Invalid", "--local-editorial-review=foo");
        Check("Invalid", "--local-editorial-review", "--local-editorial-review");
        Check("Invalid", "--local-editorial-review", "C:/synthetic/project");
        Check("Invalid", "C:/synthetic/project");
        Check("Invalid", "--unrecognized");
        Check("Invalid", "--local-editorial-review", "--self-test");
        Check("Invalid", "--self-test", "--local-editorial-review");
        Check("Invalid", "--p0-media-worker", "--local-editorial-review");
        Check("Invalid", "--maintenance-exit", "--LOCAL-EDITORIAL-REVIEW");
        Check("Invalid", "--p0-worker-key-init", "--local-editorial-review");
        Check("Invalid", "--p0-enable-delegated-wan", "--local-editorial-review");
        Check("Invalid", "--dev-broker-mock-child", "--local-editorial-review");
        Check("Invalid", "--p0-media-worker", "--unrecognized");
        Check("Invalid", "--self-test", "--unrecognized");
        Check("ExistingCommand", "--maintenance-exit");
        Check("ExistingCommand", "--self-test");
        Check("ExistingCommand", "--self-test", "--self-test-output", "C:/synthetic/self-test.json");
        // Preserve the frozen published process identity gate and its historical lookalike negative case.
        Check("ExistingCommand", "--self-test", "--self-test-exe-identity", "--self-test-output", "C:/synthetic/identity.json");
        Check("ExistingCommand", "--self-test", "--self-test-exe-identity-unknown", "--self-test-output", "C:/synthetic/legacy.json");
        Check("Invalid", "--self-test-exe-identity");
        Check("Invalid", "--self-test", "--self-test-exe-identity-unknown", "--local-editorial-review");
        Check("ExistingCommand", "--p0-media-worker");
        Check("ExistingCommand", "--p0-worker-key-init");
        Check("ExistingCommand", "--p0-worker-key-bind", new string('a', 64));
        Check("ExistingCommand", "--p0-disable-delegated-wan");
        Check("ExistingCommand", "--p0-enable-delegated-wan", "00000000-0000-4000-8000-000000000001", new string('a', 64));
        Check("ExistingCommand", "--p0-enable-scoped-wan", "00000000-0000-4000-8000-000000000001", new string('a', 64));
        Check("ExistingCommand", "--p0-disable-scoped-wan", "00000000-0000-4000-8000-000000000001", new string('a', 64));
        Check("ExistingCommand", "--p0-reconcile-rejected-wan", "00000000-0000-4000-8000-000000000001", new string('a', 64), "C:/synthetic/render.log");
        Check("ExistingCommand", "--p0-stage-delegated-wan-references", "00000000-0000-4000-8000-000000000001", new string('a', 64), new string('b', 64));
        Check("ExistingCommand", "--dev-broker-mock-child", "--session-id", "00000000-0000-4000-8000-000000000001");
    }
}
