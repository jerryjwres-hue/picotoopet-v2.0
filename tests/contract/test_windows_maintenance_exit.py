"""Release invariants for the opt-in local-only native maintenance verb."""

import unittest
from pathlib import Path

BASE = Path(__file__).resolve().parents[2] / "windows/desktop"
APP = BASE / "src/PicotooPet.Desktop"


class MaintenanceExit(unittest.TestCase):
    def test_single_headless_dispatch_precedes_broker_and_wpf(self):
        src = (APP / "Program.cs").read_text(encoding="utf-8")
        self.assertIn("MaintenanceExitCommand.Mode", src)
        self.assertLess(src.index("MaintenanceExitCommand.Mode"), src.index("MockProviderChild"))

    def test_installer_opt_in_requires_explicit_decision(self):
        src = (BASE / "release/Install-Phase2Prebuilt.ps1").read_text(encoding="utf-8-sig")
        self.assertIn("[switch]$EnableUnattendedMaintenanceExit", src)
        self.assertIn("[switch]$DisableUnattendedMaintenanceExit", src)
        self.assertIn("maintenance-exit-policy.v1", src)
        rollback = (BASE / "release/Rollback-Phase2Prebuilt.ps1").read_text(encoding="utf-8-sig")
        self.assertNotIn("maintenance-exit-policy.v1", rollback)
        self.assertLess(src.index("if ($PreflightOnly)"), src.index("maintenance-exit-policy.v1"))
        self.assertIn("P0_PREVIEW_ACTIVE_GPU_WORKER_NO_FORCE_KILL", src)
        gate = "MAINTENANCE_EXIT_REQUIRES_STRICT_PREVIEW"
        self.assertIn(gate, src)
        self.assertLess(src.index(gate), src.rindex("Invoke-ActivationCheck"))
        self.assertIn("MAINTENANCE_EXIT_POLICY_REQUIRES_ACTIVATION_SELF_TEST", src)
        self.assertIn("[string]$previousCurrent.version -ne $versionId", src)

    def test_explicit_stop_rechecked_before_both_existing_recovery_dispatches(self):
        src = (APP / "Services/P0MediaWorkerHost.cs").read_text(encoding="utf-8")
        for dispatch in ("await LtxProductionExecutor.RecoverAsync", "_ = await executor.RunAsync(resumeJobId"):
            prefix = src.split(dispatch, 1)[0]
            self.assertTrue(prefix.rstrip().endswith("if (stopSignal.WaitOne(0)) break;"))

    def test_security_boundary_no_network_or_arbitrary_command_execution(self):
        path = APP / "Services/MaintenanceExitCommand.cs"
        self.assertTrue(path.exists(), "missing app-owned local IPC")
        src = path.read_text(encoding="utf-8")
        for required in (
            "WellKnownSidType.NetworkSid",
            "GetNamedPipeClientSessionId",
            "pipe.GetAccessControl().GetOwner",
            "!expectedOwner.Equals(actualOwner)",
            "PipeOptions.FirstPipeInstance",
            "TimeSpan.FromSeconds",
            "DeliveryReceipt",
        ):
            self.assertIn(required, src)
        for forbidden in (
            "Process.Start(",
            ".Kill(",
            "ConnectAsync(server",
            "TcpListener",
            "WaitForPipeDrain",
        ):
            self.assertNotIn(forbidden, src)
