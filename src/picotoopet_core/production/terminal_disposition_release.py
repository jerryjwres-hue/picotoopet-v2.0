"""Inactive, online-only terminal diagnostic release; no API, migration or action.

The eventual verified local Core transport must resolve the separate OwnerPrincipal
and authenticated fingerprint on EVERY request, and bind invocation identity to
its live connection (not trust request JSON). It must keep the consumed handle
server-side on that one connection. A disconnected/lost-response invocation has
no resumption or retrieval API. No worker/device token or offline receipt can
substitute for this boundary. This module does not provision a grant, execute
terminal disposition, grant GPU/production authority, or verify Windows evidence.
"""

from __future__ import annotations

import hashlib
import hmac
import json
import re
import secrets
from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import UTC, datetime
from sqlite3 import Connection, IntegrityError, Row
from typing import Annotated, Literal
from uuid import uuid4

from pydantic import AfterValidator, BaseModel, ConfigDict, Field, ValidationError, model_validator

from picotoopet_core.db.database import Database
from picotoopet_core.security.owner_principal import (
    OwnerCredentialConfig,
    OwnerPrincipal,
    OwnerReviewRegistry,
)

TERMINAL_DISPOSITION_PERMISSION = "diagnostic.terminal_disposition"
_ACTION = "QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY"
_MAX_APPROVAL_MS = 300_000
_CHALLENGE_MS = 30_000
_ID_PATTERN = r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$"
_SHA_PATTERN = r"^[0-9a-f]{64}$"

# Deliberately NOT included in Database.apply_migrations or startup. Future
# official acceptance must review installing this dedicated additive table.
TERMINAL_RELEASE_SCHEMA = r"""
CREATE TABLE terminal_disposition_releases (
    approval_id TEXT PRIMARY KEY NOT NULL,
    terminal_run_id TEXT NOT NULL UNIQUE,
    scope_sha256 TEXT NOT NULL UNIQUE,
    owner_decision_sha256 TEXT NOT NULL UNIQUE,
    pin_sha256 TEXT NOT NULL UNIQUE,
    marker_sha256 TEXT NOT NULL UNIQUE,
    original_consumed_use_sha256 TEXT NOT NULL UNIQUE,
    continuation_use_sha256 TEXT NOT NULL UNIQUE,
    canonical_scope_json TEXT NOT NULL CHECK(length(canonical_scope_json)<=4096),
    owner_actor_id TEXT NOT NULL,
    owner_credential_id TEXT NOT NULL,
    registry_revision INTEGER NOT NULL CHECK(registry_revision>=1),
    credential_grant_sha256 TEXT NOT NULL CHECK(length(credential_grant_sha256)=64),
    approved_at_ms INTEGER NOT NULL,
    approval_expires_at_ms INTEGER NOT NULL CHECK(approval_expires_at_ms>approved_at_ms
      AND approval_expires_at_ms-approved_at_ms<=300000),
    invocation_id TEXT,
    invocation_nonce_sha256 TEXT,
    challenge_sha256 TEXT UNIQUE,
    claimed_at_ms INTEGER,
    challenge_expires_at_ms INTEGER,
    consumed_at_ms INTEGER,
    live_session_sha256 TEXT UNIQUE,
    CHECK(original_consumed_use_sha256<>continuation_use_sha256),
    CHECK((claimed_at_ms IS NULL)=(invocation_id IS NULL)
      AND (claimed_at_ms IS NULL)=(invocation_nonce_sha256 IS NULL)
      AND (claimed_at_ms IS NULL)=(challenge_sha256 IS NULL)
      AND (claimed_at_ms IS NULL)=(challenge_expires_at_ms IS NULL)),
    CHECK(claimed_at_ms IS NULL OR
      (claimed_at_ms>=approved_at_ms AND challenge_expires_at_ms>claimed_at_ms
       AND challenge_expires_at_ms<=approval_expires_at_ms
       AND challenge_expires_at_ms-claimed_at_ms<=30000
       AND length(invocation_nonce_sha256)=64 AND length(challenge_sha256)=64)),
    CHECK((consumed_at_ms IS NULL)=(live_session_sha256 IS NULL)),
    CHECK(consumed_at_ms IS NULL OR
      (claimed_at_ms IS NOT NULL AND consumed_at_ms>=claimed_at_ms
       AND consumed_at_ms<challenge_expires_at_ms AND length(live_session_sha256)=64))
) STRICT
"""


def _nonzero(value: str) -> str:
    if not value.replace("-", "").strip("0"):
        raise ValueError("TERMINAL_RELEASE_ZERO_IDENTITY")
    return value


_Sha = Annotated[str, Field(strict=True, min_length=64, max_length=64, pattern=_SHA_PATTERN),
                 AfterValidator(_nonzero)]
_Id = Annotated[str, Field(strict=True, min_length=36, max_length=36, pattern=_ID_PATTERN),
                AfterValidator(_nonzero)]


class TerminalReleaseScope(BaseModel):
    """Exact owner-reviewed artifact/evidence binding, never a production scope."""

    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    subject_key: str = Field(pattern=r"^pet:[a-z0-9][a-z0-9-]{1,63}$", max_length=68)
    action: Literal["QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY"]
    terminal_run_id: _Id
    scope_sha256: _Sha
    owner_decision_sha256: _Sha
    pin_sha256: _Sha
    new_build_sha256: _Sha
    marker_sha256: _Sha
    original_consumed_use_sha256: _Sha
    continuation_use_sha256: _Sha
    settled_baseline_sha256: _Sha

    @model_validator(mode="after")
    def _separate_uses(self) -> TerminalReleaseScope:
        if self.original_consumed_use_sha256 == self.continuation_use_sha256:
            raise ValueError("TERMINAL_RELEASE_CONSUMED_USES_NOT_DISTINCT")
        return self


class TerminalReleaseInvocation(BaseModel):
    """Derived from a verified live receiver; nonce is never a stored bearer."""

    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    instance_id: _Id
    nonce: _Sha


@dataclass(frozen=True, slots=True)
class _NoAuthority:
    candidate_only: Literal[True] = field(default=True, init=False)
    no_post: Literal[True] = field(default=True, init=False)
    runtime_readiness_verified: Literal[False] = field(default=False, init=False)
    enrollment_allowed: Literal[False] = field(default=False, init=False)
    render_or_post_allowed: Literal[False] = field(default=False, init=False)
    successor_allowed: Literal[False] = field(default=False, init=False)


@dataclass(frozen=True, slots=True)
class TerminalReleaseApproval(_NoAuthority):
    approval_id: str
    scope: TerminalReleaseScope
    expires_at: datetime


@dataclass(frozen=True, slots=True)
class TerminalReleaseChallenge(_NoAuthority):
    approval_id: str
    instance_id: str
    challenge_nonce: str = field(repr=False)
    expires_at: datetime


@dataclass(frozen=True, slots=True)
class _ConsumedInvocation(_NoAuthority):
    """Process-private result; never serialize or return as a reusable credential.

    A transport can keep this in its live connection context only AFTER its
    unique successful consume. The database stores just the random hash; no
    lookup reconstructs the handle. require_current is a check, not consume.
    """

    approval_id: str
    scope: TerminalReleaseScope
    instance_id: str
    _session_nonce: str = field(repr=False)
    expires_at: datetime


class TerminalReleaseError(RuntimeError):
    """Closed failure codes, without credential, unrelated path or nonce data."""


def _canonical(value: object) -> str:
    return json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False)


def _digest(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def _ms(value: datetime) -> int:
    return int(value.timestamp() * 1000)


def _date(value: int) -> datetime:
    return datetime.fromtimestamp(value / 1000, UTC)


def _match(left: object, right: object) -> bool:
    return (
        isinstance(left, str) and isinstance(right, str)
        and hmac.compare_digest(left.encode("utf-8"), right.encode("utf-8"))
    )


def _valid_sha(value: object) -> bool:
    return isinstance(value, str) and re.fullmatch(_SHA_PATTERN, value) is not None


def _validated_scope(scope: TerminalReleaseScope) -> TerminalReleaseScope:
    try:
        if type(scope) is not TerminalReleaseScope:
            raise ValueError
        return TerminalReleaseScope.model_validate(scope.model_dump())
    except (ValueError, ValidationError) as error:
        raise TerminalReleaseError("TERMINAL_RELEASE_SCOPE_INVALID") from error


def _validated_invocation(invocation: TerminalReleaseInvocation) -> TerminalReleaseInvocation:
    try:
        if type(invocation) is not TerminalReleaseInvocation:
            raise ValueError
        return TerminalReleaseInvocation.model_validate(invocation.model_dump())
    except (ValueError, ValidationError) as error:
        raise TerminalReleaseError("TERMINAL_RELEASE_INVOCATION_INVALID") from error


class TerminalDispositionRelease:
    """One terminal-specific owner approval, claim and consume, all Core-local.

    This internal service assumes its caller already verified an authentic
    local Core transport and resolved the owner with resolve_owner_principal.
    No network entry point calls it. No raw approval or receipt authenticates
    the owner. The supplied clock is a trusted server clock (test seam only).
    """

    def __init__(
        self,
        database: Database,
        current_registry: Callable[[], OwnerReviewRegistry],
        *,
        clock: Callable[[], datetime] = lambda: datetime.now(UTC),
    ) -> None:
        self.database = database
        self.current_registry = current_registry
        self.clock = clock

    def _now(self) -> datetime:
        now = self.clock()
        if not isinstance(now, datetime) or now.tzinfo is None or now.utcoffset() is None:
            raise TerminalReleaseError("TERMINAL_RELEASE_CLOCK_INVALID")
        return now.astimezone(UTC)

    def _grant(
        self, scope: TerminalReleaseScope, principal: OwnerPrincipal,
        authenticated_fingerprint: str, now: datetime,
    ) -> tuple[OwnerCredentialConfig, str]:
        # Re-resolve the trusted grant, including its fingerprint and exact
        # current registry revision, inside each Database.transaction.
        registry = self.current_registry()
        if (
            not isinstance(principal, OwnerPrincipal)
            or not isinstance(registry, OwnerReviewRegistry)
            or not _valid_sha(authenticated_fingerprint)
            or scope.subject_key not in principal.subject_keys
            or TERMINAL_DISPOSITION_PERMISSION not in principal.permissions
        ):
            raise TerminalReleaseError("TERMINAL_RELEASE_OWNER_SCOPE_FORBIDDEN")
        for grant in registry.credentials:
            if (
                grant.enabled
                and _match(grant.actor_id, principal.actor_id)
                and _match(grant.credential_id, principal.credential_id)
                and grant.registry_revision == principal.registry_revision
                and grant.subject_keys == principal.subject_keys
                and grant.permissions == principal.permissions
                and scope.subject_key in grant.subject_keys
                and TERMINAL_DISPOSITION_PERMISSION in grant.permissions
                and (grant.expires_at is None or grant.expires_at > now)
                and _match(grant.token_sha256, authenticated_fingerprint)
            ):
                return grant, _digest(_canonical(grant.model_dump(mode="json")))
        raise TerminalReleaseError("TERMINAL_RELEASE_OWNER_GRANT_UNAVAILABLE")

    @staticmethod
    def _scope_columns(scope: TerminalReleaseScope) -> tuple[str, ...]:
        return (
            scope.terminal_run_id, scope.scope_sha256, scope.owner_decision_sha256,
            scope.pin_sha256, scope.marker_sha256, scope.original_consumed_use_sha256,
            scope.continuation_use_sha256,
        )

    def _bound_row(
        self, connection: Connection, approval_id: str, scope: TerminalReleaseScope,
        principal: OwnerPrincipal, fingerprint: str, now: datetime,
    ) -> Row:
        if not isinstance(approval_id, str) or not re.fullmatch(_ID_PATTERN, approval_id):
            raise TerminalReleaseError("TERMINAL_RELEASE_APPROVAL_INVALID")
        _, grant_sha = self._grant(scope, principal, fingerprint, now)
        row = connection.execute(
            "SELECT * FROM terminal_disposition_releases WHERE approval_id=?", (approval_id,)
        ).fetchone()
        if row is None:
            raise TerminalReleaseError("TERMINAL_RELEASE_APPROVAL_ABSENT")
        columns = (
            "terminal_run_id", "scope_sha256", "owner_decision_sha256", "pin_sha256",
            "marker_sha256", "original_consumed_use_sha256", "continuation_use_sha256",
        )
        if (
            not _match(row["canonical_scope_json"], _canonical(scope.model_dump(mode="json")))
            or any(not _match(row[name], expected)
                   for name, expected in zip(columns, self._scope_columns(scope), strict=True))
            or not _match(row["owner_actor_id"], principal.actor_id)
            or not _match(row["owner_credential_id"], principal.credential_id)
            or row["registry_revision"] != principal.registry_revision
            or not _match(row["credential_grant_sha256"], grant_sha)
            or not row["approved_at_ms"] <= _ms(now) < row["approval_expires_at_ms"]
        ):
            raise TerminalReleaseError("TERMINAL_RELEASE_APPROVAL_SCOPE_OR_EXPIRY_MISMATCH")
        return row

    def approve(
        self, scope: TerminalReleaseScope, expires_in_seconds: int, principal: OwnerPrincipal,
        authenticated_fingerprint: str,
    ) -> TerminalReleaseApproval:
        scope = _validated_scope(scope)
        if type(expires_in_seconds) is not int or not 1 <= expires_in_seconds <= 300:
            raise TerminalReleaseError("TERMINAL_RELEASE_EXPIRY_INVALID")
        with self.database.terminal_release_transaction() as connection:
            now = self._now()
            grant, grant_sha = self._grant(scope, principal, authenticated_fingerprint, now)
            approved = _ms(now)
            expires = approved + expires_in_seconds * 1000
            if grant.expires_at is not None:
                expires = min(expires, _ms(grant.expires_at))
            if not approved < expires <= approved + _MAX_APPROVAL_MS:
                raise TerminalReleaseError("TERMINAL_RELEASE_EXPIRY_INVALID")
            # The same old/new consumed lineage can never be re-pinned, even
            # under a new run/marker or swapped roles. No renewal or refund.
            uses = (scope.original_consumed_use_sha256, scope.continuation_use_sha256)
            if connection.execute(
                "SELECT 1 FROM terminal_disposition_releases "
                "WHERE original_consumed_use_sha256 IN (?,?) "
                "OR continuation_use_sha256 IN (?,?) LIMIT 1", uses + uses,
            ).fetchone() is not None:
                raise TerminalReleaseError("TERMINAL_RELEASE_LINEAGE_ALREADY_BOUND")
            approval_id = str(uuid4())
            try:
                connection.execute(
                    "INSERT INTO terminal_disposition_releases "
                    "(approval_id,terminal_run_id,scope_sha256,owner_decision_sha256,pin_sha256,"
                    "marker_sha256,original_consumed_use_sha256,continuation_use_sha256,"
                    "canonical_scope_json,owner_actor_id,owner_credential_id,registry_revision,"
                    "credential_grant_sha256,approved_at_ms,approval_expires_at_ms) "
                    "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    (approval_id, *self._scope_columns(scope),
                     _canonical(scope.model_dump(mode="json")), grant.actor_id, grant.credential_id,
                     grant.registry_revision, grant_sha, approved, expires),
                )
            except IntegrityError as error:
                raise TerminalReleaseError("TERMINAL_RELEASE_LINEAGE_ALREADY_BOUND") from error
        return TerminalReleaseApproval(approval_id, scope, _date(expires))

    def claim(
        self, approval_id: str, scope: TerminalReleaseScope, invocation: TerminalReleaseInvocation,
        principal: OwnerPrincipal, authenticated_fingerprint: str,
    ) -> TerminalReleaseChallenge:
        scope = _validated_scope(scope)
        invocation = _validated_invocation(invocation)
        with self.database.terminal_release_transaction() as connection:
            now = self._now()
            row = self._bound_row(connection, approval_id, scope, principal,
                                  authenticated_fingerprint, now)
            if row["claimed_at_ms"] is not None or row["consumed_at_ms"] is not None:
                raise TerminalReleaseError("TERMINAL_RELEASE_CHALLENGE_ALREADY_CLAIMED")
            issued = _ms(now)
            expires = min(issued + _CHALLENGE_MS, row["approval_expires_at_ms"])
            if expires <= issued:
                raise TerminalReleaseError("TERMINAL_RELEASE_CHALLENGE_EXPIRED")
            nonce = secrets.token_hex(32)
            changed = connection.execute(
                "UPDATE terminal_disposition_releases SET invocation_id=?,"
                "invocation_nonce_sha256=?,challenge_sha256=?,claimed_at_ms=?,"
                "challenge_expires_at_ms=? WHERE approval_id=? AND claimed_at_ms IS NULL "
                "AND consumed_at_ms IS NULL",
                (invocation.instance_id, _digest(invocation.nonce), _digest(nonce),
                 issued, expires, approval_id),
            )
            if changed.rowcount != 1:
                raise TerminalReleaseError("TERMINAL_RELEASE_CLAIM_CONFLICT")
        return TerminalReleaseChallenge(approval_id, invocation.instance_id, nonce, _date(expires))

    @staticmethod
    def _require_invocation(row: Row, invocation: TerminalReleaseInvocation) -> None:
        if (
            row["claimed_at_ms"] is None
            or not _match(row["invocation_id"], invocation.instance_id)
            or not _match(row["invocation_nonce_sha256"], _digest(invocation.nonce))
        ):
            raise TerminalReleaseError("TERMINAL_RELEASE_INVOCATION_MISMATCH")

    def consume(
        self, approval_id: str, scope: TerminalReleaseScope, invocation: TerminalReleaseInvocation,
        challenge_nonce: str, principal: OwnerPrincipal, authenticated_fingerprint: str,
    ) -> _ConsumedInvocation:
        scope = _validated_scope(scope)
        invocation = _validated_invocation(invocation)
        with self.database.terminal_release_transaction() as connection:
            now = self._now()
            row = self._bound_row(connection, approval_id, scope, principal,
                                  authenticated_fingerprint, now)
            self._require_invocation(row, invocation)
            instant = _ms(now)
            if (
                row["consumed_at_ms"] is not None
                or not row["claimed_at_ms"] <= instant < row["challenge_expires_at_ms"]
                or not _valid_sha(challenge_nonce)
                or not _match(row["challenge_sha256"], _digest(challenge_nonce))
            ):
                raise TerminalReleaseError("TERMINAL_RELEASE_CHALLENGE_NOT_ACTIVE")
            # Secret only exists in the successful in-process return. It is not
            # a signing key or a network credential, and no DB read returns it.
            session_nonce = secrets.token_hex(32)
            changed = connection.execute(
                "UPDATE terminal_disposition_releases SET consumed_at_ms=?,live_session_sha256=? "
                "WHERE approval_id=? AND consumed_at_ms IS NULL",
                (instant, _digest(session_nonce), approval_id),
            )
            if changed.rowcount != 1:
                raise TerminalReleaseError("TERMINAL_RELEASE_CONSUME_CONFLICT")
            expires = row["approval_expires_at_ms"]
        # Return strictly AFTER durable commit. There is no rollback/refund on
        # response loss and no second consume or recovery of this live handle.
        return _ConsumedInvocation(approval_id, scope, invocation.instance_id,
                                   session_nonce, _date(expires))

    def require_current(
        self, consumed: _ConsumedInvocation, scope: TerminalReleaseScope,
        invocation: TerminalReleaseInvocation, principal: OwnerPrincipal,
        authenticated_fingerprint: str,
    ) -> None:
        """Repeat a live same-connection check, never issue or consume approval."""
        scope = _validated_scope(scope)
        invocation = _validated_invocation(invocation)
        if (
            type(consumed) is not _ConsumedInvocation
            or consumed.scope != scope
            or consumed.instance_id != invocation.instance_id
            or not _valid_sha(consumed._session_nonce)
        ):
            raise TerminalReleaseError("TERMINAL_RELEASE_LIVE_HANDLE_INVALID")
        with self.database.terminal_release_transaction() as connection:
            now = self._now()
            row = self._bound_row(connection, consumed.approval_id, scope, principal,
                                  authenticated_fingerprint, now)
            self._require_invocation(row, invocation)
            if (
                row["consumed_at_ms"] is None
                or not row["consumed_at_ms"] <= _ms(now)
                or consumed.expires_at != _date(row["approval_expires_at_ms"])
                or not _match(row["live_session_sha256"], _digest(consumed._session_nonce))
            ):
                raise TerminalReleaseError("TERMINAL_RELEASE_LIVE_HANDLE_INVALID")
