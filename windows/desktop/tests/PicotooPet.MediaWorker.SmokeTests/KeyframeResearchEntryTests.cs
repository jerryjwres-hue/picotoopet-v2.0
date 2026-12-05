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
        RecoveryTests.Assert(session.GetMethod("RequestImportedKeyframeReauthorizationAsync") is not null,
            "Missing explicit expired-grant request entry");
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var page = new PicotooPet.Desktop.Views.Pages.TaskCenterPage();
                var actions = (System.Windows.Controls.WrapPanel)page.FindName("ResearchActions");
                RecoveryTests.Assert(actions is not null && actions.Children.Count == 5,
                    "Task Center must expose actual import/status/execute/reauthorize/revoke controls");
                RecoveryTests.Assert(page.FindName("ResearchStatus") is System.Windows.Controls.TextBlock,
                    "Task Center must show Core receipt and research result location");
                var revoke = actions!.Children.OfType<System.Windows.Controls.Button>()
                    .Single(button => (string)button.Content == "撤销执行授权");
                var availableDuringAction = false;
                Func<Task<System.Text.Json.JsonElement>> action = () =>
                {
                    availableDuringAction = revoke.IsEnabled;
                    return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(new {
                        status = "NeedsHuman", approval_status = "Approved", approval_id = "synthetic-ui-only", tasks = Array.Empty<object>() }));
                };
                var operation = (Task)page.GetType().GetMethod("ResearchActionAsync",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(page, [action])!;
                operation.GetAwaiter().GetResult();
                RecoveryTests.Assert(availableDuringAction, "revocation must remain reachable during execution");
                var renew = (System.Windows.Controls.Button)page.FindName("ResearchReauthorize");
                RecoveryTests.Assert(!renew.IsEnabled, "active or unknown receipt cannot enable reauthorization");
                Func<Task<System.Text.Json.JsonElement>> expired = () => Task.FromResult(
                    System.Text.Json.JsonSerializer.SerializeToElement(new {
                        status = "NeedsHuman", approval_status = "Approved", approval_id = "expired-synthetic",
                        approval_expired = true, reauthorization_eligible = true, tasks = Array.Empty<object>() }));
                ((Task)page.GetType().GetMethod("ResearchActionAsync",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(page, [expired])!).GetAwaiter().GetResult();
                RecoveryTests.Assert(renew.IsEnabled, "only Core eligible expired receipt enables explicit request");
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure is not null) throw new InvalidOperationException("KEYFRAME_WPF_ENTRY_MISSING", failure);
        return Task.CompletedTask;
    }
}
