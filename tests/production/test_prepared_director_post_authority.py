"""Synthetic distinct local-console post capability and exactly one fresh receipt."""
from __future__ import annotations

import hashlib
import json
import sys
from datetime import UTC, datetime, timedelta

import pytest
from test_prepared_director_availability import PUBLIC_KEY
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
    exact,
)
from test_prepared_director_continuation import clock, facts
from test_prepared_director_reservation import (
    OTHER_RUN,
    receipt_digest,
    reservation_history,
    reservation_issue,
    reserve,
    setup_claim,
)
from test_prepared_director_reservation import challenge as reservation_challenge
from test_prepared_director_reservation_codec import signed_reservation
from test_prepared_director_submission import core as core
from test_prepared_director_submission import revoke_scope, rows
from test_prepared_director_terminal import issue as terminal_issue
from test_prepared_director_terminal import settle
from test_prepared_director_terminal_codec import signed_terminal
from test_prepared_director_two_shot_continuation import THIRD_RUN, next_reservation
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, headers

from picotoopet_core.production.prepared_director_capability import PreparedDirectorProducerRegistry
from picotoopet_core.security import worker_pairing

CAPABILITIES = "prepared_director_capabilities"


def paired(db, monkeypatch):
    monkeypatch.setattr(worker_pairing, "_require_local_console", lambda _: OPERATOR)
    monkeypatch.setattr("builtins.input", lambda prompt: prompt.split("[")[1].split("]")[0])
    return worker_pairing.PairedWorkerTrust(db).enroll_from_local_console(
        EXECUTOR, PUBLIC_KEY.hex(), trust_model=TRUST,
    )


def confirm_post(monkeypatch, key_id, *, build=BUILD, contract=CONTRACT, runtime=RUNTIME):
    exact_phrase = f"ENROLL PREPARED-DIRECTOR-POST-ONCE {key_id} {build} {contract} {runtime}"

    def reply(prompt):
        assert exact_phrase in prompt
        return exact_phrase

    monkeypatch.setattr("builtins.input", reply)


def create_post_enabled(db, monkeypatch):
    key_id = paired(db, monkeypatch)
    confirm_post(monkeypatch, key_id)
    service = PreparedDirectorProducerRegistry(db)
    try:
        cap = service.enroll_from_local_console(**exact(key_id), post_enabled=True)
    except TypeError as error:
        if "unexpected keyword argument 'post_enabled'" not in str(error):
            raise
        pytest.fail("PREPARED_DIRECTOR_POST_CAPABILITY_RED: distinct post enrollment absent")
    assert cap.post_enabled is True
    return cap


def independent_receipt(cap, *, post_enabled):
    domain = ("picotoopet.prepared-director-console-post-enrollment/1" if post_enabled
              else "picotoopet.prepared-director-console-enrollment/1")
    values = [
        domain, cap.capability_id, PROFILE, cap.worker_key_id, cap.executor_id,
        cap.build_sha256, cap.renderer_contract_sha256, cap.runtime_manifest_sha256,
        cap.worker_key_snapshot_sha256, cap.registered_by, cap.enrolled_at.isoformat(),
    ]
    if post_enabled:
        values.append("renderer_post_once")
    return hashlib.sha256(json.dumps(
        values, ensure_ascii=False, separators=(",", ":"), allow_nan=False,
    ).encode("utf-8")).hexdigest()


def test_actual_post_capability_console_distinct_receipt_and_fresh_acceptance_once(
    core, monkeypatch,
):
    settings, app, client, db = core
    cap = create_post_enabled(db, monkeypatch)
    assert cap.operator_receipt_sha256 == independent_receipt(cap, post_enabled=True)
    assert rows(db, CAPABILITIES)[0]["post_enabled"] == 1
    assert PreparedDirectorProducerRegistry(db).get(cap.capability_id) == cap
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch, cap=cap, count=2)
    snapshot = facts(db)
    assert reservation_challenge(
        client, digest, lease, changes={"can_post": True},
    ).status_code == 422
    assert facts(db) == snapshot
    expected = reservation_issue(client, digest, lease)
    signed = signed_reservation(expected)
    before = facts(db)
    assert reserve(client, digest, lease, {**signed, "can_post": True}).status_code == 422
    assert reserve(client, digest, lease, signed, bearer="f"*64).status_code == 403
    assert facts(db) == before
    accepted = reserve(client, digest, lease, signed)
    assert accepted.status_code == 200, accepted.text
    fresh = accepted.json()
    assert fresh["can_post"] is True and fresh["can_publish"] is False
    assert fresh["hold_reason"] is None and fresh["state"] == "RESERVED_AWAITING_RENDERER"
    assert fresh["reservation_receipt_sha256"] == receipt_digest(fresh)
    assert fresh["lease_id"] == lease["lease_id"]
    assert fresh["reservation_expires_unix_ms"] == lease["lease_expires_unix_ms"]
    assert "lease_token" not in fresh
    durable = facts(db)
    # Fresh positive response is projection, not a second durable permission or
    # new queue event; the exact nonce was consumed into one reservation only.
    assert len(rows(db, "prepared_director_shot_reservations")) == 1
    assert durable["task_events"] == before["task_events"]
    assert durable["event_outbox"] == before["event_outbox"]
    assert rows(db, "production_jobs") == () and rows(db, "production_attempts") == ()
    assert lease["lease_token"] not in json.dumps(durable)
    historic = dict(fresh, can_post=False)
    assert reservation_history(client, digest).json() == historic
    replay = reserve(client, digest, lease, signed)
    assert replay.status_code == 200 and replay.json() == historic
    assert facts(db) == durable
    assert reservation_challenge(client, digest, lease, run_id=OTHER_RUN).status_code == 409
    # A genuinely restarted app, new DB connection and same historical record
    # never grant a fresh send, even after the original lease cutoff.
    from fastapi.testclient import TestClient

    from picotoopet_core.api.app import create_app

    client.close()
    app.state.services.close()
    reopened = create_app(settings)
    other = TestClient(reopened, client=("127.0.0.1", 51157))
    try:
        assert reservation_history(other, digest).json() == historic
        assert reserve(other, digest, lease, signed).json() == historic
        clock(monkeypatch, lease["lease_expires_unix_ms"] + 1)
        old = reservation_history(other, digest).json()
        assert old["can_post"] is False and old["state"] == "RESERVATION_HELD"
        assert reserve(other, digest, lease, signed).json() == old
        assert facts(reopened.state.services.database) == durable
    finally:
        other.close()
        reopened.state.services.close()


def test_legacy_capability_no_post_never_in_place_upgraded(core, monkeypatch):
    _, _, client, db = core
    key_id = paired(db, monkeypatch)
    service = PreparedDirectorProducerRegistry(db)
    confirm_enroll(monkeypatch, key_id)
    cap = service.enroll_from_local_console(**exact(key_id))
    assert cap.post_enabled is False
    assert cap.operator_receipt_sha256 == independent_receipt(cap, post_enabled=False)
    assert rows(db, CAPABILITIES)[0]["post_enabled"] == 0
    confirm_post(monkeypatch, key_id)
    with pytest.raises(ValueError):
        service.enroll_from_local_console(**exact(key_id), post_enabled=True)
    assert service.get(cap.capability_id) == cap
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch, cap=cap, count=2)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    # A raw flag flip must not turn an OLD fresh signed nonce into post authority.
    pending = facts(db)
    db.execute(f"UPDATE {CAPABILITIES} SET post_enabled=1 WHERE capability_id=?",
               (cap.capability_id,))
    assert reserve(client, digest, lease, signed).status_code in (403, 409)
    assert facts(db) == pending
    db.execute(f"UPDATE {CAPABILITIES} SET post_enabled=0 WHERE capability_id=?",
               (cap.capability_id,))
    accepted = reserve(client, digest, lease, signed)
    assert accepted.status_code == 200 and accepted.json()["can_post"] is False
    before = facts(db)
    db.execute(f"UPDATE {CAPABILITIES} SET post_enabled=1 WHERE capability_id=?",
               (cap.capability_id,))
    with pytest.raises(ValueError, match="RECEIPT"):
        service.get(cap.capability_id)
    observed = reservation_history(client, digest)
    assert observed.status_code == 409 or observed.json()["can_post"] is False
    replay = reserve(client, digest, lease, signed)
    assert replay.status_code == 409 or replay.json()["can_post"] is False
    db.execute(f"UPDATE {CAPABILITIES} SET post_enabled=0 WHERE capability_id=?",
               (cap.capability_id,))
    assert facts(db) == before and service.get(cap.capability_id) == cap
    confirm_revoke(monkeypatch, cap.capability_id)
    service.revoke_from_local_console(cap.capability_id)
    confirm_post(monkeypatch, key_id)
    with pytest.raises(ValueError):
        service.enroll_from_local_console(**exact(key_id), post_enabled=True)


def test_distinct_post_operator_confirmation_strict_type_and_no_remote_enrollment(
    core, monkeypatch,
):
    _, _, client, db = core
    key_id = paired(db, monkeypatch)
    service = PreparedDirectorProducerRegistry(db)
    confirm_enroll(monkeypatch, key_id)
    # Old mode's confirmation text cannot authorize actual renderer POST.
    monkeypatch.setattr("builtins.input", lambda _: (
        f"ENROLL PREPARED-DIRECTOR {key_id} {BUILD} {CONTRACT} {RUNTIME}"
    ))
    with pytest.raises(ValueError, match="OPERATOR_CONFIRMATION"):
        service.enroll_from_local_console(**exact(key_id), post_enabled=True)
    for wrong in (1, 0, "true", None, []):
        with pytest.raises(ValueError):
            service.enroll_from_local_console(**exact(key_id), post_enabled=wrong)
    assert rows(db, CAPABILITIES) == ()
    for token in (DEVICE, OWNER):
        response = client.post(PREFIX + "/producer-capabilities/enroll", json={
            **exact(key_id), "post_enabled": True, "producer_profile": PROFILE,
        }, headers=headers(token))
        assert response.status_code in (404, 405)
    assert rows(db, CAPABILITIES) == ()
    confirm_post(monkeypatch, key_id)
    with monkeypatch.context() as patch:
        def unavailable(_):
            raise PermissionError("synthetic console unavailable")
        patch.setattr(worker_pairing, "_require_local_console", unavailable)
        with pytest.raises(PermissionError):
            service.enroll_from_local_console(**exact(key_id), post_enabled=True)
    assert rows(db, CAPABILITIES) == ()
    # Actual CLI path with explicit flag and distinct console phrase, no live DB.
    monkeypatch.setattr(sys, "argv", [
        "worker-pairing", "--database", str(db.path), "enroll-prepared-director",
        "--key-id", key_id, "--executor-id", EXECUTOR, "--build-sha256", BUILD,
        "--renderer-contract-sha256", CONTRACT, "--runtime-manifest-sha256", RUNTIME,
        "--enable-post",
    ])
    worker_pairing.main()
    row, = rows(db, CAPABILITIES)
    assert row["post_enabled"] == 1
    cap = service.get(row["capability_id"])
    assert cap.operator_receipt_sha256 == independent_receipt(cap, post_enabled=True)


@pytest.mark.parametrize("kind", [
    "owner-revoked", "capability-revoked", "key-revoked", "owner-token-rotated", "nonce-expired",
])
def test_enabled_capability_still_requires_current_exact_scope_and_fresh_nonce(
    core, monkeypatch, tmp_path, kind,
):
    _, _, client, db = core
    cap = create_post_enabled(db, monkeypatch)
    _, digest, approval, _, _, _, lease = setup_claim(client, db, monkeypatch, cap=cap, count=2)
    expected = reservation_issue(client, digest, lease)
    signed = signed_reservation(expected)
    if kind == "nonce-expired":
        clock(monkeypatch, expected["expires_unix_ms"])
    else:
        revoke_scope(client, db, digest, approval, cap, monkeypatch, kind, tmp_path)
    before = facts(db)
    assert reserve(client, digest, lease, signed).status_code in (403, 409)
    assert facts(db) == before
    assert rows(db, "prepared_director_shot_reservations") == ()


def test_fresh_post_authorities_for_exact_retry_and_next_shot_never_reissued(core, monkeypatch):
    _, _, client, db = core
    cap = create_post_enabled(db, monkeypatch)
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch, cap=cap, count=2)
    first_witness = signed_reservation(reservation_issue(client, digest, lease))
    first = reserve(client, digest, lease, first_witness).json()
    assert first["can_post"] is True
    terminal = settle(client, digest, signed_terminal(terminal_issue(
        client, digest, first, outcome="known_failure",
    ))).json()
    assert terminal["outcome"] == "known_failure" and terminal["can_post"] is False
    _, retry_signed, retry = next_reservation(
        client, digest, lease, lease["shots"][0], OTHER_RUN, attempt=2,
    )
    assert retry["can_post"] is True
    assert retry["previous_terminal_receipt_sha256"] == terminal["terminal_receipt_sha256"]
    assert reserve(client, digest, lease, retry_signed).json()["can_post"] is False
    assert reserve(client, digest, lease, first_witness).json()["can_post"] is False
    succeeded = settle(client, digest, signed_terminal(terminal_issue(
        client, digest, retry,
    ))).json()
    assert succeeded["outcome"] == "succeeded" and succeeded["can_post"] is False
    _, next_signed, second = next_reservation(
        client, digest, lease, lease["shots"][1], THIRD_RUN,
    )
    assert second["can_post"] is True
    assert second["reservation_id"] != retry["reservation_id"]
    for record in (first, retry, second):
        history = client.get(PREFIX + "/" + digest + "/reservation",
                             params={"reservation_id": record["reservation_id"]},
                             headers=headers(DEVICE))
        assert history.status_code == 200
        assert history.json()["can_post"] is False
    assert reserve(client, digest, lease, next_signed).json()["can_post"] is False
    assert rows(db, "production_jobs") == () and rows(db, "production_attempts") == ()


def test_enabled_scope_revoked_after_staged_reservation_rolls_back_before_fresh_authority(
    core, monkeypatch,
):
    from picotoopet_core.production.prepared_director_submission import (
        PreparedDirectorSubmissionService,
    )

    _, _, client, db = core
    cap = create_post_enabled(db, monkeypatch)
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch, cap=cap, count=2)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    before = facts(db)
    original = PreparedDirectorSubmissionService._hold_reason
    observed = False

    def mutate(self, connection, revision, witness, challenge):
        nonlocal observed
        if connection.execute(
            "SELECT 1 FROM prepared_director_shot_reservations LIMIT 1",
        ).fetchone() is not None:
            observed = True
            # A genuine change during the same transaction, simulate scope loss.
            connection.execute(f"UPDATE {CAPABILITIES} SET revoked_at=?,revoked_by=? "
                               "WHERE capability_id=?",
                               (datetime.now(UTC).isoformat(), OPERATOR, cap.capability_id))
        return original(self, connection, revision, witness, challenge)

    monkeypatch.setattr(PreparedDirectorSubmissionService, "_hold_reason", mutate)
    response = reserve(client, digest, lease, signed)
    assert observed and response.status_code == 409
    assert facts(db) == before
    assert PreparedDirectorProducerRegistry(db).get(cap.capability_id) == cap



@pytest.mark.parametrize("late_loss", ["cutoff", "owner-token-rotated"])
def test_enabled_fresh_response_scope_loss_after_history_validation_rolls_back(
    core, monkeypatch, tmp_path, late_loss,
):
    from picotoopet_core.production import prepared_director_reservation
    from picotoopet_core.production.prepared_director_submission import (
        PreparedDirectorSubmissionService,
    )

    _, _, client, db = core
    cap = create_post_enabled(db, monkeypatch)
    _, digest, approval, _, _, _, lease = setup_claim(client, db, monkeypatch, cap=cap, count=2)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    before = facts(db)
    original_history = PreparedDirectorSubmissionService._history_with_claim
    crossed = False

    def history_then_advance(self, connection, selected_digest, row):
        nonlocal crossed
        result = original_history(self, connection, selected_digest, row)
        receipt = result[2]
        if receipt is not None and receipt.state == "RESERVED_AWAITING_RENDERER":
            crossed = True
            if late_loss == "cutoff":
                cutoff = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
                    milliseconds=receipt.reservation_expires_unix_ms,
                )
                monkeypatch.setattr(prepared_director_reservation, "_utc_now", lambda: cutoff)
            else:
                revoke_scope(client, db, digest, approval, cap, monkeypatch, late_loss, tmp_path)
        return result

    monkeypatch.setattr(
        PreparedDirectorSubmissionService, "_history_with_claim", history_then_advance,
    )
    response = reserve(client, digest, lease, signed)
    expected_denial = 409 if late_loss == "cutoff" else 403
    assert crossed and response.status_code == expected_denial
    assert facts(db) == before
