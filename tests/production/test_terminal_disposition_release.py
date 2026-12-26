"""Terminal release service: real disposable SQLite, never the app or a real owner."""

from __future__ import annotations

import sqlite3
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta
from threading import Barrier

import pytest
from pydantic import ValidationError

from picotoopet_core.db.database import Database
from picotoopet_core.security.owner_principal import (
    OwnerAuthFailure,
    OwnerCredentialConfig,
    OwnerReviewRegistry,
    owner_token_fingerprint,
    resolve_owner_principal,
)

PERMISSION = "diagnostic.terminal_disposition"
ACTION = "QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY"
OWNER = "a" * 64
DEVICE = "synthetic-device-never-an-owner"
SUBJECT = "pet:synthetic"
RUN = "00000000-0000-4000-8000-000000000001"
INSTANCE = "00000000-0000-4000-8000-000000000002"


def test_exact_inactive_terminal_release_module_exists():
    # First scoped RED is a failing test body, never a collection/setup error.
    try:
        import picotoopet_core.production.terminal_disposition_release  # noqa: F401
    except ModuleNotFoundError as error:
        if error.name != "picotoopet_core.production.terminal_disposition_release":
            raise
        pytest.fail("TERMINAL_RELEASE_RED: inactive exact one-use service absent")


@pytest.fixture
def api():
    from picotoopet_core.production import terminal_disposition_release as module
    return module


class Context:
    def __init__(self, api, db):
        self.api = api
        self.db = db
        self.now = datetime(2040, 1, 1, tzinfo=UTC)
        self.registry = self.make_registry()
        self.service = api.TerminalDispositionRelease(
            db, lambda: self.registry, clock=lambda: self.now
        )
        self.scope = api.TerminalReleaseScope(
            subject_key=SUBJECT,
            action=ACTION,
            terminal_run_id=RUN,
            scope_sha256="1" * 64,
            owner_decision_sha256="2" * 64,
            pin_sha256="3" * 64,
            new_build_sha256="4" * 64,
            marker_sha256="5" * 64,
            original_consumed_use_sha256="6" * 64,
            continuation_use_sha256="7" * 64,
            settled_baseline_sha256="8" * 64,
        )
        self.invocation = api.TerminalReleaseInvocation(
            instance_id=INSTANCE, nonce="9" * 64
        )

    def make_registry(self, **changes):
        raw = {
            "credential_id": "synthetic-owner",
            "actor_id": "synthetic-actor",
            "token_sha256": owner_token_fingerprint(OWNER),
            "subject_keys": (SUBJECT,),
            "permissions": (PERMISSION,),
            "enabled": True,
            "registry_revision": 1,
            "expires_at": self.now + timedelta(hours=1),
        }
        raw.update(changes)
        return OwnerReviewRegistry(credentials=(OwnerCredentialConfig(**raw),))

    def auth(self, token=OWNER):
        return (
            resolve_owner_principal(
                supplied_token=token, device_token=DEVICE, registry=self.registry, now=self.now
            ),
            owner_token_fingerprint(token),
        )

    def approve(self):
        return self.service.approve(self.scope, 120, *self.auth())

    def claim(self, approval):
        return self.service.claim(approval.approval_id, self.scope, self.invocation, *self.auth())

    def consume(self, approval, challenge):
        return self.service.consume(
            approval.approval_id, self.scope, self.invocation, challenge.challenge_nonce,
            *self.auth(),
        )

    def row(self):
        return self.db.fetchone("SELECT * FROM terminal_disposition_releases")

    def live(self, consumed):
        return self.service.require_current(consumed, self.scope, self.invocation, *self.auth())


@pytest.fixture
def context(api, tmp_path):
    db = Database(tmp_path / "synthetic-core.sqlite3")
    db.open()
    try:
        # Real existing Core migrations on this disposable DB only. The new
        # inactive schema is deliberately NOT part of regular migrations.
        db.apply_migrations()
        assert db.scalar(
            "SELECT COUNT(*) FROM sqlite_master WHERE name='terminal_disposition_releases'"
        ) == 0
        with db.transaction() as connection:
            connection.execute(api.TERMINAL_RELEASE_SCHEMA)
        yield Context(api, db)
    finally:
        db.close()


def assert_no_authority(result):
    assert result.candidate_only is True
    assert result.runtime_readiness_verified is False
    assert result.enrollment_allowed is False
    assert result.render_or_post_allowed is False
    assert result.successor_allowed is False


def test_real_one_use_and_live_check_is_not_second_consume(context):
    c = context
    tables = ("tasks", "production_jobs", "prepared_project_approvals",
              "prepared_director_capabilities")
    before = {t: c.db.scalar(f"SELECT COUNT(*) FROM {t}") for t in tables}
    a = c.approve()
    assert_no_authority(a)
    assert a.scope == c.scope
    ch = c.claim(a)
    assert_no_authority(ch)
    assert ch.approval_id == a.approval_id
    assert ch.expires_at <= c.now + timedelta(seconds=30)
    result = c.consume(a, ch)
    assert_no_authority(result)
    assert c.row()["consumed_at_ms"] is not None
    assert c.live(result) is None
    assert c.live(result) is None
    for action in (
        c.approve, lambda: c.claim(a), lambda: c.consume(a, ch),
    ):
        with pytest.raises(c.api.TerminalReleaseError):
            action()
    assert c.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases") == 1
    assert {t: c.db.scalar(f"SELECT COUNT(*) FROM {t}") for t in tables} == before


def test_lost_responses_never_reissue_or_refund(context):
    c = context
    a = c.approve()
    with pytest.raises(c.api.TerminalReleaseError):
        c.approve()  # lost approval response is not idempotently returned
    ch = c.claim(a)
    with pytest.raises(c.api.TerminalReleaseError):
        c.claim(a)  # lost challenge response cannot be reissued
    # Drop the only returned live handle, then reopen with an independent connection.
    c.consume(a, ch)
    db = Database(c.db.path)
    db.open()
    try:
        other = c.api.TerminalDispositionRelease(db, lambda: c.registry, clock=lambda: c.now)
        with pytest.raises(c.api.TerminalReleaseError):
            other.consume(a.approval_id, c.scope, c.invocation, ch.challenge_nonce, *c.auth())
        # An approval, challenge, or raw JSON is not the process-private live handle.
        for not_a_handle in (a, ch, {"approval_id": a.approval_id}):
            with pytest.raises(c.api.TerminalReleaseError):
                other.require_current(not_a_handle, c.scope, c.invocation, *c.auth())
    finally:
        db.close()


@pytest.mark.parametrize("field", [
    "scope_sha256", "owner_decision_sha256", "pin_sha256", "new_build_sha256",
    "marker_sha256", "original_consumed_use_sha256", "continuation_use_sha256",
    "settled_baseline_sha256", "subject_key", "terminal_run_id",
])
def test_exact_scope_at_claim_and_consume(context, field):
    c = context
    a = c.approve()
    replacement = ("pet:other" if field == "subject_key" else
                   "00000000-0000-4000-8000-000000000003" if field == "terminal_run_id" else
                   "e" * 64)
    other = c.api.TerminalReleaseScope(**(c.scope.model_dump() | {field: replacement}))
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.claim(a.approval_id, other, c.invocation, *c.auth())
    assert c.row()["claimed_at_ms"] is None
    ch = c.claim(a)
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.consume(
            a.approval_id, other, c.invocation, ch.challenge_nonce, *c.auth()
        )
    assert c.row()["consumed_at_ms"] is None
    result = c.consume(a, ch)
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.require_current(result, other, c.invocation, *c.auth())


@pytest.mark.parametrize("field", ["instance_id", "nonce"])
def test_invocation_and_server_challenge_bound(context, field):
    c = context
    a = c.approve()
    ch = c.claim(a)
    altered = c.api.TerminalReleaseInvocation(**(
        c.invocation.model_dump() | {
            field: "00000000-0000-4000-8000-000000000003" if field == "instance_id" else "f" * 64
        }
    ))
    for invocation, secret in ((altered, ch.challenge_nonce), (c.invocation, "0" * 64)):
        with pytest.raises(c.api.TerminalReleaseError):
            c.service.consume(a.approval_id, c.scope, invocation, secret, *c.auth())
    assert c.row()["consumed_at_ms"] is None
    result = c.consume(a, ch)
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.require_current(result, c.scope, altered, *c.auth())


@pytest.mark.parametrize("changes,token", [
    ({"enabled": False}, OWNER),
    ({"registry_revision": 2}, OWNER),
    ({"permissions": ("production.prepared_project",)}, OWNER),
    ({"subject_keys": ("pet:other",)}, OWNER),
    ({"actor_id": "changed-owner"}, OWNER),
    ({"credential_id": "changed-credential"}, OWNER),
    ({"token_sha256": owner_token_fingerprint("b" * 64)}, "b" * 64),
])
def test_current_grant_rotation_or_revocation_denies(context, changes, token):
    c = context
    a = c.approve()
    ch = c.claim(a)
    original = c.registry
    auth = c.auth()
    c.registry = c.make_registry(**changes)
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.consume(a.approval_id, c.scope, c.invocation, ch.challenge_nonce, *auth)
    assert c.row()["consumed_at_ms"] is None
    # Even an actually re-resolved new principal cannot carry the old grant.
    if changes.get("enabled") is not False:
        with pytest.raises(c.api.TerminalReleaseError):
            c.service.consume(
                a.approval_id, c.scope, c.invocation, ch.challenge_nonce, *c.auth(token)
            )
    c.registry = original
    result = c.consume(a, ch)
    c.registry = c.make_registry(**changes)
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.require_current(result, c.scope, c.invocation, *auth)


def test_only_separate_exact_owner_permission_not_device_or_production(context):
    c = context
    with pytest.raises(OwnerAuthFailure, match="DEVICE_TOKEN_FORBIDDEN"):
        c.auth(DEVICE)
    for scope in (("owner_facts.review",), ("production.prepared_project",), ()):
        c.registry = c.make_registry(permissions=scope)
        with pytest.raises(c.api.TerminalReleaseError):
            c.approve()
    c.registry = c.make_registry()
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.approve(c.scope, 120, c.auth()[0], owner_token_fingerprint(DEVICE))
    assert c.row() is None
    # Dedicated diagnostic permission is not production or owner-fact authority.
    principal, _ = c.auth()
    assert principal.permissions == (PERMISSION,)
    assert "production.prepared_project" not in principal.permissions


@pytest.mark.parametrize("stage", ["approval", "challenge", "live", "credential"])
def test_expiry_is_closed_and_never_reissues(context, stage):
    c = context
    if stage == "credential":
        c.registry = c.make_registry(expires_at=c.now + timedelta(seconds=5))
    a = c.approve()
    auth = c.auth()
    if stage == "approval":
        c.now += timedelta(seconds=120)
        with pytest.raises(c.api.TerminalReleaseError):
            c.claim(a)
    else:
        ch = c.claim(a)
        if stage == "live":
            result = c.consume(a, ch)
            c.now += timedelta(seconds=120)
            with pytest.raises(c.api.TerminalReleaseError):
                c.service.require_current(result, c.scope, c.invocation, *auth)
        else:
            c.now += timedelta(seconds=5 if stage == "credential" else 30)
            with pytest.raises(c.api.TerminalReleaseError):
                c.service.consume(a.approval_id, c.scope, c.invocation, ch.challenge_nonce, *auth)
    with pytest.raises((c.api.TerminalReleaseError, OwnerAuthFailure)):
        c.approve()
    assert c.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases") == 1


@pytest.mark.parametrize("shared", [
    "terminal_run_id", "marker_sha256", "original_consumed_use_sha256",
    "continuation_use_sha256",
])
def test_lineage_cannot_be_repinned_or_reissued(context, shared):
    c = context
    c.approve()
    changed = c.scope.model_dump()
    for index, field in enumerate([
        "terminal_run_id", "marker_sha256", "original_consumed_use_sha256",
        "continuation_use_sha256", "scope_sha256", "owner_decision_sha256", "pin_sha256",
        "new_build_sha256", "settled_baseline_sha256",
    ]):
        if field != shared:
            changed[field] = ("00000000-0000-4000-8000-000000000009"
                              if field == "terminal_run_id" else f"{index + 10:064x}")
    other = c.api.TerminalReleaseScope(**changed)
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.approve(other, 120, *c.auth())
    assert c.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases") == 1


def test_closed_types_no_pseudo_authority_fields(context):
    c = context
    for change in (
        {"action": "production.prepared_project"}, {"marker_sha256": "0" * 64},
        {"new_build_sha256": "A" * 64}, {"pin_sha256": True},
        {"successor_allowed": True}, {"subject_key": "other"},
    ):
        with pytest.raises(ValidationError):
            c.api.TerminalReleaseScope(**(c.scope.model_dump() | change))
    for seconds in (True, 0, 301, "120"):
        with pytest.raises((ValidationError, c.api.TerminalReleaseError)):
            c.service.approve(c.scope, seconds, *c.auth())


def test_two_independent_sqlite_connections_only_one_consume(context):
    c = context
    a = c.approve()
    ch = c.claim(a)
    auth = c.auth()
    barrier = Barrier(2)

    def consume_in_new_connection():
        db = Database(c.db.path)
        db.open()
        try:
            service = c.api.TerminalDispositionRelease(db, lambda: c.registry, clock=lambda: c.now)
            barrier.wait(timeout=10)
            try:
                return service.consume(
                    a.approval_id, c.scope, c.invocation, ch.challenge_nonce, *auth
                )
            except c.api.TerminalReleaseError:
                return None
        finally:
            db.close()

    with ThreadPoolExecutor(max_workers=2) as pool:
        futures = [pool.submit(consume_in_new_connection) for _ in range(2)]
        results = [f.result(timeout=15) for f in futures]
    winners = [r for r in results if r is not None]
    assert len(winners) == 1
    assert_no_authority(winners[0])
    assert c.row()["consumed_at_ms"] is not None
    assert c.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases") == 1


def test_cross_role_consumed_use_cannot_be_reused(context):
    c = context
    c.approve()
    # Even with new marker/run and new proof, reversing the two use roles
    # must not mint a second approval for the same consumed lineage.
    other = c.api.TerminalReleaseScope(**(c.scope.model_dump() | {
        "terminal_run_id": "00000000-0000-4000-8000-000000000003",
        "marker_sha256": "a" * 64,
        "scope_sha256": "b" * 64,
        "owner_decision_sha256": "c" * 64,
        "pin_sha256": "d" * 64,
        "original_consumed_use_sha256": c.scope.continuation_use_sha256,
        "continuation_use_sha256": c.scope.original_consumed_use_sha256,
    }))
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.approve(other, 120, *c.auth())
    assert c.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases") == 1


def test_credential_fingerprint_and_live_handle_not_reconstructible_from_claim(context):
    from dataclasses import replace

    c = context
    a = c.approve()
    ch = c.claim(a)
    result = c.consume(a, ch)
    assert ch.challenge_nonce not in repr(ch)
    assert result._session_nonce not in repr(result)
    # A real successful response has a separate process-private random handle;
    # neither the public challenge nor a guessed value can re-check it.
    forged = replace(result, _session_nonce=ch.challenge_nonce)
    with pytest.raises(c.api.TerminalReleaseError):
        c.live(forged)
    with pytest.raises(c.api.TerminalReleaseError):
        c.service.require_current(
            result, c.scope, c.invocation, c.auth()[0], owner_token_fingerprint(DEVICE)
        )
    assert c.live(result) is None


def test_stored_exact_scope_and_identity_tamper_denied(context):
    c = context
    a = c.approve()
    ch = c.claim(a)
    # Synthetic DB corruption, never modified by service and never actual DB.
    with c.db.transaction() as conn:
        conn.execute("UPDATE terminal_disposition_releases SET canonical_scope_json = ?", ("{}",))
    with pytest.raises(c.api.TerminalReleaseError):
        c.consume(a, ch)
    assert c.row()["consumed_at_ms"] is None


def test_distinct_unrelated_lineage_not_blocked(context):
    c = context
    c.approve()
    other = c.api.TerminalReleaseScope(**(c.scope.model_dump() | {
        "terminal_run_id": "00000000-0000-4000-8000-000000000003",
        "marker_sha256": "a" * 64, "scope_sha256": "b" * 64,
        "owner_decision_sha256": "c" * 64, "pin_sha256": "d" * 64,
        "original_consumed_use_sha256": "e" * 64, "continuation_use_sha256": "f" * 64,
    }))
    c.service.approve(other, 120, *c.auth())
    assert c.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases") == 2


def test_existing_project_authority_uses_its_own_permission_and_tables(context):
    from test_prepared_project_models import raw, revision

    from picotoopet_core.production.prepared_project_authority import (
        ApprovePreparedProject,
        PreparedProjectAuthority,
        PreparedProjectError,
    )

    c = context
    legacy = PreparedProjectAuthority(c.db, lambda: c.registry)
    data = revision()
    # The same subject is used to prove denied permission, not denied identity.
    data["subject_key"] = SUBJECT
    preview = legacy.preview(raw(data))
    assert preview.state == "WAITING_FOR_OWNER_REVIEW"
    action = ApprovePreparedProject(revision_digest=preview.revision_digest, expires_in_seconds=120)
    with pytest.raises(PreparedProjectError):
        legacy.approve(preview.revision_digest, action, *c.auth())
    c.approve()
    c.registry = c.make_registry(permissions=("production.prepared_project",),
                                 expires_at=None)
    approved = legacy.approve(preview.revision_digest, action, *c.auth())
    assert approved.state == "OWNER_APPROVED_AWAITING_PRODUCER"
    assert approved.can_submit is False
    assert approved.can_publish is False
    assert c.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases") == 1
    assert c.db.scalar("SELECT COUNT(*) FROM prepared_project_approvals") == 1



class _InterruptedConnection(sqlite3.Connection):
    """Real TEMP SQLite, with one injected failure at a precise boundary."""

    fault = None

    def execute(self, sql, parameters=()):
        cursor = super().execute(sql, parameters)
        if self.fault == "after_begin" and sql == "BEGIN IMMEDIATE":
            self.fault = None
            raise KeyboardInterrupt("synthetic after genuine BEGIN")
        if (
            self.fault in ("after_update", "after_update_rollback_failure")
            and sql.startswith("UPDATE terminal_disposition_releases SET consumed_at_ms=")
        ):
            if self.fault == "after_update":
                self.fault = None
            raise KeyboardInterrupt("synthetic after genuine consume UPDATE")
        return cursor

    def commit(self):
        if self.fault == "before_commit":
            self.fault = None
            raise sqlite3.OperationalError("synthetic before genuine COMMIT")
        if self.fault == "after_commit":
            self.fault = None
            super().commit()
            raise KeyboardInterrupt("synthetic lost result after genuine COMMIT")
        super().commit()

    def rollback(self):
        if self.fault == "after_update_rollback_failure":
            self.fault = None
            raise sqlite3.OperationalError("synthetic rollback failure")
        super().rollback()


def _install_fault_connection(c, monkeypatch):
    # The fixture already opened/migrated only tmp_path's synthetic DB. Reopen
    # this same disposable file using an actual sqlite.Connection subclass.
    c.db.close()
    real_connect = sqlite3.connect

    def connect(*args, **kwargs):
        assert "factory" not in kwargs
        return real_connect(*args, factory=_InterruptedConnection, **kwargs)

    with monkeypatch.context() as patch:
        patch.setattr(sqlite3, "connect", connect)
        c.db.open()
    assert isinstance(c.db.connection, _InterruptedConnection)
    assert c.db.scalar("PRAGMA synchronous") == 2  # same FULL durability
    return c.db.connection


@pytest.mark.parametrize("fault", ["after_begin", "after_update", "before_commit"])
def test_terminal_interrupt_cleanup_rolls_back_and_keeps_shared_connection_usable(
    context, monkeypatch, fault,
):
    c = context
    a = c.approve()
    ch = c.claim(a)
    conn = _install_fault_connection(c, monkeypatch)
    conn.fault = fault
    expected = sqlite3.OperationalError if fault == "before_commit" else KeyboardInterrupt
    with pytest.raises(expected):
        c.consume(a, ch)
    assert not conn.in_transaction, (
        "TERMINAL_RELEASE_INTERRUPT_RED: genuine consume transaction left open"
    )
    assert c.row()["consumed_at_ms"] is None
    assert c.row()["live_session_sha256"] is None
    # Another unrelated transaction on the SAME shared connection works.
    with c.db.transaction() as unrelated:
        unrelated.execute("CREATE TABLE synthetic_after_interrupt (value INTEGER)")
        unrelated.execute("INSERT INTO synthetic_after_interrupt VALUES (7)")
    assert c.db.scalar("SELECT value FROM synthetic_after_interrupt") == 7
    assert not conn.in_transaction
    assert c.row()["claimed_at_ms"] is not None
    with pytest.raises(c.api.TerminalReleaseError):
        c.claim(a)


def test_terminal_commit_interrupt_preserves_spent_use_and_no_result(context, monkeypatch):
    c = context
    a = c.approve()
    ch = c.claim(a)
    conn = _install_fault_connection(c, monkeypatch)
    conn.fault = "after_commit"
    with pytest.raises(KeyboardInterrupt):
        c.consume(a, ch)
    with pytest.raises(RuntimeError):
        _ = c.db.connection
    # Independent new connection proves actual committed state, not an
    # uncommitted value visible only on the interrupted original connection.
    other_db = Database(c.db.path)
    other_db.open()
    try:
        assert other_db.scalar(
            "SELECT consumed_at_ms FROM terminal_disposition_releases"
        ) is not None
        assert other_db.scalar(
            "SELECT live_session_sha256 FROM terminal_disposition_releases"
        ) is not None
        other = c.api.TerminalDispositionRelease(
            other_db, lambda: c.registry, clock=lambda: c.now
        )
        with pytest.raises(c.api.TerminalReleaseError):
            other.consume(a.approval_id, c.scope, c.invocation, ch.challenge_nonce, *c.auth())
        with pytest.raises(c.api.TerminalReleaseError):
            other.claim(a.approval_id, c.scope, c.invocation, *c.auth())
        # No process-private handle was returned and no second consume exists.
        with other_db.transaction() as unrelated:
            unrelated.execute("CREATE TABLE synthetic_after_commit (value INTEGER)")
            unrelated.execute("INSERT INTO synthetic_after_commit VALUES (8)")
        assert other_db.scalar("SELECT value FROM synthetic_after_commit") == 8
    finally:
        other_db.close()


def test_terminal_cleanup_failure_detaches_poisoned_shared_connection(context, monkeypatch):
    c = context
    a = c.approve()
    ch = c.claim(a)
    conn = _install_fault_connection(c, monkeypatch)
    conn.fault = "after_update_rollback_failure"
    with pytest.raises(KeyboardInterrupt):
        c.consume(a, ch)
    # Do not leave any operation able to use this unverified shared handle.
    with pytest.raises(RuntimeError):
        _ = c.db.connection
    other_db = Database(c.db.path)
    other_db.open()
    try:
        assert other_db.scalar(
            "SELECT consumed_at_ms FROM terminal_disposition_releases"
        ) is None
        assert other_db.scalar(
            "SELECT claimed_at_ms FROM terminal_disposition_releases"
        ) is not None
    finally:
        other_db.close()


def test_terminal_nested_begin_never_rolls_back_callers_transaction(context):
    c = context
    a = c.approve()
    ch = c.claim(a)
    with c.db.transaction() as existing:
        existing.execute("CREATE TABLE synthetic_preexisting (value INTEGER)")
        existing.execute("INSERT INTO synthetic_preexisting VALUES (13)")
        with pytest.raises((RuntimeError, sqlite3.Error)):
            c.consume(a, ch)
        assert existing.in_transaction
        assert existing.execute("SELECT value FROM synthetic_preexisting").fetchone()[0] == 13
    assert c.db.scalar("SELECT value FROM synthetic_preexisting") == 13
    assert c.row()["consumed_at_ms"] is None
