"""Closed capability enrollment tests; no live key, Worker, renderer or user database."""

from __future__ import annotations

import sys
from uuid import UUID

import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi.testclient import TestClient
from test_prepared_project_authority import DEVICE, OWNER, PREFIX, config, headers, post_preview

from picotoopet_core.api.app import create_app
from picotoopet_core.db.database import Database
from picotoopet_core.security import worker_pairing

BUILD = "a" * 64
CONTRACT = "b" * 64
RUNTIME = "d" * 64
EXECUTOR = "synthetic-prepared-worker"
OPERATOR = "SYNTHETIC_CONSOLE_ONLY"
PROFILE = "production.prepared-director-comfyui.v1"
TRUST = worker_pairing.PairedWorkerTrust.OPERATOR_TRUSTED_PRIVATE_HOST_V1


def registry(db):
    try:
        from picotoopet_core.production.prepared_director_capability import (
            PreparedDirectorProducerRegistry,
        )
    except ModuleNotFoundError as error:
        if error.name != "picotoopet_core.production.prepared_director_capability":
            raise
        pytest.fail("PREPARED_DIRECTOR_CAPABILITY_RED: distinct registry absent")
    return PreparedDirectorProducerRegistry(db)


@pytest.fixture
def db(tmp_path):
    store = Database(tmp_path / "synthetic-prepared-capability.db")
    store.open()
    store.apply_migrations()
    try:
        yield store
    finally:
        store.close()


def key(db, monkeypatch, *, trust_model=TRUST, executor=EXECUTOR):
    # As established legacy enrollment tests, simulate only console OS/interaction;
    # real public-key identity, trusted policy, SQLite and checked proof remain actual.
    monkeypatch.setattr(worker_pairing, "_require_local_console", lambda _: OPERATOR)
    monkeypatch.setattr("builtins.input", lambda prompt: prompt.split("[")[1].split("]")[0])
    public = Ed25519PrivateKey.generate().public_key().public_bytes(
        serialization.Encoding.Raw, serialization.PublicFormat.Raw,
    ).hex()
    return worker_pairing.PairedWorkerTrust(db).enroll_from_local_console(
        executor, public, trust_model=trust_model,
    )


def exact(
    worker_key_id, *, build=BUILD, contract=CONTRACT, runtime=RUNTIME, executor=EXECUTOR,
):
    return {
        "worker_key_id": worker_key_id, "executor_id": executor,
        "build_sha256": build, "renderer_contract_sha256": contract,
        "runtime_manifest_sha256": runtime,
    }


def confirm_enroll(
    monkeypatch, worker_key_id, *, build=BUILD, contract=CONTRACT, runtime=RUNTIME,
):
    expected = f"ENROLL PREPARED-DIRECTOR {worker_key_id} {build} {contract} {runtime}"

    def approve(prompt):
        assert expected in prompt
        return expected

    monkeypatch.setattr("builtins.input", approve)


def confirm_revoke(monkeypatch, capability_id):
    expected = f"REVOKE PREPARED-DIRECTOR {capability_id}"

    def revoke(prompt):
        assert expected in prompt
        return expected

    monkeypatch.setattr("builtins.input", revoke)


def execution_facts(db):
    return {
        name: tuple(dict(row) for row in db.fetchall(f"SELECT * FROM {name} ORDER BY rowid"))
        for name in ("tasks", "production_jobs", "production_tasks", "production_attempts",
                     "production_worker_challenges", "event_outbox")
    }


def capability_facts(db):
    return tuple(dict(row) for row in db.fetchall(
        "SELECT * FROM prepared_director_capabilities ORDER BY rowid"
    ))


def test_explicit_console_capability_registration_binds_reviewed_identity(db, monkeypatch):
    service = registry(db)
    before = execution_facts(db)
    worker_key_id = key(db, monkeypatch)
    existing_key = dict(db.fetchone(
        "SELECT * FROM production_worker_keys WHERE key_id=?", (worker_key_id,)
    ))
    # Old B trust is not prepared-director registration.
    assert db.scalar("SELECT COUNT(*) FROM prepared_director_capabilities") == 0
    monkeypatch.setattr("builtins.input", lambda _: "unrelated old enrollment")
    with pytest.raises(ValueError, match="OPERATOR_CONFIRMATION"):
        service.enroll_from_local_console(**exact(worker_key_id))
    assert capability_facts(db) == ()
    confirm_enroll(monkeypatch, worker_key_id)
    result = service.enroll_from_local_console(**exact(worker_key_id))
    assert str(UUID(result.capability_id)) == result.capability_id
    assert result.producer_profile == PROFILE
    assert result.worker_key_id == worker_key_id and result.executor_id == EXECUTOR
    assert result.build_sha256 == BUILD and result.renderer_contract_sha256 == CONTRACT
    assert result.runtime_manifest_sha256 == RUNTIME
    assert result.revoked_at is None and len(result.operator_receipt_sha256) == 64
    assert capability_facts(db)[0]["operator_receipt_sha256"] == result.operator_receipt_sha256
    assert capability_facts(db)[0]["registered_by"] == OPERATOR
    assert len(capability_facts(db)[0]["worker_key_snapshot_sha256"]) == 64
    assert dict(db.fetchone(
        "SELECT * FROM production_worker_keys WHERE key_id=?", (worker_key_id,)
    )) == existing_key
    before_cap = capability_facts(db)
    with pytest.raises(ValueError):
        service.enroll_from_local_console(**exact(worker_key_id))
    assert capability_facts(db) == before_cap
    assert execution_facts(db) == before

    # Actual same-file restart, idempotent additive schema, exact active read in transaction.
    db.close()
    db.open()
    db.apply_migrations()
    service = registry(db)
    assert service.get(result.capability_id) == result
    with db.transaction() as connection:
        assert service.require_active_locked(
            connection, capability_id=result.capability_id, **exact(worker_key_id)
        ) == result
    assert capability_facts(db) == before_cap
    assert db.scalar("SELECT MAX(version) FROM schema_migrations") == 24


def test_active_check_requires_this_database_and_an_actual_transaction(db, tmp_path, monkeypatch):
    service = registry(db)
    worker_key_id = key(db, monkeypatch)
    confirm_enroll(monkeypatch, worker_key_id)
    result = service.enroll_from_local_console(**exact(worker_key_id))
    before = capability_facts(db)
    with pytest.raises(ValueError):
        service.require_active_locked(
            db.connection, capability_id=result.capability_id, **exact(worker_key_id),
        )
    other = Database(tmp_path / "different-synthetic-database.db")
    other.open()
    other.apply_migrations()
    try:
        with other.transaction() as connection, pytest.raises(ValueError):
            service.require_active_locked(
                connection, capability_id=result.capability_id, **exact(worker_key_id),
            )
    finally:
        other.close()
    assert capability_facts(db) == before


def test_real_nonconsole_registry_and_cli_gate_before_database_open(db, tmp_path, monkeypatch):
    service = registry(db)
    # No mocked console here: this actual noninteractive/Linux/CI peer must fail closed.
    with pytest.raises(ValueError, match="PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"):
        service.enroll_from_local_console(**exact("wk-" + "d" * 40))
    absent = tmp_path / "never-create.db"
    monkeypatch.setattr(sys, "argv", [
        "worker_pairing", "--database", str(absent), "enroll-prepared-director",
        "--key-id", "wk-" + "d" * 40, "--executor-id", EXECUTOR,
        "--build-sha256", BUILD, "--renderer-contract-sha256", CONTRACT,
        "--runtime-manifest-sha256", RUNTIME,
    ])
    with pytest.raises(ValueError, match="PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"):
        worker_pairing.main()
    assert not absent.exists()
    assert capability_facts(db) == ()


@pytest.mark.parametrize("invalid", ["strict-key", "unknown", "wrong-executor", "revoked",
                                     "bad-build", "bad-contract", "bad-runtime",
                                     "operator-mismatch",
                                     "key-public-mismatch", "key-fingerprint-mismatch"])
def test_registration_rejects_untrusted_identity_without_any_new_rows(db, monkeypatch, invalid):
    service = registry(db)
    worker_key_id = key(
        db, monkeypatch,
        trust_model=(worker_pairing.PairedWorkerTrust.STRICT_UNVERIFIED
                     if invalid == "strict-key" else TRUST),
    )
    values = exact(worker_key_id)
    if invalid == "unknown":
        values["worker_key_id"] = "wk-" + "c" * 40
    elif invalid == "wrong-executor":
        values["executor_id"] = "synthetic-other"
    elif invalid == "revoked":
        worker_pairing.PairedWorkerTrust(db).revoke_from_local_console(worker_key_id)
    elif invalid == "bad-build":
        values["build_sha256"] = "A" * 64
    elif invalid == "bad-contract":
        values["renderer_contract_sha256"] = CONTRACT + "\n"
    elif invalid == "bad-runtime":
        values["runtime_manifest_sha256"] = "e" * 63
    elif invalid == "operator-mismatch":
        monkeypatch.setattr(worker_pairing, "_require_local_console", lambda _: "OTHER_CONSOLE")
    elif invalid == "key-public-mismatch":
        db.execute("UPDATE production_worker_keys SET public_key_hex=? WHERE key_id=?",
                   ("c" * 64, worker_key_id))
    elif invalid == "key-fingerprint-mismatch":
        db.execute("UPDATE production_worker_keys SET key_fingerprint=? WHERE key_id=?",
                   ("c" * 64, worker_key_id))
    # A valid looking explicit input may not repair a bad key, identity or pin.
    confirm_enroll(
        monkeypatch, values["worker_key_id"], build=values["build_sha256"],
        contract=values["renderer_contract_sha256"], runtime=values["runtime_manifest_sha256"],
    )
    before = execution_facts(db)
    with pytest.raises(ValueError):
        service.enroll_from_local_console(**values)
    assert capability_facts(db) == ()
    assert execution_facts(db) == before


def test_paired_key_changed_during_confirmation_never_creates_capability(db, monkeypatch):
    service = registry(db)
    worker_key_id = key(db, monkeypatch)
    expected = f"ENROLL PREPARED-DIRECTOR {worker_key_id} {BUILD} {CONTRACT} {RUNTIME}"

    def changed(prompt):
        assert expected in prompt
        db.execute("UPDATE production_worker_keys SET operator_receipt_sha256=? WHERE key_id=?",
                   ("e" * 64, worker_key_id))
        return expected

    monkeypatch.setattr("builtins.input", changed)
    before = execution_facts(db)
    with pytest.raises(ValueError):
        service.enroll_from_local_console(**exact(worker_key_id))
    assert capability_facts(db) == ()
    assert execution_facts(db) == before


@pytest.mark.parametrize("mutation", ["build", "contract", "runtime", "key", "executor",
                                      "revoked-key",
                                      "key-snapshot", "capability-revoked"])
def test_live_capability_check_rejects_changed_identity_and_old_receipt(db, monkeypatch, mutation):
    service = registry(db)
    worker_key_id = key(db, monkeypatch)
    confirm_enroll(monkeypatch, worker_key_id)
    receipt = service.enroll_from_local_console(**exact(worker_key_id))
    values = exact(worker_key_id)
    if mutation == "build":
        values["build_sha256"] = "c" * 64
    elif mutation == "contract":
        values["renderer_contract_sha256"] = "c" * 64
    elif mutation == "runtime":
        values["runtime_manifest_sha256"] = "c" * 64
    elif mutation == "key":
        values["worker_key_id"] = "wk-" + "c" * 40
    elif mutation == "executor":
        values["executor_id"] = "synthetic-other"
    elif mutation == "revoked-key":
        monkeypatch.setattr("builtins.input", lambda prompt: prompt.split("[")[1].split("]")[0])
        worker_pairing.PairedWorkerTrust(db).revoke_from_local_console(worker_key_id)
    elif mutation == "key-snapshot":
        db.execute("UPDATE production_worker_keys SET operator_receipt_sha256=? WHERE key_id=?",
                   ("f" * 64, worker_key_id))
    else:
        confirm_revoke(monkeypatch, receipt.capability_id)
        service.revoke_from_local_console(receipt.capability_id)
    before = capability_facts(db)
    with db.transaction() as connection, pytest.raises(ValueError):
        service.require_active_locked(connection, capability_id=receipt.capability_id, **values)
    assert capability_facts(db) == before


@pytest.mark.parametrize("rotation", ["build", "runtime"])
def test_revocation_terminal_and_rotated_pin_requires_explicit_new_capability(
    db, monkeypatch, rotation,
):
    service = registry(db)
    worker_key_id = key(db, monkeypatch)
    confirm_enroll(monkeypatch, worker_key_id)
    original = service.enroll_from_local_console(**exact(worker_key_id))
    rotated = {"build": "c" * 64} if rotation == "build" else {"runtime": "c" * 64}
    # No simultaneous candidate even for different build or runtime.
    confirm_enroll(monkeypatch, worker_key_id, **rotated)
    with pytest.raises(ValueError):
        service.enroll_from_local_console(**exact(worker_key_id, **rotated))
    # Revocation cannot be caller body or stale console input.
    monkeypatch.setattr("builtins.input", lambda _: "not-authorized")
    with pytest.raises(ValueError, match="OPERATOR_CONFIRMATION"):
        service.revoke_from_local_console(original.capability_id)
    assert service.get(original.capability_id) == original
    confirm_revoke(monkeypatch, original.capability_id)
    service.revoke_from_local_console(original.capability_id)
    revoked = service.get(original.capability_id)
    assert revoked.revoked_at is not None
    assert revoked.operator_receipt_sha256 == original.operator_receipt_sha256
    confirm_enroll(monkeypatch, worker_key_id)
    with pytest.raises(ValueError):
        service.enroll_from_local_console(**exact(worker_key_id))
    confirm_enroll(monkeypatch, worker_key_id, **rotated)
    new = service.enroll_from_local_console(**exact(worker_key_id, **rotated))
    assert new.capability_id != original.capability_id
    assert service.get(original.capability_id) == revoked
    assert len(capability_facts(db)) == 2


def test_actual_core_cannot_register_via_api_or_treat_local_pin_as_signed_proof(
    tmp_path, monkeypatch,
):
    monkeypatch.delenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE", raising=False)
    app = create_app(config(tmp_path, with_new_permission=True))
    client = TestClient(app, client=("127.0.0.1", 51156))
    db = app.state.services.database
    try:
        service = registry(db)
        worker_key_id = key(db, monkeypatch)
        before = execution_facts(db)
        for token in (DEVICE, OWNER):
            fake = client.post(
                PREFIX + "/producer-capabilities/enroll", json={
                    **exact(worker_key_id), "producer_profile": PROFILE, "owner_approved": True,
                }, headers=headers(token),
            )
            assert fake.status_code in (404, 405)
        assert capability_facts(db) == ()
        confirm_enroll(monkeypatch, worker_key_id)
        service.enroll_from_local_console(**exact(worker_key_id))
        draft = post_preview(client)
        assert draft.status_code == 200
        digest = draft.json()["revision_digest"]
        endpoint = PREFIX + "/" + digest
        approved = client.post(endpoint + "/owner-approve", json={
            "revision_digest": digest, "expires_in_seconds": 3600,
        }, headers=headers(OWNER))
        assert approved.status_code == 200
        receipt = approved.json()
        assert receipt["state"] == "OWNER_APPROVED_AWAITING_PRODUCER"
        assert receipt["can_submit"] is False and receipt["task_id"] is None
        denied = client.post(endpoint + "/submit", json={
            "revision_digest": digest, "approval_id": receipt["approval_id"],
        }, headers=headers(DEVICE))
        assert denied.status_code == 409
        assert denied.json()["error"]["code"] == "PREPARED_PROJECT_PRODUCER_UNAVAILABLE"
        assert execution_facts(db) == before
    finally:
        client.close()
        app.state.services.close()


def test_actual_nonconsole_cannot_revoke_previously_enrolled_capability(db, tmp_path, monkeypatch):
    service = registry(db)
    with monkeypatch.context() as synthetic:
        worker_key_id = key(db, synthetic)
        confirm_enroll(synthetic, worker_key_id)
        receipt = service.enroll_from_local_console(**exact(worker_key_id))
    before = capability_facts(db)
    with pytest.raises(ValueError, match="PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"):
        service.revoke_from_local_console(receipt.capability_id)
    absent = tmp_path / "never-open-revoke.db"
    monkeypatch.setattr(sys, "argv", [
        "worker_pairing", "--database", str(absent), "revoke-prepared-director",
        "--capability-id", receipt.capability_id,
    ])
    with pytest.raises(ValueError, match="PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"):
        worker_pairing.main()
    assert not absent.exists() and capability_facts(db) == before


def test_existing_local_console_cli_registers_and_revokes_exact_pins(db, monkeypatch, capsys):
    registry(db)
    worker_key_id = key(db, monkeypatch)
    confirm_enroll(monkeypatch, worker_key_id)
    capsys.readouterr()
    monkeypatch.setattr(sys, "argv", [
        "worker_pairing", "--database", str(db.path), "enroll-prepared-director",
        "--key-id", worker_key_id, "--executor-id", EXECUTOR,
        "--build-sha256", BUILD, "--renderer-contract-sha256", CONTRACT,
        "--runtime-manifest-sha256", RUNTIME,
    ])
    before = execution_facts(db)
    worker_pairing.main()
    cap = capability_facts(db)
    assert len(cap) == 1 and cap[0]["capability_id"] in capsys.readouterr().out
    capability_id = cap[0]["capability_id"]
    assert cap[0]["worker_key_id"] == worker_key_id
    assert cap[0]["build_sha256"] == BUILD and cap[0]["renderer_contract_sha256"] == CONTRACT
    assert cap[0]["runtime_manifest_sha256"] == RUNTIME
    confirm_revoke(monkeypatch, capability_id)
    monkeypatch.setattr(sys, "argv", [
        "worker_pairing", "--database", str(db.path), "revoke-prepared-director",
        "--capability-id", capability_id,
    ])
    worker_pairing.main()
    assert registry(db).get(capability_id).revoked_at is not None
    assert execution_facts(db) == before


@pytest.mark.parametrize("bad_timestamp", [
    "", "not-a-time", "2026-12-25T01:00:00", "2026-12-25T01:00:00+01:00",
    "20261225T010000+00:00",
])
def test_malformed_nonnull_revocation_never_resurrects_capability(
    db, monkeypatch, bad_timestamp,
):
    service = registry(db)
    worker_key_id = key(db, monkeypatch)
    confirm_enroll(monkeypatch, worker_key_id)
    original = service.enroll_from_local_console(**exact(worker_key_id))
    confirm_revoke(monkeypatch, original.capability_id)
    service.revoke_from_local_console(original.capability_id)
    # Corrupt only a disposable persisted timestamp; SQL intentionally treats every
    # non-null revoked_at as inactive. It must never be interpreted as active.
    db.execute(
        "UPDATE prepared_director_capabilities SET revoked_at=? WHERE capability_id=?",
        (bad_timestamp, original.capability_id),
    )
    confirm_enroll(monkeypatch, worker_key_id, runtime="c" * 64)
    new = service.enroll_from_local_console(**exact(worker_key_id, runtime="c" * 64))
    before = capability_facts(db)
    with db.transaction() as connection, pytest.raises(ValueError):
        service.require_active_locked(
            connection, capability_id=original.capability_id, **exact(worker_key_id),
        )
    with pytest.raises(ValueError):
        service.get(original.capability_id)
    with db.transaction() as connection:
        assert service.require_active_locked(
            connection, capability_id=new.capability_id,
            **exact(worker_key_id, runtime="c" * 64),
        ) == new
    assert capability_facts(db) == before
