"""One exact signed prepared project submission to the existing Core queue; no claim/POST."""

from __future__ import annotations

import hashlib
import json
import secrets
import sqlite3
from collections.abc import Callable
from dataclasses import dataclass
from datetime import UTC, datetime
from sqlite3 import Connection, Row
from typing import TYPE_CHECKING, Literal
from uuid import uuid4

from pydantic import BaseModel, ConfigDict

from picotoopet_core.db.database import Database
from picotoopet_core.domain.enums import CloudPolicy, TaskStatus
from picotoopet_core.queue.protected_task_types import PREPARED_PROJECT_TASK_TYPE
from picotoopet_core.queue.repository import QueueRepository
from picotoopet_core.security.owner_principal import OwnerReviewRegistry

from .prepared_director_availability import (
    AVAILABILITY_SCHEMA,
    CHALLENGE_TTL_MS,
    ExactUuid,
    ExecutorId,
    PreparedDirectorAvailabilityUnsigned,
    PreparedDirectorAvailabilityWitness,
    WorkerKeyId,
    encode_signed_availability_payload,
    encode_unsigned_availability_payload,
    parse_availability_witness,
    verify_availability_witness,
)
from .prepared_director_capability import (
    PreparedDirectorCapability,
    PreparedDirectorProducerRegistry,
)
from .prepared_project_authority import (
    ExactPreparedApproval,
    PreparedProjectAuthority,
    PreparedProjectError,
)
from .prepared_project_models import (
    PreparedProjectRevision,
    Sha256,
    canonical_project_bytes,
)

if TYPE_CHECKING:
    from .prepared_director_claim import PreparedDirectorClaimReceipt
    from .prepared_director_continuation import PreparedDirectorContinuationReceipt
    from .prepared_director_reservation import PreparedDirectorReservationReceipt, ShotExecution
    from .prepared_director_terminal import PreparedDirectorTerminalReceipt


_CHALLENGE_TABLE = "prepared_director_availability_challenges"
_SUBMISSION_TABLE = "prepared_director_submissions"
_SHOT_TABLE = "prepared_director_shots"


class PreparedDirectorChallengeRequest(ExactPreparedApproval):
    capability_id: ExactUuid
    worker_key_id: WorkerKeyId
    executor_id: ExecutorId


class PreparedDirectorShotReceipt(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    shot_task_id: ExactUuid
    shot_id: str
    ordinal: int
    request_id: str
    recipe_sha256: Sha256
    dispatcher_fingerprint: Sha256
    state: Literal[
        "PENDING", "RESERVED_AWAITING_RENDERER", "RESERVATION_HELD", "SUCCEEDED", "KNOWN_FAILURE",
    ]


class PreparedDirectorSubmissionReceipt(BaseModel):
    """Accepted history only. There is deliberately no lease/claim/ready action here."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    revision_digest: Sha256
    approval_id: ExactUuid
    capability_id: ExactUuid
    task_id: ExactUuid
    accepted_witness_sha256: Sha256
    shot_mapping_sha256: Sha256
    state: Literal[
        "SUBMITTED_AWAITING_CLAIM", "SUBMITTED_HELD",
        "CLAIMED_AWAITING_RESERVATION", "CLAIMED_SHOT_RESERVED",
        "CLAIMED_SHOT_TERMINAL", "CLAIMED_HELD", "SHOTS_SUCCEEDED_AWAITING_EDITORIAL_QA",
    ]
    hold_reason: str | None
    shots: tuple[PreparedDirectorShotReceipt, ...]
    availability_proof_accepted: Literal[True] = True
    can_submit: Literal[False] = False
    can_claim: Literal[False] = False
    can_publish: Literal[False] = False


@dataclass(frozen=True, slots=True)
class _CurrentScope:
    revision: PreparedProjectRevision
    approval: Row
    capability: PreparedDirectorCapability
    public_key_hex: str
    approval_scope_sha256: str
    now: datetime


def _canonical(value: object) -> bytes:
    return json.dumps(
        value, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False,
    ).encode("utf-8")


def _sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


# A nonce belongs to exactly one signed purpose, including when a later-issued
# purpose precedes a fresh earlier-purpose challenge on a different project.
_PURPOSE_CHALLENGE_TABLES = (
    "prepared_director_availability_challenges",
    "prepared_director_claim_challenges",
    "prepared_director_reservation_challenges",
    "prepared_director_terminal_challenges",
    "prepared_director_continuation_challenges",
)


def _nonce_in_other_purpose(connection: Connection, digest: str, own_table: str) -> bool:
    if own_table not in _PURPOSE_CHALLENGE_TABLES:
        raise ValueError("unexpected prepared director challenge table")
    return any(
        connection.execute(
            f"SELECT 1 FROM {table} WHERE nonce_digest=?", (digest,),
        ).fetchone() is not None
        for table in _PURPOSE_CHALLENGE_TABLES if table != own_table
    )


def _unix_ms(value: datetime) -> int:
    delta = value - datetime(1970, 1, 1, tzinfo=UTC)
    return delta.days * 86_400_000 + delta.seconds * 1000 + delta.microseconds // 1000


def _envelope(witness: PreparedDirectorAvailabilityWitness) -> bytes:
    return _canonical(witness.model_dump(mode="json", by_alias=True))


def _unsigned_raw(witness: PreparedDirectorAvailabilityUnsigned) -> bytes:
    return _canonical(witness.model_dump(mode="json", by_alias=True, exclude={"signature"}))


def _error(status: int, suffix: str) -> PreparedProjectError:
    return PreparedProjectError(status, "PREPARED_DIRECTOR_" + suffix)


def _mapping_digest(
    digest: str, approval_id: str, capability_id: str, task_id: str,
    shots: tuple[PreparedDirectorShotReceipt, ...],
) -> str:
    """Freeze the issued ordered shot IDs, not just their UUID shape or metadata."""
    return _sha(_canonical({
        "schema": "picotoopet.prepared-director-shot-mapping/1",
        "revision_digest": digest, "approval_id": approval_id,
        "capability_id": capability_id, "project_task_id": task_id,
        "shots": [shot.model_dump(mode="json", exclude={"state"}) for shot in shots],
    }))


def _scope_digest(approval: Row) -> str:
    # Only the digest leaves Core. No owner identity, token or stored grant is exposed.
    return _sha(_canonical({
        "schema": "picotoopet.prepared-director-approval-scope/1",
        "revision_digest": approval["revision_digest"], "approval_id": approval["approval_id"],
        "owner_actor_id": approval["owner_actor_id"],
        "owner_credential_id": approval["owner_credential_id"],
        "registry_revision": approval["registry_revision"],
        "credential_grant_sha256": approval["credential_grant_sha256"],
        "approved_at": approval["approved_at"], "expires_at": approval["expires_at"],
    }))


class PreparedDirectorSubmissionService:
    """Dedicated Core transaction boundary, never a generic TaskCreate escape."""

    def __init__(
        self, database: Database, queue: QueueRepository,
        current_registry: Callable[[], OwnerReviewRegistry],
    ) -> None:
        if queue.database is not database:
            raise ValueError("PREPARED_DIRECTOR_QUEUE_DATABASE_MISMATCH")
        self.database = database
        self.queue = queue
        self.authority = PreparedProjectAuthority(database, current_registry)
        self.capabilities = PreparedDirectorProducerRegistry(database)

    def _active_scope(
        self, connection: Connection, digest: str, approval_id: str, capability_id: str,
        worker_key_id: str, executor_id: str,
    ) -> _CurrentScope:
        revision = self.authority._load(connection, digest)
        approval = self.authority._latest(connection, digest)
        if approval is None or approval["approval_id"] != approval_id:
            raise _error(409, "APPROVAL_CONFLICT")
        registry = self.authority.current_registry()
        now = datetime.now(UTC)
        state = self.authority._state(registry, revision, approval, now)
        if state == "OWNER_SCOPE_UNAVAILABLE":
            raise _error(403, "OWNER_SCOPE_UNAVAILABLE")
        if state != "OWNER_APPROVED_AWAITING_PRODUCER":
            raise _error(409, "APPROVAL_NOT_ACTIVE")
        try:
            cap = self.capabilities.get(capability_id)
            cap = self.capabilities.require_active_locked(
                connection, capability_id=capability_id, worker_key_id=worker_key_id,
                executor_id=executor_id, build_sha256=cap.build_sha256,
                renderer_contract_sha256=cap.renderer_contract_sha256,
                runtime_manifest_sha256=cap.runtime_manifest_sha256,
            )
        except ValueError as error:
            raise _error(409, "CAPABILITY_UNAVAILABLE") from error
        key = connection.execute(
            "SELECT public_key_hex FROM production_worker_keys WHERE key_id=?", (worker_key_id,),
        ).fetchone()
        if key is None:
            raise _error(409, "CAPABILITY_UNAVAILABLE")
        return _CurrentScope(revision, approval, cap, key["public_key_hex"],
                             _scope_digest(approval), now)

    @staticmethod
    def _unsigned(
        scope: _CurrentScope, digest: str, nonce: str, expires_ms: int,
    ) -> PreparedDirectorAvailabilityUnsigned:
        cap = scope.capability
        try:
            return PreparedDirectorAvailabilityUnsigned.model_validate({
                "schema": AVAILABILITY_SCHEMA, "nonce": nonce, "expires_unix_ms": expires_ms,
                "capability_id": cap.capability_id, "approval_id": scope.approval["approval_id"],
                "approval_scope_sha256": scope.approval_scope_sha256,
                "worker_key_id": cap.worker_key_id, "executor_id": cap.executor_id,
                "producer_profile": cap.producer_profile, "build_sha256": cap.build_sha256,
                "renderer_contract_sha256": cap.renderer_contract_sha256,
                "runtime_manifest_sha256": cap.runtime_manifest_sha256,
                "revision_digest": digest, "revision": scope.revision.model_dump(
                    mode="json", by_alias=True,
                ),
            })
        except ValueError as error:
            raise _error(409, "CHALLENGE_SCOPE_INVALID") from error

    @staticmethod
    def _reject_duplicate_shots(connection: Connection, revision: PreparedProjectRevision) -> None:
        for shot in revision.shots:
            recipe = shot.recipe
            if connection.execute(
                f"SELECT 1 FROM {_SHOT_TABLE} WHERE request_id=? OR recipe_sha256=? "
                "OR dispatcher_fingerprint=?",
                (recipe.request_id, recipe.recipe_sha256, recipe.dispatcher_fingerprint),
            ).fetchone() is not None:
                raise _error(409, "RECIPE_ALREADY_SUBMITTED")

    def issue_challenge(
        self, digest: str, request: PreparedDirectorChallengeRequest,
    ) -> PreparedDirectorAvailabilityUnsigned:
        self.authority._match_digest(digest, request.revision_digest)
        try:
            with self.database.transaction() as connection:
                scope = self._active_scope(
                    connection, digest, request.approval_id, request.capability_id,
                    request.worker_key_id, request.executor_id,
                )
                if connection.execute(
                    f"SELECT 1 FROM {_SUBMISSION_TABLE} WHERE revision_digest=?", (digest,),
                ).fetchone() is not None:
                    raise _error(409, "PROJECT_ALREADY_SUBMITTED")
                self._reject_duplicate_shots(connection, scope.revision)
                now_ms = _unix_ms(scope.now)
                expires_ms = min(
                    now_ms + CHALLENGE_TTL_MS,
                    _unix_ms(datetime.fromisoformat(scope.approval["expires_at"])),
                )
                if expires_ms <= now_ms:
                    raise _error(409, "APPROVAL_NOT_ACTIVE")
                if connection.execute(
                    f"SELECT 1 FROM {_CHALLENGE_TABLE} WHERE revision_digest=? "
                    "AND capability_id=? AND consumed_at_unix_ms IS NULL AND expires_unix_ms>?",
                    (digest, request.capability_id, now_ms),
                ).fetchone() is not None:
                    raise _error(409, "CHALLENGE_ALREADY_ACTIVE")
                active = connection.execute(
                    f"SELECT COUNT(*) FROM {_CHALLENGE_TABLE} WHERE capability_id=? "
                    "AND consumed_at_unix_ms IS NULL AND expires_unix_ms>?",
                    (request.capability_id, now_ms),
                ).fetchone()[0]
                if active >= 3:
                    raise _error(409, "CHALLENGE_RATE_LIMITED")
                nonce = secrets.token_hex(32)
                nonce_digest = _sha(nonce.encode("ascii"))
                if _nonce_in_other_purpose(connection, nonce_digest, _CHALLENGE_TABLE):
                    raise _error(409, "AVAILABILITY_NONCE_CONFLICT")
                expected = self._unsigned(scope, digest, nonce, expires_ms)
                payload_sha = _sha(encode_unsigned_availability_payload(_unsigned_raw(expected)))
                connection.execute(
                    f"INSERT INTO {_CHALLENGE_TABLE} "
                    "(nonce_digest,revision_digest,approval_id,capability_id,worker_key_id,"
                    "executor_id,worker_public_key_hex,approval_scope_sha256,"
                    "capability_receipt_sha256,expected_payload_sha256,issued_at_unix_ms,"
                    "expires_unix_ms) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)",
                    (nonce_digest, digest, request.approval_id,
                     request.capability_id, request.worker_key_id, request.executor_id,
                     scope.public_key_hex, scope.approval_scope_sha256,
                     scope.capability.operator_receipt_sha256, payload_sha, now_ms, expires_ms),
                )
                return expected
        except sqlite3.IntegrityError as error:
            raise _error(409, "CHALLENGE_CONFLICT") from error

    @staticmethod
    def _check_challenge(
        challenge: Row | None, expected: PreparedDirectorAvailabilityUnsigned,
        scope: _CurrentScope, now_ms: int,
    ) -> None:
        if (
            challenge is None or challenge["consumed_at_unix_ms"] is not None
            or challenge["revision_digest"] != expected.revision_digest
            or challenge["approval_id"] != expected.approval_id
            or challenge["capability_id"] != expected.capability_id
            or challenge["worker_key_id"] != expected.worker_key_id
            or challenge["executor_id"] != expected.executor_id
            or challenge["worker_public_key_hex"] != scope.public_key_hex
            or challenge["approval_scope_sha256"] != scope.approval_scope_sha256
            or challenge["capability_receipt_sha256"] != scope.capability.operator_receipt_sha256
            or not challenge["issued_at_unix_ms"] <= now_ms < challenge["expires_unix_ms"]
            or challenge["expires_unix_ms"] != expected.expires_unix_ms
            or challenge["expected_payload_sha256"] != _sha(
                encode_unsigned_availability_payload(_unsigned_raw(expected))
            )
        ):
            raise _error(409, "CHALLENGE_SCOPE_OR_EXPIRY_INVALID")

    @staticmethod
    def _safe_payload(
        digest: str, approval_id: str, capability_id: str, witness_sha: str,
        revision: PreparedProjectRevision,
    ) -> dict[str, object]:
        return {
            "revision_digest": digest, "approval_id": approval_id,
            "capability_id": capability_id, "accepted_witness_sha256": witness_sha,
            "shot_count": len(revision.shots), "planned_frames": revision.planned_frames,
        }

    def submit_witness(self, digest: str, raw: bytes) -> PreparedDirectorSubmissionReceipt:
        try:
            witness = parse_availability_witness(raw)
            envelope = _envelope(witness)
            witness_sha = _sha(envelope)
        except ValueError as error:
            raise _error(422, "WITNESS_INVALID") from error
        self.authority._match_digest(digest, witness.revision_digest)
        nonce_digest = _sha(witness.nonce.encode("ascii"))
        try:
            with self.database.transaction() as connection:
                prior = self._submission_row(connection, digest)
                if prior is not None:
                    if (
                        prior["accepted_witness_sha256"] != witness_sha
                        or type(prior["accepted_witness_json"]) is not str
                        or prior["accepted_witness_json"].encode("utf-8") != envelope
                    ):
                        raise _error(409, "PROJECT_ALREADY_SUBMITTED")
                    # Historical exact replay never manufactures a new availability grant.
                    return self._history(connection, digest, prior)
                scope = self._active_scope(
                    connection, digest, witness.approval_id, witness.capability_id,
                    witness.worker_key_id, witness.executor_id,
                )
                challenge = connection.execute(
                    f"SELECT * FROM {_CHALLENGE_TABLE} WHERE nonce_digest=?", (nonce_digest,),
                ).fetchone()
                expected = self._unsigned(scope, digest, witness.nonce, witness.expires_unix_ms)
                now_ms = _unix_ms(datetime.now(UTC))
                self._check_challenge(challenge, expected, scope, now_ms)
                if _nonce_in_other_purpose(connection, nonce_digest, _CHALLENGE_TABLE):
                    raise _error(409, "AVAILABILITY_NONCE_CONFLICT")
                try:
                    verify_availability_witness(
                        raw, _unsigned_raw(expected), bytes.fromhex(scope.public_key_hex), now_ms,
                    )
                except ValueError as error:
                    raise _error(403, "WITNESS_VERIFICATION_FAILED") from error
                self._reject_duplicate_shots(connection, scope.revision)
                # Re-read current external owner registry and exact active paired capability
                # immediately before accepting the intent, under the same DB transaction.
                confirmed = self._active_scope(
                    connection, digest, witness.approval_id, witness.capability_id,
                    witness.worker_key_id, witness.executor_id,
                )
                actual_now = confirmed.now
                now_ms = _unix_ms(actual_now)
                fresh_expected = self._unsigned(
                    confirmed, digest, witness.nonce, witness.expires_unix_ms,
                )
                self._check_challenge(challenge, fresh_expected, confirmed, now_ms)
                if _unsigned_raw(fresh_expected) != _unsigned_raw(expected):
                    raise _error(409, "CHALLENGE_SCOPE_CHANGED")
                return self._accept(
                    connection, digest, witness, confirmed, envelope, witness_sha,
                    nonce_digest,
                )
        except sqlite3.IntegrityError as error:
            # One failure rolls back nonce, task, shot bindings and existing Outbox together.
            raise _error(409, "SUBMISSION_CONFLICT") from error

    def _accept(
        self, connection: Connection, digest: str, witness: PreparedDirectorAvailabilityWitness,
        scope: _CurrentScope, envelope: bytes, witness_sha: str, nonce_digest: str,
    ) -> PreparedDirectorSubmissionReceipt:
        # Record actual consumption immediately before creating any queue facts.
        # The same transaction rolls this back if any subsequent write fails.
        actual_now = datetime.now(UTC)
        now_ms = _unix_ms(actual_now)
        changed = connection.execute(
            f"UPDATE {_CHALLENGE_TABLE} SET consumed_at_unix_ms=?,accepted_witness_sha256=? "
            "WHERE nonce_digest=? AND consumed_at_unix_ms IS NULL "
            "AND issued_at_unix_ms<=? AND expires_unix_ms>?",
            (now_ms, witness_sha, nonce_digest, now_ms, now_ms),
        )
        if changed.rowcount != 1:
            raise _error(409, "CHALLENGE_ALREADY_CONSUMED_OR_EXPIRED")
        task_id = str(uuid4())
        issued_shots = tuple(
            PreparedDirectorShotReceipt(
                shot_task_id=str(uuid4()), shot_id=shot.shot_id, ordinal=shot.ordinal,
                request_id=shot.recipe.request_id, recipe_sha256=shot.recipe.recipe_sha256,
                dispatcher_fingerprint=shot.recipe.dispatcher_fingerprint, state="PENDING",
            )
            for shot in scope.revision.shots
        )
        mapping_sha = _mapping_digest(
            digest, witness.approval_id, witness.capability_id, task_id, issued_shots,
        )
        payload = self._safe_payload(
            digest, witness.approval_id, witness.capability_id, witness_sha, scope.revision,
        )
        now = actual_now.isoformat()
        # Only this dedicated service may create the reserved type after verified current proof.
        connection.execute(
            "INSERT INTO tasks(task_id,task_type,status,priority,resource_tag,payload_json,"
            "cloud_policy,attempt_count,max_attempts,timeout_seconds,created_at,updated_at) "
            "VALUES (?,?,?,?,?,?,?,?,?,?,?,?)",
            (task_id, PREPARED_PROJECT_TASK_TYPE, TaskStatus.QUEUED.value, 100,
             "prepared-director", _canonical(payload).decode("utf-8"), CloudPolicy.LOCAL_ONLY.value,
             0, 1, 86400, now, now),
        )
        connection.execute(
            f"INSERT INTO {_SUBMISSION_TABLE} (revision_digest,approval_id,capability_id,task_id,"
            "accepted_nonce_digest,accepted_witness_sha256,shot_mapping_sha256,"
            "accepted_witness_json,submitted_at_unix_ms) VALUES (?,?,?,?,?,?,?,?,?)",
            (digest, witness.approval_id, witness.capability_id, task_id, nonce_digest,
             witness_sha, mapping_sha, envelope.decode("utf-8"), now_ms),
        )
        for shot in issued_shots:
            connection.execute(
                f"INSERT INTO {_SHOT_TABLE} (shot_task_id,project_task_id,shot_id,ordinal,"
                "request_id,recipe_sha256,dispatcher_fingerprint,state) VALUES (?,?,?,?,?,?,?,?)",
                (shot.shot_task_id, task_id, shot.shot_id, shot.ordinal, shot.request_id,
                 shot.recipe_sha256, shot.dispatcher_fingerprint, shot.state),
            )
        reason = "prepared_director_reviewed_submission"
        self.queue._insert_event(
            connection, task_id=task_id, from_status=None, to_status=TaskStatus.QUEUED,
            reason=reason, trace_id=None, created_at=actual_now,
        )
        row = connection.execute("SELECT * FROM tasks WHERE task_id=?", (task_id,)).fetchone()
        assert row is not None
        self.queue._append_task_update(
            connection, record=self.queue._row_to_record(row), reason=reason,
            trace_id=None, created_at=actual_now,
        )
        accepted = self._submission_row(connection, digest)
        assert accepted is not None
        receipt = self._history(connection, digest, accepted)
        # Final current-authority check occurs inside the same transaction.
        # A changed grant after proof aborts all new facts, not a fresh held submission.
        if receipt.state != "SUBMITTED_AWAITING_CLAIM":
            raise _error(409, "SCOPE_CHANGED_BEFORE_COMMIT")
        return receipt

    @staticmethod
    def _submission_row(connection: Connection, digest: str) -> Row | None:
        return connection.execute(
            f"SELECT * FROM {_SUBMISSION_TABLE} WHERE revision_digest=?", (digest,),
        ).fetchone()

    def _hold_reason(
        self, connection: Connection, revision: PreparedProjectRevision,
        witness: PreparedDirectorAvailabilityWitness, challenge: Row,
    ) -> str | None:
        approval = self.authority._latest(connection, witness.revision_digest)
        if approval is None or approval["approval_id"] != witness.approval_id:
            return "OWNER_SCOPE_UNAVAILABLE"
        state = self.authority._state(
            self.authority.current_registry(), revision, approval, datetime.now(UTC),
        )
        if state != "OWNER_APPROVED_AWAITING_PRODUCER":
            return state
        if _scope_digest(approval) != witness.approval_scope_sha256:
            return "OWNER_SCOPE_UNAVAILABLE"
        try:
            cap = self.capabilities.require_active_locked(
                connection, capability_id=witness.capability_id,
                worker_key_id=witness.worker_key_id, executor_id=witness.executor_id,
                build_sha256=witness.build_sha256,
                renderer_contract_sha256=witness.renderer_contract_sha256,
                runtime_manifest_sha256=witness.runtime_manifest_sha256,
            )
            if cap.operator_receipt_sha256 != challenge["capability_receipt_sha256"]:
                return "PRODUCER_CAPABILITY_UNAVAILABLE"
        except ValueError:
            return "PRODUCER_CAPABILITY_UNAVAILABLE"
        return None

    def _historical_witness(
        self, connection: Connection, row: Row, revision: PreparedProjectRevision,
    ) -> tuple[PreparedDirectorAvailabilityWitness, Row]:
        raw = row["accepted_witness_json"].encode("utf-8")
        witness = parse_availability_witness(raw)
        nonce_digest = _sha(witness.nonce.encode("ascii"))
        challenge = connection.execute(
            f"SELECT * FROM {_CHALLENGE_TABLE} WHERE nonce_digest=?", (nonce_digest,),
        ).fetchone()
        if (
            _envelope(witness) != raw or _sha(raw) != row["accepted_witness_sha256"]
            or witness.revision_digest != row["revision_digest"]
            or witness.approval_id != row["approval_id"]
            or witness.capability_id != row["capability_id"]
            or canonical_project_bytes(witness.revision) != canonical_project_bytes(revision)
            or nonce_digest != row["accepted_nonce_digest"] or challenge is None
            or _nonce_in_other_purpose(connection, nonce_digest, _CHALLENGE_TABLE)
            or challenge["revision_digest"] != witness.revision_digest
            or challenge["approval_id"] != witness.approval_id
            or challenge["capability_id"] != witness.capability_id
            or challenge["worker_key_id"] != witness.worker_key_id
            or challenge["executor_id"] != witness.executor_id
            or challenge["approval_scope_sha256"] != witness.approval_scope_sha256
            or challenge["expires_unix_ms"] != witness.expires_unix_ms
            or challenge["accepted_witness_sha256"] != row["accepted_witness_sha256"]
            or challenge["consumed_at_unix_ms"] != row["submitted_at_unix_ms"]
            or not challenge["issued_at_unix_ms"] <= row["submitted_at_unix_ms"]
            < challenge["expires_unix_ms"]
            or challenge["expected_payload_sha256"] != _sha(encode_signed_availability_payload(raw))
        ):
            raise ValueError("stored accepted proof mismatch")
        # Verify historical signature at the *recorded actual acceptance time*.
        # This is evidence of the past, never refreshed authority or a live claim.
        verify_availability_witness(
            raw, _unsigned_raw(witness), bytes.fromhex(challenge["worker_public_key_hex"]),
            row["submitted_at_unix_ms"],
        )
        return witness, challenge

    def _history(
        self, connection: Connection, digest: str, row: Row,
    ) -> PreparedDirectorSubmissionReceipt:
        return self._history_with_claim(connection, digest, row)[0]

    def _history_with_claim(
        self, connection: Connection, digest: str, row: Row,
    ) -> tuple[
        PreparedDirectorSubmissionReceipt, PreparedDirectorClaimReceipt | None,
        PreparedDirectorReservationReceipt | None, PreparedDirectorTerminalReceipt | None,
        tuple[PreparedDirectorContinuationReceipt, ...], tuple[ShotExecution, ...],
    ]:
        # Import lazily: the claim path reuses this exact historical submission boundary.
        from .prepared_director_claim import _from_ms, read_claim_history_locked
        from .prepared_director_continuation import (
            current_chain_projection,
            verify_recovery_terminal_linkage,
        )
        from .prepared_director_reservation import read_execution_history_locked
        from .prepared_director_terminal import _COMPLETE_REASON

        try:
            revision = self.authority._load(connection, digest)
            witness, challenge = self._historical_witness(connection, row, revision)
            task = connection.execute(
                "SELECT * FROM tasks WHERE task_id=?", (row["task_id"],),
            ).fetchone()
            if (
                task is None or task["task_type"] != PREPARED_PROJECT_TASK_TYPE
                or task["cloud_policy"] != CloudPolicy.LOCAL_ONLY.value
                or task["payload_json"].encode("utf-8") != _canonical(self._safe_payload(
                    digest, witness.approval_id, witness.capability_id,
                    row["accepted_witness_sha256"], revision,
                ))
            ):
                raise ValueError("stored task mismatch")
            stored_shots = connection.execute(
                f"SELECT * FROM {_SHOT_TABLE} WHERE project_task_id=? ORDER BY ordinal",
                (row["task_id"],),
            ).fetchall()
            if len(stored_shots) != len(revision.shots):
                raise ValueError("stored shot coverage mismatch")
            shots = []
            for stored, shot in zip(stored_shots, revision.shots, strict=True):
                recipe = shot.recipe
                if (
                    stored["state"] != "PENDING"
                    or stored["shot_id"] != shot.shot_id or stored["ordinal"] != shot.ordinal
                    or stored["request_id"] != recipe.request_id
                    or stored["recipe_sha256"] != recipe.recipe_sha256
                    or stored["dispatcher_fingerprint"] != recipe.dispatcher_fingerprint
                ):
                    raise ValueError("stored shot mismatch")
                shots.append(PreparedDirectorShotReceipt(
                    shot_task_id=stored["shot_task_id"], shot_id=stored["shot_id"],
                    ordinal=stored["ordinal"], request_id=stored["request_id"],
                    recipe_sha256=stored["recipe_sha256"],
                    dispatcher_fingerprint=stored["dispatcher_fingerprint"], state=stored["state"],
                ))
            observed_shots = tuple(shots)
            if _mapping_digest(
                digest, witness.approval_id, witness.capability_id, row["task_id"],
                observed_shots,
            ) != row["shot_mapping_sha256"]:
                raise ValueError("stored issued shot mapping mismatch")
            hold = self._hold_reason(connection, revision, witness, challenge)
            claimed, chain = read_claim_history_locked(
                connection, row, witness, challenge, task, observed_shots, hold,
            )
            execution = read_execution_history_locked(
                connection, row, witness, challenge, claimed, chain,
            )
            verify_recovery_terminal_linkage(chain, execution)
            reservation = execution[-1].reservation if execution else None
            terminal = execution[-1].terminal if execution else None
            if reservation is not None:
                assert claimed is not None
                states = {}
                for entry in execution:
                    state = entry.reservation.state
                    if entry.terminal is not None:
                        state = ("SUCCEEDED" if entry.terminal.outcome == "succeeded"
                                 else "KNOWN_FAILURE")
                    states[entry.reservation.shot_task_id] = state
                observed_shots = tuple(
                    shot.model_copy(update={"state": states[shot.shot_task_id]})
                    if shot.shot_task_id in states else shot for shot in observed_shots
                )
                project_hold = (claimed.hold_reason if reservation.hold_reason
                                == "RESERVATION_POST_CUTOFF_EXPIRED" else reservation.hold_reason)
                claim_state = "CLAIMED_SHOT_TERMINAL" if terminal else "CLAIMED_SHOT_RESERVED"
                if terminal is not None and terminal.outcome == "known_failure" and (
                    reservation.shot_attempt == 2
                ):
                    if any(entry.accepted_at_unix_ms > terminal.settled_at_unix_ms
                           for entry in chain):
                        raise ValueError("stored continuation after retry exhaustion")
                    project_hold = "SHOT_RETRY_EXHAUSTED"
                claimed = claimed.model_copy(update={
                    "state": "CLAIMED_HELD" if project_hold is not None else claim_state,
                    "hold_reason": project_hold,
                })
            # The existing queue may be marked complete only when every issued
            # stable shot has positively verified success. Validate the exact
            # completion instant and immutable state event on every history read.
            completed = all(shot.state == "SUCCEEDED" for shot in observed_shots)
            completion_events = connection.execute(
                "SELECT * FROM task_events WHERE task_id=? AND to_status=?",
                (row["task_id"], TaskStatus.COMPLETED.value),
            ).fetchall()
            if completed:
                if claimed is None or terminal is None or terminal.outcome != "succeeded":
                    raise ValueError("complete project lacks verified final terminal")
                finished_at = _from_ms(terminal.settled_at_unix_ms).isoformat()
                if (
                    task["status"] != TaskStatus.COMPLETED.value
                    or task["finished_at"] != finished_at or len(completion_events) != 1
                    or completion_events[0]["reason"] != _COMPLETE_REASON
                    or completion_events[0]["from_status"] != TaskStatus.RUNNING.value
                    or completion_events[0]["created_at"] != finished_at
                    or any(entry.accepted_at_unix_ms > terminal.settled_at_unix_ms
                           for entry in chain)
                ):
                    raise ValueError("stored project completion mismatch")
                claimed = claimed.model_copy(update={
                    "state": "SHOTS_SUCCEEDED_AWAITING_EDITORIAL_QA", "hold_reason": None,
                })
            elif task["status"] == TaskStatus.COMPLETED.value or completion_events:
                raise ValueError("project completion lacks all selected successful shots")
            receipt = PreparedDirectorSubmissionReceipt(
                revision_digest=digest, approval_id=witness.approval_id,
                capability_id=witness.capability_id, task_id=row["task_id"],
                accepted_witness_sha256=row["accepted_witness_sha256"],
                shot_mapping_sha256=row["shot_mapping_sha256"],
                state=(claimed.state if claimed is not None else
                       "SUBMITTED_HELD" if hold is not None else "SUBMITTED_AWAITING_CLAIM"),
                hold_reason=claimed.hold_reason if claimed is not None else hold,
                shots=observed_shots,
            )
            return receipt, claimed, reservation, terminal, current_chain_projection(
                chain, "PROJECT_COMPLETED" if completed else (
                    claimed.hold_reason if claimed is not None else hold
                ),
            ), execution
        except (ValueError, TypeError, KeyError, AttributeError) as error:
            raise _error(409, "SUBMISSION_HISTORY_INVALID") from error

    def history_optional(self, digest: str) -> PreparedDirectorSubmissionReceipt | None:
        with self.database.transaction() as connection:
            # Strict persisted revision identity even for history.
            self.authority._load(connection, digest)
            row = self._submission_row(connection, digest)
            return self._history(connection, digest, row) if row is not None else None

    def history(self, digest: str) -> PreparedDirectorSubmissionReceipt:
        receipt = self.history_optional(digest)
        if receipt is None:
            raise _error(404, "SUBMISSION_NOT_FOUND")
        return receipt
