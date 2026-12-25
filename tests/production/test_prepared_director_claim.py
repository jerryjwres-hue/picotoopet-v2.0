"""Real Core synthetic signed claim/lease tests; no actual renderer/reservation/POST."""

from __future__ import annotations

import hashlib
import json
import time
from datetime import UTC, datetime, timedelta
from uuid import UUID

import pytest
from test_prepared_director_claim_codec import SCHEMA, signed_claim
from test_prepared_director_submission import (
    approved,
    create_capability,
    facts,
    history,
    issued,
    revoke_scope,
    rows,
    sign,
    submit,
)
from test_prepared_director_submission import core as core
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, headers
from test_prepared_project_models import raw

from picotoopet_core.domain.enums import TaskStatus
from picotoopet_core.production.prepared_director_claim_codec import (
    encode_unsigned_claim_payload,
)
from picotoopet_core.queue.state_machine import InvalidTransitionError

CLAIM_CHALLENGES = "prepared_director_claim_challenges"
CLAIMS = "prepared_director_project_claims"


def sha(data):
    return hashlib.sha256(data).hexdigest()


def claim_facts(db):
    return {**facts(db), CLAIM_CHALLENGES: rows(db, CLAIM_CHALLENGES), CLAIMS: rows(db, CLAIMS)}


def setup_submission(client, db, monkeypatch):
    cap = create_capability(db, monkeypatch)
    digest, approval_id = approved(client)
    initial = issued(client, digest, approval_id, cap)
    availability = sign(initial)
    accepted = submit(client, digest, availability)
    assert accepted.status_code == 200, accepted.text
    return cap, digest, approval_id, availability, accepted.json()


def graph_proposal(submission):
    return [{
        "shot_task_id": shot["shot_task_id"],
        # Invented test digest only. Real native graphs are measured after UUID.
        "graph_sha256": sha(("synthetic-graph/" + shot["shot_task_id"]).encode("ascii")),
    } for shot in submission["shots"]]


def challenge_body(submission, cap):
    return {
        "revision_digest": submission["revision_digest"],
        "project_task_id": submission["task_id"],
        "approval_id": submission["approval_id"], "capability_id": cap.capability_id,
        "worker_key_id": cap.worker_key_id, "executor_id": cap.executor_id,
        "accepted_witness_sha256": submission["accepted_witness_sha256"],
        "shot_mapping_sha256": submission["shot_mapping_sha256"],
        "graphs": graph_proposal(submission),
    }


def claim_challenge(client, digest, submission, cap, *, token=DEVICE, changes=None):
    body = challenge_body(submission, cap)
    body.update(changes or {})
    return client.post(
        PREFIX + "/" + digest + "/claim-challenge", content=raw(body), headers=headers(token),
    )


def issue(client, digest, submission, cap):
    response = claim_challenge(client, digest, submission, cap)
    assert response.status_code == 200, response.text
    return response.json()


def claim(client, digest, witness, token=DEVICE):
    return client.post(
        PREFIX + "/" + digest + "/claim-witness", content=raw(witness), headers=headers(token),
    )


def claim_history(client, digest, token=DEVICE):
    return client.get(PREFIX + "/" + digest + "/claim", headers=headers(token))


def lease_receipt_sha(value):
    names = (
        "project_task_id", "revision_digest", "approval_id", "approval_scope_sha256",
        "capability_id", "worker_key_id", "executor_id", "accepted_witness_sha256",
        "shot_mapping_sha256", "claim_witness_sha256", "lease_id", "attempt_id",
        "lease_token_sha256", "claimed_at_unix_ms", "lease_expires_unix_ms",
    )
    return sha(raw({
        "schema": "picotoopet.prepared-director-project-lease/1",
        **{name: value[name] for name in names},
    }))


def assert_fresh_claim(receipt, expected, witness, db):
    for name in (
        "project_task_id", "revision_digest", "approval_id", "approval_scope_sha256",
        "capability_id", "worker_key_id", "executor_id", "accepted_witness_sha256",
        "shot_mapping_sha256", "shots",
    ):
        assert receipt[name] == expected[name]
    assert receipt["state"] == "CLAIMED_AWAITING_RESERVATION"
    assert receipt["hold_reason"] is None
    assert receipt["can_reserve"] is False and receipt["can_publish"] is False
    assert receipt["claim_witness_sha256"] == sha(raw(witness))
    for name in ("lease_id", "attempt_id"):
        assert str(UUID(receipt[name])) == receipt[name]
    token = receipt["lease_token"]
    assert len(token) == 64 and len(bytes.fromhex(token)) == 32 and token == token.lower()
    assert receipt["lease_token_sha256"] == sha(token.encode("ascii"))
    assert 0 < receipt["lease_expires_unix_ms"] - receipt["claimed_at_unix_ms"] <= 120_000
    assert receipt["lease_receipt_sha256"] == lease_receipt_sha(receipt)
    durable = json.dumps(claim_facts(db), sort_keys=True, default=str)
    assert token not in durable
    assert "lease_token" not in witness
    assert len(rows(db, CLAIMS)) == 1
    stored = rows(db, CLAIMS)[0]
    assert stored["lease_token_sha256"] == receipt["lease_token_sha256"]
    assert stored["lease_receipt_sha256"] == receipt["lease_receipt_sha256"]


def without_token(receipt):
    return {k: v for k, v in receipt.items() if k != "lease_token"}


def test_real_signed_claim_atomic_queue_lease_and_one_time_token(core, monkeypatch):
    settings, app, client, db = core
    cap, digest, _, availability, submission = setup_submission(client, db, monkeypatch)
    before_existing = facts(db)
    response = claim_challenge(client, digest, submission, cap)
    if response.status_code == 404:
        pytest.fail("PREPARED_DIRECTOR_CLAIM_RED: dedicated claim challenge route absent")
    assert response.status_code == 200, response.text
    expected = response.json()
    assert expected["schema"] == SCHEMA
    for field in ("revision_digest", "approval_id", "capability_id",
                  "accepted_witness_sha256", "shot_mapping_sha256"):
        assert expected[field] == submission[field]
    assert expected["project_task_id"] == submission["task_id"]
    assert expected["worker_key_id"] == cap.worker_key_id
    for field in ("build_sha256", "renderer_contract_sha256", "runtime_manifest_sha256"):
        assert expected[field] == getattr(cap, field)
    for actual, original, graph in zip(
        expected["shots"], submission["shots"], graph_proposal(submission), strict=True,
    ):
        assert actual == {**{k: v for k, v in original.items() if k != "state"},
                          **graph}
    assert 0 < expected["expires_unix_ms"] - time.time_ns() // 1_000_000 <= 30_000
    nonce = rows(db, CLAIM_CHALLENGES)[0]
    assert nonce["nonce_digest"] == sha(expected["nonce"].encode("ascii"))
    assert "nonce" not in nonce
    assert nonce["expected_payload_sha256"] == sha(
        encode_unsigned_claim_payload(raw(expected))
    )
    assert rows(db, CLAIMS) == () and facts(db) == before_existing
    witness = signed_claim(expected)
    receipt_response = claim(client, digest, witness)
    assert receipt_response.status_code == 200, receipt_response.text
    receipt = receipt_response.json()
    assert_fresh_claim(receipt, expected, witness, db)
    task_id = submission["task_id"]
    task = app.state.services.queue.get(task_id)
    assert task.status is TaskStatus.RUNNING and task.attempt_count == 1
    task_row = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (task_id,))
    assert task_row["lease_owner"] == cap.executor_id
    lease_expiry = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=receipt["lease_expires_unix_ms"],
    )
    assert datetime.fromisoformat(task_row["lease_expires_at"]) == lease_expiry
    assert len(rows(db, "task_attempts")) == 1
    attempt = rows(db, "task_attempts")[0]
    assert attempt["attempt_id"] == receipt["attempt_id"]
    assert attempt["worker_id"] == cap.executor_id
    assert attempt["finished_at"] is None and attempt["status"] == TaskStatus.RUNNING.value
    assert len(rows(db, "task_events")) == len(before_existing["task_events"]) + 1
    assert len(rows(db, "event_outbox")) == len(before_existing["event_outbox"]) + 1
    assert rows(db, "prepared_director_shots") == before_existing["prepared_director_shots"]
    assert rows(db, "production_jobs") == before_existing["production_jobs"]
    assert rows(db, "production_attempts") == before_existing["production_attempts"]
    assert rows(db, "production_worker_challenges") == (
        before_existing["production_worker_challenges"]
    )
    assert rows(db, CLAIM_CHALLENGES)[0]["accepted_witness_sha256"] == (
        receipt["claim_witness_sha256"]
    )
    current = history(client, digest).json()
    assert current["task_id"] == task_id and current["state"] == "CLAIMED_AWAITING_RESERVATION"
    assert current["shots"] == submission["shots"] and current["can_claim"] is False
    project = client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()
    assert project["task_id"] == task_id and project["state"] == "CLAIMED_AWAITING_RESERVATION"
    observed = claim_history(client, digest).json()
    assert observed == without_token(receipt) and "lease_token" not in observed
    snapshot = claim_facts(db)
    assert claim(client, digest, witness).json() == observed
    assert submit(client, digest, availability).json() == current
    assert claim_challenge(client, digest, submission, cap).status_code == 409
    with pytest.raises(InvalidTransitionError):
        app.state.services.queue.renew_lease(task_id, worker_id=cap.executor_id)
    with pytest.raises(InvalidTransitionError):
        app.state.services.queue.complete_leased(task_id, worker_id=cap.executor_id)
    assert task_id not in app.state.services.queue.recover_expired_leases(
        now=lease_expiry + timedelta(seconds=1),
    )
    assert claim_facts(db) == snapshot

    # Actual restart of the same temporary DB; no reissued bearer or new attempt.
    from fastapi.testclient import TestClient

    from picotoopet_core.api.app import create_app

    client.close()
    app.state.services.close()
    reopened = create_app(settings)
    other = TestClient(reopened, client=("127.0.0.1", 51157))
    try:
        assert claim_history(other, digest).json() == observed
        assert claim(other, digest, witness).json() == observed
        assert claim_facts(reopened.state.services.database) == snapshot
    finally:
        other.close()
        reopened.state.services.close()


def test_challenge_exact_mapping_graph_proposal_and_raw_auth_boundaries(core, monkeypatch):
    _, _, client, db = core
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    before = claim_facts(db)
    graphs = graph_proposal(submission)
    bad_graphs = list(reversed(graphs))
    for changes in (
        {"project_task_id": "20000000-0000-4000-8000-000000000099"},
        {"accepted_witness_sha256": "f" * 64}, {"shot_mapping_sha256": "f" * 64},
        {"worker_key_id": "wk-" + "9" * 40}, {"executor_id": "other-synthetic"},
        {"graphs": bad_graphs}, {"graphs": graphs[:-1]}, {"lease_token": "fake"},
        {"graphs": [dict(graphs[0], graph_sha256="0" * 64), *graphs[1:]]},
        {"graphs": [graphs[0], dict(graphs[1], graph_sha256=graphs[0]["graph_sha256"]),
                    *graphs[2:]]},
        {"graphs": [dict(graphs[0], graph={"arbitrary": True}), *graphs[1:]]},
    ):
        assert claim_challenge(client, digest, submission, cap, changes=changes).status_code in (
            400, 403, 409, 422,
        )
        assert claim_facts(db) == before
    assert claim_challenge(client, digest, submission, cap, token=OWNER).status_code == 401
    endpoint = PREFIX + "/" + digest + "/claim-challenge"
    body = raw(challenge_body(submission, cap))
    duplicate = body.replace(b'"shot_task_id":', b'"shot_task_id":"bad","shot_task_id":', 1)
    assert duplicate != body
    assert client.post(endpoint, content=duplicate, headers=headers(DEVICE)).status_code == 422
    assert client.post(endpoint, content=body + b" " * (64 << 10),
                       headers=headers(DEVICE)).status_code == 413
    assert claim_facts(db) == before
    expected = issue(client, digest, submission, cap)
    assert claim_challenge(client, digest, submission, cap).status_code == 409
    assert claim_history(client, digest).status_code == 404
    assert claim_history(client, digest, token=OWNER).status_code == 401
    assert expected["shot_mapping_sha256"] == submission["shot_mapping_sha256"]


def test_valid_but_altered_signed_graph_or_scope_cannot_consume_claim_nonce(core, monkeypatch):
    _, _, client, db = core
    cap, digest, _, availability, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    before = claim_facts(db)
    graph_changed = json.loads(raw(expected))
    graph_changed["shots"][0]["graph_sha256"] = "f" * 64
    for witness in (
        availability, signed_claim(dict(expected, nonce=availability["nonce"])),
        signed_claim(graph_changed),
        signed_claim(dict(expected, accepted_witness_sha256="f" * 64)),
        dict(signed_claim(expected), signature="0" * 127 + "1"),
    ):
        assert claim(client, digest, witness).status_code in (403, 409, 422)
        assert claim_facts(db) == before
    signed = signed_claim(expected)
    envelope = raw(signed)
    duplicate = envelope.replace(b'"nonce":', b'"nonce":"bad","nonce":', 1)
    assert duplicate != envelope
    endpoint = PREFIX + "/" + digest + "/claim-witness"
    assert client.post(endpoint, content=duplicate, headers=headers(DEVICE)).status_code == 422
    assert client.post(endpoint, content=envelope + b" " * (64 << 10),
                       headers=headers(DEVICE)).status_code == 413
    assert client.post(endpoint, content=envelope, headers={
        **headers(DEVICE), "Content-Type": "text/plain",
    }).status_code == 415
    assert claim_facts(db) == before
    first = claim(client, digest, signed)
    assert first.status_code == 200
    after = claim_facts(db)
    assert claim(client, digest, signed_claim(dict(expected, nonce="f" * 64))).status_code == 409
    assert claim_facts(db) == after


def test_expired_claim_nonce_refreshes_same_owner_scope_no_new_prompt(core, monkeypatch):
    _, _, client, db = core
    cap, digest, approval_id, _, submission = setup_submission(client, db, monkeypatch)
    initial = issue(client, digest, submission, cap)
    expired = dict(initial, expires_unix_ms=time.time_ns() // 1_000_000 - 1)
    db.execute(f"UPDATE {CLAIM_CHALLENGES} SET issued_at_unix_ms=?,expires_unix_ms=?,"
               "expected_payload_sha256=?", (expired["expires_unix_ms"] - 30_000,
                                             expired["expires_unix_ms"], sha(
        encode_unsigned_claim_payload(raw(expired))
    )))
    before = claim_facts(db)
    assert claim(client, digest, signed_claim(expired)).status_code in (403, 409)
    assert claim_facts(db) == before
    fresh = issue(client, digest, submission, cap)
    assert fresh["nonce"] != initial["nonce"] and fresh["approval_id"] == approval_id
    assert db.scalar("SELECT COUNT(*) FROM prepared_project_approvals") == 1
    assert claim(client, digest, signed_claim(fresh)).status_code == 200


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-expired", "registry-lost",
                                 "owner-token-rotated", "capability-revoked", "key-revoked"])
def test_current_scope_loss_before_claim_never_consumes_nonce_or_leases(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap, digest, approval_id, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    revoke_scope(client, db, digest, approval_id, cap, monkeypatch, kind, tmp_path)
    before = claim_facts(db)
    assert claim(client, digest, signed_claim(expected)).status_code in (403, 409)
    assert claim_challenge(client, digest, submission, cap).status_code in (403, 409)
    assert claim_facts(db) == before and rows(db, CLAIMS) == ()


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-expired", "registry-lost",
                                 "owner-token-rotated", "capability-revoked", "key-revoked"])
def test_claim_historical_replay_after_current_scope_loss_never_reissues_token(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap, digest, approval_id, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    witness = signed_claim(expected)
    accepted = claim(client, digest, witness)
    assert accepted.status_code == 200
    original = accepted.json()
    revoke_scope(client, db, digest, approval_id, cap, monkeypatch, kind, tmp_path)
    before = claim_facts(db)
    observed = claim_history(client, digest)
    assert observed.status_code == 200
    held = observed.json()
    assert held["state"] == "CLAIMED_HELD" and held["hold_reason"]
    assert held["lease_id"] == original["lease_id"] and held["shots"] == original["shots"]
    assert "lease_token" not in held and held["can_reserve"] is False
    project_history = history(client, digest).json()
    assert project_history["state"] == "CLAIMED_HELD"
    assert project_history["task_id"] == submission["task_id"]
    project = client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()
    assert project["state"] == "CLAIMED_HELD" and project["task_id"] == submission["task_id"]
    assert claim(client, digest, witness).json() == held
    assert claim_challenge(client, digest, submission, cap).status_code in (403, 409)
    assert claim_facts(db) == before


def test_lease_expiry_is_held_and_never_renewed_or_reissued_by_replay(core, monkeypatch):
    from picotoopet_core.production import prepared_director_claim

    _, _, client, db = core
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    witness = signed_claim(expected)
    accepted = claim(client, digest, witness)
    assert accepted.status_code == 200
    receipt = accepted.json()
    before = claim_facts(db)
    # Deterministic future clock for this disposable historical read only;
    # stored original lease receipt and signed acceptance remain unchanged.
    expired = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=receipt["lease_expires_unix_ms"] + 1,
    )
    monkeypatch.setattr(prepared_director_claim, "_utc_now", lambda: expired)
    held = claim_history(client, digest).json()
    assert held["state"] == "CLAIMED_HELD" and held["hold_reason"] == "LEASE_EXPIRED"
    assert "lease_token" not in held and held["lease_id"] == receipt["lease_id"]
    assert history(client, digest).json()["state"] == "CLAIMED_HELD"
    assert client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()["state"] == (
        "CLAIMED_HELD"
    )
    assert claim(client, digest, witness).json() == held
    assert claim_facts(db) == before


def test_atomic_outbox_abort_never_leaves_lease_or_running_task(core, monkeypatch):
    _, _, client, db = core
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    witness = signed_claim(expected)
    before = claim_facts(db)
    db.execute("CREATE TRIGGER synthetic_claim_abort BEFORE INSERT ON event_outbox "
               "BEGIN SELECT RAISE(ABORT, 'synthetic claim outbox failure'); END")
    try:
        denied = claim(client, digest, witness)
        assert denied.status_code in (409, 500, 503)
        assert claim_facts(db) == before
    finally:
        db.execute("DROP TRIGGER synthetic_claim_abort")
    accepted = claim(client, digest, witness)
    assert accepted.status_code == 200
    assert_fresh_claim(accepted.json(), expected, witness, db)


@pytest.mark.parametrize("field,new", [
    ("lease_id", "20000000-0000-4000-8000-000000000099"),
    ("lease_token_sha256", "f" * 64),
])
def test_valid_shaped_changed_lease_identity_cannot_replace_original_receipt(
    core, monkeypatch, field, new,
):
    _, _, client, db = core
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    witness = signed_claim(expected)
    accepted = claim(client, digest, witness).json()
    assert_fresh_claim(accepted, expected, witness, db)
    observed = without_token(accepted)
    before = claim_facts(db)
    db.execute(f"UPDATE {CLAIMS} SET {field}=?", (new,))
    corrupted = claim_facts(db)
    assert claim_history(client, digest).status_code == 409
    assert claim(client, digest, witness).status_code == 409
    assert claim_facts(db) == corrupted
    db.execute(f"UPDATE {CLAIMS} SET {field}=?", (accepted[field],))
    assert claim_history(client, digest).json() == observed
    assert claim(client, digest, witness).json() == observed
    assert claim_facts(db) == before



def test_lease_expiry_is_capped_by_genuine_current_owner_grant(core, monkeypatch):
    from picotoopet_core.security.owner_principal import OwnerReviewRegistry

    settings, app, client, db = core
    grants = settings.owner_review_registry.credentials
    expiry = datetime.now(UTC) + timedelta(seconds=75)
    bounded = grants[0].model_copy(update={"expires_at": expiry})
    app.state.services.settings = settings.model_copy(update={
        "owner_review_registry": OwnerReviewRegistry(credentials=(bounded, *grants[1:])),
    })
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    receipt = claim(client, digest, signed_claim(expected)).json()
    assert_fresh_claim(receipt, expected, signed_claim(expected), db)
    delta = expiry - datetime(1970, 1, 1, tzinfo=UTC)
    exact_ms = delta.days * 86_400_000 + delta.seconds * 1000 + delta.microseconds // 1000
    assert receipt["lease_expires_unix_ms"] <= exact_ms
    assert receipt["lease_expires_unix_ms"] - receipt["claimed_at_unix_ms"] < 120_000


def test_current_same_revision_owner_rotation_after_staged_claim_writes_rolls_back(
    core, monkeypatch,
):
    from picotoopet_core.api.routes import prepared_projects
    from picotoopet_core.security.owner_principal import (
        OwnerReviewRegistry,
        owner_token_fingerprint,
    )

    settings, _, client, db = core
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    grants = settings.owner_review_registry.credentials
    rotated = grants[0].model_copy(update={"token_sha256": owner_token_fingerprint("e" * 64)})
    changed = OwnerReviewRegistry(credentials=(rotated, *grants[1:]))
    observed_staged = False

    def current(_settings):
        nonlocal observed_staged
        # Same actual SQLite connection sees own writes under transaction;
        # change only the external current-registry read when those writes exist.
        if rows(db, CLAIMS):
            observed_staged = True
            return changed
        return settings.owner_review_registry

    monkeypatch.setattr(prepared_projects, "current_production_registry", current)
    before = claim_facts(db)
    denied = claim(client, digest, signed_claim(expected))
    assert denied.status_code in (403, 409) and observed_staged
    assert claim_facts(db) == before


def test_nonce_expiring_during_final_signature_verification_cannot_be_backdated(core, monkeypatch):
    from picotoopet_core.production import prepared_director_claim

    _, _, client, db = core
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    expected = issue(client, digest, submission, cap)
    before = claim_facts(db)
    cutoff = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=expected["expires_unix_ms"],
    )
    instant = cutoff - timedelta(milliseconds=1)
    original_verify = prepared_director_claim.verify_claim_witness
    signature_checks = 0

    def verified(*args):
        nonlocal instant, signature_checks
        actual = original_verify(*args)
        signature_checks += 1
        if signature_checks == 2:
            # Real Ed25519 verification completed at the challenge boundary;
            # the previously sampled time is now stale.
            instant = cutoff
        return actual

    monkeypatch.setattr(prepared_director_claim, "_utc_now", lambda: instant)
    monkeypatch.setattr(prepared_director_claim, "verify_claim_witness", verified)
    response = claim(client, digest, signed_claim(expected))
    assert signature_checks >= 2
    assert response.status_code in (403, 409)
    assert claim_facts(db) == before


def test_historical_clock_rollback_cannot_make_lease_active(core, monkeypatch):
    from picotoopet_core.production import prepared_director_claim

    _, _, client, db = core
    cap, digest, _, _, submission = setup_submission(client, db, monkeypatch)
    witness = signed_claim(issue(client, digest, submission, cap))
    accepted = claim(client, digest, witness).json()
    assert_fresh_claim(accepted, witness, witness, db)
    before = claim_facts(db)
    earlier = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=accepted["claimed_at_unix_ms"] - 1,
    )
    monkeypatch.setattr(prepared_director_claim, "_utc_now", lambda: earlier)
    held = claim_history(client, digest).json()
    assert held["state"] == "CLAIMED_HELD" and held["hold_reason"] == "LEASE_CLOCK_REGRESSION"
    assert held["lease_id"] == accepted["lease_id"] and "lease_token" not in held
    assert history(client, digest).json()["state"] == "CLAIMED_HELD"
    assert client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()["state"] == (
        "CLAIMED_HELD"
    )
    assert claim(client, digest, witness).json() == held
    assert claim_facts(db) == before
