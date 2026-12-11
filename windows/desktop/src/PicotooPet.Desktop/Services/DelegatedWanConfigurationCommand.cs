using System.IO;
using PicotooPet.Desktop.Core.Networking;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Core.Security;

namespace PicotooPet.Desktop.Services;

/// <summary>One deliberate local operator action; not a Goal or renderer entry.</summary>
internal static class DelegatedWanConfigurationCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            // 01. Stop is local and permission-reducing. An active permit
            //     prevents mutation; no automatic retry or force-close.
            if (args.Length == 1 && args[0] == "--p0-disable-delegated-wan")
            {
                P0ThreeShotAcceptanceGate.DisableDelegatedWanAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
                Console.Out.WriteLine("DELEGATED_WAN_CONFIGURATION=HOLD");
                return 0;
            }
            if (args.Length != 3 || args[0] != "--p0-enable-delegated-wan")
                throw new ProductionWorkerException("DELEGATED_WAN_CONFIGURATION_INVALID");

            // 02. Only use the existing paired Core endpoint and device
            //     credential store. No URL, bearer or path arguments.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PicotooPetV2", "Desktop");
            var settings = await new DesktopSettingsStore(Path.Combine(root, "settings.json"))
                .LoadAsync(ct).ConfigureAwait(false);
            if (!Uri.TryCreate(settings.MacBaseUrl, UriKind.Absolute, out var uri)
                || !SecureCoreEndpoint.IsAllowed(uri))
                throw new ProductionWorkerException("DELEGATED_WAN_CORE_UNAVAILABLE");
            var token = new CredentialManagerTokenStore().Read();
            if (string.IsNullOrWhiteSpace(token))
                throw new ProductionWorkerException("DELEGATED_WAN_CORE_UNAVAILABLE");
            await using var client = MacCoreProductionClient.Create(MacCoreClientOptions.CreateDefault(uri, token));

            // 03. Core must independently confirm the actual standing grant
            //     for the exact already-frozen job. No claim/POST/approval.
            await P0ThreeShotAcceptanceGate.EnableDelegatedWanAtPathAsync(args[1], args[2],
                P0ThreeShotAcceptanceGate.DefaultPath,
                new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot),
                cancellation => client.GetDelegatedWanAdmissionAsync(args[1], cancellation),
                ct).ConfigureAwait(false);
            Console.Out.WriteLine("DELEGATED_WAN_CONFIGURATION=ENABLED");
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // 04. Only closed diagnostics. Never print bearer, response,
            //     source paths, or free-text exceptions to the agent.
            var code = error is ProductionWorkerException worker ? worker.Code : "DELEGATED_WAN_CONFIGURATION_FAILED";
            Console.Error.WriteLine(code);
            return 2;
        }
    }
}
