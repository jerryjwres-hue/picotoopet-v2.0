using PicotooPet.Desktop.Core.DevBroker;

namespace PicotooPet.Desktop;

/// <summary>在任何 WPF、XAML、单实例锁或桌面服务创建前分流固定子进程模式。</summary>
internal static class Program
{
    /// <summary>先处理无界面 Mock Broker；普通启动先配置进程 DPI，再创建 WPF Application。</summary>
    [STAThread]
    public static int Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var launch = ClassifyLaunch(args);
        if (launch == LaunchMode.Invalid)
        {
            Console.Out.WriteLine("PICOTOOPET_STARTUP=INVALID_ARGUMENTS");
            return 2;
        }
        if (launch == LaunchMode.PreparedRuntimeInstalledProfileRecovery)
            return Services.ProductionReference.PreparedDirectorInstalledProfileRecoveryCommand.RunAsync(
                args[1],args[2],args[3],args[4],args[5],args[6],args[7],args[8],args[9],args[10],CancellationToken.None).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeInstalledProfileAbortContinuation)
            return Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunInstalledProfileAsync(
                args[1],args[2],args[3],args[4],args[5],CancellationToken.None,abortContinuation:true).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeInstalledProfileRecoveredSuccessor)
            return Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunInstalledProfileAsync(
                args[1],args[2],args[3],args[4],args[5],CancellationToken.None,recoveredSuccessor:true).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeInstalledProfileCandidate)
            return Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunInstalledProfileAsync(
                args[1],args[2],args[3],args[4],args[5],CancellationToken.None).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeReuseRecovery)
            return Services.ProductionReference.PreparedDirectorRuntimeRecoveryCommand.RunReuseAsync(
                args[1],args[2],args[3],args[4],args[5],args[6],CancellationToken.None).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeCandidateCleanStopDiagnostics)
            return Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunDiagnosticHistoryAsync(
                args[1],args[2],args[3],args[4],args[5],args[6],CancellationToken.None).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeCandidateCleanStopSuccessor)
            return Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunCleanStopSuccessorAsync(
                args[1],args[2],args[3],args[4],args[5],args[6],CancellationToken.None).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeCandidateReuseWithReviewedHostSecurity)
            return Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunReviewedReuseAsync(
                args[1],args[2],args[3],args[4],args[5],args[6],CancellationToken.None).GetAwaiter().GetResult();
        if (launch == LaunchMode.PreparedRuntimeRecovery)
            return TryRunPreparedDirectorRuntimeRecoveryStartup(args,
                (receipt,sha,parentSha,markerSha)=>Services.ProductionReference.PreparedDirectorRuntimeRecoveryCommand.RunAsync(
                    receipt,sha,parentSha,markerSha,CancellationToken.None).GetAwaiter().GetResult(),
                out var recoveryExitCode) ? recoveryExitCode : 2;
        if (launch == LaunchMode.PreparedRuntimeCandidateReuse)
            return TryRunPreparedDirectorRuntimeCandidateReuseStartup(args,
                (manifest,sha,snapshot,root)=>Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunReuseAsync(
                    manifest,sha,snapshot,root,CancellationToken.None).GetAwaiter().GetResult(),
                out var reuseExitCode) ? reuseExitCode : 2;
        if (launch == LaunchMode.PreparedRuntimeCandidate)
            return TryRunPreparedDirectorRuntimeCandidateStartup(args,
                (manifest,sha,root)=>Services.ProductionReference.PreparedDirectorRuntimeCandidateCommand.RunAsync(
                    manifest,sha,root,CancellationToken.None).GetAwaiter().GetResult(),
                out var candidateExitCode) ? candidateExitCode : 2;
        if (launch == LaunchMode.ReviewOnly)
        {
            // The separate offline UI thread must not activate a third-party text service.
            // This gate is before WPF, any top-level window, file selection, or media.
            return TryRunLocalEditorialReviewStartup(args, Services.OfflineReviewInputIsolation.TryDisableCurrentUiThread,
                RunLocalEditorialReview, out var reviewExitCode) ? reviewExitCode : 2;
        }
        if (args.Length > 0 && args[0] == Services.MaintenanceExitCommand.Mode)
            return Services.MaintenanceExitCommand.RunAsync(args).GetAwaiter().GetResult();

        // Explicit local key lifecycle only. This never enrolls Core or releases GPU HOLD.
        if (args.Length == 1 && args[0] == "--p0-worker-key-init")
        {
            var identity = Services.ProductionReference.WorkerLocalPairing.Initialize(WorkerExecutorId());
            Console.Out.WriteLine(System.Text.Json.JsonSerializer.Serialize(identity));
            return 0;
        }
        if (args.Length == 2 && args[0] == "--p0-worker-key-bind")
        {
            Services.ProductionReference.WorkerLocalPairing.Bind(WorkerExecutorId(), args[1]);
            return 0;
        }
        // Explicit operator configuration, never a worker startup side effect.
        if (args.Length > 0 && args[0] is ("--p0-enable-delegated-wan" or "--p0-disable-delegated-wan" or "--p0-reconcile-rejected-wan"
            or "--p0-enable-scoped-wan" or "--p0-disable-scoped-wan"))
        {
            return Services.DelegatedWanConfigurationCommand.RunAsync(args).GetAwaiter().GetResult();
        }
        // Explicit CPU staging for settled B evidence; never launch WPF or a media worker.
        if (args.Length > 0 && args[0] == Services.ProductionReference.DelegatedWanReferenceStaging.Mode)
            return Services.ProductionReference.DelegatedWanReferenceStaging.RunAsync(args).GetAwaiter().GetResult();
        if (MockProviderChild.TryRun(
                args,
                Console.Out,
                Console.Error,
                out var brokerExitCode))
        {
            return brokerExitCode;
        }

        // ── P0 媒体子进程必须在初始化任何 WPF Application 之前启动。 ──
        if (args.Length == 1 && string.Equals(args[0], "--p0-media-worker", StringComparison.Ordinal))
        {
            return Services.P0MediaWorkerHost.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);

        var application = new App();
        application.InitializeComponent();
        return application.Run();
    }

    // Pure route/ordering seam exercised by the pre-WPF classifier smoke test.
    // Only the canonical, exact offline mode can invoke application-local IME
    // isolation. The production branch and all historical command routes are untouched.
    private static bool TryRunLocalEditorialReviewStartup(string[] args,
        Func<bool> isolateCurrentUiThread, Func<int> startReviewApp, out int exitCode)
    {
        exitCode = 0;
        if (ClassifyLaunch(args) != LaunchMode.ReviewOnly) return false;
        if (!isolateCurrentUiThread())
        {
            exitCode = 3;
            return true;
        }
        exitCode = startReviewApp();
        return true;
    }

    private static int RunLocalEditorialReview()
    {
        // Same executable and existing native panel. The thread-local isolation
        // above has already succeeded; no normal production services are created.
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        var reviewApplication = new App(localEditorialReviewOnly: true);
        reviewApplication.InitializeComponent();
        return reviewApplication.Run();
    }

    private const string PreparedInstalledProfileMode="--p0-prepared-runtime-installed-profile-candidate";
    private const string PreparedInstalledProfileRecoveryMode="--p0-reconcile-prepared-runtime-installed-profile";
    private const string PreparedInstalledAbortContinuationMode="--p0-prepared-runtime-installed-profile-abort-continuation";
    private const string PreparedInstalledRecoveredSuccessorMode="--p0-prepared-runtime-installed-profile-recovered-successor";
    private const string PreparedRecoveryMode="--p0-reconcile-prepared-runtime-candidate";
    private const string PreparedReuseMode="--p0-prepared-runtime-candidate-reuse";
    private const string PreparedReviewedReuseMode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security";
    private const string PreparedCleanStopSuccessorMode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-successor";
    private const string PreparedDiagnosticHistoryMode="--p0-prepared-runtime-candidate-reuse-with-reviewed-host-security-clean-stop-diagnostics";
    private const string PreparedReuseRecoveryMode="--p0-reconcile-prepared-runtime-candidate-reuse";
    private static bool TryRunPreparedDirectorRuntimeRecoveryStartup(string[] args,
        Func<string,string,string,string,int> start,out int exitCode)
    {
        exitCode=0;
        if(ClassifyLaunch(args)!=LaunchMode.PreparedRuntimeRecovery)return false;
        exitCode=start(args[1],args[2],args[3],args[4]);return true;
    }
    private static bool TryRunPreparedDirectorRuntimeCandidateReuseStartup(string[] args,
        Func<string,string,string,string,int> start,out int exitCode)
    {
        exitCode=0;
        if(ClassifyLaunch(args)!=LaunchMode.PreparedRuntimeCandidateReuse)return false;
        exitCode=start(args[1],args[2],args[3],args[4]);return true;
    }
    private static bool DistinctLocalTrees(string first,string second)
    {
        if(!Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(first)
            || !Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(second))return false;
        first=first.Replace('/','\\');second=second.Replace('/','\\');
        return !string.Equals(first,second,StringComparison.OrdinalIgnoreCase)
            && !first.StartsWith(second+"\\",StringComparison.OrdinalIgnoreCase)
            && !second.StartsWith(first+"\\",StringComparison.OrdinalIgnoreCase);
    }
    private const string PreparedCandidateMode="--p0-prepared-runtime-candidate";
    private static bool TryRunPreparedDirectorRuntimeCandidateStartup(string[] args,
        Func<string,string,string,int> start,out int exitCode)
    {
        exitCode=0;
        if(ClassifyLaunch(args)!=LaunchMode.PreparedRuntimeCandidate)return false;
        exitCode=start(args[1],args[2],args[3]);return true;
    }
    private const string ReviewMode = "--local-editorial-review";
    private enum LaunchMode { Production, ReviewOnly, PreparedRuntimeCandidate, PreparedRuntimeCandidateReuse, PreparedRuntimeRecovery,
        PreparedRuntimeCandidateReuseWithReviewedHostSecurity, PreparedRuntimeReuseRecovery, ExistingCommand, Invalid, PreparedRuntimeCandidateCleanStopSuccessor, PreparedRuntimeCandidateCleanStopDiagnostics, PreparedRuntimeInstalledProfileCandidate, PreparedRuntimeInstalledProfileRecovery, PreparedRuntimeInstalledProfileRecoveredSuccessor, PreparedRuntimeInstalledProfileAbortContinuation }

    // The no-argument production entry and explicitly recognized prior commands remain
    // intact. No unknown switch or file can accidentally start the production GUI/Worker.
    private static LaunchMode ClassifyLaunch(string[] args)
    {
        if (args.Length == 0) return LaunchMode.Production;
        if(args.Any(argument=>string.Equals(argument,PreparedInstalledProfileRecoveryMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==11 && args[0]==PreparedInstalledProfileRecoveryMode
                && DistinctLocalTrees(args[1],args[7])&&DistinctLocalTrees(args[1],args[9])&&DistinctLocalTrees(args[7],args[9])
                && args.Skip(2).Take(5).All(Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash)
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[8])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[10])
                ? LaunchMode.PreparedRuntimeInstalledProfileRecovery : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedInstalledAbortContinuationMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==6 && args[0]==PreparedInstalledAbortContinuationMode
                && DistinctLocalTrees(args[1],args[3])&&DistinctLocalTrees(args[4],args[3])&&DistinctLocalTrees(args[1],args[4])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[5])
                ? LaunchMode.PreparedRuntimeInstalledProfileAbortContinuation : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedInstalledRecoveredSuccessorMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==6 && args[0]==PreparedInstalledRecoveredSuccessorMode
                && DistinctLocalTrees(args[1],args[3])&&DistinctLocalTrees(args[4],args[3])&&DistinctLocalTrees(args[1],args[4])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[5])
                ? LaunchMode.PreparedRuntimeInstalledProfileRecoveredSuccessor : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedInstalledProfileMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==6 && args[0]==PreparedInstalledProfileMode
                && DistinctLocalTrees(args[1],args[3])&&DistinctLocalTrees(args[4],args[3])&&DistinctLocalTrees(args[1],args[4])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[5])
                ? LaunchMode.PreparedRuntimeInstalledProfileCandidate : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedDiagnosticHistoryMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==7 && args[0]==PreparedDiagnosticHistoryMode
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(args[1])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && DistinctLocalTrees(args[3],args[4])&&DistinctLocalTrees(args[3],args[5])&&DistinctLocalTrees(args[4],args[5])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[6])
                ? LaunchMode.PreparedRuntimeCandidateCleanStopDiagnostics : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedCleanStopSuccessorMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==7 && args[0]==PreparedCleanStopSuccessorMode
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(args[1])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && DistinctLocalTrees(args[3],args[4])&&DistinctLocalTrees(args[3],args[5])&&DistinctLocalTrees(args[4],args[5])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[6])
                ? LaunchMode.PreparedRuntimeCandidateCleanStopSuccessor : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedReviewedReuseMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==7 && args[0]==PreparedReviewedReuseMode
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(args[1])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && DistinctLocalTrees(args[3],args[4])&&DistinctLocalTrees(args[3],args[5])&&DistinctLocalTrees(args[4],args[5])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[6])
                ? LaunchMode.PreparedRuntimeCandidateReuseWithReviewedHostSecurity : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedReuseRecoveryMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==7 && args[0]==PreparedReuseRecoveryMode
                && DistinctLocalTrees(args[1],args[5])
                && args.Skip(2).Take(3).All(Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash)
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[6])
                ? LaunchMode.PreparedRuntimeReuseRecovery : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedRecoveryMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==5 && args[0]==PreparedRecoveryMode
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(args[1])
                && args.Skip(2).All(Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash)
                ? LaunchMode.PreparedRuntimeRecovery : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedReuseMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==5 && args[0]==PreparedReuseMode
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(args[1])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && DistinctLocalTrees(args[3],args[4])
                ? LaunchMode.PreparedRuntimeCandidateReuse : LaunchMode.Invalid;
        if(args.Any(argument=>string.Equals(argument,PreparedCandidateMode,StringComparison.OrdinalIgnoreCase)))
            return args.Length==4 && args[0]==PreparedCandidateMode
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(args[1])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePins.IsHash(args[2])
                && Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths.IsSafeSyntax(args[3])
                ? LaunchMode.PreparedRuntimeCandidate : LaunchMode.Invalid;
        if (args.Any(argument => string.Equals(argument, ReviewMode, StringComparison.OrdinalIgnoreCase)))
            return args.Length == 1 && args[0] == ReviewMode ? LaunchMode.ReviewOnly : LaunchMode.Invalid;

        // Preserve the original maintenance protocol (including its INVALID reply
        // on extra arguments). The exact review flag is rejected above before any dispatch.
        if (args[0] == Services.MaintenanceExitCommand.Mode) return LaunchMode.ExistingCommand;

        static bool Positional(string argument) =>
            !string.IsNullOrWhiteSpace(argument) && !argument.StartsWith("--", StringComparison.Ordinal);

        var existing = args[0] switch
        {
            "--p0-media-worker" or "--p0-worker-key-init" or "--p0-disable-delegated-wan" =>
                args.Length == 1,
            "--p0-worker-key-bind" =>
                args.Length == 2 && Positional(args[1]),
            "--p0-enable-delegated-wan" or "--p0-enable-scoped-wan" or "--p0-disable-scoped-wan" =>
                args.Length == 3 && args.Skip(1).All(Positional),
            "--p0-reconcile-rejected-wan" or "--p0-stage-delegated-wan-references" =>
                args.Length == 4 && args.Skip(1).All(Positional),
            "--dev-broker-mock-child" =>
                args.Length == 3 && args[1] == "--session-id" && Positional(args[2]),
            _ => false,
        };
        if (existing) return LaunchMode.ExistingCommand;

        // The release's frozen EXE-identity test includes a specific historical
        // lookalike flag whose only meaning is an ordinary self-test, never identity.
        // Preserve that named compatibility case, not arbitrary unknown flags.
        var selfTest = false;
        var output = false;
        var identityFlag = false;
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!selfTest && string.Equals(argument, "--self-test", StringComparison.OrdinalIgnoreCase))
                selfTest = true;
            else if (!output && string.Equals(argument, "--self-test-output", StringComparison.OrdinalIgnoreCase)
                && index + 1 < args.Length && Positional(args[index + 1]))
            {
                output = true;
                index++;
            }
            else if (!identityFlag && argument is "--self-test-exe-identity" or "--self-test-exe-identity-unknown")
                identityFlag = true;
            else
                return LaunchMode.Invalid;
        }
        return selfTest ? LaunchMode.ExistingCommand : LaunchMode.Invalid;
    }

    private static string WorkerExecutorId() => Services.ProductionExecutionService.NormalizeExecutorId($"windows-production-{Environment.MachineName}");
}
