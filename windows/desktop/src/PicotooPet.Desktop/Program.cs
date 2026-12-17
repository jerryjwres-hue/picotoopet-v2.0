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

    private static string WorkerExecutorId() => Services.ProductionExecutionService.NormalizeExecutorId($"windows-production-{Environment.MachineName}");
}
