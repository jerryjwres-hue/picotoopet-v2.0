"""Actual isolated Core terminal recording from synthetic signed evidence only."""

from __future__ import annotations

import json
import time
from datetime import UTC, datetime, timedelta
from uuid import UUID

import pytest
from test_prepared_director_claim import claim, claim_history, sha
from test_prepared_director_reservation import (
    OTHER_RUN,
    reservation_facts,
    reservation_history,
    reservation_issue,
    reserve,
    setup_claim,
)
from test_prepared_director_reservation import challenge as reserve_challenge
from test_prepared_director_reservation_codec import signed_reservation
from test_prepared_director_submission import core as core
from test_prepared_director_submission import history, revoke_scope, rows, submit
from test_prepared_director_terminal_codec import SCHEMA, signed_terminal
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, headers
from test_prepared_project_models import raw

from picotoopet_core.production.prepared_director_terminal_codec import (
    encode_unsigned_terminal_payload,
)

CHALLENGES = "prepared_director_terminal_challenges"
TERMINALS = "prepared_director_shot_terminals"


def terminal_facts(db):
    return {**reservation_facts(db), CHALLENGES: rows(db, CHALLENGES),
            TERMINALS: rows(db, TERMINALS)}


def setup_reserved(client, db, monkeypatch, *, approval_seconds=3600):
    cap, digest, approval, _, availability, claim_witness, lease = setup_claim(
        client, db, monkeypatch, approval_seconds=approval_seconds,
    )
    reservation_witness = signed_reservation(reservation_issue(client, digest, lease))
    result = reserve(client, digest, lease, reservation_witness)
    assert result.status_code == 200, result.text
    return (cap, digest, approval, availability, claim_witness, lease,
            reservation_witness, result.json())


def evidence_body(reservation, outcome="succeeded"):
    # Invented proof digest values only; native actual signer must derive these
    # from a positively validated Submitted marker, history and CPU media probe.
    identity = {name: reservation[name] for name in (
        "revision_digest", "project_task_id", "reservation_id", "reservation_witness_sha256",
        "reservation_receipt_sha256", "shot_task_id", "run_id",
    )}
    result = {
        **identity, "prompt_id": reservation["run_id"], "submitted_journal_sha256": "a" * 64,
        "history_sha256": "b" * 64, "outcome": outcome,
    }
    if outcome == "succeeded":
        return {
            **result, "output_sha256": "c" * 64, "output_bytes": 123456, "output_width": 576,
            "output_height": 1024, "output_frames": reservation["frames"], "output_fps": 24,
            "output_mime_type": "video/mp4", "media_probe_sha256": "d" * 64,
        }
    assert outcome == "known_failure"
    return {**result, "failure_code": "COMFY_EXECUTION_FAILED"}


def challenge(client, digest, reservation, *, outcome="succeeded", changes=None, token=DEVICE):
    value = evidence_body(reservation, outcome)
    value.update(changes or {})
    # No raw lease bearer here, including after expiry/process restart.
    return client.post(PREFIX + "/" + digest + "/terminal-challenge",
                       content=raw(value), headers=headers(token))


def issue(client, digest, reservation, **kwargs):
    response = challenge(client, digest, reservation, **kwargs)
    assert response.status_code == 200, response.text
    return response.json()


def settle(client, digest, witness, token=DEVICE):
    return client.post(PREFIX + "/" + digest + "/terminal-witness",
                       content=raw(witness), headers=headers(token))


def terminal_history(client, digest, token=DEVICE):
    return client.get(PREFIX + "/" + digest + "/terminal", headers=headers(token))


def terminal_receipt_sha(value):
    return sha(raw({
        "schema": "picotoopet.prepared-director-shot-terminal/1",
        **{key: val for key, val in value.items() if key not in (
            "terminal_receipt_sha256", "state", "hold_reason", "can_continue", "can_post",
            "can_publish",
        )},
    }))


def assert_receipt(receipt, expected, witness, db):
    assert receipt["terminal_witness_sha256"] == sha(raw(witness))
    assert receipt["terminal_receipt_sha256"] == terminal_receipt_sha(receipt)
    assert str(UUID(receipt["terminal_id"])) == receipt["terminal_id"]
    assert receipt["terminal_id"] not in (
        expected["project_task_id"], expected["shot_task_id"], expected["lease_id"],
        expected["project_attempt_id"], expected["run_id"], expected["reservation_id"],
    )
    assert receipt["settled_at_unix_ms"] < expected["expires_unix_ms"]
    for key, val in expected.items():
        if key not in ("schema", "nonce", "expires_unix_ms"):
            assert receipt[key] == val
    assert receipt["can_continue"] is False and receipt["can_post"] is False
    assert receipt["can_publish"] is False
    assert "lease_token" not in receipt and "nonce" not in receipt and "signature" not in receipt
    stored = rows(db, TERMINALS)
    assert len(stored) == 1
    assert stored[0]["terminal_id"] == receipt["terminal_id"]
    assert stored[0]["reservation_id"] == receipt["reservation_id"]
    assert stored[0]["terminal_receipt_sha256"] == receipt["terminal_receipt_sha256"]


def simulated_time_after_lease(monkeypatch, lease):
    from picotoopet_core.production import (
        prepared_director_claim,
        prepared_director_reservation,
        prepared_director_terminal,
    )

    after = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=lease["lease_expires_unix_ms"] + 1_000,
    )
    # Actual historical proofs are unchanged; deterministic future clock exercises
    # expired lease reconciliation while the original owner grant is still current.
    monkeypatch.setattr(prepared_director_claim, "_utc_now", lambda: after)
    monkeypatch.setattr(prepared_director_reservation, "_utc_now", lambda: after)
    monkeypatch.setattr(prepared_director_terminal, "_utc_now", lambda: after)
    return after


def test_real_terminal_route_records_exact_history_only_without_new_authority(core, monkeypatch):
    settings, app, client, db = core
    _, digest, _, availability, claim_witness, lease, reserve_witness, reservation = setup_reserved(
        client, db, monkeypatch,
    )
    prior = reservation_facts(db)
    response = challenge(client, digest, reservation)
    if response.status_code == 404:
        pytest.fail(
            "PREPARED_DIRECTOR_TERMINAL_RED: dedicated history-only terminal challenge absent"
        )
    assert response.status_code == 200, response.text
    expected = response.json()
    assert expected["schema"] == SCHEMA
    for name, val in evidence_body(reservation).items():
        assert expected[name] == val
    for name, val in reservation.items():
        if name not in (
            "state", "hold_reason", "can_post", "can_publish", "reserved_at_unix_ms",
            "reservation_expires_unix_ms",
        ):
            assert expected[name] == val
    assert 0 < expected["expires_unix_ms"] - time.time_ns() // 1_000_000 <= 30_000
    assert "lease_token" not in expected
    nonce = rows(db, CHALLENGES)[0]
    assert nonce["nonce_digest"] == sha(expected["nonce"].encode("ascii"))
    assert "nonce" not in nonce
    assert nonce["expected_payload_sha256"] == sha(encode_unsigned_terminal_payload(raw(expected)))
    assert rows(db, TERMINALS) == () and reservation_facts(db) == prior
    signed = signed_terminal(expected)
    response = settle(client, digest, signed)
    assert response.status_code == 200, response.text
    receipt = response.json()
    assert_receipt(receipt, expected, signed, db)
    assert receipt["state"] == "TERMINAL_SUCCEEDED" and receipt["hold_reason"] is None
    assert receipt["settled_at_unix_ms"] >= reservation["reserved_at_unix_ms"]
    assert reservation_facts(db) == prior  # no existing queue, claim or reservation mutations
    assert lease["lease_token"] not in json.dumps(terminal_facts(db), default=str)
    assert rows(db, CHALLENGES)[0]["accepted_witness_sha256"] == receipt["terminal_witness_sha256"]
    claim_now = claim_history(client, digest).json()
    assert claim_now["state"] == "CLAIMED_SHOT_TERMINAL"
    assert "lease_token" not in claim_now and claim_now["can_reserve"] is False
    submission = history(client, digest).json()
    assert submission["state"] == "CLAIMED_SHOT_TERMINAL"
    assert submission["shots"][0]["state"] == "SUCCEEDED"
    assert all(shot["state"] == "PENDING" for shot in submission["shots"][1:])
    observed_reservation = reservation_history(client, digest).json()
    assert observed_reservation["state"] == "RESERVATION_SETTLED_SUCCEEDED"
    assert observed_reservation["reservation_receipt_sha256"] == reservation[
        "reservation_receipt_sha256"
    ]
    assert observed_reservation["can_post"] is False
    project = client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()
    assert project["state"] == "CLAIMED_SHOT_TERMINAL"
    snapshot = terminal_facts(db)
    assert terminal_history(client, digest).json() == receipt
    assert terminal_history(client, digest, token=OWNER).status_code == 401
    assert terminal_history(client, digest, token="f" * 64).status_code == 401
    assert settle(client, digest, signed).json() == receipt
    assert claim(client, digest, claim_witness).json() == claim_now
    assert submit(client, digest, availability).json() == submission
    assert reserve(client, digest, lease, reserve_witness).json() == observed_reservation
    assert reserve_challenge(client, digest, lease, run_id=OTHER_RUN).status_code == 409
    assert challenge(client, digest, reservation).status_code == 409
    assert terminal_facts(db) == snapshot

    from fastapi.testclient import TestClient

    from picotoopet_core.api.app import create_app

    client.close()
    app.state.services.close()
    reopened = create_app(settings)
    other = TestClient(reopened, client=("127.0.0.1", 51157))
    try:
        assert terminal_history(other, digest).json() == receipt
        assert settle(other, digest, signed).json() == receipt
        assert terminal_facts(reopened.state.services.database) == snapshot
    finally:
        other.close()
        reopened.state.services.close()


@pytest.mark.parametrize("outcome", ["succeeded", "known_failure"])
def test_genuine_history_only_terminal_after_old_lease_expiry_no_bearer(
    core, monkeypatch, outcome,
):
    _, _, client, db = core
    _, digest, _, _, _, lease, _, reservation = setup_reserved(client, db, monkeypatch)
    after = simulated_time_after_lease(monkeypatch, lease)
    assert reservation_history(client, digest).json()["state"] == "RESERVATION_HELD"
    before = reservation_facts(db)
    expected = issue(client, digest, reservation, outcome=outcome)
    assert expected["expires_unix_ms"] > lease["lease_expires_unix_ms"]
    assert expected["expires_unix_ms"] <= int(after.timestamp() * 1000) + 30_000
    signed = signed_terminal(expected)
    receipt_response = settle(client, digest, signed)
    assert receipt_response.status_code == 200, receipt_response.text
    receipt = receipt_response.json()
    assert_receipt(receipt, expected, signed, db)
    assert receipt["state"] == ("TERMINAL_SUCCEEDED" if outcome == "succeeded"
                                else "TERMINAL_KNOWN_FAILURE")
    assert receipt["settled_at_unix_ms"] > lease["lease_expires_unix_ms"]
    assert reservation_facts(db) == before
    assert claim_history(client, digest).json()["state"] == "CLAIMED_HELD"
    submission = history(client, digest).json()
    assert submission["state"] == "CLAIMED_HELD"
    assert submission["shots"][0]["state"] == ("SUCCEEDED" if outcome == "succeeded"
                                             else "KNOWN_FAILURE")
    if outcome == "known_failure":
        assert receipt["failure_code"] == "COMFY_EXECUTION_FAILED"
        assert "output_sha256" not in receipt and "media_probe_sha256" not in receipt
    assert reserve_challenge(client, digest, lease, run_id=OTHER_RUN).status_code in (403, 409)


def test_terminal_challenge_strict_closed_evidence_and_unrelated_scope(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    before = terminal_facts(db)
    for changes in (
        {"outcome": "unknown"}, {"outcome": "interrupted"},
        {"project_task_id": OTHER_RUN}, {"reservation_id": OTHER_RUN},
        {"reservation_receipt_sha256": "f" * 64}, {"reservation_witness_sha256": "f" * 64},
        {"shot_task_id": OTHER_RUN}, {"run_id": OTHER_RUN}, {"prompt_id": OTHER_RUN},
        {"shot_attempt": 2}, {"output_width": 1080}, {"output_frames": 121},
        {"output_bytes": 0}, {"output_bytes": True}, {"media_probe_sha256": "0" * 64},
        {"submitted_journal_sha256": "0" * 64}, {"history_sha256": "F" * 64},
        {"failure_code": "COMFY_EXECUTION_FAILED"}, {"lease_token": "8" * 64},
        {"graph": {}}, {"path": "synthetic.mp4"},
    ):
        response = challenge(client, digest, reservation, changes=changes)
        assert response.status_code in (403, 409, 422)
        assert terminal_facts(db) == before
    for changes in (
        {"failure_code": "UNKNOWN"}, {"failure_code": "COMFY_EXECUTION_INTERRUPTED"},
        {"output_sha256": "f" * 64}, {"media_probe_sha256": "f" * 64},
    ):
        assert challenge(
            client, digest, reservation, outcome="known_failure", changes=changes,
        ).status_code in (403, 409, 422)
        assert terminal_facts(db) == before
    assert challenge(client, digest, reservation, token=OWNER).status_code == 401
    endpoint = PREFIX + "/" + digest + "/terminal-challenge"
    encoded = raw(evidence_body(reservation))
    duplicate = encoded.replace(
        b'"history_sha256":', b'"history_sha256":"bad","history_sha256":', 1,
    )
    assert duplicate != encoded
    assert client.post(endpoint, content=duplicate, headers=headers(DEVICE)).status_code == 422
    assert client.post(endpoint, content=encoded+b" "*(64 << 10),
                       headers=headers(DEVICE)).status_code == 413
    assert terminal_facts(db) == before


def test_valid_resigned_altered_terminal_evidence_or_prior_nonce_rejected(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, availability, claim_witness, _, reserve_witness, reservation = setup_reserved(
        client, db, monkeypatch,
    )
    expected = issue(client, digest, reservation)
    before = terminal_facts(db)
    for alternate in (
        availability, claim_witness, reserve_witness,
        signed_terminal(dict(expected, nonce=availability["nonce"])),
        signed_terminal(dict(expected, nonce=claim_witness["nonce"])),
        signed_terminal(dict(expected, nonce=reserve_witness["nonce"])),
        signed_terminal(dict(expected, submitted_journal_sha256="f" * 64)),
        signed_terminal(dict(expected, history_sha256="f" * 64)),
        signed_terminal(dict(expected, output_sha256="f" * 64)),
        signed_terminal(dict(expected, graph_sha256="f" * 64)),
        signed_terminal(dict(expected, media_probe_sha256="f" * 64)),
        dict(signed_terminal(expected), signature="f" * 128),
    ):
        assert settle(client, digest, alternate).status_code in (403, 409, 422)
        assert terminal_facts(db) == before
    encoded = raw(signed_terminal(expected))
    duplicate = encoded.replace(b'"nonce":', b'"nonce":"bad","nonce":', 1)
    endpoint = PREFIX + "/" + digest + "/terminal-witness"
    assert client.post(endpoint, content=duplicate, headers=headers(DEVICE)).status_code == 422
    assert client.post(endpoint, content=encoded+b" "*(64 << 10),
                       headers=headers(DEVICE)).status_code == 413
    assert client.post(endpoint, content=encoded, headers={
        **headers(DEVICE), "Content-Type": "text/plain",
    }).status_code == 415
    assert terminal_facts(db) == before
    assert settle(client, digest, signed_terminal(expected)).status_code == 200
    after = terminal_facts(db)
    assert settle(client, digest, signed_terminal(dict(expected, output_sha256="f"*64))
                  ).status_code == 409
    assert terminal_facts(db) == after


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-expired", "registry-lost",
                                 "owner-token-rotated", "capability-revoked", "key-revoked"])
def test_current_scope_loss_before_terminal_proof_leaves_unknown_held(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap, digest, approval, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    signed = signed_terminal(issue(client, digest, reservation))
    revoke_scope(client, db, digest, approval, cap, monkeypatch, kind, tmp_path)
    before = terminal_facts(db)
    assert settle(client, digest, signed).status_code in (403, 409)
    assert challenge(client, digest, reservation).status_code in (403, 409)
    assert terminal_facts(db) == before and rows(db, TERMINALS) == ()
    assert reservation_history(client, digest).json()["state"] == "RESERVATION_HELD"


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-token-rotated", "capability-revoked"])
def test_accepted_exact_terminal_remains_history_after_scope_loss_no_new_authority(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap, digest, approval, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    signed = signed_terminal(issue(client, digest, reservation))
    accepted = settle(client, digest, signed)
    assert accepted.status_code == 200
    original = accepted.json()
    revoke_scope(client, db, digest, approval, cap, monkeypatch, kind, tmp_path)
    before = terminal_facts(db)
    historical = terminal_history(client, digest).json()
    assert historical["state"] == "TERMINAL_SUCCEEDED"
    assert historical["terminal_receipt_sha256"] == original["terminal_receipt_sha256"]
    assert historical["output_sha256"] == original["output_sha256"]
    assert historical["can_continue"] is False and historical["can_post"] is False
    assert settle(client, digest, signed).json() == historical
    assert history(client, digest).json()["shots"][0]["state"] == "SUCCEEDED"
    assert challenge(client, digest, reservation).status_code in (403, 409)
    assert terminal_facts(db) == before


def test_terminal_insert_abort_preserves_nonce_and_unsettled_reservation(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    signed = signed_terminal(issue(client, digest, reservation))
    before = terminal_facts(db)
    db.execute(f"CREATE TRIGGER synthetic_terminal_abort BEFORE INSERT ON {TERMINALS} "
               "BEGIN SELECT RAISE(ABORT, 'synthetic terminal receipt failure'); END")
    try:
        assert settle(client, digest, signed).status_code in (409, 500, 503)
        assert terminal_facts(db) == before
    finally:
        db.execute("DROP TRIGGER synthetic_terminal_abort")
    assert settle(client, digest, signed).status_code == 200


def test_signature_completion_at_terminal_nonce_cutoff_cannot_backdate(core, monkeypatch):
    from picotoopet_core.production import prepared_director_terminal

    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    expected = issue(client, digest, reservation)
    before = terminal_facts(db)
    cutoff = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=expected["expires_unix_ms"],
    )
    instant = cutoff - timedelta(milliseconds=1)
    original = prepared_director_terminal.verify_terminal_witness
    completed = False

    def checked(*args):
        nonlocal instant, completed
        verified = original(*args)
        completed = True
        instant = cutoff
        return verified

    monkeypatch.setattr(prepared_director_terminal, "_utc_now", lambda: instant)
    monkeypatch.setattr(prepared_director_terminal, "verify_terminal_witness", checked)
    assert settle(client, digest, signed_terminal(expected)).status_code in (403, 409)
    assert completed and terminal_facts(db) == before


def test_current_owner_rotation_after_staged_terminal_rolls_back(core, monkeypatch):
    from picotoopet_core.api.routes import prepared_projects
    from picotoopet_core.security.owner_principal import (
        OwnerReviewRegistry,
        owner_token_fingerprint,
    )

    settings, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    signed = signed_terminal(issue(client, digest, reservation))
    grants = settings.owner_review_registry.credentials
    rotated = grants[0].model_copy(update={"token_sha256": owner_token_fingerprint("e" * 64)})
    changed = OwnerReviewRegistry(credentials=(rotated, *grants[1:]))
    staged = False

    def registry(_settings):
        nonlocal staged
        if rows(db, TERMINALS):
            staged = True
            return changed
        return settings.owner_review_registry

    monkeypatch.setattr(prepared_projects, "current_production_registry", registry)
    before = terminal_facts(db)
    assert settle(client, digest, signed).status_code in (403, 409)
    assert staged and terminal_facts(db) == before


def test_orphaned_or_changed_terminal_receipt_never_infers_outcome(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    signed = signed_terminal(issue(client, digest, reservation))
    result = settle(client, digest, signed)
    assert result.status_code == 200
    original = result.json()
    row = rows(db, TERMINALS)[0]
    db.execute(f"UPDATE {TERMINALS} SET terminal_id=?", (OTHER_RUN,))
    snapshot = terminal_facts(db)
    assert terminal_history(client, digest).status_code == 409
    assert settle(client, digest, signed).status_code == 409
    assert terminal_facts(db) == snapshot
    db.execute(f"UPDATE {TERMINALS} SET terminal_id=?", (original["terminal_id"],))
    db.execute(f"DELETE FROM {TERMINALS} WHERE terminal_id=?", (original["terminal_id"],))
    snapshot = terminal_facts(db)
    assert rows(db, CHALLENGES)[0]["consumed_at_unix_ms"] is not None
    assert terminal_history(client, digest).status_code == 409
    assert reservation_history(client, digest).status_code == 409
    assert settle(client, digest, signed).status_code == 409
    assert terminal_facts(db) == snapshot
    names = tuple(row)
    db.execute(f"INSERT INTO {TERMINALS} ({','.join(names)}) "
               f"VALUES ({','.join('?' for _ in names)})", tuple(row.values()))
    assert terminal_history(client, digest).json() == original



@pytest.mark.parametrize("domain", ["availability", "claim", "reservation"])
def test_terminal_nonce_issuer_cannot_reuse_actual_prior_purpose_nonce(core, monkeypatch, domain):
    from picotoopet_core.production import prepared_director_terminal

    _, _, client, db = core
    _, digest, _, availability, claim_witness, _, reserve_witness, reservation = setup_reserved(
        client, db, monkeypatch,
    )
    old = {"availability": availability, "claim": claim_witness, "reservation": reserve_witness}
    before = terminal_facts(db)
    monkeypatch.setattr(prepared_director_terminal.secrets, "token_hex",
                        lambda _length: old[domain]["nonce"])
    assert challenge(client, digest, reservation).status_code == 409
    assert terminal_facts(db) == before


def test_expired_unsigned_evidence_cannot_permanently_pin_incorrect_outcome(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    original = issue(client, digest, reservation)
    # The device-authenticated proposal has not been signed by the paired worker.
    # While active only one nonce, but expired UNUSED evidence is not authority.
    snapshot = terminal_facts(db)
    assert challenge(client, digest, reservation, outcome="known_failure").status_code == 409
    assert terminal_facts(db) == snapshot
    expired = dict(original, expires_unix_ms=time.time_ns() // 1_000_000 - 1)
    db.execute(f"UPDATE {CHALLENGES} SET issued_at_unix_ms=?,expires_unix_ms=?,"
               "expected_payload_sha256=?", (expired["expires_unix_ms"]-30_000,
                                             expired["expires_unix_ms"], sha(
        encode_unsigned_terminal_payload(raw(expired))
    )))
    before = terminal_facts(db)
    assert settle(client, digest, signed_terminal(expired)).status_code in (403, 409)
    assert terminal_facts(db) == before
    refreshed = issue(client, digest, reservation, outcome="known_failure",
                      changes={"history_sha256": "f" * 64})
    assert refreshed["nonce"] != original["nonce"]
    assert refreshed["outcome"] == "known_failure"
    assert refreshed["history_sha256"] != original["history_sha256"]
    accepted = settle(client, digest, signed_terminal(refreshed))
    assert accepted.status_code == 200
    assert accepted.json()["state"] == "TERMINAL_KNOWN_FAILURE"
    after = terminal_facts(db)
    assert settle(client, digest, signed_terminal(expired)).status_code == 409
    assert challenge(client, digest, reservation).status_code == 409
    assert terminal_facts(db) == after


def test_terminal_positive_fact_does_not_itself_grant_new_project_reservation(core, monkeypatch):
    _, _, client, db = core
    cap, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    _, other_digest, _, _, _, _, other_lease = setup_claim(
        client, db, monkeypatch, count=28, cap=cap,
    )
    witness = signed_terminal(issue(client, digest, reservation))
    receipt = settle(client, digest, witness).json()
    assert receipt["state"] == "TERMINAL_SUCCEEDED" and receipt["can_continue"] is False
    current = claim_history(client, other_digest).json()
    assert current["state"] == "CLAIMED_AWAITING_RESERVATION"
    snapshot = terminal_facts(db)
    # Positive terminal releases the prior slot but does not create a new
    # reservation. Only a separate current signed intent can do that.
    assert receipt["can_post"] is False
    assert terminal_facts(db) == snapshot
    expected = reservation_issue(client, other_digest, other_lease, run_id=OTHER_RUN)
    assert rows(db, "prepared_director_shot_reservations") == snapshot[
        "prepared_director_shot_reservations"
    ]
    accepted = reserve(client, other_digest, other_lease, signed_reservation(expected))
    assert accepted.status_code == 200, accepted.text
    assert accepted.json()["can_post"] is False



def test_extra_consumed_terminal_proof_rejects_history_until_exact_restoration(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    signed = signed_terminal(issue(client, digest, reservation))
    accepted = settle(client, digest, signed)
    assert accepted.status_code == 200
    original = accepted.json()
    accepted_row = rows(db, CHALLENGES)[0]
    extra = dict(accepted_row, nonce_digest="f" * 64, accepted_witness_sha256="e" * 64)
    names = tuple(extra)
    db.execute(f"INSERT INTO {CHALLENGES} ({','.join(names)}) "
               f"VALUES ({','.join('?' for _ in names)})", tuple(extra.values()))
    before = terminal_facts(db)
    assert terminal_history(client, digest).status_code == 409
    assert reservation_history(client, digest).status_code == 409
    assert settle(client, digest, signed).status_code == 409
    assert terminal_facts(db) == before
    db.execute(f"DELETE FROM {CHALLENGES} WHERE nonce_digest=?", (extra["nonce_digest"],))
    assert terminal_history(client, digest).json() == original


def test_terminal_challenge_deadline_capped_by_current_owner_approval(core, monkeypatch):
    from picotoopet_core.production import prepared_director_terminal

    _, _, client, db = core
    _, digest, approval, _, _, _, _, reservation = setup_reserved(
        client, db, monkeypatch, approval_seconds=60,
    )
    owner = db.fetchone("SELECT expires_at FROM prepared_project_approvals WHERE approval_id=?",
                        (approval,))
    assert owner is not None
    expires = datetime.fromisoformat(owner["expires_at"])
    delta = expires - datetime(1970, 1, 1, tzinfo=UTC)
    cutoff_ms = delta.days*86_400_000 + delta.seconds*1000 + delta.microseconds//1000
    near = expires - timedelta(seconds=10)
    monkeypatch.setattr(prepared_director_terminal, "_utc_now", lambda: near)
    expected = issue(client, digest, reservation)
    assert expected["expires_unix_ms"] == cutoff_ms
    assert settle(client, digest, signed_terminal(expected)).status_code == 200


def test_terminal_clock_before_actual_reservation_refuses_new_evidence(core, monkeypatch):
    from picotoopet_core.production import prepared_director_terminal

    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    old = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=reservation["reserved_at_unix_ms"] - 1,
    )
    before = terminal_facts(db)
    actual_clock = prepared_director_terminal._utc_now
    monkeypatch.setattr(prepared_director_terminal, "_utc_now", lambda: old)
    assert challenge(client, digest, reservation).status_code == 409
    assert terminal_facts(db) == before
    monkeypatch.setattr(prepared_director_terminal, "_utc_now", actual_clock)
    signed = signed_terminal(issue(client, digest, reservation))
    pending = terminal_facts(db)
    monkeypatch.setattr(prepared_director_terminal, "_utc_now", lambda: old)
    assert settle(client, digest, signed).status_code in (403, 409)
    assert terminal_facts(db) == pending


def test_moved_valid_fk_terminal_and_consumed_proof_cannot_fake_missing_history(core, monkeypatch):
    _, _, client, db = core
    cap, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    _, other_digest, _, _, _, _, other_lease = setup_claim(
        client, db, monkeypatch, count=28, cap=cap,
    )
    signed = signed_terminal(issue(client, digest, reservation))
    accepted = settle(client, digest, signed)
    assert accepted.status_code == 200
    original = accepted.json()
    before = terminal_facts(db)
    # Both foreign keys still reference a genuine unrelated claimed project.
    # The reservation ID and accepted signed proof remain the original project.
    db.execute(f"UPDATE {TERMINALS} SET project_task_id=?", (other_lease["project_task_id"],))
    db.execute(f"UPDATE {CHALLENGES} SET project_task_id=?", (other_lease["project_task_id"],))
    corrupted = terminal_facts(db)
    assert terminal_history(client, digest).status_code == 409
    assert reservation_history(client, digest).status_code == 409
    assert settle(client, digest, signed).status_code == 409
    assert terminal_history(client, other_digest).status_code == 409
    assert terminal_facts(db) == corrupted
    db.execute(f"UPDATE {TERMINALS} SET project_task_id=?", (reservation["project_task_id"],))
    db.execute(f"UPDATE {CHALLENGES} SET project_task_id=?", (reservation["project_task_id"],))
    assert terminal_history(client, digest).json() == original
    assert terminal_facts(db) == before


def test_clock_regression_after_staged_terminal_cannot_commit_backdated_history(core, monkeypatch):
    from picotoopet_core.production import prepared_director_terminal

    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    expected = issue(client, digest, reservation)
    before = terminal_facts(db)
    now_ms = max(time.time_ns() // 1_000_000, reservation["reserved_at_unix_ms"] + 2)
    stamp = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(milliseconds=now_ms)
    staged = False

    def clock():
        nonlocal staged
        if rows(db, TERMINALS):
            staged = True
            # Still after the original reservation and before owner expiry, but
            # now precedes the actual terminal consumption timestamp.
            return stamp - timedelta(milliseconds=1)
        return stamp

    monkeypatch.setattr(prepared_director_terminal, "_utc_now", clock)
    assert settle(client, digest, signed_terminal(expected)).status_code in (403, 409)
    assert staged and terminal_facts(db) == before
