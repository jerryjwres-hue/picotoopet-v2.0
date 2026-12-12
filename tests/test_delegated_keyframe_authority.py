"""CPU-only delegation tests using the real Core DB and approval service."""
from datetime import UTC, datetime, timedelta
from pathlib import Path
from types import SimpleNamespace

import pytest

from picotoopet_core.approvals.service import ApprovalError
from picotoopet_core.db.database import Database
from picotoopet_core.handoffs.approvals import HandoffApprovalService
from picotoopet_core.production.keyframe_research import (
    KeyframeResearchRequest, KeyframeResearchService,
)
from picotoopet_core.queue.repository import QueueRepository
from picotoopet_core.security.owner_principal import (
    OwnerCredentialConfig, OwnerReviewRegistry, resolve_owner_principal,
    owner_token_fingerprint,
)

_TOKEN = "a" * 43
_DEVICE = "device-test-token-not-delegated"


def _registry(*, enabled=True, revision=1, subject="pet:fixture", permission="production.keyframe.full_round"):
    # 01. Test-only credential; no device or production token is used.
    return OwnerReviewRegistry(credentials=(OwnerCredentialConfig(
        credential_id="agent-fixture", actor_id="codex-fixture",
        token_sha256=owner_token_fingerprint(_TOKEN), subject_keys=(subject,),
        permissions=(permission,), registry_revision=revision, enabled=enabled,
    ),))


def _principal(registry):
    return resolve_owner_principal(supplied_token=_TOKEN, device_token=_DEVICE, registry=registry)


@pytest.fixture
def context(tmp_path: Path, monkeypatch):
    # 02. Keep production validation independent of test-only synthetic assets.
    #     Exercise real transactions, digest binding and durable approval records.
    database = Database(tmp_path / "core.db")
    database.open()
    database.apply_migrations()
    approvals = HandoffApprovalService(database, QueueRepository(database))
    settings = SimpleNamespace(owner_review_registry=_registry())
    services = SimpleNamespace(settings=settings)
    service = KeyframeResearchService(database, approvals, services)
    monkeypatch.delenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE", raising=False)
    monkeypatch.setattr("picotoopet_core.production.keyframe_research.verify_waiting_draft_round", lambda *_: {})
    monkeypatch.setattr(service, "_delegated_subject", lambda _request: "pet:fixture")
    try:
        yield service, approvals, database, settings
    finally:
        database.close()


def _request(*, package="1" * 64, experiment="waiting-fixture", goal="goal-fixture", selection=None):
    # 03. Synthetic frozen graph identities; no GPU or actual private asset bytes.
    source = dict(creative_package_id="package-fixture", creative_package_sha256="2" * 64,
                  kit_digest="3" * 64, goal_id=goal, commitment_id="commit-fixture",
                  motion_digest="4" * 64, assets={}, selection=selection)
    return KeyframeResearchRequest.model_validate(dict(
        experiment_id=experiment, package_sha256=package, expires_seconds=600,
        waiting_draft={"source": source, "scope_digest": "5" * 64},
        tasks=[dict(task_id=f"S0{i}", seed=i, workflow_sha256=str(i) * 64,
                    positive_prompt_sha256="6" * 64, negative_prompt_sha256="7" * 64,
                    assets=[dict(name="character.png", sha256="8" * 64, bytes=100),
                            dict(name="scene.png", sha256="9" * 64, bytes=100)],
                    model_sha256={"model": "a" * 64})
               for i in ([selection["order"]] if selection else [1, 2, 3])],
    ))


def _approve(service, receipt, registry):
    return service.approve_delegated_round(
        receipt["job_id"], receipt["request_digest"], receipt["plan_digest"], _principal(registry),
    )


def test_delegated_full_round_is_audited_and_idempotent(context):
    service, approvals, db, settings = context
    initial = service.register(_request())
    approved = _approve(service, initial, settings.owner_review_registry)
    assert approved["approval_status"] == "Approved"
    record = approvals.get(initial["approval_id"])
    assert record.resolved_by == "production-delegate:agent-fixture:1:codex-fixture"
    assert approved["plan_digest"] == initial["plan_digest"]
    # 01. Existing live snapshot authorization distinguishes delegated from legacy.
    scope = service.reference_check(initial["job_id"], "S01", initial["plan_digest"])
    assert scope["delegated_execution"] is True
    assert _approve(service, initial, settings.owner_review_registry) == approved
    assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 0
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 1
    with db.transaction() as conn:
        service._load(conn, initial["job_id"])


def test_scope_permission_and_revocation(context):
    service, approvals, db, settings = context
    receipt = service.register(_request())
    for registry in (_registry(subject="pet:other"), _registry(permission="owner_facts.review")):
        settings.owner_review_registry = registry
        with pytest.raises(ValueError, match="DELEGATED_PRODUCTION_SCOPE_FORBIDDEN"):
            _approve(service, receipt, registry)
        assert approvals.get(receipt["approval_id"]).status == "Pending"
    settings.owner_review_registry = _registry()
    _approve(service, receipt, settings.owner_review_registry)
    settings.owner_review_registry = _registry(enabled=False)
    with db.transaction() as conn:
        with pytest.raises(ValueError, match="DELEGATED_PRODUCTION_GRANT_INACTIVE"):
            service._load(conn, receipt["job_id"])
    settings.owner_review_registry = _registry(revision=2)
    with db.transaction() as conn:
        with pytest.raises(ValueError, match="DELEGATED_PRODUCTION_GRANT_INACTIVE"):
            service._load(conn, receipt["job_id"])
    assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 0


def test_budget_stale_and_single_shot_denied(context):
    service, approvals, db, settings = context
    receipt = service.register(_request())
    with pytest.raises((ApprovalError, ValueError)):
        service.approve_delegated_round(receipt["job_id"], "0" * 64, receipt["plan_digest"], _principal(settings.owner_review_registry))
    assert approvals.get(receipt["approval_id"]).status == "Pending"
    _approve(service, receipt, settings.owner_review_registry)
    second = service.register(_request(package="b" * 64, experiment="waiting-other"))
    with pytest.raises(ValueError, match="DELEGATED_PRODUCTION_BUDGET_EXHAUSTED"):
        _approve(service, second, settings.owner_review_registry)
    single = service.register(_request(package="c" * 64, experiment="waiting-single", selection={
        "shot_id": "S02", "order": 2, "candidate_id": "d" * 32,
    }))
    with pytest.raises(ValueError, match="DELEGATED_PRODUCTION_FULL_ROUND_REQUIRED"):
        _approve(service, single, settings.owner_review_registry)
    assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 0


def test_expiry_never_renews_or_consumes(context):
    service, approvals, db, settings = context
    receipt = service.register(_request())
    # 04. An expired request cannot be approved via the standing grant.
    with db.transaction() as conn:
        conn.execute("UPDATE approvals SET expires_at=? WHERE approval_id=?", (
            (datetime.now(UTC) - timedelta(seconds=1)).isoformat(), receipt["approval_id"],
        ))
    with pytest.raises((ApprovalError, ValueError)):
        _approve(service, receipt, settings.owner_review_registry)
    assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 0
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 1


def test_http_rejects_device_and_remote_and_records_delegate(context, monkeypatch):
    from fastapi import FastAPI
    from fastapi.testclient import TestClient
    from picotoopet_core.api.errors import install_error_handlers
    from picotoopet_core.api.routes import keyframe_research

    service, approvals, db, settings = context
    settings.api_token = _DEVICE
    # 05. Real FastAPI authentication and route; synthetic source validation only.
    app = FastAPI()
    app.state.services = service.services
    app.include_router(keyframe_research.delegated_router, prefix="/api/v1")
    install_error_handlers(app)
    monkeypatch.setattr(keyframe_research, "_service", lambda _request: service)
    receipt = service.register(_request())
    route = f"/api/v1/production/keyframe-research/{receipt['job_id']}/delegated-approve"
    body = {k: receipt[k] for k in ("request_digest", "plan_digest")}
    local = TestClient(app, client=("127.0.0.1", 12345))
    remote = TestClient(app, client=("192.0.2.1", 12345))
    assert local.post(route, json=body).status_code == 401
    assert local.post(route, json=body, headers={"Authorization": f"Bearer {_DEVICE}"}).status_code == 403
    assert remote.post(route, json=body, headers={"Authorization": f"Bearer {_TOKEN}"}).status_code == 403
    assert approvals.get(receipt["approval_id"]).status == "Pending"
    result = local.post(route, json=body, headers={"Authorization": f"Bearer {_TOKEN}"})
    assert result.status_code == 200, result.text
    assert result.json()["approval_status"] == "Approved"
    assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 0
