"""Approved B: real disposable Ed25519/SQLite/HTTP admission, no live host/GPU.

Operator trust is explicitly seeded only in runner fixtures. These tests do not
claim hardware attestation or authorize enrollment on an owner's machine.
"""
from __future__ import annotations

import hashlib
import json
import sys
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace
from pathlib import Path
from uuid import uuid4

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from picotoopet_core.api.errors import install_error_handlers
from picotoopet_core.api.routes import production
from picotoopet_core.production.operator_trusted_host import prepared_journal_digest
from picotoopet_core.production.versioned_plan import WorkerWitnessV11
from picotoopet_core.production.versioned_plan import ProductionJobCreateV11Request
from picotoopet_core.security.auth import require_auth
from picotoopet_core.security import worker_pairing
from test_reference_registration_api import state as reference_state
from test_v11_paired_worker_nonce import paired, signed
from test_reference_registration_api import PACKAGE, _v11_service, payload as batch_payload
from picotoopet_core.production.reference_registration import ReferenceBatchRequestV1

# Reuse the sealed-v2 integration fixture and scripted provider transport; no
# provider/live host calls. This focused file also runs without collecting that
# fixture's original directory/conftest.
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "creative"))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "creative_quality_2026"))
from test_v2_reference_i2v_bridge import case as sealed_case  # noqa: E402


MODEL = "OPERATOR_TRUSTED_PRIVATE_HOST_V1"


@pytest.fixture()
def pilot(paired):
    db, _, service, job, plan, _, _, key_id, _ = paired
    # On the frozen RED source there is no policy column yet: still exercise
    # the actual HTTP request so the primary RED is 422 versus required 200.
    columns = {row["name"] for row in db.fetchall("PRAGMA table_info(production_worker_keys)")}
    if "trust_model" in columns:
        db.execute("UPDATE production_worker_keys SET trust_model=? WHERE key_id=?", (MODEL, key_id))
    app = FastAPI()
    install_error_handlers(app)
    app.include_router(production.router, prefix="/api/v1")
    app.state.services = SimpleNamespace(production=service)
    app.dependency_overrides[require_auth] = lambda: None
    root = f"/api/v1/production/jobs/{job.production_job_id}"
    task = next(task for task in plan.tasks if task.reference_asset is not None)
    return SimpleNamespace(paired=paired, db=db, service=service, job=job, task=task,
                           root=root, task_root=f"{root}/tasks/{task.production_task_id}", app=app)


def claim(client, p, witness=None):
    proof = witness or signed(p.paired)
    return client.post(f"{p.root}/claim", json={
        "executor_id": proof.executor_id, "worker_witness": proof.model_dump(mode="json"),
    })


def admit(client, p):
    response = claim(client, p)
    assert response.status_code == 200, response.text
    body = response.json()
    assert body["plan"]["schema_version"] == "1.1"
    assert body["lease_token"]
    return {"executor_id": body["executor_id"], "lease_token": body["lease_token"]}


def result(p, lease):
    return {**lease, "comfy_prompt_id": "fake-prompt", "output_relpath": "PicotooPet/output/fake.webm",
            "output_sha256": "b" * 64, "output_bytes": 1024, "mime_type": "video/webm",
            "width": p.task.width, "height": p.task.height,
            "frame_count": p.task.frame_count, "fps": p.task.fps}


def facts(p):
    return [tuple(row) for row in p.db.fetchall("SELECT * FROM production_jobs")], [
        tuple(row) for row in p.db.fetchall("SELECT * FROM production_tasks")], [
        tuple(row) for row in p.db.fetchall("SELECT * FROM production_attempts")]


def test_operator_trusted_signed_claim_admits_exactly_one_real_lease(pilot):
    p = pilot
    proof = signed(p.paired)
    with TestClient(p.app) as client:
        preflight = client.post(f"{p.root}/witness/preflight", json=proof.model_dump(mode="json"))
        assert preflight.status_code == 409
        assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0
        response = claim(client, p, proof)
        assert response.status_code == 200, response.text
        body = response.json()
        row = p.db.fetchone("SELECT * FROM production_jobs WHERE production_job_id=?", (p.job.production_job_id,))
        assert row["lease_token_digest"] == hashlib.sha256(body["lease_token"].encode()).hexdigest()
        assert row["lease_executor_id"] == proof.executor_id
        assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 1
        original = facts(p)
        assert claim(client, p, proof).status_code == 409
        assert facts(p) == original


def test_legacy_claim_and_bearer_policy_selection_stay_denied(pilot):
    p = pilot
    with TestClient(p.app) as client:
        assert client.post(f"{p.root}/claim", json={"executor_id": "windows-same-exe-worker"}).status_code == 409
        proof = signed(p.paired)
        response = client.post(f"{p.root}/claim", json={
            "executor_id": proof.executor_id, "worker_witness": proof.model_dump(mode="json"),
            "trust_model": MODEL,
        })
        assert response.status_code == 422
    assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0


def test_existing_strict_key_cannot_authorize_b(paired):
    db, _, service, job, _, _, _, key_id, _ = paired
    columns = {row["name"] for row in db.fetchall("PRAGMA table_info(production_worker_keys)")}
    assert "trust_model" in columns
    assert db.fetchone("SELECT trust_model FROM production_worker_keys WHERE key_id=?", (key_id,))["trust_model"] != MODEL
    with pytest.raises(ValueError):
        service.claim(job.production_job_id, "windows-same-exe-worker", worker_witness=signed(paired))
    assert db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0


@pytest.mark.parametrize("change", [{"signature": "b" * 128}, {"nonce": "1" * 64},
    {"plan_digest": "0" * 64}, {"production_job_id": "wrong-job"},
    {"executor_id": "wrong-executor"}, {"journal_state": "UNCERTAIN"}])
def test_invalid_signed_claim_leaves_nonce_and_all_execution_facts_untouched(pilot, change):
    p = pilot
    proof = signed(p.paired)
    changed = proof.model_copy(update=change)
    if "signature" not in change:
        changed = changed.model_copy(update={"signature": p.paired[6].sign(changed.signed_payload()).hex()})
    original = facts(p)
    with TestClient(p.app) as client:
        response = claim(client, p, changed)
        assert response.status_code == 409, response.text
    assert facts(p) == original
    assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0


def test_claim_rollback_restores_nonce_if_lease_write_fails(pilot):
    p = pilot
    proof = signed(p.paired)
    original = facts(p)
    p.db.execute("CREATE TRIGGER fixture_abort_claim BEFORE UPDATE OF lease_token_digest ON production_jobs "
                 "WHEN NEW.lease_token_digest IS NOT NULL BEGIN SELECT RAISE(ABORT, 'fixture lease failure'); END")
    with TestClient(p.app, raise_server_exceptions=False) as client:
        assert claim(client, p, proof).status_code != 200
        assert facts(p) == original
        assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0
        p.db.execute("DROP TRIGGER fixture_abort_claim")
        assert claim(client, p, proof).status_code == 200


def test_concurrent_claims_redeem_once(pilot):
    p = pilot
    proof = signed(p.paired)
    with TestClient(p.app) as client:
        with ThreadPoolExecutor(max_workers=4) as pool:
            responses = list(pool.map(lambda _: claim(client, p, proof).status_code, range(4)))
    assert sorted(responses) == [200, 409, 409, 409]
    assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 1


@pytest.mark.parametrize("revoke", ["key", "approval", "lease"])
@pytest.mark.parametrize("operation", ["heartbeat", "reserve", "bind", "result", "failure"])
def test_each_mutation_requires_current_admitted_lease_active_key_and_approval(pilot, revoke, operation):
    p = pilot
    with TestClient(p.app) as client:
        lease = admit(client, p)
        if operation in {"bind", "result", "failure"}:
            assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 200
        if operation in {"result", "failure"}:
            assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": "fake-prompt"}).status_code == 200
        if revoke == "key":
            p.db.execute("UPDATE production_worker_keys SET revoked_at=?", (datetime.now(UTC).isoformat(),))
        elif revoke == "approval":
            approval = p.paired[5]
            p.paired[1].revoke(approval.approval_id, request_digest=approval.approval_request_digest,
                               reason="runner fixture revoke")
        else:
            # Rotate to a syntactically valid, manually planted legacy lease.
            lease["lease_token"] = "planted-legacy-token-for-test"
            p.db.execute("UPDATE production_jobs SET lease_token_digest=? WHERE production_job_id=?",
                         (hashlib.sha256(lease["lease_token"].encode()).hexdigest(), p.job.production_job_id))
        original = facts(p)
        path, payload = {
            "heartbeat": (f"{p.root}/heartbeat", lease),
            "reserve": (f"{p.task_root}/attempt", {**lease, "comfy_prompt_id": None}),
            "bind": (f"{p.task_root}/attempt", {**lease, "comfy_prompt_id": "fake-prompt"}),
            "result": (f"{p.task_root}/result", result(p, lease)),
            "failure": (f"{p.task_root}/failure", {**lease, "comfy_prompt_id": "fake-prompt", "failure_code": "FIXTURE_FAILURE"}),
        }[operation]
        response = client.post(path, json=payload)
        assert response.status_code == 409, response.text
        assert facts(p) == original


def test_mutation_guards_and_actual_writes_share_immediate_transaction(pilot, monkeypatch):
    p = pilot
    guarded = p.service.repository._require_lease
    checks = []

    def require_locked(*args, **kwargs):
        assert p.db.connection.in_transaction, "lease check outside mutation transaction"
        checks.append(True)
        return guarded(*args, **kwargs)

    with TestClient(p.app) as client:
        lease = admit(client, p)
        monkeypatch.setattr(p.service.repository, "_require_lease", require_locked)
        assert client.post(f"{p.root}/heartbeat", json=lease).status_code == 200
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 200
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": "fake-prompt"}).status_code == 200
        assert client.post(f"{p.task_root}/failure", json={**lease, "comfy_prompt_id": "fake-prompt", "failure_code": "FIXTURE_FAILURE"}).status_code == 200
    assert len(checks) >= 4


def test_http_v11_reservation_and_binding_preserve_full_frozen_task(pilot):
    # 01. Real FastAPI serialization, not repository-only or mocked HTTP.
    p = pilot
    with TestClient(p.app) as client:
        lease = admit(client, p)
        for prompt in (None, None, "fake-prompt"):
            response = client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": prompt})
            assert response.status_code == 200, response.text
            assert response.json()["task_plan"] == p.task.model_dump(mode="json")
            assert response.json()["attempt_count"] == 1
        response = client.post(f"{p.task_root}/result", json=result(p, lease))
        assert response.status_code == 200, response.text
        assert response.json()["task_plan"] == p.task.model_dump(mode="json")


@pytest.mark.parametrize("reserved", [False, True])
def test_signed_prepared_recovery_reuses_same_first_attempt(pilot, reserved):
    p = pilot
    with TestClient(p.app) as client:
        original = signed(p.paired)
        response = claim(client, p, original)
        assert response.status_code == 200, response.text
        lease = {"executor_id": original.executor_id, "lease_token": response.json()["lease_token"]}
        if reserved:
            assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 200
        p.db.execute("UPDATE production_jobs SET lease_expires_at=?",
                     ((datetime.now(UTC) - timedelta(seconds=1)).isoformat(),))
        previous = facts(p)
        request = {"worker_key_id": original.worker_key_id, "executor_id": original.executor_id,
                   "plan_digest": original.plan_digest}
        response = client.post(f"{p.root}/worker-challenge", json={**request, "prepared_recovery": True})
        assert response.status_code == 200, response.text
        nonce = response.json()["nonce"]
        ref = next(item for item in original.references if item.production_task_id == p.task.production_task_id)
        digest = prepared_journal_digest(p.job.production_job_id, p.task.production_task_id,
                                         p.job.plan_digest, ref.graph_digest)
        # 02. A valid signature with the wrong journal cannot consume the nonce.
        wrong = signed(p.paired, nonce=nonce, journal_state="PREPARED_NO_POST",
                       journal_generation=1, journal_digest="0" * 64)
        assert claim(client, p, wrong).status_code == 409
        assert facts(p) == previous
        proof = signed(p.paired, nonce=nonce, journal_state="PREPARED_NO_POST",
                       journal_generation=1, journal_digest=digest)
        recovered = claim(client, p, proof)
        assert recovered.status_code == 200, recovered.text
        assert facts(p)[2] == previous[2]  # same attempt row, no reset or replacement
        assert recovered.json()["lease_token"] != lease["lease_token"]
        assert claim(client, p, proof).status_code == 409
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 409
        new_lease = {"executor_id": original.executor_id, "lease_token": recovered.json()["lease_token"]}
        for _ in range(2):
            again = client.post(f"{p.task_root}/attempt", json={**new_lease, "comfy_prompt_id": None})
            assert again.status_code == 200, again.text
            assert again.json()["attempt_count"] == 1
            assert again.json()["task_plan"] == p.task.model_dump(mode="json")
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1


def test_prepared_recovery_never_admits_bound_prompt(pilot):
    p = pilot
    with TestClient(p.app) as client:
        lease = admit(client, p)
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 200
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": "already-posted"}).status_code == 200
        p.db.execute("UPDATE production_jobs SET lease_expires_at=?",
                     ((datetime.now(UTC) - timedelta(seconds=1)).isoformat(),))
        previous = facts(p)
        response = client.post(f"{p.root}/worker-challenge", json={
            "worker_key_id": p.paired[7], "executor_id": lease["executor_id"],
            "plan_digest": p.job.plan_digest, "prepared_recovery": True,
        })
        assert response.status_code == 409
        assert facts(p) == previous


def test_restart_with_unresolved_attempt_cannot_claim_or_allocate_new_attempt(pilot):
    p = pilot
    with TestClient(p.app) as client:
        lease = admit(client, p)
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 200
        p.db.execute("UPDATE production_jobs SET lease_expires_at=?", ((datetime.now(UTC) - timedelta(seconds=1)).isoformat(),))
        p.db.close()
        p.db.open()
        p.db.apply_migrations()
        original = facts(p)
        assert client.post(f"{p.root}/claim", json={"executor_id": lease["executor_id"]}).status_code == 409
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 409
        assert facts(p) == original
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1


def test_admitted_result_commit_uses_locked_guard_and_keeps_original_attempt(pilot, monkeypatch):
    p = pilot
    guarded = p.service.repository._require_lease
    checked = []

    def require_locked(*args, **kwargs):
        assert p.db.connection.in_transaction
        checked.append(True)
        return guarded(*args, **kwargs)

    with TestClient(p.app) as client:
        lease = admit(client, p)
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": None}).status_code == 200
        assert client.post(f"{p.task_root}/attempt", json={**lease, "comfy_prompt_id": "fake-prompt"}).status_code == 200
        monkeypatch.setattr(p.service.repository, "_require_lease", require_locked)
        response = client.post(f"{p.task_root}/result", json=result(p, lease))
        assert response.status_code == 200, response.text
        assert response.json()["status"] == "Succeeded"
        assert response.json()["attempt_count"] == 1
        assert checked
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1


@pytest.mark.parametrize("mutation", ["key", "approval", "attempt", "task", "plan"])
def test_claim_reaudits_facts_changed_after_challenge_without_consuming_nonce(pilot, mutation):
    p = pilot
    proof = signed(p.paired)
    if mutation == "key":
        p.db.execute("UPDATE production_worker_keys SET revoked_at=?", (datetime.now(UTC).isoformat(),))
    elif mutation == "approval":
        approval = p.paired[5]
        p.paired[1].revoke(approval.approval_id, request_digest=approval.approval_request_digest,
                           reason="runner fixture revoke before Claim")
    elif mutation == "attempt":
        p.db.execute("UPDATE production_tasks SET attempt_count=1 WHERE production_task_id=?",
                     (p.task.production_task_id,))
    elif mutation == "task":
        p.db.execute("UPDATE production_tasks SET status='Cancelled' WHERE production_task_id=?",
                     (p.task.production_task_id,))
    else:
        p.db.execute("UPDATE production_jobs SET plan_digest=? WHERE production_job_id=?",
                     ("0" * 64, p.job.production_job_id))
    original = facts(p)
    with TestClient(p.app) as client:
        response = claim(client, p, proof)
        assert response.status_code == 409, response.text
    assert facts(p) == original
    assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0


def test_explicit_local_console_b_enrollment_pins_policy_and_default_stays_strict(paired, monkeypatch):
    from cryptography.hazmat.primitives import serialization
    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

    db, _, _, _, _, _, _, _, trust = paired
    # Only mock OS console interaction; persistence and cryptographic identities
    # remain real. No owner device or live enrollment is touched.
    monkeypatch.setattr(worker_pairing, "_require_local_console", lambda _: "RUNNER_FIXTURE_ONLY")
    monkeypatch.setattr("builtins.input", lambda prompt: prompt.split("[")[1].split("]")[0])
    for executor, policy in [("fixture-b", MODEL), ("fixture-strict", None)]:
        public = Ed25519PrivateKey.generate().public_key().public_bytes(
            serialization.Encoding.Raw, serialization.PublicFormat.Raw).hex()
        options = {} if policy is None else {"trust_model": policy}
        key_id = trust.enroll_from_local_console(executor, public, **options)
        row = db.fetchone("SELECT * FROM production_worker_keys WHERE key_id=?", (key_id,))
        assert (row["trust_model"] == MODEL) is (policy is not None)
    db.apply_migrations()
    db.apply_migrations()
    assert db.scalar("SELECT MAX(version) FROM schema_migrations") == 24


def test_additive_upgrade_keeps_existing_keys_strict_and_challenge_unadmitted(paired):
    db, _, _, job, _, _, _, key_id, trust = paired
    nonce = trust.issue_challenge(key_id, job.production_job_id, "windows-same-exe-worker", job.plan_digest)
    # Recreate the actual frozen pre-B column layout without dropping any key,
    # nonce or fact. SQLite on the native runner supports DROP COLUMN.
    db.execute("DROP INDEX IF EXISTS idx_worker_challenge_admitted_lease")
    db.execute("ALTER TABLE production_worker_keys DROP COLUMN trust_model")
    for column in ("admitted_lease_token_digest", "admitted_witness_sha256", "admitted_witness_json"):
        db.execute(f"ALTER TABLE production_worker_challenges DROP COLUMN {column}")
    db.apply_migrations()
    db.apply_migrations()
    assert db.scalar("SELECT COUNT(*) FROM production_worker_keys") == 1
    key = db.fetchone("SELECT * FROM production_worker_keys WHERE key_id=?", (key_id,))
    assert key["trust_model"] != MODEL
    challenge = db.fetchone("SELECT * FROM production_worker_challenges WHERE nonce_digest=?",
                           (hashlib.sha256(nonce.encode()).hexdigest(),))
    assert challenge["consumed_at"] is None
    assert challenge["admitted_lease_token_digest"] is None
    assert challenge["admitted_witness_json"] is None


def test_durable_admission_survives_reopen_but_spent_witness_cannot_rotate_lease(pilot):
    p = pilot
    proof = signed(p.paired)
    with TestClient(p.app) as client:
        response = claim(client, p, proof)
        assert response.status_code == 200, response.text
        lease = {key: response.json()[key] for key in ("executor_id", "lease_token")}
        p.db.close()
        p.db.open()
        p.db.apply_migrations()
        assert client.post(f"{p.root}/heartbeat", json=lease).status_code == 200
        original = facts(p)
        assert claim(client, p, proof).status_code == 409
        assert facts(p) == original


def test_repository_direct_claim_cannot_skip_frozen_approval_or_strict_policy(pilot):
    p = pilot
    proof = signed(p.paired)
    p.db.execute("UPDATE production_worker_keys SET trust_model='STRICT_UNVERIFIED'")
    original = facts(p)
    with pytest.raises(ValueError):
        p.service.repository.claim_job(p.job.production_job_id, proof.executor_id,
                                      worker_witness=proof)
    assert facts(p) == original
    assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0


def test_concurrent_b_claims_for_different_jobs_allow_one_active_executor_lease(pilot):
    p = pilot
    first = signed(p.paired)
    other = p.service.create_job_v11(ProductionJobCreateV11Request(
        creative_package_id=p.job.creative_package_id, idempotency_key="other-b-job",
        approved_reference_ids=[p.paired[5].approval_id]))
    other_case = (*p.paired[:3], other, p.service.get_plan(other.production_job_id), *p.paired[5:])
    second = signed(other_case)
    with TestClient(p.app) as client:
        def post(proof):
            return client.post(f"/api/v1/production/jobs/{proof.production_job_id}/claim", json={
                "executor_id": proof.executor_id, "worker_witness": proof.model_dump(mode="json")}).status_code
        with ThreadPoolExecutor(max_workers=2) as pool:
            statuses = list(pool.map(post, [first, second]))
    assert sorted(statuses) == [200, 409]
    assert p.db.scalar("SELECT COUNT(*) FROM production_jobs WHERE lease_token_digest IS NOT NULL") == 1
    assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 1


def test_pilot_first_shot_creates_new_frozen_four_second_plan_from_one_image(sealed_case):
    c = sealed_case
    before = c.stored_package()
    existing = c.service.create_job_v11(c.request([c.approval(c.shots)], key="full-existing"))
    frozen = c.service.get_plan(existing.production_job_id).model_dump(mode="json")
    approval = c.approval(c.shots[:1])
    app = FastAPI()
    install_error_handlers(app)
    app.include_router(production.router, prefix="/api/v1")
    app.state.services = SimpleNamespace(production=c.service)
    app.dependency_overrides[require_auth] = lambda: None
    request = {"creative_package_id": c.package.creative_package_id,
               "idempotency_key": "first-four-second-pilot", "approved_reference_ids": [approval],
               "pilot_first_shot": True}
    with TestClient(app) as client:
        response = client.post("/api/v1/production/jobs/v1.1", json=request)
        assert response.status_code == 200, response.text
        job_id = response.json()["production_job_id"]
        plan = client.get(f"/api/v1/production/jobs/{job_id}/plan").json()
        assert job_id != existing.production_job_id
        assert len(plan["tasks"]) == 1
        task = plan["tasks"][0]
        assert (task["shot_id"], task["order"], task["render_intent"]) == (c.shots[0], 1, "IMAGE_TO_VIDEO")
        assert (task["frame_count"], task["fps"], task["target_duration_ms"]) == (97, 24, 4000)
        assert plan["target_runtime_ms"] == 4000
        assert task["reference_asset"]["approval_id"] == approval
        assert client.post("/api/v1/production/jobs/v1.1", json=request).json()["production_job_id"] == job_id
        toggle = client.post("/api/v1/production/jobs/v1.1", json={**request, "pilot_first_shot": False})
        assert toggle.status_code == 409
    assert c.stored_package() == before
    assert c.service.get_plan(existing.production_job_id).model_dump(mode="json") == frozen
    assert len(frozen["tasks"]) == 3


@pytest.mark.parametrize("shots", ["second", "extra", "all"])
def test_pilot_first_shot_rejects_nonfirst_or_extra_image_grants(sealed_case, shots):
    c = sealed_case
    selected = {"second": c.shots[1:2], "extra": c.shots[:2], "all": c.shots}[shots]
    approval = c.approval(selected)
    request = ProductionJobCreateV11Request.model_validate({
        "creative_package_id": c.package.creative_package_id, "idempotency_key": f"bad-selector-{shots}",
        "approved_reference_ids": [approval], "pilot_first_shot": True})
    before = c.stored_package()
    with pytest.raises(ValueError):
        c.service.create_job_v11(request)
    assert c.counts() == (0, 0)
    assert c.stored_package() == before


def test_pilot_first_shot_checks_entire_sealed_bible_even_for_unselected_shots(sealed_case):
    c = sealed_case
    approval = c.approval(c.shots[:1])
    before = json.loads(c.stored_package()[1])
    before["stage_results"]["shot_plan.v1"]["shots"][1]["action"] = "tampered unselected action"
    c.rt.database.execute("UPDATE creative_packages SET manifest_json=? WHERE creative_package_id=?",
                         (json.dumps(before), c.package.creative_package_id))
    request = ProductionJobCreateV11Request.model_validate({
        "creative_package_id": c.package.creative_package_id, "idempotency_key": "tampered-pilot",
        "approved_reference_ids": [approval], "pilot_first_shot": True})
    with pytest.raises(ValueError, match="PRODUCTION_V11_BRIDGE_PACKAGE_NOT_SEALED_V2"):
        c.service.create_job_v11(request)
    assert c.counts() == (0, 0)


@pytest.fixture()
def legitimate_one_shot(reference_state):
    db, registration, approvals, store, _ = reference_state
    row = db.fetchone("SELECT * FROM creative_packages WHERE creative_package_id=?", (PACKAGE,))
    manifest = json.loads(row["manifest_json"])
    package_id = str(uuid4())
    manifest["creative_package_id"] = package_id
    stages = manifest["stage_results"]
    script = stages["script.v1"]
    script["beats"] = script["beats"][:1]
    script["target_duration_seconds"] = 3
    script["cta_beat_id"] = script["beats"][0]["beat_id"]
    stages["shot_plan.v1"]["shots"] = stages["shot_plan.v1"]["shots"][:1]
    location, digest = store.write_creative_package(package_id, manifest)
    # This is a new one-shot fixture artifact, before any consent/production
    # facts. Keep the original on-disk artifact immutable.
    db.execute("UPDATE creative_packages SET creative_package_id=?,package_digest=?,"
               "package_relpath=?,manifest_json=? WHERE creative_package_id=?",
               (package_id, digest, location, json.dumps(manifest), PACKAGE))
    body = batch_payload(digest)
    body["creative_package_id"] = package_id
    body["selected_references"] = body["selected_references"][:1]
    batch = registration.register(ReferenceBatchRequestV1.model_validate(body),
                                  idempotency_key="one-shot-real-registration")
    approvals.decide_for_control_center(
        approval_id=batch.approval_id, decision="approve", request_digest=batch.approval_request_digest,
        idempotency_key="one-shot-fixture-decision", resolved_by="RUNNER_FIXTURE_ONLY", reason="test consent")
    return _v11_service(reference_state), ProductionJobCreateV11Request(
        creative_package_id=package_id, idempotency_key="legitimate-one-shot-full-mode",
        approved_reference_ids=[batch.approval_id])


def test_nonpilot_one_shot_v11_replays_without_inventing_pilot_mode(legitimate_one_shot):
    service, request = legitimate_one_shot
    job = service.create_job_v11(request)
    assert len(service.get_plan(job.production_job_id).tasks) == 1
    assert request.pilot_first_shot is False
    assert service.create_job_v11(request).production_job_id == job.production_job_id


def test_pilot_true_cannot_reuse_unsealed_one_shot_to_bypass_pilot_validation(legitimate_one_shot):
    service, request = legitimate_one_shot
    job = service.create_job_v11(request)
    before = service.get_plan(job.production_job_id).model_dump(mode="json")
    with pytest.raises(ValueError, match="PRODUCTION_V11_BRIDGE_PACKAGE_NOT_SEALED_V2"):
        service.create_job_v11(request.model_copy(update={"pilot_first_shot": True}))
    assert service.get_plan(job.production_job_id).model_dump(mode="json") == before


def register_sealed_references(c, shots):
    from picotoopet_core.handoffs.approvals import HandoffApprovalService
    from picotoopet_core.production.reference_registration import ReferenceRegistrationService

    approvals = HandoffApprovalService(c.rt.database, None)
    registration = ReferenceRegistrationService(c.rt.database, approvals, c.rt.store)
    body = {
        "schema_version": "reference_batch.v1", "goal_id": c.goal_id,
        "creative_package_id": c.package.creative_package_id,
        "creative_package_digest": c.package.package_digest,
        "selected_references": [{
            # 01. 每个 synthetic shot 使用独立字节身份声明；并不假称已读取用户图片。
            #     Legacy single-shot 与 sealed full-three-shot 测试共用此 helper。
            "shot_id": shot, "input_relative_path": (
                f"PicotooPet/references/{hashlib.sha256(shot.encode('utf-8')).hexdigest()}/{shot}.png"
            ),
            "sha256": hashlib.sha256(shot.encode("utf-8")).hexdigest(),
            "bytes": 12, "source_reference": "USER_SUPPLIED",
            "source_digest": c.package.source_set_digest, "rights_scope": "wan22.i2v.production.v1",
        } for shot in shots],
        "user_confirms_preview_and_rights": True,
    }
    batch = registration.register(ReferenceBatchRequestV1.model_validate(body),
                                  idempotency_key="sealed-real-image-registration")
    return registration, approvals, batch


def test_real_first_image_registration_approval_and_one_shot_pilot_pipeline(sealed_case):
    c = sealed_case
    before = c.stored_package()
    registration, approvals, batch = register_sealed_references(c, c.shots[:1])
    assert batch.status == "Pending"
    assert len(batch.references) == 1
    approvals.decide_for_control_center(
        approval_id=batch.approval_id, decision="approve", request_digest=batch.approval_request_digest,
        idempotency_key="first-image-real-decision", resolved_by="RUNNER_FIXTURE_ONLY", reason="test consent")
    assert registration.get(batch.approval_id).status == "Approved"
    request = c.request([batch.approval_id], key="first-image-real-pilot").model_copy(
        update={"pilot_first_shot": True})
    job = c.service.create_job_v11(request)
    plan = c.service.get_plan(job.production_job_id)
    assert len(plan.tasks) == 1
    assert plan.tasks[0].shot_id == c.shots[0]
    assert (plan.tasks[0].frame_count, plan.tasks[0].fps, plan.target_runtime_ms) == (97, 24, 4000)
    assert plan.tasks[0].reference_asset.asset_id == batch.references[0].asset_id
    assert c.service.create_job_v11(request).production_job_id == job.production_job_id
    assert c.stored_package() == before


@pytest.mark.parametrize("selected", ["nonfirst", "partial_two"])
def test_real_sealed_registration_still_rejects_nonfirst_and_partial_two(sealed_case, selected):
    from picotoopet_core.approvals.service import ApprovalError

    c = sealed_case
    shots = c.shots[1:2] if selected == "nonfirst" else c.shots[:2]
    with pytest.raises(ApprovalError, match="PRODUCTION_V11_BRIDGE_FULL_COVERAGE_REQUIRED"):
        register_sealed_references(c, shots)
    assert c.rt.database.scalar("SELECT COUNT(*) FROM approvals WHERE approval_type='production.reference_asset.v1'") == 0
    assert c.counts() == (0, 0)


def test_real_sealed_registration_full_image_coverage_remains_allowed(sealed_case):
    c = sealed_case
    _, _, batch = register_sealed_references(c, c.shots)
    assert batch.status == "Pending"
    assert {reference.shot_id for reference in batch.references} == set(c.shots)
