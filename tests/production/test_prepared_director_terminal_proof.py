"""Synthetic authenticated retrieval of a sealed terminal proof; no new authority."""

from __future__ import annotations

from datetime import UTC, datetime, timedelta

import pytest
from test_prepared_director_availability import PUBLIC_KEY
from test_prepared_director_claim_codec import sha
from test_prepared_director_submission import core as core
from test_prepared_director_submission import revoke_scope, rows
from test_prepared_director_terminal import (
    TERMINALS,
    issue,
    settle,
    setup_reserved,
    simulated_time_after_lease,
    terminal_facts,
    terminal_history,
    terminal_receipt_sha,
)
from test_prepared_director_terminal_codec import signed_terminal
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, headers
from test_prepared_project_models import raw

from picotoopet_core.production.prepared_director_terminal_codec import verify_terminal_witness


def proof(client, digest, token=DEVICE):
    return client.get(PREFIX + "/" + digest + "/terminal-proof", headers=headers(token))


def test_read_only_exact_terminal_proof_after_expiry_and_restart(core, monkeypatch):
    settings, app, client, db = core
    _, digest, _, _, _, lease, _, reservation = setup_reserved(client, db, monkeypatch)
    simulated_time_after_lease(monkeypatch, lease)
    expected = issue(client, digest, reservation)
    original_signed = signed_terminal(expected)
    settled = settle(client, digest, original_signed)
    assert settled.status_code == 200, settled.text
    receipt = settled.json()
    # The terminal nonce itself is now expired (not just the original lease).
    # The still-current owner/capability may retrieve sealed historic evidence.
    from picotoopet_core.production import prepared_director_terminal

    recovery_ms = expected["expires_unix_ms"] + 60_000
    recovery = datetime(1970, 1, 1, tzinfo=UTC) + timedelta(milliseconds=recovery_ms)
    monkeypatch.setattr(prepared_director_terminal, "_utc_now", lambda: recovery)
    with pytest.raises(ValueError):
        verify_terminal_witness(raw(original_signed), raw(expected), PUBLIC_KEY, recovery_ms)
    before = terminal_facts(db)
    response = proof(client, digest)
    if response.status_code == 404:
        pytest.fail(
            "PREPARED_DIRECTOR_TERMINAL_PROOF_RED: sealed historical proof retrieval absent"
        )
    assert response.status_code == 200, response.text
    value = response.json()
    assert set(value) == {"receipt", "witness"} and value["receipt"] == receipt
    assert value["witness"] == original_signed
    assert sha(raw(value["witness"])) == receipt["terminal_witness_sha256"]
    assert terminal_receipt_sha(receipt) == receipt["terminal_receipt_sha256"]
    verified = verify_terminal_witness(
        raw(value["witness"]), raw(expected), PUBLIC_KEY, receipt["settled_at_unix_ms"],
    )
    assert verified.signature == original_signed["signature"]
    assert receipt["hold_reason"] == "LEASE_EXPIRED" and receipt["can_continue"] is False
    assert receipt["can_post"] is False and receipt["can_publish"] is False
    assert lease["lease_token"] not in raw(value).decode("utf-8")
    assert proof(client, digest, OWNER).status_code == 401
    assert proof(client, digest, "f" * 64).status_code == 401
    assert terminal_facts(db) == before

    from fastapi.testclient import TestClient

    from picotoopet_core.api.app import create_app

    client.close()
    app.state.services.close()
    reopened = create_app(settings)
    other = TestClient(reopened, client=("127.0.0.1", 51157))
    try:
        # Same accepted proof retrieved after restart, no raw lease bearer or newly
        # signed terminal nonce. Exact historic timestamp used for verification.
        observed = proof(other, digest)
        assert observed.status_code == 200 and observed.json() == value
        assert terminal_facts(reopened.state.services.database) == before
    finally:
        other.close()
        reopened.state.services.close()


@pytest.mark.parametrize("kind", ["owner-revoked", "owner-expired", "owner-token-rotated",
                                 "registry-lost", "capability-revoked", "key-revoked"])
def test_proof_retrieval_requires_current_exact_scope_receipt_remains_history(
    core, tmp_path, monkeypatch, kind,
):
    _, _, client, db = core
    cap, digest, approval, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    signed = signed_terminal(issue(client, digest, reservation, outcome="known_failure"))
    accepted = settle(client, digest, signed)
    assert accepted.status_code == 200
    assert proof(client, digest).json()["witness"] == signed
    revoke_scope(client, db, digest, approval, cap, monkeypatch, kind, tmp_path)
    before = terminal_facts(db)
    assert proof(client, digest).status_code in (403, 409)
    receipt = terminal_history(client, digest).json()
    assert receipt["state"] == "TERMINAL_KNOWN_FAILURE" and receipt["can_continue"] is False
    assert receipt["terminal_receipt_sha256"] == accepted.json()["terminal_receipt_sha256"]
    assert terminal_facts(db) == before


def test_no_proof_until_genuine_acceptance_corrupt_envelope_never_exposed(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, _, _, _, reservation = setup_reserved(client, db, monkeypatch)
    assert proof(client, digest).status_code == 404
    expected = issue(client, digest, reservation)
    assert proof(client, digest).status_code == 404
    signed = signed_terminal(expected)
    accepted = settle(client, digest, signed)
    assert accepted.status_code == 200
    row = rows(db, TERMINALS)[0]
    alternate = signed_terminal(dict(expected, history_sha256="f" * 64))
    db.execute(f"UPDATE {TERMINALS} SET terminal_witness_json=?", (raw(alternate).decode(),))
    before = terminal_facts(db)
    assert proof(client, digest).status_code == 409
    assert terminal_facts(db) == before
    db.execute(f"UPDATE {TERMINALS} SET terminal_witness_json=?", (row["terminal_witness_json"],))
    value = proof(client, digest).json()
    assert value["witness"] == signed and value["receipt"] == accepted.json()
