using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PicotooPet.Desktop.Views;
using PicotooPet.Desktop.ViewModels;

namespace PicotooPet.Desktop.Core.SmokeTests;

internal static class LocalEditorialStartupSmokeTests
{
    private static readonly string[] ReviewArgs = ["--local-editorial-review"];
    private static readonly string[] ProductionLifetimeFields =
        ["_session", "_logger", "_shellViewModel", "_shellWindow", "_trayService", "_singleInstanceMutex",
         "_initialization", "_maintenanceDelivery"];
    public static void Run() => RunActualEntryOnSta(CheckClassification());

    // Same assertions, without entering the actual native Program.Main on another branch.
    public static void RunClassificationOnly() => _ = CheckClassification();

    private static Type CheckClassification()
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
        Check("ExistingCommand", "--maintenance-exit", "unexpected"); // Legacy protocol produces its exact INVALID reply.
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
        CheckOfflineImeGate(program);
        return program;
    }

    private static void CheckOfflineImeGate(Type program)
    {
        // Real production route helper, injected operations only to prove the
        // ordering and failure gate without changing this test thread's IME.
        var gate = program.GetMethod("TryRunLocalEditorialReviewStartup", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_IME_ISOLATION_RED: offline entry guard absent");
        (bool Handled, int Code, string Calls) Invoke(string[] args, bool isolationSucceeded)
        {
            var calls = new List<string>();
            Func<bool> isolate = () => { calls.Add("isolate-current-ui-thread"); return isolationSucceeded; };
            Func<int> review = () => { calls.Add("start-review-app"); return 37; };
            object?[] invocation = [args, isolate, review, -1];
            var handled = (bool)(gate.Invoke(null, invocation)
                ?? throw new InvalidOperationException("Offline guard returned no route"));
            return (handled, (int)(invocation[3] ?? -1), string.Join(",", calls));
        }

        var success = Invoke(ReviewArgs, true);
        SmokeAssert.True(success.Handled && success.Code == 37
            && success.Calls == "isolate-current-ui-thread,start-review-app",
            "Only exact offline startup isolates once, before WPF, and preserves actual review exit code");
        var failure = Invoke(ReviewArgs, false);
        SmokeAssert.True(failure.Handled && failure.Code == 3
            && failure.Calls == "isolate-current-ui-thread",
            "Failure to isolate the offline UI thread rejects startup before any app is constructed");
        foreach (string[] other in new string[][]
        {
            [], ["--LOCAL-EDITORIAL-REVIEW"], ["--local-editorial-review", "--local-editorial-review"],
            ["--local-editorial-review", "C:/synthetic/file"], ["--self-test", "--local-editorial-review"],
            ["--self-test"], ["--maintenance-exit"], ["--p0-media-worker"], ["--unrecognized"]
        })
        {
            var result = Invoke(other, false);
            SmokeAssert.True(!result.Handled && result.Code == 0 && result.Calls.Length == 0,
                "Normal, invalid, and other recognized routes never touch the offline input-method guard");
        }
    }

    private static void RunActualEntryOnSta(Type program)
    {
        // Native, disposable hosted validation only. The route test above does not
        // touch the machine; this positive test starts the actual Program.Main.
        string? head = Environment.GetEnvironmentVariable("GITHUB_SHA");
        bool ExactPlayerCandidate(string branch) => Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/heads/" + branch
            && Environment.GetEnvironmentVariable("GITHUB_REF_NAME") == branch
            && Environment.GetEnvironmentVariable("PICOTOO_SOURCE_REF") == branch
            && Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "workflow_dispatch"
            && Environment.GetEnvironmentVariable("GITHUB_WORKFLOW_REF") ==
                "jerryjwres-hue/picotoopet-v2.0/.github/workflows/windows-ui-preview-release.yml@refs/heads/" + branch
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_HEAD_REF"))
            && head is { Length: 40 } && head.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            && head == Environment.GetEnvironmentVariable("GITHUB_WORKFLOW_SHA")
            && head == Environment.GetEnvironmentVariable("PICOTOO_SOURCE_HEAD_SHA");
        bool exactR7 = ExactPlayerCandidate("validation/r7-offline-editorial-player-20261224");
        bool exactR8 = ExactPlayerCandidate("validation/r8-offline-editorial-project-worklist-20261224");
        bool exactR9 = ExactPlayerCandidate("validation/r9-prepared-director-integrated-candidate-20261225");
        SmokeAssert.True(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
            && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
            && Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows"
            && Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == "jerryjwres-hue/picotoopet-v2.0"
            && (Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/heads/validation/r5-offline-editorial-ui-preview-20261224" || exactR7 || exactR8 || exactR9),
            "Hosted exact candidate actual-entry test only");
        var main = program.GetMethod("Main", BindingFlags.Static | BindingFlags.Public)
            ?? throw new InvalidOperationException("Native Program.Main missing");
        Exception? failure = null;
        bool observed = false;
        var thread = new Thread(() =>
        {
            var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
                { Interval = TimeSpan.FromMilliseconds(100) };
            try
            {
                // An existing ordinary-production mutex object must not block the
                // separately chosen offline review mode. The worker stop event is
                // a synthetic canary, not an actual Worker process.
                using var production = new Mutex(false, @"Local\PicotooPetV2.Desktop.SingleInstance", out var ownMutex);
                using var stop = new EventWaitHandle(false, EventResetMode.AutoReset,
                    @"Local\PicotooPetV2.P0MediaWorker.ExplicitExit", out var ownEvent);
                SmokeAssert.True(ownMutex && ownEvent, "Fresh hosted session required; no existing host");
                timer.Tick += (_, _) =>
                {
                    var app = Application.Current;
                    if (app?.MainWindow is not Window window || !window.IsLoaded) return;
                    timer.Stop();
                    try
                    {
                        SmokeAssert.Equal("Picotoo Pet AI - Local Editorial Review (Offline / Read-only)",
                            window.Title, "Same native EXE dedicated read-only window");
                        foreach (var field in ProductionLifetimeFields)
                        {
                            var member = app.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                                ?? throw new InvalidOperationException("Production lifetime field absent: " + field);
                            SmokeAssert.True(member.GetValue(app) is null, "No production lifetime created: " + field);
                        }
                        var panel = (window.Content as ScrollViewer)?.Content as LocalEditorialReviewPanel
                            ?? throw new InvalidOperationException("Formal offline window did not reuse exact native FilmStudio panel");
                        var model = panel.DataContext as LocalEditorialReviewViewModel
                            ?? throw new InvalidOperationException("Formal offline window did not bind the real local review VM");
                        SmokeAssert.Equal("NONE", model.Authority, "Offline review cannot claim production authority");
                        SmokeAssert.True(panel.Content is Expander { IsExpanded: true }
                            && panel.FindName("OpenTimelineButton") is Button { IsEnabled: true }
                            && panel.FindName("OpenCompatibilityButton") is Button { IsEnabled: true }
                            && panel.FindName("OpenFeedbackButton") is Button { IsEnabled: false },
                            "Only the existing initial read-only controls are available");
                        SmokeAssert.True(model.Current is null && !model.IsBusy, "Explicit selection only; no project opened by startup");
                        if (exactR7 || exactR8 || exactR9)
                            SmokeAssert.True(model.IsOfflinePlaybackEnabled && model.IsMuted && !model.CanPlay && !model.CanPause
                                && !model.CanStop && !model.CanToggleSound && model.PlaybackImage is null,
                                "R7 actual offline entry exposes no player action, audio or image without explicit selected cut");
                        if (exactR8 || exactR9)
                            SmokeAssert.True(panel.FindName("OpenProjectWorklistButton") is Button { IsEnabled: true }
                                && model.CanLoadProjectWorklist && model.CurrentWorklist is null,
                                "R8 actual offline entry exposes only explicit read-only worklist selection, not an opened project");
                        observed = true;
                    }
                    catch (Exception error) { failure = error; }
                    finally { window.Close(); }
                };
                timer.Start();
                SmokeAssert.Equal(0, (int)(main.Invoke(null, [ReviewArgs]) ?? -1),
                    "Actual native review window closed cleanly");
                SmokeAssert.True(!stop.WaitOne(0), "Review closure must never signal real production stop endpoint");
            }
            catch (Exception error) { failure = error; }
            finally { timer.Stop(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Actual native review entry did not complete; no forced process exit");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        SmokeAssert.True(observed, "Actual Program.Main review startup and native UI were observed");
    }
}
