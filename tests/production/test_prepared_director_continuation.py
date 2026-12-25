"""Real isolated Core signed effective lease continuation; no actual renderer or POST."""

from __future__ import annotations

import importlib
import json
from datetime import UTC, datetime, timedelta
from uuid import UUID

import pytest
from test_prepared_director_claim import claim, claim_history, sha
from test_prepared_director_continuation_codec import (
    SCHEMA,
    continuation_receipt_sha,
    signed_continuation,
)
from test_prepared_director_reservation import (
    LEASE_HEADER,
    reservation_history,
    reservation_issue,
    reserve,
    setup_claim,
)
from test_prepared_director_reservation_codec import signed_reservation
from test_prepared_director_submission import core as core
from test_prepared_director_submission import revoke_scope, rows
from test_prepared_director_terminal import issue as terminal_issue
from test_prepared_director_terminal import settle, terminal_facts
from test_prepared_director_terminal_codec import signed_terminal
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, headers
from test_prepared_project_models import raw

from picotoopet_core.domain.enums import TaskStatus
from picotoopet_core.queue.state_machine import InvalidTransitionError

CHALLENGES = "prepared_director_continuation_challenges"
CONTINUATIONS = "prepared_director_lease_continuations"


def facts(db):
    return {**terminal_facts(db), CHALLENGES: rows(db, CHALLENGES),
            CONTINUATIONS: rows(db, CONTINUATIONS)}


def setup_two(client, db, monkeypatch, *, approval_seconds=3600):
    cap, digest, approval, _, availability, claim_witness, lease = setup_claim(
        client, db, monkeypatch, count=2, approval_seconds=approval_seconds,
    )
    witness = signed_reservation(reservation_issue(client, digest, lease))
    response = reserve(client, digest, lease, witness)
    assert response.status_code == 200, response.text
    return cap, digest, approval, availability, claim_witness, lease, witness, response.json()


def clock(monkeypatch, now_ms):
    from picotoopet_core.production import (
        prepared_director_claim,
        prepared_director_reservation,
        prepared_director_terminal,
    )

    moment = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(milliseconds=now_ms)
    modules = [prepared_director_claim, prepared_director_reservation, prepared_director_terminal]
    # On the true baseline the service module is absent; still exercise the
    # actual existing routes and real HTTP404 of the dedicated new endpoint.
    name = "picotoopet_core.production.prepared_director_continuation"
    try:
        modules.append(importlib.import_module(name))
    except ModuleNotFoundError as error:
        if error.name != name:
            raise
    for module in modules:
        monkeypatch.setattr(module, "_utc_now", lambda: moment)


def preceding(lease, latest=None):
    if latest is None:
        return {
            "prior_effective_lease_receipt_sha256": lease["lease_receipt_sha256"],
            "prior_effective_lease_expires_unix_ms": lease["lease_expires_unix_ms"],
            "prior_lease_id": lease["lease_id"], "continuation_index": 1,
        }
    return {
        "prior_effective_lease_receipt_sha256": latest["continuation_receipt_sha256"],
        "prior_effective_lease_expires_unix_ms": latest["next_lease_expires_unix_ms"],
        "prior_lease_id": latest["next_lease_id"],
        "continuation_index": latest["continuation_index"] + 1,
    }


def request_body(lease, latest=None, terminal=None):
    value = {
        "mode": "heartbeat" if terminal is None else "recover_after_terminal",
        "revision_digest": lease["revision_digest"], "project_task_id": lease["project_task_id"],
        "initial_lease_receipt_sha256": lease["lease_receipt_sha256"], **preceding(lease, latest),
    }
    if terminal is not None:
        value["settled_terminal_receipt_sha256"] = terminal["terminal_receipt_sha256"]
    return value


def transport(token, bearer):
    value = headers(token)
    if bearer is not None:
        value[LEASE_HEADER] = bearer
    return value


def challenge(client, digest, lease, *, latest=None, terminal=None, bearer=None, changes=None,
              token=DEVICE):
    body = request_body(lease, latest, terminal)
    body.update(changes or {})
    return client.post(PREFIX + "/" + digest + "/lease-continuation-challenge",
                       content=raw(body), headers=transport(token, bearer))


def issue(client, digest, lease, **kwargs):
    result = challenge(client, digest, lease, **kwargs)
    assert result.status_code == 200, result.text
    return result.json()


def accept(client, digest, witness, *, bearer=None, token=DEVICE):
    return client.post(PREFIX + "/" + digest + "/lease-continuation-witness",
                       content=raw(witness), headers=transport(token, bearer))


def history(client, digest, token=DEVICE):
    return client.get(PREFIX + "/" + digest + "/lease-continuation", headers=headers(token))


def check_receipt(receipt, expected, signed):
    for name, value in expected.items():
        if name not in ("schema", "nonce", "expires_unix_ms"):
            assert receipt[name] == value
    assert receipt["continuation_witness_sha256"] == sha(raw(signed))
    assert receipt["continuation_receipt_sha256"] == continuation_receipt_sha(receipt)
    assert str(UUID(receipt["continuation_id"])) == receipt["continuation_id"]
    assert receipt["accepted_at_unix_ms"] < expected["expires_unix_ms"]
    assert receipt["state"] == "LEASE_CONTINUATION_ACTIVE"
    assert receipt["hold_reason"] is None
    assert receipt["can_post"] is False and receipt["can_publish"] is False


def verify_queue_lease(db, lease, effective):
    task = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (lease["project_task_id"],))
    assert task is not None
    assert task["status"] == TaskStatus.RUNNING.value and task["attempt_count"] == 1
    assert task["lease_owner"] == lease["executor_id"]
    expiry = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=effective["next_lease_expires_unix_ms"],
    )
    accepted = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=effective["accepted_at_unix_ms"],
    )
    assert datetime.fromisoformat(task["lease_expires_at"]) == expiry
    assert datetime.fromisoformat(task["updated_at"]) == accepted


def test_actual_automatic_heartbeat_keeps_project_not_original_post_cutoff(core, monkeypatch):
    _, app, client, db = core
    _, digest, _, _, claim_witness, lease, _, reservation = setup_two(client, db, monkeypatch)
    old = terminal_facts(db)
    base_ms = lease["claimed_at_unix_ms"]
    raw_bearer = lease["lease_token"]
    latest = None
    for number in range(1, 8):
        now_ms = base_ms + 60_000 * number
        clock(monkeypatch, now_ms)
        response = challenge(client, digest, lease, latest=latest, bearer=raw_bearer)
        if number == 1 and response.status_code == 404:
            pytest.fail("PREPARED_DIRECTOR_CONTINUATION_RED: dedicated lease continuation absent")
        assert response.status_code == 200, response.text
        expected = response.json()
        assert expected["schema"] == SCHEMA and expected["mode"] == "heartbeat"
        assert expected["continuation_index"] == number
        assert expected["next_lease_id"] == expected["prior_lease_id"] == lease["lease_id"]
        assert expected["prior_lease_token_sha256"] == lease["lease_token_sha256"]
        assert expected["initial_lease_receipt_sha256"] == lease["lease_receipt_sha256"]
        assert expected["prior_effective_lease_receipt_sha256"] == (
            lease["lease_receipt_sha256"] if latest is None
            else latest["continuation_receipt_sha256"]
        )
        assert expected["expires_unix_ms"] <= expected["prior_effective_lease_expires_unix_ms"]
        assert expected["next_lease_expires_unix_ms"] == now_ms + 120_000
        signed = signed_continuation(expected)
        accepted = accept(client, digest, signed, bearer=raw_bearer)
        assert accepted.status_code == 200, accepted.text
        latest = accepted.json()
        check_receipt(latest, expected, signed)
        assert "lease_token" not in latest
        assert latest["effective_lease_token_sha256"] == lease["lease_token_sha256"]
        assert history(client, digest).json() == latest
        verify_queue_lease(db, lease, latest)
        actual = terminal_facts(db)
        for table, values in old.items():
            if table != "tasks":
                assert actual[table] == values
        old_task = old["tasks"][0]
        new_task = actual["tasks"][0]
        mutable = {"lease_expires_at", "updated_at"}
        assert {k: v for k, v in old_task.items() if k not in mutable} == {
            k: v for k, v in new_task.items() if k not in mutable
        }
        claim_now = claim_history(client, digest).json()
        assert claim_now["state"] == "CLAIMED_SHOT_RESERVED"
        assert claim_now["lease_receipt_sha256"] == lease["lease_receipt_sha256"]
        assert claim_now["lease_expires_unix_ms"] == lease["lease_expires_unix_ms"]
        existing = reservation_history(client, digest).json()
        assert existing["reservation_receipt_sha256"] == reservation["reservation_receipt_sha256"]
        assert existing["reservation_expires_unix_ms"] == reservation["reservation_expires_unix_ms"]
        if now_ms >= reservation["reservation_expires_unix_ms"]:
            assert existing["state"] == "RESERVATION_HELD"
            assert existing["hold_reason"] == "RESERVATION_POST_CUTOFF_EXPIRED"
        assert existing["can_post"] is False
        snapshot = facts(db)
        assert accept(client, digest, signed, bearer=raw_bearer).json() == latest
        assert facts(db) == snapshot
    assert latest is not None and len(rows(db, CONTINUATIONS)) == 7
    assert raw_bearer not in json.dumps(facts(db), default=str)
    # Positive historical terminal after the original one-shot POST cutoff. It
    # does not extend that cutoff or create a new queue task, attempt or send.
    evidence = terminal_issue(client, digest, reservation)
    settled = settle(client, digest, signed_terminal(evidence))
    assert settled.status_code == 200
    assert claim_history(client, digest).json()["state"] == "CLAIMED_SHOT_TERMINAL"
    assert claim(client, digest, claim_witness).json()["lease_receipt_sha256"] == (
        lease["lease_receipt_sha256"]
    )
    with pytest.raises(InvalidTransitionError):
        app.state.services.queue.renew_lease(
            lease["project_task_id"], worker_id=lease["executor_id"],
        )


@pytest.mark.parametrize("outcome", ["succeeded", "known_failure"])
def test_expired_initial_lease_recovery_only_after_positive_terminal_new_bearer_once(
    core, monkeypatch, outcome,
):
    settings, app, client, db = core
    _, digest, _, _, _, lease, _, reservation = setup_two(client, db, monkeypatch)
    signed_terminal_proof = signed_terminal(
        terminal_issue(client, digest, reservation, outcome=outcome)
    )
    settled = settle(client, digest, signed_terminal_proof)
    assert settled.status_code == 200
    terminal = settled.json()
    old = terminal_facts(db)
    assert challenge(client, digest, lease, terminal=terminal).status_code == 409
    clock(monkeypatch, lease["lease_expires_unix_ms"])
    assert claim_history(client, digest).json()["state"] == "CLAIMED_HELD"
    # Existing expired bearer is not renewed; new purpose/paired signature binds
    # exact latest accepted positive terminal and same original project.
    assert challenge(client, digest, lease, bearer=lease["lease_token"]).status_code == 409
    assert challenge(client, digest, lease, terminal={
        "terminal_receipt_sha256": "f" * 64,
    }).status_code == 409
    expected = issue(client, digest, lease, terminal=terminal)
    assert expected["mode"] == "recover_after_terminal" and expected["continuation_index"] == 1
    assert expected["prior_effective_lease_receipt_sha256"] == lease["lease_receipt_sha256"]
    assert expected["settled_terminal_receipt_sha256"] == terminal["terminal_receipt_sha256"]
    assert expected["next_lease_id"] != lease["lease_id"]
    signed = signed_continuation(expected)
    accepted = accept(client, digest, signed)
    assert accepted.status_code == 200, accepted.text
    fresh = accepted.json()
    check_receipt(fresh, expected, signed)
    token = fresh["lease_token"]
    assert token != lease["lease_token"]
    assert sha(token.encode("ascii")) == fresh["effective_lease_token_sha256"]
    assert token not in json.dumps(facts(db), default=str)
    for table, values in old.items():
        if table != "tasks":
            assert terminal_facts(db)[table] == values
    verify_queue_lease(db, lease, fresh)
    without = {k: v for k, v in fresh.items() if k != "lease_token"}
    snapshot = facts(db)
    assert history(client, digest).json() == without
    assert accept(client, digest, signed).json() == without
    assert claim_history(client, digest).json()["lease_receipt_sha256"] == (
        lease["lease_receipt_sha256"]
    )
    assert claim_history(client, digest).json()["state"] == "CLAIMED_SHOT_TERMINAL"
    assert facts(db) == snapshot

    from fastapi.testclient import TestClient

    from picotoopet_core.api.app import create_app

    client.close()
    app.state.services.close()
    reopened = create_app(settings)
    other = TestClient(reopened, client=("127.0.0.1", 51157))
    try:
        assert history(other, digest).json() == without
        assert accept(other, digest, signed).json() == without
        assert facts(reopened.state.services.database) == snapshot
        clock(monkeypatch, fresh["accepted_at_unix_ms"] + 60_000)
        assert challenge(other, digest, lease, latest=fresh, bearer=lease["lease_token"]
                         ).status_code in (403, 409)
        issue(other, digest, lease, latest=fresh, bearer=token)
    finally:
        other.close()
        reopened.state.services.close()


def test_expired_lease_without_positive_terminal_unknown_cannot_recover(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    clock(monkeypatch, lease["lease_expires_unix_ms"] + 1)
    snapshot = facts(db)
    assert challenge(client, digest, lease, bearer=lease["lease_token"]).status_code == 409
    assert challenge(client, digest, lease, terminal={"terminal_receipt_sha256": "f"*64}
                     ).status_code == 409
    assert facts(db) == snapshot


def test_wrong_bearer_stale_chain_and_resigned_changed_scope_rejected(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    before = facts(db)
    for bearer in (None, "f"*64):
        assert challenge(client, digest, lease, bearer=bearer).status_code in (401, 403, 409)
        assert facts(db) == before
    good = lease["lease_token"]
    for bad in (
        {"prior_effective_lease_receipt_sha256": "f"*64},
        {"continuation_index": 2}, {"next_lease_id": lease["lease_id"]},
        {"prior_lease_id": lease["attempt_id"]}, {"lease_token": good},
    ):
        response = challenge(client, digest, lease, bearer=good, changes=bad)
        assert response.status_code in (403, 409, 422)
        assert facts(db) == before
    assert challenge(client, digest, lease, bearer=good, token=OWNER).status_code == 401
    expected = issue(client, digest, lease, bearer=good)
    snapshot = facts(db)
    for change in (
        {"nonce": "f"*64}, {"runtime_manifest_sha256": "f"*64},
        {"next_lease_expires_unix_ms": expected["next_lease_expires_unix_ms"]-1},
    ):
        assert accept(client, digest, signed_continuation(dict(expected, **change)),
                      bearer=good).status_code in (403,409,422)
        assert facts(db) == snapshot
    signed = signed_continuation(expected)
    assert accept(client, digest, signed, bearer="f"*64).status_code in (403,409)
    assert facts(db) == snapshot
    accepted = accept(client, digest, signed, bearer=good)
    assert accepted.status_code == 200
    clock(monkeypatch, accepted.json()["accepted_at_unix_ms"] + 60_000)
    after = facts(db)
    assert challenge(client, digest, lease, bearer=good).status_code == 409
    assert facts(db) == after


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-token-rotated", "capability-revoked",
                                 "key-revoked"])
def test_current_scope_loss_never_extends_core_lease(core, monkeypatch, tmp_path, kind):
    _, _, client, db = core
    cap, digest, approval, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    signed = signed_continuation(issue(client, digest, lease, bearer=lease["lease_token"]))
    revoke_scope(client, db, digest, approval, cap, monkeypatch, kind, tmp_path)
    before = facts(db)
    assert accept(client, digest, signed, bearer=lease["lease_token"]).status_code in (403,409)
    assert facts(db) == before


def test_continuation_atomic_abort_and_orphan_chain_never_fake_current_lease(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    signed = signed_continuation(issue(client, digest, lease, bearer=lease["lease_token"]))
    before = facts(db)
    db.execute(f"CREATE TRIGGER synthetic_continuation_abort BEFORE INSERT ON {CONTINUATIONS} "
               "BEGIN SELECT RAISE(ABORT, 'synthetic continuation insert failure'); END")
    try:
        response = accept(client, digest, signed, bearer=lease["lease_token"])
        assert response.status_code in (409, 500, 503)
        assert facts(db) == before
    finally:
        db.execute("DROP TRIGGER synthetic_continuation_abort")
    accepted = accept(client, digest, signed, bearer=lease["lease_token"])
    assert accepted.status_code == 200
    original = accepted.json()
    row = rows(db, CONTINUATIONS)[0]
    db.execute(f"DELETE FROM {CONTINUATIONS} WHERE continuation_id=?",
               (original["continuation_id"],))
    corrupted = facts(db)
    assert claim_history(client, digest).status_code == 409
    assert history(client, digest).status_code == 409
    assert accept(client, digest, signed, bearer=lease["lease_token"]).status_code == 409
    assert facts(db) == corrupted
    names = tuple(row)
    db.execute(f"INSERT INTO {CONTINUATIONS} ({','.join(names)}) "
               f"VALUES ({','.join('?' for _ in names)})", tuple(row.values()))
    assert history(client, digest).json() == original



def test_current_registry_rotation_after_staged_chain_and_actual_queue_update(core, monkeypatch):
    from picotoopet_core.api.routes import prepared_projects
    from picotoopet_core.security.owner_principal import (
        OwnerReviewRegistry,
        owner_token_fingerprint,
    )

    settings, _, client, db = core
    _, digest, _, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    signed = signed_continuation(issue(client, digest, lease, bearer=lease["lease_token"]))
    original_task = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (lease["project_task_id"],))
    grants = settings.owner_review_registry.credentials
    rotated = grants[0].model_copy(update={"token_sha256": owner_token_fingerprint("e" * 64)})
    changed = OwnerReviewRegistry(credentials=(rotated, *grants[1:]))
    staged = False

    def registry(_settings):
        nonlocal staged
        task = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (lease["project_task_id"],))
        if (
            rows(db, CONTINUATIONS)
            and task["lease_expires_at"] != original_task["lease_expires_at"]
        ):
            staged = True
            return changed
        return settings.owner_review_registry

    monkeypatch.setattr(prepared_projects, "current_production_registry", registry)
    before = facts(db)
    assert accept(client, digest, signed, bearer=lease["lease_token"]).status_code in (403,409)
    assert staged and facts(db) == before


def test_heartbeat_nonce_crosses_expiry_during_actual_signature_no_renewal(core, monkeypatch):
    from picotoopet_core.production import prepared_director_continuation

    _, _, client, db = core
    _, digest, _, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    expected = issue(client, digest, lease, bearer=lease["lease_token"])
    before = facts(db)
    cutoff = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=expected["expires_unix_ms"],
    )
    instant = cutoff - timedelta(milliseconds=1)
    original = prepared_director_continuation.verify_continuation_witness
    completed = False

    def checked(*args):
        nonlocal instant, completed
        result = original(*args)
        completed = True
        instant = cutoff
        return result

    monkeypatch.setattr(prepared_director_continuation, "_utc_now", lambda: instant)
    monkeypatch.setattr(prepared_director_continuation, "verify_continuation_witness", checked)
    assert accept(client, digest, signed_continuation(expected),
                  bearer=lease["lease_token"]).status_code in (403,409)
    assert completed and facts(db) == before


def test_continuation_rejects_earlier_purpose_nonce_and_duplicate_headers(core, monkeypatch):
    from picotoopet_core.production import prepared_director_continuation

    _, _, client, db = core
    _, digest, _, availability, claim_witness, lease, reservation_witness, reservation = setup_two(
        client, db, monkeypatch,
    )
    terminal_witness = signed_terminal(terminal_issue(client, digest, reservation))
    assert settle(client, digest, terminal_witness).status_code == 200
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    bearer = lease["lease_token"]
    before = facts(db)
    for prior in (availability, claim_witness, reservation_witness, terminal_witness):
        with monkeypatch.context() as patch:
            patch.setattr(prepared_director_continuation.secrets, "token_hex",
                          lambda _length, nonce=prior["nonce"]: nonce)
            assert challenge(client, digest, lease, bearer=bearer).status_code == 409
            assert facts(db) == before
    endpoint = PREFIX + "/" + digest + "/lease-continuation-challenge"
    data = raw(request_body(lease))
    good = transport(DEVICE, bearer)
    assert client.post(endpoint, content=data, headers=[*good.items(), (LEASE_HEADER, bearer)]
                       ).status_code in (401,403,409,422)
    duplicate = data.replace(b'"mode":', b'"mode":"heartbeat","mode":', 1)
    assert duplicate != data
    assert client.post(endpoint, content=duplicate, headers=good).status_code == 422
    assert client.post(endpoint, content=data+b" "*(64<<10), headers=good).status_code == 413
    assert facts(db) == before
    signed = signed_continuation(issue(client, digest, lease, bearer=bearer))
    pending = facts(db)
    endpoint = PREFIX + "/" + digest + "/lease-continuation-witness"
    data = raw(signed)
    assert client.post(endpoint, content=data, headers=[*good.items(), (LEASE_HEADER,bearer)]
                       ).status_code in (401,403,409,422)
    duplicate = data.replace(b'"nonce":', b'"nonce":"invalid","nonce":', 1)
    assert duplicate != data
    assert client.post(endpoint, content=duplicate, headers=good).status_code == 422
    assert facts(db) == pending



def test_actual_owner_deadline_caps_effective_lease_and_denies_expired_recovery(core, monkeypatch):
    _, _, client, db = core
    _, digest, approval, _, _, lease, _, reservation = setup_two(
        client, db, monkeypatch, approval_seconds=180,
    )
    terminal = settle(client, digest, signed_terminal(terminal_issue(client, digest, reservation)))
    assert terminal.status_code == 200
    approved = db.fetchone("SELECT expires_at FROM prepared_project_approvals WHERE approval_id=?",
                           (approval,))
    cutoff = datetime.fromisoformat(approved["expires_at"])
    delta = cutoff - datetime(1970, 1, 1, tzinfo=UTC)
    cutoff_ms = delta.days*86_400_000 + delta.seconds*1000 + delta.microseconds//1000
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 65_000)
    expected = issue(client, digest, lease, bearer=lease["lease_token"])
    assert expected["next_lease_expires_unix_ms"] == cutoff_ms
    accepted = accept(client, digest, signed_continuation(expected), bearer=lease["lease_token"])
    assert accepted.status_code == 200
    current = accepted.json()
    clock(monkeypatch, cutoff_ms + 1)
    snapshot = facts(db)
    assert challenge(client, digest, lease, latest=current,
                     terminal=terminal.json()).status_code in (403,409)
    assert facts(db) == snapshot


def test_corrupt_nonlatest_chain_or_extra_consumed_proof_and_actual_queue_expiry_fail_closed(
    core, monkeypatch,
):
    _, _, client, db = core
    _, digest, _, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    latest = None
    for ordinal in (1, 2):
        clock(monkeypatch, lease["claimed_at_unix_ms"] + ordinal*60_000)
        expected = issue(client, digest, lease, latest=latest, bearer=lease["lease_token"])
        signed = signed_continuation(expected)
        accepted = accept(client, digest, signed, bearer=lease["lease_token"])
        assert accepted.status_code == 200
        latest = accepted.json()
    baseline = facts(db)
    first = rows(db, CONTINUATIONS)[0]
    db.execute(f"UPDATE {CONTINUATIONS} SET continuation_receipt_sha256=? "
               "WHERE continuation_id=?", ("f"*64, first["continuation_id"]))
    corrupted = facts(db)
    assert history(client, digest).status_code == 409
    assert claim_history(client, digest).status_code == 409
    assert challenge(client, digest, lease, latest=latest, bearer=lease["lease_token"]
                     ).status_code == 409
    assert facts(db) == corrupted
    db.execute(f"UPDATE {CONTINUATIONS} SET continuation_receipt_sha256=? "
               "WHERE continuation_id=?", (first["continuation_receipt_sha256"],
                                            first["continuation_id"]))
    assert facts(db) == baseline
    first_nonce = rows(db, CHALLENGES)[0]
    extra = dict(first_nonce, nonce_digest="f"*64, accepted_witness_sha256="e"*64)
    names = tuple(extra)
    db.execute(f"INSERT INTO {CHALLENGES} ({','.join(names)}) "
               f"VALUES ({','.join('?' for _ in names)})", tuple(extra.values()))
    assert history(client, digest).status_code == 409
    db.execute(f"DELETE FROM {CHALLENGES} WHERE nonce_digest=?", (extra["nonce_digest"],))
    assert facts(db) == baseline
    task = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (lease["project_task_id"],))
    old_expiry = task["lease_expires_at"]
    changed = (datetime.fromisoformat(old_expiry) + timedelta(milliseconds=1)).isoformat()
    db.execute("UPDATE tasks SET lease_expires_at=? WHERE task_id=?",
               (changed, lease["project_task_id"]))
    assert history(client, digest).status_code == 409
    assert claim_history(client, digest).status_code == 409
    db.execute("UPDATE tasks SET lease_expires_at=? WHERE task_id=?",
               (old_expiry, lease["project_task_id"]))
    assert facts(db) == baseline
    assert history(client, digest).json() == latest


def test_accepted_heartbeat_nonce_cannot_be_reissued_by_terminal_challenge(core, monkeypatch):
    from test_prepared_director_terminal import challenge as terminal_challenge

    from picotoopet_core.production import prepared_director_terminal

    _, _, client, db = core
    _, digest, _, _, _, lease, _, reservation = setup_two(client, db, monkeypatch)
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    heartbeat = issue(client, digest, lease, bearer=lease["lease_token"])
    assert accept(client, digest, signed_continuation(heartbeat), bearer=lease["lease_token"]
                  ).status_code == 200
    snapshot = facts(db)
    with monkeypatch.context() as patch:
        patch.setattr(prepared_director_terminal.secrets, "token_hex",
                      lambda _length: heartbeat["nonce"])
        assert terminal_challenge(client, digest, reservation).status_code == 409
    assert facts(db) == snapshot
    signed = signed_terminal(terminal_issue(client, digest, reservation))
    assert settle(client, digest, signed).status_code == 200


def test_continuation_nonce_cannot_be_reissued_by_later_other_project_availability_or_claim(
    core, monkeypatch,
):
    from test_prepared_director_claim import claim_challenge
    from test_prepared_director_claim import issue as claim_issue
    from test_prepared_director_claim_codec import signed_claim
    from test_prepared_director_submission import approved, issued, sign, submit
    from test_prepared_director_submission import challenge as availability_challenge
    from test_prepared_project_models import revision

    from picotoopet_core.production import prepared_director_claim, prepared_director_submission

    _, _, client, db = core
    cap, digest, _, _, _, lease, _, _ = setup_two(client, db, monkeypatch)
    # Use actual current time throughout both projects. A new heartbeat
    # already extends the cutoff measured before the preceding reservation.
    heartbeat = issue(client, digest, lease, bearer=lease["lease_token"])
    assert accept(client, digest, signed_continuation(heartbeat), bearer=lease["lease_token"]
                  ).status_code == 200
    other_digest, approval = approved(client, revision(28))
    snapshot = facts(db)
    with monkeypatch.context() as patch:
        patch.setattr(prepared_director_submission.secrets, "token_hex",
                      lambda _length: heartbeat["nonce"])
        assert availability_challenge(client, other_digest, approval, cap).status_code == 409
    assert facts(db) == snapshot
    availability = sign(issued(client, other_digest, approval, cap))
    submitted = submit(client, other_digest, availability)
    assert submitted.status_code == 200
    submission = submitted.json()
    snapshot = facts(db)
    with monkeypatch.context() as patch:
        patch.setattr(prepared_director_claim.secrets, "token_hex",
                      lambda _length: heartbeat["nonce"])
        assert claim_challenge(client, other_digest, submission, cap).status_code == 409
    assert facts(db) == snapshot
    accepted = claim(client, other_digest, signed_claim(claim_issue(
        client, other_digest, submission, cap,
    )))
    assert accepted.status_code == 200, accepted.text


def test_continuation_nonce_cannot_be_reissued_by_later_first_reservation(core, monkeypatch):
    from test_prepared_director_reservation import challenge as reservation_challenge

    from picotoopet_core.production import prepared_director_reservation

    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch, count=2)
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    heartbeat = issue(client, digest, lease, bearer=lease["lease_token"])
    renewed = accept(client, digest, signed_continuation(heartbeat), bearer=lease["lease_token"])
    assert renewed.status_code == 200
    receipt = renewed.json()
    effective = {
        **lease, "lease_id": receipt["next_lease_id"],
        "lease_receipt_sha256": receipt["continuation_receipt_sha256"],
        "lease_expires_unix_ms": receipt["next_lease_expires_unix_ms"],
        "lease_token_sha256": receipt["effective_lease_token_sha256"],
    }
    snapshot = facts(db)
    assert reservation_challenge(client, digest, lease).status_code == 409
    assert facts(db) == snapshot
    with monkeypatch.context() as patch:
        patch.setattr(prepared_director_reservation.secrets, "token_hex",
                      lambda _length: heartbeat["nonce"])
        assert reservation_challenge(client, digest, effective).status_code == 409
    assert facts(db) == snapshot
    assert reserve(client, digest, effective, signed_reservation(
        reservation_issue(client, digest, effective),
    )).status_code == 200
