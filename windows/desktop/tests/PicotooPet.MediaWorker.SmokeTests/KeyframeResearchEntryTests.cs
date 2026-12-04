using System;
using System.Threading.Tasks;
using PicotooPet.Desktop.Services;

namespace PicotooPet.MediaWorker.SmokeTests;

internal static class KeyframeResearchEntryTests
{
    internal static Task RunAsync()
    {
        var session = typeof(ControlCenterSession);
        RecoveryTests.Assert(session.GetMethod("ImportKeyframeResearchPackageAsync") is not null,
            "Missing real user frozen-package import entry");
        RecoveryTests.Assert(session.GetMethod("ExecuteImportedKeyframeResearchAsync") is not null,
            "Missing real user research renderer/output entry");
        return Task.CompletedTask;
    }
}
