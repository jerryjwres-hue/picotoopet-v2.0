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
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var page = new PicotooPet.Desktop.Views.Pages.TaskCenterPage();
                var actions = (System.Windows.Controls.WrapPanel)page.FindName("ResearchActions");
                RecoveryTests.Assert(actions is not null && actions.Children.Count == 4,
                    "Task Center must expose actual import/status/execute/revoke controls");
                RecoveryTests.Assert(page.FindName("ResearchStatus") is System.Windows.Controls.TextBlock,
                    "Task Center must show Core receipt and research result location");
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure is not null) throw new InvalidOperationException("KEYFRAME_WPF_ENTRY_MISSING", failure);
        return Task.CompletedTask;
    }
}
