"""Real Core HTTP/SQLite synthetic signed project submission; no actual executor."""

from __future__ import annotations

import hashlib
import json
import sqlite3
import time
from datetime import UTC, datetime, timedelta
from uuid import UUID

import pytest
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi.testclient import TestClient
from test_prepared_director_availability import PUBLIC_KEY, PUBLIC_SEED, SCHEMA
from test_prepared_director_capability import (
    BUILD,
    CONTRACT,
    EXECUTOR,
    OPERATOR,
    PROFILE,
    RUNTIME,
    TRUST,
    confirm_enroll,
    confirm_revoke,
)
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, config, headers, post_preview
from test_prepared_project_models import raw, revision

from picotoopet_core.api.app import create_app
from picotoopet_core.domain.enums import CloudPolicy, TaskStatus
from picotoopet_core.production.prepared_director_availability import (
    encode_unsigned_availability_payload,
)
from picotoopet_core.production.prepared_director_capability import PreparedDirectorProducerRegistry
from picotoopet_core.queue.protected_task_types import PREPARED_PROJECT_TASK_TYPE
from picotoopet_core.security import worker_pairing
from picotoopet_core.security.owner_principal import OwnerReviewRegistry, owner_token_fingerprint

CHALLENGES = "prepared_director_availability_challenges"
SUBMISSIONS = "prepared_director_submissions"
SHOTS = "prepared_director_shots"
OLD_TABLES = ("production_jobs", "production_tasks", "production_attempts",
              "production_worker_challenges")
EXECUTION_TABLES = ("tasks", "task_events", "task_attempts", "event_outbox", *OLD_TABLES)


def rows(db, table):
    return tuple(dict(row) for row in db.fetchall(f"SELECT * FROM {table} ORDER BY rowid"))


def facts(db, *, include_challenges=True):
    tables = (*EXECUTION_TABLES, SUBMISSIONS, SHOTS)
    if include_challenges:
        tables = (*tables, CHALLENGES)
    return {table: rows(db, table) for table in tables}


def old_facts(db):
    return {table: rows(db, table) for table in EXECUTION_TABLES}


def exact_uuid(value):
    assert str(UUID(value)) == value


def create_capability(db, monkeypatch):
    # Existing established console gate fixture only. Actual synthetic Ed25519
    # verification, paired key, local registration and database remain real.
    monkeypatch.setattr(worker_pairing, "_require_local_console", lambda _: OPERATOR)
    monkeypatch.setattr("builtins.input", lambda prompt: prompt.split("[")[1].split("]")[0])
    key_id = worker_pairing.PairedWorkerTrust(db).enroll_from_local_console(
        EXECUTOR, PUBLIC_KEY.hex(), trust_model=TRUST,
    )
    confirm_enroll(monkeypatch, key_id)
    registry = PreparedDirectorProducerRegistry(db)
    cap = registry.enroll_from_local_console(
        worker_key_id=key_id, executor_id=EXECUTOR, build_sha256=BUILD,
        renderer_contract_sha256=CONTRACT, runtime_manifest_sha256=RUNTIME,
    )
    return cap


@pytest.fixture
def core(tmp_path, monkeypatch):
    monkeypatch.delenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE", raising=False)
    settings = config(tmp_path, with_new_permission=True)
    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51157), raise_server_exceptions=False)
    try:
        yield settings, app, client, app.state.services.database
    finally:
        client.close()
        app.state.services.close()


def approved(client, value=None):
    draft = post_preview(client, value)
    assert draft.status_code == 200
    digest = draft.json()["revision_digest"]
    reply = client.post(
        PREFIX + "/" + digest + "/owner-approve",
        json={"revision_digest": digest, "expires_in_seconds": 3600}, headers=headers(OWNER),
    )
    assert reply.status_code == 200, reply.text
    return digest, reply.json()["approval_id"]


def challenge_body(digest, approval_id, cap):
    return {
        "revision_digest": digest, "approval_id": approval_id, "capability_id": cap.capability_id,
        "worker_key_id": cap.worker_key_id, "executor_id": cap.executor_id,
    }


def challenge(client, digest, approval_id, cap, *, token=DEVICE, changes=None):
    body = challenge_body(digest, approval_id, cap)
    if changes:
        body.update(changes)
    return client.post(
        PREFIX + "/" + digest + "/availability-challenge", content=raw(body),
        headers=headers(token),
    )


def sign(expected):
    # Public RFC8032 key: independent canonical reference, not real signing authority.
    original = dict(expected)
    payload = (SCHEMA + "\n").encode("ascii") + raw(original)
    original["signature"] = Ed25519PrivateKey.from_private_bytes(PUBLIC_SEED).sign(payload).hex()
    return original


def submit(client, digest, witness, token=DEVICE):
    return client.post(
        PREFIX + "/" + digest + "/submit-witness", content=raw(witness),
        headers=headers(token),
    )


def history(client, digest, token=DEVICE):
    return client.get(PREFIX + "/" + digest + "/submission", headers=headers(token))


def issued(client, digest, approval_id, cap):
    result = challenge(client, digest, approval_id, cap)
    assert result.status_code == 200, result.text
    return result.json()


def assert_accepted(receipt, expected, witness):
    assert receipt["revision_digest"] == expected["revision_digest"]
    assert receipt["approval_id"] == expected["approval_id"]
    assert receipt["capability_id"] == expected["capability_id"]
    assert receipt["state"] == "SUBMITTED_AWAITING_CLAIM"
    assert receipt["hold_reason"] is None
    assert receipt["availability_proof_accepted"] is True
    assert receipt["can_claim"] is False and receipt["can_publish"] is False
    assert receipt["can_submit"] is False
    assert receipt["accepted_witness_sha256"] == hashlib.sha256(raw(witness)).hexdigest()
    exact_uuid(receipt["task_id"])
    assert len(receipt["shots"]) == len(expected["revision"]["shots"])
    ids = set()
    for shot, source in zip(receipt["shots"], expected["revision"]["shots"], strict=True):
        exact_uuid(shot["shot_task_id"])
        ids.add(shot["shot_task_id"])
        assert shot["shot_id"] == source["shot_id"] and shot["ordinal"] == source["ordinal"]
        for name in ("request_id", "recipe_sha256", "dispatcher_fingerprint"):
            assert shot[name] == source["recipe"][name]
        assert shot["state"] == "PENDING" and shot.get("graph_sha256") is None
    assert len(ids) == len(receipt["shots"])
    independent_mapping = {
        "schema": "picotoopet.prepared-director-shot-mapping/1",
        "revision_digest": expected["revision_digest"], "approval_id": expected["approval_id"],
        "capability_id": expected["capability_id"], "project_task_id": receipt["task_id"],
        "shots": [{k: v for k, v in shot.items() if k != "state"}
                  for shot in receipt["shots"]],
    }
    assert receipt["shot_mapping_sha256"] == hashlib.sha256(raw(independent_mapping)).hexdigest()
    # Historical receipt never exposes original witness, nonce, or private grant.
    assert "nonce" not in receipt and "accepted_witness_json" not in receipt
    assert "credential_grant_sha256" not in receipt and "owner_credential_id" not in receipt


def test_real_core_challenge_and_atomic_exact_project_submission(core, tmp_path, monkeypatch):
    settings, app, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    before = old_facts(db)
    earlier = time.time_ns() // 1_000_000
    reply = challenge(client, digest, approval_id, cap)
    if reply.status_code == 404:
        pytest.fail("PREPARED_DIRECTOR_SUBMISSION_RED: availability challenge route absent")
    assert reply.status_code == 200, reply.text
    expected = reply.json()
    assert expected["schema"] == SCHEMA
    assert expected["revision_digest"] == digest and expected["approval_id"] == approval_id
    assert expected["capability_id"] == cap.capability_id
    assert expected["worker_key_id"] == cap.worker_key_id and expected["executor_id"] == EXECUTOR
    assert expected["producer_profile"] == PROFILE
    assert expected["build_sha256"] == BUILD and expected["renderer_contract_sha256"] == CONTRACT
    assert expected["runtime_manifest_sha256"] == RUNTIME
    assert expected["revision"] == revision(19)
    assert earlier < expected["expires_unix_ms"] <= time.time_ns() // 1_000_000 + 30_000
    assert time.time_ns() // 1_000_000 < expected["expires_unix_ms"]
    nonce_digest = hashlib.sha256(expected["nonce"].encode("ascii")).hexdigest()
    row = rows(db, CHALLENGES)[0]
    assert row["nonce_digest"] == nonce_digest and "nonce" not in row
    assert row["expected_payload_sha256"] == hashlib.sha256(
        encode_unsigned_availability_payload(raw(expected))
    ).hexdigest()
    assert row["consumed_at_unix_ms"] is None
    assert rows(db, SUBMISSIONS) == rows(db, SHOTS) == ()
    assert old_facts(db) == before
    # Unsigned legacy action is still not submission authority.
    held = client.post(PREFIX + "/" + digest + "/submit", json={
        "revision_digest": digest, "approval_id": approval_id,
    }, headers=headers(DEVICE))
    assert held.status_code == 409 and old_facts(db) == before

    witness = sign(expected)
    accepted = submit(client, digest, witness)
    assert accepted.status_code == 200, accepted.text
    receipt = accepted.json()
    assert_accepted(receipt, expected, witness)
    task = app.state.services.queue.get(receipt["task_id"])
    assert task.task_type == PREPARED_PROJECT_TASK_TYPE and task.status is TaskStatus.QUEUED
    assert task.attempt_count == 0
    task_row = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (task.task_id,))
    assert task_row["cloud_policy"] == CloudPolicy.LOCAL_ONLY.value
    assert task_row["lease_owner"] is None and task_row["lease_expires_at"] is None
    assert len(rows(db, SUBMISSIONS)) == 1 and len(rows(db, SHOTS)) == 19
    assert rows(db, SUBMISSIONS)[0]["task_id"] == task.task_id
    assert rows(db, SUBMISSIONS)[0]["shot_mapping_sha256"] == receipt["shot_mapping_sha256"]
    assert rows(db, CHALLENGES)[0]["consumed_at_unix_ms"] is not None
    assert rows(db, CHALLENGES)[0]["accepted_witness_sha256"] == receipt["accepted_witness_sha256"]
    assert all(rows(db, table) == before[table] for table in OLD_TABLES)
    assert len(rows(db, "tasks")) == len(before["tasks"]) + 1
    assert len(rows(db, "task_events")) == len(before["task_events"]) + 1
    assert len(rows(db, "event_outbox")) == len(before["event_outbox"]) + 1
    assert rows(db, "task_attempts") == before["task_attempts"]
    safe_payload = json.loads(task_row["payload_json"])
    assert safe_payload == {
        "revision_digest": digest, "approval_id": approval_id,
        "capability_id": cap.capability_id,
        "accepted_witness_sha256": receipt["accepted_witness_sha256"],
        "shot_count": len(expected["revision"]["shots"]),
        "planned_frames": expected["revision"]["planned_frames"],
    }
    event = rows(db, "event_outbox")[-1]
    assert event["topic"] == "task.updated"
    assert json.loads(event["payload_json"])["payload"] == safe_payload
    private_grant = db.fetchone(
        "SELECT credential_grant_sha256 FROM prepared_project_approvals WHERE approval_id=?",
        (approval_id,),
    )[0]
    for forbidden in (expected["nonce"], witness["signature"], private_grant,
                      "credential_grant_sha256", "accepted_witness_json"):
        assert forbidden not in task_row["payload_json"] and forbidden not in event["payload_json"]
    assert history(client, digest).json() == receipt
    actual_project = client.get(PREFIX + "/" + digest, headers=headers(DEVICE))
    assert actual_project.status_code == 200 and actual_project.json()["task_id"] == task.task_id
    snapshot = facts(db)
    assert app.state.services.queue.lease_next("synthetic-generic") is None
    assert submit(client, digest, witness).json() == receipt
    different = sign(dict(expected, nonce="f" * 64))
    assert submit(client, digest, different).status_code == 409
    assert challenge(client, digest, approval_id, cap).status_code == 409
    assert facts(db) == snapshot

    # Reopen actual same temporary Core database, not a fake replay object.
    client.close()
    app.state.services.close()
    restarted = create_app(settings)
    other = TestClient(restarted, client=("127.0.0.1", 51157))
    try:
        assert history(other, digest).json() == receipt
        assert submit(other, digest, witness).json() == receipt
        assert facts(restarted.state.services.database) == snapshot
    finally:
        other.close()
        restarted.state.services.close()


def test_challenge_requires_current_exact_owner_registration_and_device_auth(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    draft = post_preview(client).json()
    digest = draft["revision_digest"]
    unknown = "10000000-0000-4000-8000-000000000003"
    assert challenge(client, digest, unknown, cap).status_code in (403, 404, 409)
    digest, approval_id = approved(client)
    before = facts(db)
    for changed in (
        {"approval_id": unknown}, {"capability_id": unknown},
        {"worker_key_id": "wk-" + "9" * 40}, {"executor_id": "other-executor"},
        {"revision_digest": "e" * 64}, {"owner_approved": True},
    ):
        result = challenge(client, digest, approval_id, cap, changes=changed)
        assert result.status_code in (400, 403, 404, 409, 422)
        assert facts(db) == before
    for token in (OWNER, "untrusted-synthetic-device"):
        assert challenge(client, digest, approval_id, cap, token=token).status_code == 401
    action = raw(challenge_body(digest, approval_id, cap))
    duplicate = action.replace(b'"approval_id":', b'"approval_id":"bad","approval_id":', 1)
    assert duplicate != action
    endpoint = PREFIX + "/" + digest + "/availability-challenge"
    assert client.post(endpoint, content=duplicate, headers=headers(DEVICE)).status_code == 422
    assert client.post(endpoint, content=action + b" " * 2048,
                       headers=headers(DEVICE)).status_code == 413
    assert client.post(endpoint, content=action, headers={
        **headers(DEVICE), "Content-Type": "text/plain",
    }).status_code == 415
    assert facts(db) == before
    valid = issued(client, digest, approval_id, cap)
    assert challenge(client, digest, approval_id, cap).status_code == 409
    assert len(rows(db, CHALLENGES)) == 1 and rows(db, SUBMISSIONS) == ()
    assert history(client, digest).status_code == 404
    assert history(client, digest, token=OWNER).status_code == 401
    assert valid["approval_id"] == approval_id


def test_expired_nonce_can_refresh_same_owner_scope_without_creating_work(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    initial = issued(client, digest, approval_id, cap)
    # Actual persisted synthetic past challenge with matching exact signed payload,
    # not a mocked clock or a mismatch-only negative.
    expired = dict(initial, expires_unix_ms=time.time_ns() // 1_000_000 - 1)
    db.execute(
        f"UPDATE {CHALLENGES} SET issued_at_unix_ms=?,expires_unix_ms=?,"
        "expected_payload_sha256=?",
        (expired["expires_unix_ms"] - 30_000, expired["expires_unix_ms"], hashlib.sha256(
            encode_unsigned_availability_payload(raw(expired))
        ).hexdigest()),
    )
    before = facts(db)
    denied = submit(client, digest, sign(expired))
    assert denied.status_code in (403, 409, 422)
    assert facts(db) == before
    refreshed = issued(client, digest, approval_id, cap)
    assert refreshed["nonce"] != initial["nonce"] and refreshed["approval_id"] == approval_id
    assert len(rows(db, CHALLENGES)) == 2 and rows(db, SUBMISSIONS) == ()
    # Refresh consumes no owner approval or task.
    assert db.scalar("SELECT COUNT(*) FROM prepared_project_approvals") == 1
    assert submit(client, digest, sign(refreshed)).status_code == 200


def test_challenge_expiry_never_exceeds_current_owner_expiry(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    expiry = datetime.now(UTC) + timedelta(seconds=10)
    db.execute("UPDATE prepared_project_approvals SET expires_at=? WHERE approval_id=?",
               (expiry.isoformat(), approval_id))
    result = issued(client, digest, approval_id, cap)
    since_epoch = expiry - datetime(1970, 1, 1, tzinfo=UTC)
    exact_owner_ms = (since_epoch.days * 86_400_000 + since_epoch.seconds * 1000
                      + since_epoch.microseconds // 1000)
    assert result["expires_unix_ms"] <= exact_owner_ms
    assert result["expires_unix_ms"] > time.time_ns() // 1_000_000
    assert rows(db, SUBMISSIONS) == ()


def test_different_or_bad_signed_witness_does_not_consume_nonce(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    expected = issued(client, digest, approval_id, cap)
    valid = sign(expected)
    before = facts(db)
    bad_signature = dict(valid, signature="0" * 127 + "1")
    bad_pin = sign(dict(expected, runtime_manifest_sha256="f" * 64))
    bad_approval = sign(dict(expected, approval_scope_sha256="f" * 64))
    for bad in (bad_signature, bad_pin, bad_approval):
        assert submit(client, digest, bad).status_code in (403, 409, 422)
        assert facts(db) == before
    # Raw oversized or duplicate fields must not be last-wins parsed by HTTP.
    duplicate = raw(valid).replace(b'"nonce":', b'"nonce":"0","nonce":', 1)
    assert duplicate != raw(valid)
    for body in (duplicate, raw(valid) + b" " * (160 << 10)):
        denied = client.post(PREFIX + "/" + digest + "/submit-witness", content=body,
                             headers=headers(DEVICE))
        assert denied.status_code in (413, 422)
        assert facts(db) == before
    assert submit(client, digest, valid, token=OWNER).status_code == 401
    assert facts(db) == before
    assert submit(client, digest, valid).status_code == 200


def revoke_scope(client, db, digest, approval_id, cap, monkeypatch, kind, tmp_path):
    if kind == "owner-revoked":
        response = client.post(PREFIX + "/" + digest + "/owner-revoke", json={
            "revision_digest": digest, "approval_id": approval_id,
        }, headers=headers(OWNER))
        assert response.status_code == 200
    elif kind == "owner-expired":
        now = datetime.now(UTC)
        db.execute("UPDATE prepared_project_approvals SET approved_at=?,expires_at=? "
                   "WHERE approval_id=?", ((now - timedelta(hours=2)).isoformat(),
                                           (now - timedelta(hours=1)).isoformat(), approval_id))
    elif kind == "registry-lost":
        monkeypatch.setenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE",
                           str(tmp_path / "synthetic-registry-absent"))
    elif kind == "owner-token-rotated":
        # Same actor/credential/revision but changed actual token fingerprint.
        services = client.app.state.services
        grants = services.settings.owner_review_registry.credentials
        rotated = grants[0].model_copy(update={"token_sha256": owner_token_fingerprint("e" * 64)})
        services.settings = services.settings.model_copy(update={
            "owner_review_registry": OwnerReviewRegistry(credentials=(rotated, *grants[1:])),
        })
    elif kind == "capability-revoked":
        confirm_revoke(monkeypatch, cap.capability_id)
        PreparedDirectorProducerRegistry(db).revoke_from_local_console(cap.capability_id)
    else:
        monkeypatch.setattr("builtins.input", lambda prompt: prompt.split("[")[1].split("]")[0])
        worker_pairing.PairedWorkerTrust(db).revoke_from_local_console(cap.worker_key_id)


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-expired", "registry-lost",
                                 "owner-token-rotated", "capability-revoked", "key-revoked"])
def test_current_authority_loss_before_submission_blocks_nonce_and_queue(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    expected = issued(client, digest, approval_id, cap)
    revoke_scope(client, db, digest, approval_id, cap, monkeypatch, kind, tmp_path)
    before = facts(db)
    assert submit(client, digest, sign(expected)).status_code in (403, 409, 422)
    assert challenge(client, digest, approval_id, cap).status_code in (403, 409)
    assert facts(db) == before


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-expired", "registry-lost",
                                 "owner-token-rotated", "capability-revoked", "key-revoked"])
def test_exact_accepted_replay_after_authority_loss_is_historical_hold_only(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    expected = issued(client, digest, approval_id, cap)
    witness = sign(expected)
    accepted = submit(client, digest, witness)
    assert accepted.status_code == 200
    original = accepted.json()
    revoke_scope(client, db, digest, approval_id, cap, monkeypatch, kind, tmp_path)
    before = facts(db)
    observed = history(client, digest)
    assert observed.status_code == 200
    historical = observed.json()
    assert historical["task_id"] == original["task_id"] and historical["shots"] == original["shots"]
    assert historical["state"] == "SUBMITTED_HELD" and historical["hold_reason"]
    assert historical["availability_proof_accepted"] is True
    assert not historical["can_claim"] and not historical["can_submit"]
    assert not historical["can_publish"]
    replay = submit(client, digest, witness)
    assert replay.status_code == 200 and replay.json() == historical
    assert facts(db) == before


def test_cross_revision_duplicate_recipe_request_never_creates_partial_project(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    first = issued(client, digest, approval_id, cap)
    assert submit(client, digest, sign(first)).status_code == 200
    changed = revision(19)
    changed["shots"][0]["recipe"]["seed"] -= 1
    second_digest, second_approval = approved(client, changed)
    assert second_digest != digest
    before_challenge = facts(db)
    second = challenge(client, second_digest, second_approval, cap)
    # A domain duplicate can be detected before issuance or in submission, but
    # never create even a partial queue/task/shot or consume an invalid proof.
    if second.status_code == 200:
        before = facts(db)
        result = submit(client, second_digest, sign(second.json()))
        assert result.status_code == 409
        assert facts(db) == before
    else:
        assert second.status_code == 409
        assert facts(db) == before_challenge
    assert len(rows(db, SUBMISSIONS)) == 1 and len(rows(db, SHOTS)) == 19
    assert len(rows(db, "tasks")) == 1


def test_actual_sqlite_outbox_abort_rolls_back_every_new_submission_fact(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    expected = issued(client, digest, approval_id, cap)
    witness = sign(expected)
    before = facts(db)
    # Real SQLite failure after transactional writes, not a mocked queue.
    db.execute("CREATE TRIGGER synthetic_abort_outbox BEFORE INSERT ON event_outbox "
               "BEGIN SELECT RAISE(ABORT, 'synthetic R9 outbox failure'); END")
    try:
        rejected = submit(client, digest, witness)
        assert rejected.status_code in (409, 500, 503)
        assert facts(db) == before
    finally:
        db.execute("DROP TRIGGER synthetic_abort_outbox")
    accepted = submit(client, digest, witness)
    assert accepted.status_code == 200
    assert_accepted(accepted.json(), expected, witness)


def test_corrupt_persisted_shot_identity_cannot_be_returned_as_valid_replay(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    expected = issued(client, digest, approval_id, cap)
    witness = sign(expected)
    receipt = submit(client, digest, witness).json()
    assert_accepted(receipt, expected, witness)
    before_mutation = facts(db)
    try:
        db.execute(f"UPDATE {SHOTS} SET recipe_sha256=? WHERE shot_task_id=?",
                   ("f" * 64, receipt["shots"][0]["shot_task_id"]))
    except sqlite3.IntegrityError:
        # A database-level immutable fact constraint is also fail closed.
        assert history(client, digest).json() == receipt
        assert submit(client, digest, witness).json() == receipt
        assert facts(db) == before_mutation
        return
    before = facts(db)
    assert history(client, digest).status_code in (409, 422)
    assert submit(client, digest, witness).status_code in (409, 422)
    assert facts(db) == before



def test_old_trusted_key_without_distinct_capability_still_holds(core, monkeypatch):
    _, _, client, db = core
    monkeypatch.setattr(worker_pairing, "_require_local_console", lambda _: OPERATOR)
    monkeypatch.setattr("builtins.input", lambda prompt: prompt.split("[")[1].split("]")[0])
    key_id = worker_pairing.PairedWorkerTrust(db).enroll_from_local_console(
        EXECUTOR, PUBLIC_KEY.hex(), trust_model=TRUST,
    )
    digest, approval_id = approved(client)
    before = facts(db)
    denied = client.post(PREFIX + "/" + digest + "/availability-challenge", json={
        "revision_digest": digest, "approval_id": approval_id,
        "capability_id": "10000000-0000-4000-8000-000000000003",
        "worker_key_id": key_id, "executor_id": EXECUTOR,
    }, headers=headers(DEVICE))
    assert denied.status_code in (403, 404, 409)
    assert facts(db) == before


def test_per_capability_active_nonce_limit_never_mints_unbounded_challenges(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    for index in range(4):
        selected = revision(19)
        selected["shots"][0]["recipe"]["seed"] -= index
        digest, approval_id = approved(client, selected)
        before = facts(db)
        response = challenge(client, digest, approval_id, cap)
        if index < 3:
            assert response.status_code == 200
        else:
            assert response.status_code == 409
            assert facts(db) == before
    assert len(rows(db, CHALLENGES)) == 3
    assert rows(db, SUBMISSIONS) == rows(db, "tasks") == ()



def test_rotated_owner_before_first_nonce_never_enables_approval(core, tmp_path, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    revoke_scope(client, db, digest, approval_id, cap, monkeypatch,
                 "owner-token-rotated", tmp_path)
    before = facts(db)
    assert challenge(client, digest, approval_id, cap).status_code in (403, 409)
    assert facts(db) == before


@pytest.mark.parametrize("rotation_read", [2, 3])
def test_same_revision_owner_rotation_during_atomic_acceptance_rolls_back(
    core, monkeypatch, rotation_read,
):
    from picotoopet_core.api.routes import prepared_projects

    settings, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    witness = sign(issued(client, digest, approval_id, cap))
    grants = settings.owner_review_registry.credentials
    rotated = grants[0].model_copy(update={"token_sha256": owner_token_fingerprint("e" * 64)})
    changed = OwnerReviewRegistry(credentials=(rotated, *grants[1:]))
    calls = 0

    def current(_settings):
        nonlocal calls
        calls += 1
        return changed if calls >= rotation_read else settings.owner_review_registry

    # Actual current registry changes between signature verification and write,
    # or after write but before the transaction commits; no mocked DB/crypto.
    monkeypatch.setattr(prepared_projects, "current_production_registry", current)
    before = facts(db)
    denied = submit(client, digest, witness)
    assert denied.status_code in (403, 409)
    assert calls >= rotation_read and facts(db) == before


def test_valid_but_changed_issued_shot_uuid_cannot_replace_original_mapping(core, monkeypatch):
    _, _, client, db = core
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    expected = issued(client, digest, approval_id, cap)
    witness = sign(expected)
    original = submit(client, digest, witness).json()
    assert_accepted(original, expected, witness)
    original_id = original["shots"][0]["shot_task_id"]
    replacement = "10000000-0000-4000-8000-000000000099"
    exact_uuid(replacement)
    assert replacement != original_id
    before = facts(db)
    assert submit(client, digest, witness).json() == original
    db.execute(
        f"UPDATE {SHOTS} SET shot_task_id=? WHERE shot_task_id=?",
        (replacement, original_id),
    )
    assert db.scalar(f"SELECT COUNT(*) FROM {SHOTS} WHERE shot_task_id=?", (replacement,)) == 1
    corrupted = facts(db)
    assert history(client, digest).status_code == 409
    assert submit(client, digest, witness).status_code == 409
    assert facts(db) == corrupted
    # Restore only the synthetic damaged row; original exact issued receipt remains valid.
    db.execute(f"UPDATE {SHOTS} SET shot_task_id=? WHERE shot_task_id=?",
               (original_id, replacement))
    assert history(client, digest).json() == original
    assert submit(client, digest, witness).json() == original
    assert facts(db) == before
