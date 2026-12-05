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
        // 01. The actual native Task Center is the only operator surface.
        RecoveryTests.Assert(session.GetMethod("ReadImportedKeyframeOperatorStateAsync") is not null,
            "Missing read-only recovery operator state entry");
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var page = new PicotooPet.Desktop.Views.Pages.TaskCenterPage();
                var actions = (System.Windows.Controls.WrapPanel)page.FindName("ResearchActions");
                RecoveryTests.Assert(actions is not null && actions.Children.Count == 8,
                    "Task Center must expose actual import/status/execute/reauthorize/revoke and three recovery controls");
                var recover = (System.Windows.Controls.Button)page.FindName("ResearchRequestRecovery");
                var complete = (System.Windows.Controls.Button)page.FindName("ResearchCompleteRecovery");
                var continuation = (System.Windows.Controls.Button)page.FindName("ResearchContinue");
                var execute = (System.Windows.Controls.Button)page.FindName("ResearchExecute");
                RecoveryTests.Assert(page.FindName("ResearchLegacyEvidencePath") is System.Windows.Controls.TextBox
                    && page.FindName("ResearchBrowseEvidence") is System.Windows.Controls.Button,
                    "explicit optional legacy evidence selector must be native WPF");
                RecoveryTests.Assert(!recover.IsEnabled && !complete.IsEnabled && !continuation.IsEnabled,
                    "unknown state cannot enable recovery or continuation");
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
                // 02. Operator state is observation, not authority. Every actual
                //     command still goes through the signed Session/Core gates.
                void Observe(object value)
                {
                    Func<Task<System.Text.Json.JsonElement>> read = () => Task.FromResult(
                        System.Text.Json.JsonSerializer.SerializeToElement(value));
                    ((Task)page.GetType().GetMethod("ResearchActionAsync",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(page, [read])!).GetAwaiter().GetResult();
                }
                Observe(new { status = "Rendering", approval_status = "Approved", approval_id = "expired-render",
                    approval_expired = true, recovery_request_available = true, recovery_complete_available = false,
                    continuation_available = false, execution_blocked_by_recovery = true,
                    tasks = new[] { new { task_id = "A_27183", status = "Running", attempt_count = 1 } } });
                RecoveryTests.Assert(recover.IsEnabled && !complete.IsEnabled && !continuation.IsEnabled && !execute.IsEnabled && !renew.IsEnabled,
                    "expired consumed attempt offers collection only, never ordinary execution");
                Observe(new { status = "Rendering", approval_status = "Approved", approval_id = "expired-render",
                    recovery_request_available = true, recovery_complete_available = true,
                    recovery_approval_status = "Approved", recovery_history_kind = "legacy_status_outputs",
                    recovery_approval_id = "synthetic-recovery", execution_blocked_by_recovery = true,
                    tasks = new[] { new { task_id = "A_27183", status = "Running", attempt_count = 1 } } });
                RecoveryTests.Assert(complete.IsEnabled && !execute.IsEnabled && !continuation.IsEnabled,
                    "approved recovery can settle but cannot render");
                var status = (System.Windows.Controls.TextBlock)page.FindName("ResearchStatus");
                RecoveryTests.Assert(status.Text.Contains("legacy_status_outputs", StringComparison.Ordinal),
                    "legacy evidence limitation remains visible");
                Observe(new { status = "NeedsHuman", approval_status = "Approved", approval_id = "expired-render",
                    approval_expired = true, continuation_available = true, execution_blocked_by_recovery = true,
                    tasks = new[] { new { task_id = "A_27183", status = "Succeeded", attempt_count = 1,
                        recovery_provenance = "OWNER_ACCEPTED_LEGACY_EVIDENCE" } } });
                RecoveryTests.Assert(!recover.IsEnabled && !complete.IsEnabled && continuation.IsEnabled && !execute.IsEnabled,
                    "settled recovery only offers a new remaining-task approval");
                RecoveryTests.Assert(status.Text.Contains("OWNER_ACCEPTED_LEGACY_EVIDENCE", StringComparison.Ordinal),
                    "accepted incomplete provenance must remain visible after settlement");
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure is not null) throw new InvalidOperationException("KEYFRAME_WPF_ENTRY_MISSING", failure);
        return Task.CompletedTask;
    }
}
