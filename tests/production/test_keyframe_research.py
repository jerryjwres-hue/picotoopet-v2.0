"""CPU-only admission tests; no renderer, network provider or real user assets."""
import hashlib
import importlib.util
import json
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta

import pytest
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

from picotoopet_core.approvals.service import ApprovalService
from picotoopet_core.db.database import Database
from picotoopet_core.handoffs.approvals import HandoffApprovalService
from picotoopet_core.queue.repository import QueueRepository


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


@pytest.fixture
def env(tmp_path):
    name = "picotoopet_core.production.keyframe_research"
    assert importlib.util.find_spec(name) is not None, "Missing bounded keyframe research admission"
    module = __import__(name, fromlist=["KeyframeResearchService"])
    db = Database(tmp_path / "core.sqlite3")
    db.open()
    db.apply_migrations()
    approval = HandoffApprovalService(db, QueueRepository(db))
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes_raw().hex()
    key_id = "wk-" + hashlib.sha256(bytes.fromhex(public)).hexdigest()[:40]
    db.execute(
        "INSERT INTO production_worker_keys(key_id,executor_id,public_key_hex,key_fingerprint,"
        "registered_by,operator_receipt_sha256,enrolled_at,trust_model) VALUES(?,?,?,?,?,?,?,?)",
        (key_id, "test-worker", public, hashlib.sha256(bytes.fromhex(public)).hexdigest(),
         "CPU-fixture", "a" * 64, datetime.now(UTC).isoformat(), "OPERATOR_TRUSTED_PRIVATE_HOST_V1"),
    )
    request = module.KeyframeResearchRequest(
        experiment_id="synthetic-style-pilot", package_sha256="b" * 64,
        tasks=[{"task_id": f"{arm}_{seed}", "seed": seed, "workflow_sha256": digest([arm, seed]),
                "positive_prompt_sha256": digest(arm), "negative_prompt_sha256": digest("negative"),
                "assets": [{"name": "C8B.png", "sha256": "c" * 64, "bytes": 123}],
                "model_sha256": {"qwen.safetensors": "d" * 64}}
               for seed in (27183, 59321) for arm in ("A", "B")],
    )
    service = module.KeyframeResearchService(db, approval)
    yield module, db, service, approval, request, private, key_id
    db.close()


def registered(env, approve=True):
    _, db, service, approvals, request, *_ = env
    receipt = service.register(request)
    if approve:
        approvals.decide_for_control_center(
            approval_id=receipt["approval_id"], decision="approve",
            request_digest=receipt["request_digest"], idempotency_key="CPU-owner-decision",
            resolved_by="owner", reason="CPU-only exact task scope",
        )
    return receipt


def witness(env, receipt, *, mutation=None):
    module, _, service, _, _, private, key_id = env
    challenge = service.challenge(receipt["job_id"], key_id, "test-worker", receipt["plan_digest"])
    task = challenge["task"]
    ref = task["assets"][0]
    raw = dict(
        worker_key_id=key_id, executor_id="test-worker", production_job_id=receipt["job_id"],
        plan_digest=receipt["plan_digest"], issued_at=challenge["issued_at"],
        expires_at=challenge["expires_at"], nonce=challenge["nonce"],
        worker_executable_sha256="e" * 64, journal_digest="f" * 64,
        journal_generation=0, journal_state="NO_PRIOR_POST", signature="1" * 128,
        task_id=task["task_id"], task_digest=challenge["task_digest"],
        package_sha256=receipt["package_sha256"],
        references=[dict(production_task_id=challenge["production_task_id"], shot_id=task["task_id"],
            asset_id=ref["name"], approval_id=receipt["approval_id"],
            approval_request_digest=receipt["request_digest"], source_sha256=ref["sha256"],
            source_bytes=ref["bytes"], source_relative_path="assets/C8B.png",
            snapshot_sha256=ref["sha256"], snapshot_bytes=ref["bytes"],
            snapshot_receipt_sha256="9" * 64, graph_digest=task["workflow_sha256"],
            snapshot_relative_path="PicotooPet/research/C8B.png")],
    )
    if mutation:
        mutation(raw)
    item = module.KeyframeResearchWitness(**raw)
    return item.model_copy(update={"signature": private.sign(item.signed_payload()).hex()})


def test_four_claims_only_and_no_production_asset_registration(env):
    _, db, service, *_ = env
    receipt = registered(env)
    for _ in range(4):
        proof = witness(env, receipt)
        claim = service.claim(receipt["job_id"], proof)
        assert datetime.fromisoformat(claim["lease_expires_at"]) > datetime.now(UTC) + timedelta(seconds=60)
        assert claim["output_relative_path"].startswith("research/keyframes/")
        assert service.recheck(receipt["job_id"], proof.task_id, "test-worker", claim["lease_token"])
        service.finish(receipt["job_id"], proof.task_id, "test-worker", claim["lease_token"],
                       success=True, output_sha256="8" * 64)
    with pytest.raises(ValueError):
        witness(env, receipt)
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 4
    assert db.fetchone("SELECT count(*) FROM production_packages")[0] == 0
    assert service.register(env[4])["job_id"] == receipt["job_id"]


def test_reference_scope_is_live_and_not_itself_an_execution_grant(env):
    _, db, service, *_ = env
    receipt = registered(env)
    scope = service.reference_check(receipt["job_id"], "A_27183", receipt["plan_digest"])
    assert scope["task"]["task_id"] == "A_27183"
    assert "lease_token" not in scope
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 0
    service.revoke(receipt["job_id"], receipt["request_digest"], "Owner revoked")
    with pytest.raises(ValueError): service.reference_check(receipt["job_id"], "A_27183", receipt["plan_digest"])


@pytest.mark.parametrize("fault", ["package", "task", "workflow", "asset", "signature", "uncertain"])
def test_tampered_signed_scope_is_denied_without_consumption(env, fault):
    _, db, service, *_ = env
    receipt = registered(env)
    def change(raw):
        if fault == "package": raw["package_sha256"] = "0" * 64
        if fault == "task": raw["task_id"] = "B_59321"
        if fault == "workflow": raw["references"][0]["graph_digest"] = "0" * 64
        if fault == "asset": raw["references"][0]["snapshot_sha256"] = "0" * 64
        if fault == "uncertain": raw["journal_state"] = "UNCERTAIN"
    proof = witness(env, receipt, mutation=change)
    if fault == "signature": proof = proof.model_copy(update={"signature": "2" * 128})
    with pytest.raises(ValueError): service.claim(receipt["job_id"], proof)
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 0
    assert db.fetchone("SELECT count(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL")[0] == 0


def test_replay_and_inflight_claim_cannot_add_attempts(env):
    _, db, service, *_ = env
    receipt = registered(env)
    proof = witness(env, receipt)
    service.claim(receipt["job_id"], proof)
    with pytest.raises(ValueError): service.claim(receipt["job_id"], proof)
    with pytest.raises(ValueError): witness(env, receipt)
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 1


@pytest.mark.parametrize("reason", ["missing_approval", "expired", "revoked", "key_revoked"])
def test_current_authority_required(env, reason):
    _, db, service, *_ = env
    receipt = registered(env, approve=reason != "missing_approval")
    if reason == "expired":
        db.execute("UPDATE approvals SET expires_at=?", ((datetime.now(UTC)-timedelta(seconds=1)).isoformat(),))
    if reason == "revoked": service.revoke(receipt["job_id"], receipt["request_digest"], "Owner revoked")
    if reason == "key_revoked": db.execute("UPDATE production_worker_keys SET revoked_at=?", (datetime.now(UTC).isoformat(),))
    with pytest.raises(ValueError): witness(env, receipt)
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 0


@pytest.mark.parametrize("reason", ["failure", "revoked", "expired_lease", "scope_changed", "key_revoked"])
def test_post_reservation_changes_stop_all_remaining_tasks(env, reason):
    _, db, service, *_ = env
    receipt = registered(env)
    proof = witness(env, receipt)
    claim = service.claim(receipt["job_id"], proof)
    if reason == "failure":
        service.finish(receipt["job_id"], proof.task_id, "test-worker", claim["lease_token"], success=False)
    if reason == "revoked": service.revoke(receipt["job_id"], receipt["request_digest"], "Owner revoked")
    if reason == "expired_lease":
        db.execute("UPDATE production_jobs SET lease_expires_at=?", ((datetime.now(UTC)-timedelta(seconds=1)).isoformat(),))
    if reason == "scope_changed": db.execute("UPDATE production_jobs SET plan_digest=?", ("0"*64,))
    if reason == "key_revoked": db.execute("UPDATE production_worker_keys SET revoked_at=?", (datetime.now(UTC).isoformat(),))
    with pytest.raises(ValueError): service.recheck(receipt["job_id"], proof.task_id, "test-worker", claim["lease_token"])
    with pytest.raises(ValueError): witness(env, receipt)
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 1


def test_extra_or_duplicate_tasks_and_changed_registration_are_denied(env):
    module, _, service, _, request, *_ = env
    registered(env)
    for tasks in (list(request.tasks)+[request.tasks[0]], [request.tasks[0]]*4):
        with pytest.raises(ValueError): module.KeyframeResearchRequest(**{**request.model_dump(), "tasks": tasks})
    changed = request.model_dump()
    changed["tasks"][0]["positive_prompt_sha256"] = "0" * 64
    with pytest.raises(ValueError): service.register(module.KeyframeResearchRequest(**changed))
    # Re-zipping/renaming the same experiment must not restore its four attempts.
    changed = request.model_dump()
    changed["package_sha256"] = "7" * 64
    with pytest.raises(ValueError): service.register(module.KeyframeResearchRequest(**changed))


def test_concurrent_claims_consume_one_nonce_and_one_attempt(env):
    _, db, service, *_ = env
    receipt = registered(env)
    proof = witness(env, receipt)
    def claim(_):
        try:
            service.claim(receipt["job_id"], proof)
            return True
        except ValueError:
            return False
    with ThreadPoolExecutor(max_workers=2) as pool:
        assert sorted(pool.map(claim, range(2))) == [False, True]
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 1


def test_legacy_video_domain_cannot_authorize_image_research(env):
    from picotoopet_core.security.worker_pairing import PairedWorkerTrust
    _, db, service, _, _, private, key_id = env
    receipt = registered(env)
    with pytest.raises(ValueError):
        PairedWorkerTrust(db).issue_challenge(key_id, receipt["job_id"], "test-worker", receipt["plan_digest"])
    proof = witness(env, receipt)
    wrong = proof.signed_payload().replace(b"picotoopet.research.keyframe.worker_witness.v1",
                                          b"picotoopet.production.worker_witness.v1", 1)
    with pytest.raises(ValueError):
        service.claim(receipt["job_id"], proof.model_copy(update={"signature": private.sign(wrong).hex()}))


def test_authenticated_existing_api_registers_only_pending_approval(env):
    from types import SimpleNamespace
    from fastapi import FastAPI
    from fastapi.testclient import TestClient
    from picotoopet_core.api.errors import install_error_handlers
    from picotoopet_core.api.routes import keyframe_research
    from picotoopet_core.security.auth import require_auth
    _, db, _, approvals, request, *_ = env
    app = FastAPI()
    install_error_handlers(app)
    app.include_router(keyframe_research.router, prefix="/api/v1")
    app.state.services = SimpleNamespace(database=db, approvals=approvals)
    # Actual dependency is present; its established auth policy is not replaced.
    assert all(any(dep.call is require_auth for dep in route.dependant.dependencies)
               for route in app.routes if hasattr(route, "dependant"))
    app.dependency_overrides[require_auth] = lambda: None
    with TestClient(app) as client:
        receipt = client.post("/api/v1/production/keyframe-research", json=request.model_dump(mode="json"))
        assert receipt.status_code == 201
        assert receipt.json()["approval_status"] == "Pending"
        job_id = receipt.json()["job_id"]
        assert client.get(f"/api/v1/production/keyframe-research/{job_id}").status_code == 200
        assert "lease_token" not in receipt.json()
        assert client.post(f"/api/v1/production/keyframe-research/{job_id}/claim", json={}).status_code == 422


def test_other_unfinished_gpu_job_blocks_research_before_nonce(env):
    _, db, service, _, _, _, key_id = env
    receipt = registered(env)
    db.execute("INSERT INTO production_jobs(production_job_id,creative_package_id,creative_package_digest,"
               "project_key,production_profile,status,idempotency_key,created_at,updated_at) "
               "VALUES('other-gpu','other','abc','p','production.comfyui.v1','Rendering','other',?,?)",
               (datetime.now(UTC).isoformat(), datetime.now(UTC).isoformat()))
    with pytest.raises(ValueError, match="KEYFRAME_OTHER_GPU_TASK_UNFINISHED"):
        service.challenge(receipt["job_id"], key_id, "test-worker", receipt["plan_digest"])


# ── Explicit renewal of an expired, entirely unused approval only. ──
def _advance_past_approval(env, monkeypatch, receipt):
    module, db, *_ = env
    old = db.fetchone("SELECT * FROM approvals WHERE approval_id=?", (receipt["approval_id"],))
    future = datetime.fromisoformat(old["expires_at"]) + timedelta(seconds=1)

    class FutureClock(datetime):
        @classmethod
        def now(cls, tz=None):
            return future.astimezone(tz) if tz is not None else future.replace(tzinfo=None)

    # 01. Advance the service clock; do not mutate the frozen approval bytes.
    monkeypatch.setattr(module, "datetime", FutureClock)
    return dict(old)


@pytest.mark.parametrize("approve", [False, True])
def test_expired_unused_scope_requires_new_explicit_owner_approval(env, monkeypatch, approve):
    _, db, service, approvals, request, *_ = env
    receipt = registered(env, approve=approve)
    old_plan = json.loads(db.fetchone("SELECT plan_json FROM production_jobs")[0])
    old_approval = _advance_past_approval(env, monkeypatch, receipt)
    # 02. Ordinary registration and reads must remain strictly idempotent.
    assert service.register(request)["approval_id"] == receipt["approval_id"]
    expired = service.get(receipt["job_id"])
    assert expired["approval_expired"] is True
    assert expired["reauthorization_eligible"] is True
    fresh = service.request_reauthorization(
        receipt["job_id"], receipt["request_digest"], receipt["plan_digest"])
    assert fresh["job_id"] == receipt["job_id"]
    assert fresh["approval_id"] != receipt["approval_id"]
    assert fresh["plan_digest"] != receipt["plan_digest"]
    assert fresh["approval_status"] == "Pending"
    assert fresh["approval_expired"] is False
    assert fresh["package_sha256"] == receipt["package_sha256"]
    assert fresh["tasks"] == receipt["tasks"]
    assert all(t["attempt_count"] == 0 for t in fresh["tasks"])
    # 03. Retain the complete historical grant, original task scope and job.
    assert dict(db.fetchone("SELECT * FROM approvals WHERE approval_id=?", (receipt["approval_id"],))) == old_approval
    new_plan = json.loads(db.fetchone("SELECT plan_json FROM production_jobs")[0])
    assert new_plan["request"] == old_plan["request"]
    assert new_plan["reauthorization_history"] == [{
        "approval_id": receipt["approval_id"],
        "approval_request_digest": receipt["request_digest"],
        "plan_digest": receipt["plan_digest"],
    }]
    assert db.fetchone("SELECT count(*) FROM production_jobs")[0] == 1
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 0
    assert db.fetchone("SELECT count(*) FROM approvals")[0] == 2
    assert service.register(request)["approval_id"] == fresh["approval_id"]
    # 04. Stale request replay cannot mint more grants; Pending cannot sign.
    with pytest.raises(ValueError):
        service.request_reauthorization(receipt["job_id"], receipt["request_digest"], receipt["plan_digest"])
    with pytest.raises(ValueError):
        witness(env, fresh)
    assert db.fetchone("SELECT count(*) FROM approvals")[0] == 2
    approvals.decide_for_control_center(
        approval_id=fresh["approval_id"], decision="approve",
        request_digest=fresh["request_digest"], idempotency_key="CPU-renewal-owner-decision",
        resolved_by="owner", reason="Explicit approval of unchanged CPU-only scope",
    )
    proof = witness(env, fresh)
    claim = service.claim(fresh["job_id"], proof)
    assert claim["task_id"] == "A_27183"
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == 1


@pytest.mark.parametrize("case", ["active", "revoked", "consumed", "inflight", "stale_digest"])
def test_reauthorization_denies_unsafe_or_nonexpired_scope(env, monkeypatch, case):
    _, db, service, _, _, *_ = env
    receipt = registered(env)
    if case == "revoked":
        service.revoke(receipt["job_id"], receipt["request_digest"], "Owner revoked")
    if case in {"consumed", "inflight"}:
        proof = witness(env, receipt)
        claim = service.claim(receipt["job_id"], proof)
        if case == "consumed":
            service.finish(receipt["job_id"], proof.task_id, "test-worker", claim["lease_token"],
                           success=True, output_sha256="8" * 64)
    if case != "active":
        _advance_past_approval(env, monkeypatch, receipt)
    before = db.fetchone("SELECT count(*) FROM production_attempts")[0]
    request_digest = "0" * 64 if case == "stale_digest" else receipt["request_digest"]
    with pytest.raises(ValueError):
        service.request_reauthorization(receipt["job_id"], request_digest, receipt["plan_digest"])
    assert db.fetchone("SELECT count(*) FROM approvals")[0] == 1
    assert db.fetchone("SELECT count(*) FROM production_attempts")[0] == before
    assert service.get(receipt["job_id"])["approval_id"] == receipt["approval_id"]
