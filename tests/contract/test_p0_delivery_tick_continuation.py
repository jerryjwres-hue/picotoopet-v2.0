"""The shipping observation seam runs before a GPU-only branch can exit the tick."""

from pathlib import Path


def test_completed_delivery_runs_before_pending_or_ltx_dispatch():
    root = Path(__file__).resolve().parents[2]
    text = (root / "windows/desktop/src/PicotooPet.Desktop/Services/P0MediaWorkerHost.cs").read_text(encoding="utf-8")
    assert "await CompletedGoalDeliveryPoll.RunAsync(" in text, (
        "the shipping worker lacks the independent completed-only observation pass"
    )
    observe = text.index("await CompletedGoalDeliveryPoll.RunAsync(")
    assert observe < text.index("if (pending.HasPending)")
    assert observe < text.index("P0ThreeShotAcceptanceGate.SelectLtxAsync(")


def test_visible_older_job_and_c011_can_read_exact_job_outside_recent_listing():
    services = Path(__file__).resolve().parents[2] / "windows/desktop/src/PicotooPet.Desktop/Services"
    poll = (services / "CompletedGoalDeliveryPoll.cs").read_text(encoding="utf-8")
    authority = (services / "C011QaDeliveryAuthority.cs").read_text(encoding="utf-8")
    assert "await readExactJob(jobId, ct)" in poll, "the old visible Goal must use an exact-job fallback"
    assert "session.GetProductionJobAsync(jobId, ct)" in authority, "C011 must not reintroduce the recent limit"
    assert "session.GetProductionJobsAsync(ct)" not in authority


def test_retryable_discovery_failure_keeps_the_existing_pending_path():
    services = Path(__file__).resolve().parents[2] / "windows/desktop/src/PicotooPet.Desktop/Services"
    poll = (services / "CompletedGoalDeliveryPoll.cs").read_text(encoding="utf-8")
    assert "pending.HasPending && IsRetryableDiscoveryError(error)" in poll


if __name__ == "__main__":
    test_completed_delivery_runs_before_pending_or_ltx_dispatch()
    test_visible_older_job_and_c011_can_read_exact_job_outside_recent_listing()
    test_retryable_discovery_failure_keeps_the_existing_pending_path()
