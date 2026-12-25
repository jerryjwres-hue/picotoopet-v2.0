"""Adversarial protected-type tests against only disposable Core SQLite."""

import hashlib
from datetime import UTC, datetime, timedelta
from uuid import uuid4

import pytest
from fastapi.testclient import TestClient

from picotoopet_core.api.app import create_app
from picotoopet_core.approvals.service import ApprovalError, ApprovalService
from picotoopet_core.config.models import AppSettings
from picotoopet_core.config.paths import RuntimePaths
from picotoopet_core.db.database import Database
from picotoopet_core.domain.enums import CloudPolicy, TaskStatus
from picotoopet_core.domain.models import TaskCreate
from picotoopet_core.queue.diagnostic_repository import DiagnosticQueueRepository
from picotoopet_core.queue.repository import LeaseOwnershipError, QueueRepository
from picotoopet_core.queue.state_machine import InvalidTransitionError
from picotoopet_core.queue.task_visibility import TaskVisibilityRepository
from picotoopet_core.results.models import StoredResult

PROTECTED = "production.prepared-director-project.v1"
OWNER = "synthetic-worker"
REJECTED = (InvalidTransitionError, LeaseOwnershipError, ApprovalError, ValueError)


@pytest.fixture
def db(tmp_path):
    store = Database(tmp_path / "synthetic-queue.db")
    store.open()
    store.apply_migrations()
    try:
        yield store
    finally:
        store.close()


def adversarial_row(db, status, *, expired=False):
    """Only synthetic SQL seeds simulate a row created by the new dedicated service."""
    task_id = str(uuid4())
    now = datetime.now(UTC)
    lease = now + timedelta(seconds=-1 if expired else 600)
    db.execute(
        "INSERT INTO tasks (task_id, task_type, status, priority, idempotency_key, dedupe_key, "
        "payload_json, cloud_policy, attempt_count, max_attempts, timeout_seconds, "
        "lease_owner, lease_expires_at, created_at, updated_at) "
        "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
        (task_id, PROTECTED, status.value, 100, "synthetic:" + task_id,
         "synthetic-dedupe:" + task_id,
         '{"revision_digest":"' + "a" * 64 + '"}', CloudPolicy.LOCAL_ONLY.value,
         1, 3, 3600, OWNER, lease.isoformat(), now.isoformat(), now.isoformat()),
    )
    return task_id


def snapshot(db, task_id):
    row = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (task_id,))
    scoped = {
        table: tuple(dict(x) for x in db.fetchall(
            f"SELECT * FROM {table} WHERE task_id=? ORDER BY rowid", (task_id,)
        ))
        for table in ("task_attempts", "task_events", "task_visibility", "approvals", "results")
    }
    # Temp DB has no background dispatcher; any extra outbox entry is an unauthorized effect.
    scoped["outbox"] = tuple(
        dict(x) for x in db.fetchall("SELECT * FROM event_outbox ORDER BY rowid")
    )
    return dict(row), scoped


def test_generic_create_and_internal_create_cannot_forge_protected_type(db):
    queue = QueueRepository(db)
    forged = TaskCreate(task_type=PROTECTED, payload={"approved": True},
                        idempotency_key="untrusted-generic", cloud_policy=CloudPolicy.LOCAL_ONLY)
    with pytest.raises(REJECTED):
        queue.create(forged)
    with db.transaction() as connection, pytest.raises(REJECTED):
        queue._create_in_transaction(connection, request=forged)
    assert db.fetchone("SELECT count(*) AS n FROM tasks")["n"] == 0
    # Old generic idempotency lookup cannot return an authoritative project task as if
    # it belonged to a different request/type.
    reserved = adversarial_row(db, TaskStatus.QUEUED)
    unrelated = TaskCreate(task_type="system.noop", payload={},
                           idempotency_key="synthetic:" + reserved)
    before = snapshot(db, reserved)
    with pytest.raises(REJECTED):
        queue.create(unrelated)
    colliding = TaskCreate(task_type="system.noop", payload={},
                           dedupe_key="synthetic-dedupe:" + reserved)
    with pytest.raises(REJECTED):
        queue.create(colliding)
    with db.transaction() as connection, pytest.raises(REJECTED):
        queue._create_in_transaction(
            connection, request=TaskCreate(task_type="system.noop"), parent_task_id=reserved,
        )
    assert snapshot(db, reserved) == before
    assert db.fetchone("SELECT count(*) AS n FROM tasks")["n"] == 1


@pytest.mark.parametrize("queue_cls", [QueueRepository, DiagnosticQueueRepository])
def test_generic_leasing_and_retry_do_not_touch_protected_task(db, queue_cls):
    queue = queue_cls(db)
    pending = adversarial_row(db, TaskStatus.QUEUED)
    before = snapshot(db, pending)
    # Unrestricted and explicitly caller-selected task types are both denied.
    assert queue.lease_next(OWNER) is None
    assert queue.lease_next(OWNER, supported_task_types=(PROTECTED,)) is None
    assert snapshot(db, pending) == before
    with pytest.raises(REJECTED):
        queue.transition(pending, TaskStatus.RUNNING, "synthetic adversary")
    with db.transaction() as connection, pytest.raises(REJECTED):
        queue.transition_in_transaction(connection, task_id=pending,
                                        target=TaskStatus.CANCELLED,
                                        reason="synthetic adversary")
    assert snapshot(db, pending) == before
    failed = adversarial_row(db, TaskStatus.FAILED)
    before_failed = snapshot(db, failed)
    with pytest.raises(REJECTED):
        queue.retry(failed)
    assert snapshot(db, failed) == before_failed
    assert db.fetchone("SELECT count(*) AS n FROM tasks")["n"] == 2
    # Unrelated existing generic task remains leaseable.
    generic = queue.create(TaskCreate(task_type="system.noop", payload={}))
    leased = queue.lease_next(OWNER, supported_task_types=(PROTECTED, "system.noop"))
    assert leased is not None and leased.task_id == generic.task_id


@pytest.mark.parametrize("queue_cls", [QueueRepository, DiagnosticQueueRepository])
def test_generic_active_lease_mutations_and_expiry_skip_protected_task(db, queue_cls):
    queue = queue_cls(db)
    running = adversarial_row(db, TaskStatus.RUNNING)
    before = snapshot(db, running)
    with pytest.raises(REJECTED):
        queue.renew_lease(running, worker_id=OWNER)
    with pytest.raises(REJECTED):
        queue.complete_leased(running, worker_id=OWNER)
    with pytest.raises(REJECTED):
        queue.fail_leased(running, worker_id=OWNER, error_code="FAKE", error_message="fake")
    assert snapshot(db, running) == before
    expired = adversarial_row(db, TaskStatus.RUNNING, expired=True)
    before_expired = snapshot(db, expired)
    assert expired not in queue.recover_expired_leases()
    assert snapshot(db, expired) == before_expired
    if isinstance(queue, DiagnosticQueueRepository):
        assert expired not in queue.recover_expired_supported_leases(
            supported_task_types=(PROTECTED,))
        waiting = adversarial_row(db, TaskStatus.RETRYING)
        before_waiting = snapshot(db, waiting)
        assert waiting not in queue.promote_retries(supported_task_types=(PROTECTED,))
        assert snapshot(db, waiting) == before_waiting
        with pytest.raises(REJECTED):
            queue.request_cancel(running)
        with pytest.raises(REJECTED):
            queue.cancel_leased(running, worker_id=OWNER)
        result = StoredResult("b" * 64, db.path.parent / "synthetic-object",
                              db.path.parent / "synthetic-manifest", 1, "synthetic-result")
        with pytest.raises(REJECTED):
            queue.complete_leased_with_result(running, worker_id=OWNER,
                                              stored_result=result, schema_version="1.0")
        assert snapshot(db, running) == before
        assert snapshot(db, expired) == before_expired
        assert db.fetchone("SELECT count(*) AS n FROM results")["n"] == 0


def test_generic_approval_cannot_grant_prepared_project_permission(db):
    queue = QueueRepository(db)
    task = adversarial_row(db, TaskStatus.WAITING_FOR_APPROVAL)
    before = snapshot(db, task)
    with pytest.raises(REJECTED):
        ApprovalService(db, queue).request(
            task_id=task, approval_type="prepared-project",
            scope={"owner_approved": True},
            requested_by="synthetic-device",
            expires_at=datetime.now(UTC) + timedelta(hours=1),
        )
    assert db.fetchone("SELECT count(*) AS n FROM approvals")["n"] == 0
    assert snapshot(db, task) == before


def seed_generic_approval(db, task_id, *, expired=False):
    """Adversarial existing generic approval with a known token, not an OwnerPrincipal."""
    approval_id, token = str(uuid4()), "synthetic-approval-token-never-installed"
    now = datetime.now(UTC)
    db.execute(
        "INSERT INTO approvals (approval_id,task_id,approval_type,scope_json,status,"
        "token_hash,requested_by,expires_at,requested_at) VALUES (?,?,?,?,?,?,?,?,?)",
        (approval_id, task_id, "prepared-project", "{}", "Pending",
         hashlib.sha256(token.encode()).hexdigest(), "synthetic-device",
         (now + timedelta(seconds=-1 if expired else 3600)).isoformat(), now.isoformat()),
    )
    return approval_id, token


@pytest.mark.parametrize("expired", [False, True])
def test_already_existing_generic_approval_cannot_mutate_protected_task(db, expired):
    queue = QueueRepository(db)
    task = adversarial_row(db, TaskStatus.WAITING_FOR_APPROVAL)
    approval_id, token = seed_generic_approval(db, task, expired=expired)
    approvals = ApprovalService(db, queue)
    digest = approvals.get(approval_id).request_digest
    before = snapshot(db, task)
    for decision in ("approve", "reject"):
        with pytest.raises(REJECTED):
            approvals.decide_for_control_center(
                approval_id=approval_id, decision=decision, request_digest=digest,
                idempotency_key="synthetic-" + decision, resolved_by="synthetic-device",
                reason="adversarial generic approval",
            )
        method = approvals.approve if decision == "approve" else approvals.reject
        with pytest.raises(REJECTED):
            method(approval_id=approval_id, token=token, resolved_by="synthetic-device",
                   reason="adversarial generic token approval")
        assert snapshot(db, task) == before


def test_real_generic_task_and_approval_endpoints_cannot_mutate_protected_rows(
    tmp_path, monkeypatch
):
    monkeypatch.delenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE", raising=False)
    token = "synthetic-device-never-installed-task2"
    app = create_app(AppSettings(
        paths=RuntimePaths.from_root(tmp_path / "synthetic-runtime"), api_token=token,
    ))
    client = TestClient(app, client=("127.0.0.1", 51211))
    headers = {"Authorization": f"Bearer {token}"}
    db = app.state.services.database
    try:
        queued = adversarial_row(db, TaskStatus.QUEUED)
        failed = adversarial_row(db, TaskStatus.FAILED)
        pending = adversarial_row(db, TaskStatus.WAITING_FOR_APPROVAL)
        approval_id, approval_token = seed_generic_approval(db, pending)
        digest = app.state.services.approvals.get(approval_id).request_digest
        before = {task: snapshot(db, task) for task in (queued, failed, pending)}
        visibility = TaskVisibilityRepository(db)
        with pytest.raises(REJECTED):
            visibility.set_hidden(queued, hidden=True)
        with pytest.raises(REJECTED):
            visibility.set_hidden(queued, hidden=False)

        for task_id, action in (
            (queued, "cancel"), (failed, "retry"), (queued, "hide"),
            (queued, "restore"), (failed, "hide"), (failed, "restore"),
        ):
            result = client.post(f"/api/v1/tasks/{task_id}/{action}", headers=headers)
            assert result.status_code in (400, 403, 409, 422)
        for action in ("batch-hide", "batch-restore"):
            result = client.post(f"/api/v1/tasks/{action}", headers=headers,
                                 json={"task_ids": [queued, failed]})
            assert result.status_code == 200
            outcomes = result.json()["outcomes"]
            assert len(outcomes) == 2 and all(not item["success"] for item in outcomes)

        for decision in ("approve", "reject"):
            result = client.post(
                f"/api/v1/approvals/{approval_id}/decision",
                headers={**headers, "Idempotency-Key": "synthetic-action-" + decision},
                json={"decision": decision, "request_digest": digest, "reason": "generic"},
            )
            assert result.status_code in (400, 403, 409, 422)
            result = client.post(
                f"/api/v1/approvals/{approval_id}/{decision}", headers=headers,
                json={"token": approval_token, "reason": "generic"},
            )
            assert result.status_code in (400, 403, 409, 422)
        assert {task: snapshot(db, task) for task in before} == before
    finally:
        client.close()
        app.state.services.close()
