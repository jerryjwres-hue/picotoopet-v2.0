"""Actual Core synthetic one-shot reservation; no renderer or POST authority."""

from __future__ import annotations

import json
import time
from datetime import UTC, datetime, timedelta
from uuid import UUID

import pytest
from test_prepared_director_claim import (
    claim,
    claim_facts,
    claim_history,
    issue,
    sha,
)
from test_prepared_director_claim_codec import signed_claim
from test_prepared_director_reservation_codec import RUN_ID, SCHEMA, signed_reservation
from test_prepared_director_submission import (
    approved,
    create_capability,
    history,
    issued,
    revoke_scope,
    rows,
    sign,
    submit,
)
from test_prepared_director_submission import core as core
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, headers, post_preview
from test_prepared_project_models import raw, revision

from picotoopet_core.production.prepared_director_reservation_codec import (
    encode_unsigned_reservation_payload,
)

RESERVATIONS = "prepared_director_shot_reservations"
CHALLENGES = "prepared_director_reservation_challenges"
LEASE_HEADER = "X-Prepared-Director-Lease"
OTHER_RUN = "30000000-0000-4000-8000-000000000004"


def reservation_facts(db):
    return {**claim_facts(db), RESERVATIONS: rows(db, RESERVATIONS),
            CHALLENGES: rows(db, CHALLENGES)}


def setup_claim(client, db, monkeypatch, *, count=19, cap=None, approval_seconds=3600):
    cap = cap if cap is not None else create_capability(db, monkeypatch)
    prepared = revision(count)
    if approval_seconds == 3600:
        digest, approval_id = approved(client, prepared)
    else:
        preview = post_preview(client, prepared)
        assert preview.status_code == 200
        digest = preview.json()["revision_digest"]
        owner = client.post(PREFIX + "/" + digest + "/owner-approve", json={
            "revision_digest": digest, "expires_in_seconds": approval_seconds,
        }, headers=headers(OWNER))
        assert owner.status_code == 200
        approval_id = owner.json()["approval_id"]
    availability = sign(issued(client, digest, approval_id, cap))
    submitted = submit(client, digest, availability)
    assert submitted.status_code == 200, submitted.text
    submission = submitted.json()
    claim_witness = signed_claim(issue(client, digest, submission, cap))
    accepted = claim(client, digest, claim_witness)
    assert accepted.status_code == 200, accepted.text
    return cap, digest, approval_id, prepared, availability, claim_witness, accepted.json()


def transport(token, lease_token):
    values = headers(token)
    if lease_token is not None:
        values[LEASE_HEADER] = lease_token
    return values


def request_body(receipt, run_id=RUN_ID):
    return {
        "revision_digest": receipt["revision_digest"],
        "project_task_id": receipt["project_task_id"], "lease_id": receipt["lease_id"],
        "project_attempt_id": receipt["attempt_id"],
        "claim_witness_sha256": receipt["claim_witness_sha256"],
        "lease_receipt_sha256": receipt["lease_receipt_sha256"],
        "shot_task_id": receipt["shots"][0]["shot_task_id"],
        "run_id": run_id, "shot_attempt": 1,
    }


def challenge(client, digest, receipt, *, changes=None, run_id=RUN_ID,
              token=DEVICE, bearer=True):
    body = request_body(receipt, run_id)
    body.update(changes or {})
    secret = receipt["lease_token"] if bearer is True else bearer
    return client.post(PREFIX + "/" + digest + "/reservation-challenge",
                       content=raw(body), headers=transport(token, secret))


def reservation_issue(client, digest, receipt, **kwargs):
    response = challenge(client, digest, receipt, **kwargs)
    assert response.status_code == 200, response.text
    return response.json()


def reserve(client, digest, receipt, witness, *, bearer=True, token=DEVICE):
    secret = receipt["lease_token"] if bearer is True else bearer
    return client.post(PREFIX + "/" + digest + "/reservation-witness",
                       content=raw(witness), headers=transport(token, secret))


def reservation_history(client, digest, token=DEVICE):
    return client.get(PREFIX + "/" + digest + "/reservation", headers=headers(token))


def receipt_digest(value):
    return sha(raw({
        "schema": "picotoopet.prepared-director-shot-reservation/1",
        **{key: val for key, val in value.items() if key not in (
            "reservation_receipt_sha256", "state", "hold_reason", "can_post", "can_publish",
        )},
    }))


def check_receipt(receipt, expected, signed, lease, db):
    assert receipt["state"] == "RESERVED_AWAITING_RENDERER"
    assert receipt["hold_reason"] is None and receipt["can_post"] is False
    assert receipt["can_publish"] is False
    for name, val in expected.items():
        if name not in ("schema", "nonce", "expires_unix_ms"):
            assert receipt[name] == val
    assert receipt["reservation_witness_sha256"] == sha(raw(signed))
    assert str(UUID(receipt["reservation_id"])) == receipt["reservation_id"]
    assert receipt["reservation_id"] not in (
        expected["project_task_id"], expected["shot_task_id"], expected["lease_id"],
        expected["project_attempt_id"], expected["run_id"],
    )
    assert lease["claimed_at_unix_ms"] <= receipt["reserved_at_unix_ms"] < expected[
        "expires_unix_ms"
    ]
    assert receipt["reservation_expires_unix_ms"] == lease["lease_expires_unix_ms"]
    assert receipt["reservation_receipt_sha256"] == receipt_digest(receipt)
    assert "lease_token" not in receipt and "nonce" not in receipt and "signature" not in receipt
    persisted = rows(db, RESERVATIONS)
    assert len(persisted) == 1
    assert persisted[0]["reservation_id"] == receipt["reservation_id"]
    assert persisted[0]["run_id"] == receipt["run_id"]
    assert persisted[0]["reservation_receipt_sha256"] == receipt["reservation_receipt_sha256"]
    assert lease["lease_token"] not in json.dumps(reservation_facts(db), default=str)


def test_real_signed_one_shot_reservation_never_starts_renderer(core, monkeypatch):
    settings, app, client, db = core
    cap, digest, _, prepared, availability, claim_witness, lease = setup_claim(
        client, db, monkeypatch,
    )
    prior = claim_facts(db)
    response = challenge(client, digest, lease)
    if response.status_code == 404:
        pytest.fail("PREPARED_DIRECTOR_RESERVATION_RED: dedicated reservation challenge absent")
    assert response.status_code == 200, response.text
    expected = response.json()
    assert expected["schema"] == SCHEMA
    for name in (
        "project_task_id", "revision_digest", "approval_id", "approval_scope_sha256",
        "capability_id", "worker_key_id", "executor_id", "accepted_witness_sha256",
        "shot_mapping_sha256", "claim_witness_sha256", "lease_receipt_sha256",
        "lease_id", "lease_token_sha256",
    ):
        assert expected[name] == lease[name]
    assert expected["project_attempt_id"] == lease["attempt_id"]
    for name, val in lease["shots"][0].items():
        assert expected[name] == val
    assert expected["frames"] == prepared["shots"][0]["recipe"]["frames"]
    assert expected["run_id"] == RUN_ID and expected["shot_attempt"] == 1
    for name in ("build_sha256", "renderer_contract_sha256", "runtime_manifest_sha256"):
        assert expected[name] == getattr(cap, name)
    assert "lease_token" not in expected
    assert 0 < expected["expires_unix_ms"] - time.time_ns() // 1_000_000 <= 30_000
    assert expected["expires_unix_ms"] <= lease["lease_expires_unix_ms"]
    nonce = rows(db, CHALLENGES)[0]
    assert nonce["nonce_digest"] == sha(expected["nonce"].encode("ascii"))
    assert "nonce" not in nonce
    assert nonce["expected_payload_sha256"] == sha(
        encode_unsigned_reservation_payload(raw(expected))
    )
    assert rows(db, RESERVATIONS) == () and claim_facts(db) == prior
    signed = signed_reservation(expected)
    response = reserve(client, digest, lease, signed)
    assert response.status_code == 200, response.text
    receipt = response.json()
    check_receipt(receipt, expected, signed, lease, db)
    assert rows(db, CHALLENGES)[0]["accepted_witness_sha256"] == receipt[
        "reservation_witness_sha256"
    ]
    # Dedicated durable reservation only: existing task/attempt/outbox and stable shot
    # mapping byte-for-byte unchanged. No legacy production task, submit or GPU.
    assert claim_facts(db) == prior
    current = claim_history(client, digest).json()
    assert current["state"] == "CLAIMED_SHOT_RESERVED" and current["can_reserve"] is False
    assert "lease_token" not in current and current["shots"] == lease["shots"]
    submission = history(client, digest).json()
    assert submission["state"] == "CLAIMED_SHOT_RESERVED"
    assert submission["shots"][0]["state"] == "RESERVED_AWAITING_RENDERER"
    assert all(shot["state"] == "PENDING" for shot in submission["shots"][1:])
    assert submission["shot_mapping_sha256"] == lease["shot_mapping_sha256"]
    project = client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()
    assert project["state"] == "CLAIMED_SHOT_RESERVED"
    assert project["task_id"] == lease["project_task_id"]
    snapshot = reservation_facts(db)
    assert reservation_history(client, digest).json() == receipt
    assert reserve(client, digest, lease, signed).json() == receipt
    assert reserve(client, digest, lease, signed, bearer="f" * 64).status_code in (401, 403, 409)
    assert claim(client, digest, claim_witness).json() == current
    assert submit(client, digest, availability).json() == submission
    assert challenge(client, digest, lease, run_id=OTHER_RUN).status_code == 409
    assert reservation_facts(db) == snapshot

    from fastapi.testclient import TestClient

    from picotoopet_core.api.app import create_app

    client.close()
    app.state.services.close()
    reopened = create_app(settings)
    other = TestClient(reopened, client=("127.0.0.1", 51157))
    try:
        assert reservation_history(other, digest).json() == receipt
        assert reserve(other, digest, lease, signed).json() == receipt
        assert reservation_facts(reopened.state.services.database) == snapshot
    finally:
        other.close()
        reopened.state.services.close()


def test_exact_bearer_ordered_shot_run_and_raw_transport(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    before = reservation_facts(db)
    for changes in (
        {"shot_task_id": lease["shots"][1]["shot_task_id"]},
        {"project_task_id": OTHER_RUN}, {"project_attempt_id": OTHER_RUN},
        {"lease_id": OTHER_RUN}, {"claim_witness_sha256": "f" * 64},
        {"lease_receipt_sha256": "f" * 64}, {"reservation_id": OTHER_RUN},
        {"run_id": lease["lease_id"]}, {"run_id": lease["shots"][0]["shot_task_id"]},
        {"shot_attempt": 2}, {"shot_attempt": True}, {"shot_attempt": 1.0},
        {"graph_sha256": "f" * 64}, {"frames": 121}, {"lease_token": lease["lease_token"]},
        {"can_post": True},
    ):
        assert challenge(client, digest, lease, changes=changes).status_code in (400, 403, 409, 422)
        assert reservation_facts(db) == before
    for bearer in (None, "f" * 64, lease["lease_token"].upper(), "8" * 63):
        assert challenge(client, digest, lease, bearer=bearer).status_code in (401, 403, 409, 422)
        assert reservation_facts(db) == before
    assert challenge(client, digest, lease, token=OWNER).status_code == 401
    assert reservation_history(client, digest, token=OWNER).status_code == 401
    endpoint = PREFIX + "/" + digest + "/reservation-challenge"
    body = raw(request_body(lease))
    good_headers = transport(DEVICE, lease["lease_token"])
    duplicate = body.replace(b'"run_id":', b'"run_id":"bad","run_id":', 1)
    assert duplicate != body
    assert client.post(endpoint, content=duplicate, headers=good_headers).status_code == 422
    assert client.post(endpoint, content=body + b" " * (64 << 10),
                       headers=good_headers).status_code == 413
    assert client.post(endpoint, content=body, headers=[
        *good_headers.items(), (LEASE_HEADER, lease["lease_token"]),
    ]).status_code in (401, 403, 409, 422)
    assert reservation_facts(db) == before
    reservation_issue(client, digest, lease)
    assert challenge(client, digest, lease).status_code == 409
    assert reservation_history(client, digest).status_code == 404


def test_resigned_wrong_scope_or_prior_nonce_cannot_consume_current_reservation(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, availability, claim_witness, lease = setup_claim(client, db, monkeypatch)
    expected = reservation_issue(client, digest, lease)
    before = reservation_facts(db)
    for changed in (
        availability, claim_witness,
        signed_reservation(dict(expected, nonce=availability["nonce"])),
        signed_reservation(dict(expected, nonce=claim_witness["nonce"])),
        signed_reservation(dict(expected, graph_sha256="f" * 64)),
        signed_reservation(dict(expected, frames=97)),
        signed_reservation(dict(expected, run_id=OTHER_RUN)),
        signed_reservation(dict(expected, lease_receipt_sha256="f" * 64)),
        dict(signed_reservation(expected), signature="f" * 128),
    ):
        assert reserve(client, digest, lease, changed).status_code in (403, 409, 422)
        assert reservation_facts(db) == before
    good = signed_reservation(expected)
    for bearer in (None, "f" * 64):
        assert reserve(client, digest, lease, good, bearer=bearer).status_code in (401, 403, 409)
        assert reservation_facts(db) == before
    endpoint = PREFIX + "/" + digest + "/reservation-witness"
    encoded = raw(good)
    duplicate = encoded.replace(b'"nonce":', b'"nonce":"bad","nonce":', 1)
    assert duplicate != encoded
    good_headers = transport(DEVICE, lease["lease_token"])
    assert client.post(endpoint, content=duplicate, headers=good_headers).status_code == 422
    assert client.post(endpoint, content=encoded + b" " * (64 << 10),
                       headers=good_headers).status_code == 413
    assert client.post(endpoint, content=encoded, headers=[
        *good_headers.items(), (LEASE_HEADER, lease["lease_token"]),
    ]).status_code in (401, 403, 409, 422)
    assert client.post(endpoint, content=encoded, headers={
        **good_headers, "Content-Type": "text/plain",
    }).status_code == 415
    assert reservation_facts(db) == before
    assert reserve(client, digest, lease, good).status_code == 200
    after = reservation_facts(db)
    assert reserve(client, digest, lease, signed_reservation(dict(expected, run_id=OTHER_RUN))
                   ).status_code == 409
    assert reservation_facts(db) == after


def test_expired_challenge_refreshes_same_native_run_not_scope(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    original = reservation_issue(client, digest, lease)
    expired = dict(original, expires_unix_ms=time.time_ns() // 1_000_000 - 1)
    db.execute(f"UPDATE {CHALLENGES} SET issued_at_unix_ms=?,expires_unix_ms=?,"
               "expected_payload_sha256=?", (expired["expires_unix_ms"] - 30_000,
                                             expired["expires_unix_ms"], sha(
        encode_unsigned_reservation_payload(raw(expired))
    )))
    before = reservation_facts(db)
    assert reserve(client, digest, lease, signed_reservation(expired)).status_code in (403, 409)
    assert reservation_facts(db) == before
    # The same logical run may refresh its purpose nonce. An expired nonce
    # does not authorize silently substituting a new native run identity.
    assert challenge(client, digest, lease, run_id=OTHER_RUN).status_code == 409
    assert reservation_facts(db) == before
    refreshed = reservation_issue(client, digest, lease)
    assert refreshed["run_id"] == original["run_id"]
    assert refreshed["shot_task_id"] == original["shot_task_id"]
    assert refreshed["nonce"] != original["nonce"]
    assert reserve(client, digest, lease, signed_reservation(refreshed)).status_code == 200


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-expired", "registry-lost",
                                 "owner-token-rotated", "capability-revoked", "key-revoked"])
def test_current_scope_loss_before_reservation_never_consumes(core, tmp_path, monkeypatch, kind):
    _, _, client, db = core
    cap, digest, approval_id, _, _, _, lease = setup_claim(client, db, monkeypatch)
    expected = reservation_issue(client, digest, lease)
    revoke_scope(client, db, digest, approval_id, cap, monkeypatch, kind, tmp_path)
    before = reservation_facts(db)
    assert reserve(client, digest, lease, signed_reservation(expected)).status_code in (403, 409)
    assert challenge(client, digest, lease).status_code in (403, 409)
    assert reservation_facts(db) == before and rows(db, RESERVATIONS) == ()


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-token-rotated", "capability-revoked",
                                 "key-revoked"])
def test_scope_loss_after_reservation_preserves_historical_held_receipt(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap, digest, approval_id, _, _, _, lease = setup_claim(client, db, monkeypatch)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    response = reserve(client, digest, lease, signed)
    assert response.status_code == 200
    original = response.json()
    revoke_scope(client, db, digest, approval_id, cap, monkeypatch, kind, tmp_path)
    before = reservation_facts(db)
    held = reservation_history(client, digest).json()
    assert held["state"] == "RESERVATION_HELD" and held["hold_reason"]
    assert held["reservation_id"] == original["reservation_id"] and held["can_post"] is False
    assert held["reservation_receipt_sha256"] == original["reservation_receipt_sha256"]
    assert reserve(client, digest, lease, signed).json() == held
    assert claim_history(client, digest).json()["state"] == "CLAIMED_HELD"
    submission = history(client, digest).json()
    assert submission["state"] == "CLAIMED_HELD"
    assert submission["shots"][0]["state"] == "RESERVATION_HELD"
    assert client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()["state"] == (
        "CLAIMED_HELD"
    )
    assert challenge(client, digest, lease, run_id=OTHER_RUN).status_code in (403, 409)
    assert reservation_facts(db) == before


def test_expiry_uncertainty_blocks_next_project_and_unique_run(core, monkeypatch):
    from picotoopet_core.production import prepared_director_claim, prepared_director_reservation

    _, _, client, db = core
    cap, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch, approval_seconds=60)
    _, other_digest, _, _, _, _, other_lease = setup_claim(
        client, db, monkeypatch, count=28, cap=cap,
    )
    first = reservation_issue(client, digest, lease)
    before = reservation_facts(db)
    # A native-owned logical run ID cannot be reused for another project.
    assert challenge(client, other_digest, other_lease, run_id=RUN_ID).status_code == 409
    assert reservation_facts(db) == before
    second = reservation_issue(client, other_digest, other_lease, run_id=OTHER_RUN)
    signed = signed_reservation(first)
    accepted = reserve(client, digest, lease, signed)
    assert accepted.status_code == 200
    snapshot = reservation_facts(db)
    # Even a genuine independently issued and signed second project challenge
    # cannot reserve against the same unresolved native capability.
    assert reserve(client, other_digest, other_lease, signed_reservation(second)).status_code == 409
    assert reservation_facts(db) == snapshot
    # Expiry is NOT proof original renderer stopped; no automatic requeue/retry.
    after = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=lease["lease_expires_unix_ms"] + 1,
    )
    assert lease["lease_expires_unix_ms"] + 1 < other_lease["lease_expires_unix_ms"]
    monkeypatch.setattr(prepared_director_claim, "_utc_now", lambda: after)
    monkeypatch.setattr(prepared_director_reservation, "_utc_now", lambda: after)
    held = reservation_history(client, digest).json()
    assert held["state"] == "RESERVATION_HELD" and held["hold_reason"] == "LEASE_EXPIRED"
    assert reserve(client, digest, lease, signed).json() == held
    assert claim_history(client, other_digest).json()["state"] == "CLAIMED_AWAITING_RESERVATION"
    assert challenge(client, other_digest, other_lease, run_id=OTHER_RUN).status_code == 409
    assert reservation_facts(db) == snapshot


def test_insert_abort_rolls_back_nonce_and_reservation(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    before = reservation_facts(db)
    db.execute(f"CREATE TRIGGER synthetic_reservation_abort BEFORE INSERT ON {RESERVATIONS} "
               "BEGIN SELECT RAISE(ABORT, 'synthetic reservation persistence failure'); END")
    try:
        assert reserve(client, digest, lease, signed).status_code in (409, 500, 503)
        assert reservation_facts(db) == before
    finally:
        db.execute("DROP TRIGGER synthetic_reservation_abort")
    assert reserve(client, digest, lease, signed).status_code == 200


@pytest.mark.parametrize("field,new", [("reservation_id", OTHER_RUN), ("run_id", OTHER_RUN)])
def test_valid_shaped_changed_reservation_identity_replay_rejected(core, monkeypatch, field, new):
    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    original = reserve(client, digest, lease, signed).json()
    assert original["reservation_receipt_sha256"] == receipt_digest(original)
    snapshot = reservation_facts(db)
    db.execute(f"UPDATE {RESERVATIONS} SET {field}=?", (new,))
    before = reservation_facts(db)
    assert reservation_history(client, digest).status_code == 409
    assert reserve(client, digest, lease, signed).status_code == 409
    assert history(client, digest).status_code == 409
    assert reservation_facts(db) == before
    db.execute(f"UPDATE {RESERVATIONS} SET {field}=?", (original[field],))
    assert reservation_history(client, digest).json() == original
    assert reservation_facts(db) == snapshot


def test_actual_signature_completion_after_nonce_expiry_cannot_reserve(core, monkeypatch):
    from picotoopet_core.production import prepared_director_reservation

    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    expected = reservation_issue(client, digest, lease)
    before = reservation_facts(db)
    cutoff = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=expected["expires_unix_ms"],
    )
    instant = cutoff - timedelta(milliseconds=1)
    original = prepared_director_reservation.verify_reservation_witness
    verified = False

    def checked(*args):
        nonlocal instant, verified
        evidence = original(*args)
        verified = True
        instant = cutoff
        return evidence

    monkeypatch.setattr(prepared_director_reservation, "_utc_now", lambda: instant)
    monkeypatch.setattr(prepared_director_reservation, "verify_reservation_witness", checked)
    assert reserve(client, digest, lease, signed_reservation(expected)).status_code in (403, 409)
    assert verified and reservation_facts(db) == before



def test_current_owner_token_rotation_after_staged_reservation_rolls_back(core, monkeypatch):
    from picotoopet_core.api.routes import prepared_projects
    from picotoopet_core.security.owner_principal import (
        OwnerReviewRegistry,
        owner_token_fingerprint,
    )

    settings, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    grants = settings.owner_review_registry.credentials
    rotated = grants[0].model_copy(update={"token_sha256": owner_token_fingerprint("e" * 64)})
    changed = OwnerReviewRegistry(credentials=(rotated, *grants[1:]))
    staged = False

    def registry(_settings):
        nonlocal staged
        if rows(db, RESERVATIONS):
            staged = True
            return changed
        return settings.owner_review_registry

    monkeypatch.setattr(prepared_projects, "current_production_registry", registry)
    before = reservation_facts(db)
    assert reserve(client, digest, lease, signed).status_code in (403, 409)
    assert staged and reservation_facts(db) == before


def test_reservation_clock_rollback_is_held_without_new_run(core, monkeypatch):
    from picotoopet_core.production import prepared_director_reservation

    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    accepted = reserve(client, digest, lease, signed)
    assert accepted.status_code == 200
    original = accepted.json()
    before = reservation_facts(db)
    earlier = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(
        milliseconds=original["reserved_at_unix_ms"] - 1,
    )
    monkeypatch.setattr(prepared_director_reservation, "_utc_now", lambda: earlier)
    held = reservation_history(client, digest).json()
    assert held["state"] == "RESERVATION_HELD"
    assert held["hold_reason"] == "RESERVATION_CLOCK_REGRESSION"
    assert held["reservation_receipt_sha256"] == original["reservation_receipt_sha256"]
    assert reserve(client, digest, lease, signed).json() == held
    assert history(client, digest).json()["state"] == "CLAIMED_HELD"
    assert reservation_facts(db) == before



@pytest.mark.parametrize("old_domain", ["availability", "claim"])
def test_nonce_issuer_rejects_actual_prior_domain_collision(core, monkeypatch, old_domain):
    from picotoopet_core.production import prepared_director_reservation

    _, _, client, db = core
    _, digest, _, _, availability, claim_witness, lease = setup_claim(client, db, monkeypatch)
    prior = availability if old_domain == "availability" else claim_witness
    before = reservation_facts(db)
    # Force the random nonce generator to an actual previously used nonce;
    # domain and table separation must be checked before issuing any challenge.
    monkeypatch.setattr(prepared_director_reservation.secrets, "token_hex",
                        lambda _length: prior["nonce"])
    assert challenge(client, digest, lease).status_code == 409
    assert reservation_facts(db) == before


def test_revoking_and_reenrolling_capability_cannot_clear_unresolved_producer(core, monkeypatch):
    from test_prepared_director_capability import confirm_enroll, confirm_revoke

    from picotoopet_core.production.prepared_director_capability import (
        PreparedDirectorProducerRegistry,
    )

    _, _, client, db = core
    cap, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    witness = signed_reservation(reservation_issue(client, digest, lease))
    first = reserve(client, digest, lease, witness)
    assert first.status_code == 200
    before = first.json()
    registry = PreparedDirectorProducerRegistry(db)
    confirm_revoke(monkeypatch, cap.capability_id)
    registry.revoke_from_local_console(cap.capability_id)
    replacement_runtime = "c" * 64
    confirm_enroll(monkeypatch, cap.worker_key_id, build=cap.build_sha256,
                   contract=cap.renderer_contract_sha256, runtime=replacement_runtime)
    new_cap = registry.enroll_from_local_console(
        worker_key_id=cap.worker_key_id, executor_id=cap.executor_id,
        build_sha256=cap.build_sha256, renderer_contract_sha256=cap.renderer_contract_sha256,
        runtime_manifest_sha256=replacement_runtime,
    )
    assert new_cap.capability_id != cap.capability_id
    assert new_cap.worker_key_id == cap.worker_key_id and new_cap.executor_id == cap.executor_id
    _, new_digest, _, _, _, _, new_lease = setup_claim(
        client, db, monkeypatch, count=28, cap=new_cap,
    )
    held = reservation_history(client, digest).json()
    assert held["state"] == "RESERVATION_HELD"
    assert held["reservation_id"] == before["reservation_id"]
    assert claim_history(client, new_digest).json()["state"] == "CLAIMED_AWAITING_RESERVATION"
    snapshot = reservation_facts(db)
    # Registry rotation is not actual terminal/reconciliation evidence.
    assert challenge(client, new_digest, new_lease, run_id=OTHER_RUN).status_code == 409
    assert reservation_facts(db) == snapshot


def test_deleted_reservation_cannot_erase_consumed_nonce_or_release_global_lock(core, monkeypatch):
    _, _, client, db = core
    cap, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    _, other_digest, _, _, _, _, other_lease = setup_claim(
        client, db, monkeypatch, count=28, cap=cap,
    )
    signed = signed_reservation(reservation_issue(client, digest, lease))
    original = reserve(client, digest, lease, signed).json()
    assert original["reservation_receipt_sha256"] == receipt_digest(original)
    original_row = rows(db, RESERVATIONS)[0]
    db.execute(f"DELETE FROM {RESERVATIONS} WHERE reservation_id=?", (original["reservation_id"],))
    snapshot = reservation_facts(db)
    assert rows(db, RESERVATIONS) == ()
    assert rows(db, CHALLENGES)[0]["consumed_at_unix_ms"] is not None
    assert reservation_history(client, digest).status_code == 409
    assert history(client, digest).status_code == 409
    assert client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).status_code == 409
    assert reserve(client, digest, lease, signed).status_code == 409
    # Independently intact second project still has a current valid claim.
    assert claim_history(client, other_digest).json()["state"] == "CLAIMED_AWAITING_RESERVATION"
    assert challenge(client, other_digest, other_lease, run_id=OTHER_RUN).status_code == 409
    assert reservation_facts(db) == snapshot
    names = tuple(original_row)
    db.execute(f"INSERT INTO {RESERVATIONS} ({','.join(names)}) "
               f"VALUES ({','.join('?' for _ in names)})", tuple(original_row.values()))
    assert reservation_history(client, digest).json() == original
    assert challenge(client, other_digest, other_lease, run_id=OTHER_RUN).status_code == 409


def test_extra_consumed_challenge_cannot_be_ignored_in_reservation_history(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, lease = setup_claim(client, db, monkeypatch)
    signed = signed_reservation(reservation_issue(client, digest, lease))
    original = reserve(client, digest, lease, signed).json()
    assert original["reservation_receipt_sha256"] == receipt_digest(original)
    accepted_nonce = rows(db, CHALLENGES)[0]
    extra = dict(accepted_nonce, nonce_digest="f" * 64, accepted_witness_sha256="e" * 64)
    names = tuple(extra)
    db.execute(f"INSERT INTO {CHALLENGES} ({','.join(names)}) "
               f"VALUES ({','.join('?' for _ in names)})", tuple(extra.values()))
    snapshot = reservation_facts(db)
    assert reservation_history(client, digest).status_code == 409
    assert reserve(client, digest, lease, signed).status_code == 409
    assert reservation_facts(db) == snapshot
    db.execute(f"DELETE FROM {CHALLENGES} WHERE nonce_digest=?", (extra["nonce_digest"],))
    assert reservation_history(client, digest).json() == original
