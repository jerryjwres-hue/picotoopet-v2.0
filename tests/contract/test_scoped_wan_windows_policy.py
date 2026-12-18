"""Portable regression on shipping entrypoints; native tests exercise real file locking."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2] / "windows/desktop/src"
D = ROOT / "PicotooPet.Desktop"
C = ROOT / "PicotooPet.Desktop.Core"


def test_once_and_standing_use_separate_admission_urls():
    text = (C / "Networking/MacCoreClient.Production.cs").read_text(encoding="utf-8")
    assert "delegated-wan-admission" in text
    assert "scoped-wan-admission" in text
    assert "GetScopedWanAdmissionAsync" in text


def test_same_exe_operation_is_explicit_and_routes_before_wpf():
    program = (D / "Program.cs").read_text(encoding="utf-8")
    for command in ("--p0-enable-scoped-wan", "--p0-disable-scoped-wan"):
        assert program.index(command) < program.index("new App()")
    config = (D / "Services/DelegatedWanConfigurationCommand.cs").read_text(encoding="utf-8")
    assert "EnableScopedWanAtPathAsync" in config
    assert "DisableScopedWanAtPath" in config


def test_claim_and_new_post_recheck_scoped_expiry_at_use():
    execution = (D / "Services/ProductionExecutionService.cs").read_text(encoding="utf-8")
    claim = execution[execution.index("using var claimPermit"):]
    assert claim.index("RequireCurrentScopedPermit(claimPermit)") < claim.index("ShippingReferences.ClaimAsync(")
    post = execution[execution.index("using var permit = claim.Plan.SchemaVersion"):]
    assert post.index("RequireCurrentScopedPermit(permit)") < post.index("MarkProductionAttemptAsync(")
    final = post[post.index("var current = await _session.MarkProductionAttemptAsync"):post.index("promptId = await _comfy.SubmitPromptAsync")]
    assert final.count("RequireCurrentScopedPermit(permit);") == 2
    assert final.rindex("RequireCurrentScopedPermit(permit);") > final.rindex("_journal.Save(state);")


def test_single_production_marker_is_signing_input_only_from_scoped_permit():
    code = (D / "Services/ProductionReference/CoreWorkerChallengeClient.cs").read_text(encoding="utf-8")
    start = code.index("internal async Task<ProductionClaimRecord> ClaimPreparedAsync")
    scope = code[start:code.index("Explicit LTX reservation", start)]
    assert scope.index("RequireCurrentScopedPermit(permit)") < scope.index('PostAsync(route + "/worker-challenge"')
    assert scope.index("IsScopedWanPermit(permit)") < scope.index('witness["schema_version"] = WorkerWitnessEncoding.ScopedWanSchema')
    assert scope.index('witness["schema_version"] = WorkerWitnessEncoding.ScopedWanSchema') < scope.index("SignMeasuredUnderLockAsync")
    assert scope.rindex("RequireCurrentScopedPermit(permit)") < scope.index("ClaimProductionJobWithWorkerWitnessAsync")


if __name__ == "__main__":
    test_once_and_standing_use_separate_admission_urls()
    test_same_exe_operation_is_explicit_and_routes_before_wpf()
    test_claim_and_new_post_recheck_scoped_expiry_at_use()
    test_single_production_marker_is_signing_input_only_from_scoped_permit()
