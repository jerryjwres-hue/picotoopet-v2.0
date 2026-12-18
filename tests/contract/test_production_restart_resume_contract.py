import re
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SERVICE = ROOT / "src/picotoopet_core/production/service.py"
EXECUTOR = ROOT / "windows/desktop/src/PicotooPet.Desktop/Services/ProductionExecutionService.cs"


def test_core_claim_derives_unfinished_only_resume_plan() -> None:
    # ── Core owns the durable snapshot and filters Succeeded shots centrally ─
    source = SERVICE.read_text(encoding="utf-8")
    assert "snapshots = {task.production_task_id: task for task in claim.tasks}" in source
    assert "if snapshot.status is ProductionTaskStatus.SUCCEEDED" in source
    assert 'claim.plan.model_copy(update={"tasks": resume_tasks})' in source
    assert 'claim.model_copy(update={"plan": resume_plan})' in source


def test_windows_executes_only_the_claim_resume_plan() -> None:
    # ── Windows must not fall back to full task snapshots for render selection ─
    source = EXECUTOR.read_text(encoding="utf-8")
    assert "foreach (var task in claim.Plan.Tasks.OrderBy(item => item.Order))" in source
    assert "foreach (var task in claim.Tasks" not in source


def test_finished_package_finalization_is_not_blocked_by_gpu_hold() -> None:
    # Same real reconciliation first; GPU uncertainty still blocks ALL fresh GPU dispatch.
    host = EXECUTOR.with_name("P0MediaWorkerHost.cs").read_text(encoding="utf-8")
    start = host.index("var poll = await CompletedGoalDeliveryPoll.RunAsync")
    pending = host.index("if (pending.HasPending)", start)
    observe = host.index("session.FinalVideoDelivery.Observe", start)
    allow = host.index("P0ThreeShotAcceptanceGate.AllowsJobAsync(", pending)
    execute = host.index("await executor.RunAsync(jobId", allow)
    assert start < observe < pending < allow < execute
    assert "pendingRecovery.ReconcileAsync" in host[start:observe]
    assert "journal.Pending(pruneSettled: false)" in host[start:observe]
    assert "if (poll is null) break;" in host[observe:pending]
    assert "P0ThreeShotAcceptanceGate.SelectLtxAsync" in host[pending:execute]


def test_hidden_autonomous_goal_ready_package_uses_only_existing_cpu_delivery() -> None:
    source = EXECUTOR.with_name("CompletedGoalDeliveryPoll.cs").read_text(encoding="utf-8")
    reconcile = source.index("await reconcile(caller)")
    checked = source.index("readPending().Select", reconcile)
    observe = source.index("observe(goalId, continuation)", checked)
    guarded = source[checked:observe]
    for requirement in (
        'job.Status == "production_ready"',
        "excluded.Contains(job.ProductionJobId)",
        "CanonicalGoalId(job.ProjectKey)",
        "await readContinuation(goalId, ct)",
        "completed.ProductionJobId != jobId",
        'continuation?.ProductionStatus != "production_ready"',
        "await readPackage(completed.ProductionJobId, ct)",
        'package.QualityOutcome != "PASS"',
        "package.PlanDigest != completed.PlanDigest",
        "if (Stopping()) return null;",
    ):
        assert requirement in guarded
    for requirement in ('"autonomous-goal:"', '"goal-"', 'Guid.TryParseExact(id, "D"'):
        assert requirement in source[observe:]
    for forbidden in ("executor.RunAsync", "ClaimProductionJobAsync", "ComfyProductionClient"):
        assert forbidden not in source


def test_headless_postproduction_failure_has_redacted_diagnostic() -> None:
    # ── No new log of user-authored text or authentication secrets.
    coordinator = (ROOT / "windows/desktop/src/PicotooPet.Desktop/Services/PostProductionDeliveryCoordinator.cs").read_text(encoding="utf-8")
    session = (ROOT / "windows/desktop/src/PicotooPet.Desktop/Services/ControlCenterSession.cs").read_text(encoding="utf-8")
    assert "failureReporter: session.LogPostProductionFailure" in coordinator
    assert coordinator.count("_failureReporter?.Invoke(goalId, jobId, stage, error)") == 2
    assert "P0_POSTPRODUCTION_FAILED" in session
    assert '"UNCLASSIFIED"' in session


def test_headless_postproduction_reports_typed_api_status_by_stage_and_retries_5xx_only() -> None:
    # ── 500 retry is CPU-only and cannot loosen the upstream exact GPU HOLD gate.
    # ── The authenticated HTTP response body and user-authored text never enter logs.
    coordinator = (ROOT / "windows/desktop/src/PicotooPet.Desktop/Services/PostProductionDeliveryCoordinator.cs").read_text(encoding="utf-8")
    session = (ROOT / "windows/desktop/src/PicotooPet.Desktop/Services/ControlCenterSession.cs").read_text(encoding="utf-8")
    for stage in ("PLAN_FETCH", "PLAN_VALIDATE", "C004_ASSEMBLE",
                  "NARRATION_SYNTHESIZE", "OVERLAY_RENDER", "C009_MASTER",
                  "C011_AUTHORITY", "C011_VERIFY", "C011_PERSIST"):
        assert f'stage = "{stage}"' in coordinator
    assert coordinator.count("_failureReporter?.Invoke(goalId, jobId, stage, error)") == 2
    assert "api.StatusCode is 408 or 429 or >= 500 and <= 599" in coordinator
    assert "api?.Code ?? error.Message" in session
    assert "api?.StatusCode ?? 0" in session
    assert "http_status={status} code={code}" in session
    assert "stage={stage} exception_type=" in session


def test_explicit_exit_after_live_admission_stops_new_goal_dispatch() -> None:
    """A signal arriving during either async lookup must not be lost before launch."""
    host = ROOT / "windows/desktop/src/PicotooPet.Desktop/Services/P0MediaWorkerHost.cs"
    source = host.read_text(encoding="utf-8")
    start = source.index("foreach (var goal in goals)")
    allow = source.index("P0ThreeShotAcceptanceGate.AllowsJobAsync(", start)
    execute = source.index("await executor.RunAsync(jobId", allow)
    gated = source[allow:execute]
    guard = re.search(
        r"if\s*\(stopSignal\.WaitOne\(0\)\)\s*\{\s*explicitStop\s*=\s*true;\s*break;\s*\}",
        gated,
    )
    assert guard is not None
    assert "await " not in gated[guard.end():]
