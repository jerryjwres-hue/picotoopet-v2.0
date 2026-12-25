"""Durable exact revision and local-owner approval; deliberately no execution producer."""

from __future__ import annotations

import hashlib
import hmac
import json
import re
from collections.abc import Callable
from datetime import UTC, datetime, timedelta
from sqlite3 import Connection, Row
from typing import Literal
from uuid import uuid4

from pydantic import BaseModel, ConfigDict, Field, StrictInt

from picotoopet_core.db.database import Database
from picotoopet_core.security.owner_principal import (
    OwnerCredentialConfig,
    OwnerPrincipal,
    OwnerReviewRegistry,
)

from .prepared_project_models import (
    PreparedProjectRevision,
    Sha256,
    canonical_project_bytes,
    canonical_project_digest,
    parse_prepared_project_revision,
)

PREPARED_PROJECT_PERMISSION = "production.prepared_project"
PreparedProjectState = Literal[
    "WAITING_FOR_OWNER_REVIEW", "OWNER_APPROVED_AWAITING_PRODUCER",
    "OWNER_REVOKED", "OWNER_APPROVAL_EXPIRED", "OWNER_SCOPE_UNAVAILABLE",
    "SUBMITTED_AWAITING_CLAIM", "SUBMITTED_HELD",
    "CLAIMED_AWAITING_RESERVATION", "CLAIMED_SHOT_RESERVED",
    "CLAIMED_SHOT_TERMINAL", "CLAIMED_HELD", "SHOTS_SUCCEEDED_AWAITING_EDITORIAL_QA",
]


class PreparedProjectReceipt(BaseModel):
    """A truthful metadata/approval state, never an execution or publication grant."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    revision_digest: Sha256
    project_key: str
    subject_key: str
    plan_sha256: Sha256
    shot_count: int
    fps: int
    planned_frames: int
    state: PreparedProjectState
    approval_id: str | None = None
    approved_expires_at: datetime | None = None
    producer_registered: bool = False
    can_submit: Literal[False] = False
    task_id: str | None = None
    can_publish: Literal[False] = False
    hold_reason: str | None = None


class _Action(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    revision_digest: Sha256


class ApprovePreparedProject(_Action):
    expires_in_seconds: StrictInt = Field(ge=60, le=86400)


class ExactPreparedApproval(_Action):
    approval_id: str = Field(
        strict=True, min_length=36, max_length=36,
        pattern=r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
    )


class PreparedProjectError(RuntimeError):
    def __init__(self, status: int, code: str) -> None:
        super().__init__(code)
        self.status = status
        self.code = code


class PreparedProjectAuthority:
    """Operate only Core-stored, raw-validated immutable revisions under one write lock."""

    def __init__(
        self, database: Database, current_registry: Callable[[], OwnerReviewRegistry],
    ) -> None:
        self.database = database
        self.current_registry = current_registry

    @staticmethod
    def _revision(raw: bytes) -> PreparedProjectRevision:
        try:
            return parse_prepared_project_revision(raw)
        except ValueError as error:
            raise PreparedProjectError(422, "PREPARED_PROJECT_REVISION_INVALID") from error

    @staticmethod
    def _load(connection: Connection, digest: str) -> PreparedProjectRevision:
        if re.fullmatch(r"[0-9a-f]{64}", digest, flags=re.ASCII) is None:
            raise PreparedProjectError(422, "PREPARED_PROJECT_DIGEST_INVALID")
        row = connection.execute(
            "SELECT * FROM prepared_project_revisions WHERE revision_digest = ?", (digest,)
        ).fetchone()
        if row is None:
            raise PreparedProjectError(404, "PREPARED_PROJECT_NOT_FOUND")
        try:
            data = row["canonical_json"].encode("utf-8")
            revision = parse_prepared_project_revision(data)
            if (
                not hmac.compare_digest(canonical_project_digest(revision), digest)
                or canonical_project_bytes(revision) != data
                or revision.project_key != row["project_key"]
                or revision.subject_key != row["subject_key"]
            ):
                raise ValueError("stored revision mismatch")
        except (AttributeError, ValueError) as error:
            raise PreparedProjectError(409, "PREPARED_PROJECT_STORED_IDENTITY_INVALID") from error
        return revision

    @staticmethod
    def _latest(connection: Connection, digest: str) -> Row | None:
        return connection.execute(
            "SELECT * FROM prepared_project_approvals WHERE revision_digest = ? "
            "ORDER BY rowid DESC LIMIT 1", (digest,),
        ).fetchone()

    @staticmethod
    def _grant(
        registry: OwnerReviewRegistry, subject: str, actor: str, credential: str,
        registry_revision: int, now: datetime,
    ) -> OwnerCredentialConfig | None:
        for grant in registry.credentials:
            if (
                grant.enabled
                and grant.actor_id == actor and grant.credential_id == credential
                and grant.registry_revision == registry_revision
                and subject in grant.subject_keys
                and PREPARED_PROJECT_PERMISSION in grant.permissions
                and (grant.expires_at is None or grant.expires_at > now)
            ):
                return grant
        return None

    @staticmethod
    def _grant_digest(grant: OwnerCredentialConfig) -> str:
        """Privately bind the actual credential to its granted scopes, never its bearer."""
        exact = {
            "actor_id": grant.actor_id,
            "credential_id": grant.credential_id,
            "registry_revision": grant.registry_revision,
            "token_sha256": grant.token_sha256,
            "subjects": sorted(grant.subject_keys),
            "permissions": sorted(grant.permissions),
            "expires_at": (
                grant.expires_at.astimezone(UTC).isoformat() if grant.expires_at else None
            ),
        }
        canonical = json.dumps(exact, sort_keys=True, separators=(",", ":"), allow_nan=False)
        return hashlib.sha256(canonical.encode("utf-8")).hexdigest()

    @classmethod
    def _row_grant(
        cls, registry: OwnerReviewRegistry, revision: PreparedProjectRevision,
        row: Row, now: datetime,
    ) -> OwnerCredentialConfig | None:
        grant = cls._grant(
            registry, revision.subject_key, row["owner_actor_id"], row["owner_credential_id"],
            row["registry_revision"], now,
        )
        if grant is None or not hmac.compare_digest(
            cls._grant_digest(grant), row["credential_grant_sha256"]
        ):
            return None
        return grant

    @classmethod
    def _state(
        cls, registry: OwnerReviewRegistry, revision: PreparedProjectRevision,
        approval: Row | None, now: datetime,
    ) -> PreparedProjectState:
        if approval is None:
            return "WAITING_FOR_OWNER_REVIEW"
        if approval["revoked_at"] is not None:
            return "OWNER_REVOKED"
        if datetime.fromisoformat(approval["expires_at"]) <= now:
            return "OWNER_APPROVAL_EXPIRED"
        grant = cls._row_grant(registry, revision, approval, now)
        if grant is None or (
            grant.expires_at is not None
            and datetime.fromisoformat(approval["expires_at"]) > grant.expires_at
        ):
            return "OWNER_SCOPE_UNAVAILABLE"
        return "OWNER_APPROVED_AWAITING_PRODUCER"

    @classmethod
    def _receipt(
        cls, registry: OwnerReviewRegistry, revision: PreparedProjectRevision, digest: str,
        approval: Row | None, now: datetime,
    ) -> PreparedProjectReceipt:
        return PreparedProjectReceipt(
            revision_digest=digest, project_key=revision.project_key,
            subject_key=revision.subject_key, plan_sha256=revision.plan_sha256,
            shot_count=len(revision.shots), fps=revision.fps,
            planned_frames=revision.planned_frames,
            state=cls._state(registry, revision, approval, now),
            approval_id=approval["approval_id"] if approval is not None else None,
            approved_expires_at=(
                datetime.fromisoformat(approval["expires_at"]) if approval is not None else None
            ),
        )

    def preview(self, raw: bytes) -> PreparedProjectReceipt:
        revision = self._revision(raw)
        canonical = canonical_project_bytes(revision)
        digest = canonical_project_digest(revision)
        with self.database.transaction() as connection:
            now = datetime.now(UTC)
            # Append-only identity; never update an existing digest.
            connection.execute(
                "INSERT INTO prepared_project_revisions "
                "(revision_digest,canonical_json,project_key,subject_key,created_at) "
                "VALUES (?,?,?,?,?) ON CONFLICT(revision_digest) DO NOTHING",
                (digest, canonical.decode("utf-8"), revision.project_key,
                 revision.subject_key, now.isoformat()),
            )
            observed = self._load(connection, digest)
            if canonical_project_bytes(observed) != canonical:
                raise PreparedProjectError(409, "PREPARED_PROJECT_REVISION_CONFLICT")
            return self._receipt(
                self.current_registry(), observed, digest, self._latest(connection, digest), now
            )

    def get(self, digest: str) -> PreparedProjectReceipt:
        with self.database.transaction() as connection:
            revision = self._load(connection, digest)
            return self._receipt(
                self.current_registry(), revision, digest, self._latest(connection, digest),
                datetime.now(UTC),
            )

    @staticmethod
    def _match_digest(digest: str, expected: str) -> None:
        if not hmac.compare_digest(digest.encode("utf-8"), expected.encode("utf-8")):
            raise PreparedProjectError(409, "PREPARED_PROJECT_REVISION_CONFLICT")

    @classmethod
    def _owner_grant(
        cls, registry: OwnerReviewRegistry, revision: PreparedProjectRevision,
        principal: OwnerPrincipal, authenticated_fingerprint: str, now: datetime,
    ) -> OwnerCredentialConfig:
        if (
            revision.subject_key not in principal.subject_keys
            or PREPARED_PROJECT_PERMISSION not in principal.permissions
        ):
            raise PreparedProjectError(403, "PREPARED_PROJECT_OWNER_SCOPE_FORBIDDEN")
        grant = cls._grant(
            registry, revision.subject_key, principal.actor_id, principal.credential_id,
            principal.registry_revision, now,
        )
        if grant is None or not hmac.compare_digest(
            grant.token_sha256, authenticated_fingerprint
        ):
            raise PreparedProjectError(403, "PREPARED_PROJECT_OWNER_SCOPE_UNAVAILABLE")
        return grant

    @staticmethod
    def _same_owner(approval: Row, principal: OwnerPrincipal) -> bool:
        return (
            approval["owner_actor_id"] == principal.actor_id
            and approval["owner_credential_id"] == principal.credential_id
            and approval["registry_revision"] == principal.registry_revision
        )

    def approve(
        self, digest: str, action: ApprovePreparedProject, principal: OwnerPrincipal,
        authenticated_fingerprint: str,
    ) -> PreparedProjectReceipt:
        self._match_digest(digest, action.revision_digest)
        with self.database.transaction() as connection:
            revision = self._load(connection, digest)
            registry = self.current_registry()
            now = datetime.now(UTC)
            grant = self._owner_grant(
                registry, revision, principal, authenticated_fingerprint, now,
            )
            previous = self._latest(connection, digest)
            if previous is not None:
                if self._state(registry, revision, previous, now) != (
                    "OWNER_APPROVED_AWAITING_PRODUCER"
                ):
                    # A delayed old approval body cannot regrant an inactive receipt.
                    raise PreparedProjectError(409, "PREPARED_PROJECT_APPROVAL_INACTIVE")
                if not self._same_owner(previous, principal):
                    raise PreparedProjectError(409, "PREPARED_PROJECT_OWNER_CONFLICT")
                return self._receipt(registry, revision, digest, previous, now)
            expires = now + timedelta(seconds=action.expires_in_seconds)
            if grant.expires_at is not None:
                expires = min(expires, grant.expires_at.astimezone(UTC))
            if expires <= now:
                raise PreparedProjectError(403, "PREPARED_PROJECT_OWNER_SCOPE_UNAVAILABLE")
            approval_id = str(uuid4())
            connection.execute(
                "INSERT INTO prepared_project_approvals "
                "(approval_id,revision_digest,owner_actor_id,owner_credential_id,"
                "registry_revision,credential_grant_sha256,approved_at,expires_at) "
                "VALUES (?,?,?,?,?,?,?,?)",
                (approval_id, digest, principal.actor_id, principal.credential_id,
                 principal.registry_revision, self._grant_digest(grant), now.isoformat(),
                 expires.isoformat()),
            )
            approval = self._latest(connection, digest)
            assert approval is not None and approval["approval_id"] == approval_id
            return self._receipt(registry, revision, digest, approval, now)

    def revoke(
        self, digest: str, action: ExactPreparedApproval, principal: OwnerPrincipal,
        authenticated_fingerprint: str,
    ) -> PreparedProjectReceipt:
        self._match_digest(digest, action.revision_digest)
        with self.database.transaction() as connection:
            revision = self._load(connection, digest)
            registry = self.current_registry()
            now = datetime.now(UTC)
            grant = self._owner_grant(
                registry, revision, principal, authenticated_fingerprint, now,
            )
            approval = self._latest(connection, digest)
            if approval is None or approval["approval_id"] != action.approval_id:
                raise PreparedProjectError(409, "PREPARED_PROJECT_APPROVAL_CONFLICT")
            if not self._same_owner(approval, principal) or not hmac.compare_digest(
                self._grant_digest(grant), approval["credential_grant_sha256"]
            ):
                raise PreparedProjectError(403, "PREPARED_PROJECT_OWNER_CONFLICT")
            if approval["revoked_at"] is None:
                connection.execute(
                    "UPDATE prepared_project_approvals SET revoked_at=? WHERE approval_id=?",
                    (now.isoformat(), action.approval_id),
                )
            return self._receipt(registry, revision, digest, self._latest(connection, digest), now)

    def submit(self, digest: str, action: ExactPreparedApproval) -> PreparedProjectReceipt:
        self._match_digest(digest, action.revision_digest)
        with self.database.transaction() as connection:
            revision = self._load(connection, digest)
            approval = self._latest(connection, digest)
            if approval is None or approval["approval_id"] != action.approval_id:
                raise PreparedProjectError(409, "PREPARED_PROJECT_APPROVAL_CONFLICT")
            state = self._state(self.current_registry(), revision, approval, datetime.now(UTC))
            if state == "OWNER_SCOPE_UNAVAILABLE":
                raise PreparedProjectError(403, "PREPARED_PROJECT_OWNER_SCOPE_UNAVAILABLE")
            if state != "OWNER_APPROVED_AWAITING_PRODUCER":
                raise PreparedProjectError(409, "PREPARED_PROJECT_APPROVAL_NOT_ACTIVE")
            # No registered producer or capability exists for this profile yet.
            # Never fabricate readiness or mint a generic production/task record.
            raise PreparedProjectError(409, "PREPARED_PROJECT_PRODUCER_UNAVAILABLE")
