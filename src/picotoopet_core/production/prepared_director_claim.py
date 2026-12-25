"""Exact project claim/lease under existing Core authority; no renderer reservation."""

from __future__ import annotations

import json
import secrets
import sqlite3
from datetime import UTC, datetime, timedelta
from sqlite3 import Connection, Row
from typing import TYPE_CHECKING, Literal
from uuid import uuid4

from pydantic import BaseModel, ConfigDict, Field, StrictInt

from picotoopet_core.domain.enums import TaskStatus
from picotoopet_core.queue.protected_task_types import PREPARED_PROJECT_TASK_TYPE
from picotoopet_core.queue.state_machine import ensure_transition

from .prepared_director_availability import (
    CHALLENGE_TTL_MS,
    MAX_UNIX_MS,
    ExactUuid,
    ExecutorId,
    NonzeroSha256,
    PreparedDirectorAvailabilityUnsigned,
    WorkerKeyId,
    _strict_object,
)
from .prepared_director_claim_codec import (
    CLAIM_SCHEMA,
    MAX_CLAIM_BYTES,
    PreparedDirectorClaimShot,
    PreparedDirectorClaimUnsigned,
    PreparedDirectorClaimWitness,
    encode_signed_claim_payload,
    encode_unsigned_claim_payload,
    parse_claim_witness,
    verify_claim_witness,
)
from .prepared_director_submission import (
    PreparedDirectorShotReceipt,
    PreparedDirectorSubmissionReceipt,
    PreparedDirectorSubmissionService,
    _canonical,
    _CurrentScope,
    _error,
    _nonce_in_other_purpose,
    _sha,
    _unix_ms,
)
from .prepared_project_models import MAX_SHOTS

if TYPE_CHECKING:
    from .prepared_director_continuation import PreparedDirectorContinuationReceipt


_CHALLENGES = "prepared_director_claim_challenges"
_CLAIMS = "prepared_director_project_claims"
_LEASE_TTL_MS = 120_000
_CLAIM_REASON = "prepared_director_claimed_awaiting_reservation"


def _utc_now() -> datetime:
    return datetime.now(UTC)


def _from_ms(value: int) -> datetime:
    return datetime(1970, 1, 1, tzinfo=UTC) + timedelta(milliseconds=value)


class _GraphPin(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    shot_task_id: ExactUuid
    graph_sha256: NonzeroSha256


class PreparedDirectorClaimRequest(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    revision_digest: NonzeroSha256
    project_task_id: ExactUuid
    approval_id: ExactUuid
    capability_id: ExactUuid
    worker_key_id: WorkerKeyId
    executor_id: ExecutorId
    accepted_witness_sha256: NonzeroSha256
    shot_mapping_sha256: NonzeroSha256
    graphs: tuple[_GraphPin, ...] = Field(min_length=1, max_length=MAX_SHOTS)


class _LeaseIdentity(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    project_task_id: ExactUuid
    revision_digest: NonzeroSha256
    approval_id: ExactUuid
    approval_scope_sha256: NonzeroSha256
    capability_id: ExactUuid
    worker_key_id: WorkerKeyId
    executor_id: ExecutorId
    accepted_witness_sha256: NonzeroSha256
    shot_mapping_sha256: NonzeroSha256
    claim_witness_sha256: NonzeroSha256
    lease_id: ExactUuid
    attempt_id: ExactUuid
    lease_token_sha256: NonzeroSha256
    claimed_at_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)
    lease_expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)


class PreparedDirectorClaimReceipt(_LeaseIdentity):
    lease_receipt_sha256: NonzeroSha256
    shots: tuple[PreparedDirectorClaimShot, ...]
    state: Literal[
        "CLAIMED_AWAITING_RESERVATION", "CLAIMED_SHOT_RESERVED",
        "CLAIMED_SHOT_TERMINAL", "CLAIMED_HELD", "SHOTS_SUCCEEDED_AWAITING_EDITORIAL_QA",
    ]
    hold_reason: str | None
    can_reserve: Literal[False] = False
    can_publish: Literal[False] = False


class FreshPreparedDirectorClaimReceipt(PreparedDirectorClaimReceipt):
    """Returned only by the transaction that issues the token; never persisted."""

    lease_token: NonzeroSha256


def _envelope(witness: PreparedDirectorClaimWitness) -> bytes:
    return _canonical(witness.model_dump(mode="json", by_alias=True))


def _unsigned_raw(value: PreparedDirectorClaimUnsigned) -> bytes:
    return _canonical(value.model_dump(mode="json", by_alias=True, exclude={"signature"}))


def _graph_json(graphs: tuple[_GraphPin, ...]) -> str:
    return _canonical([pin.model_dump(mode="json") for pin in graphs]).decode("utf-8")


def _expected(
    availability: PreparedDirectorAvailabilityUnsigned, submission: Row,
    shots: tuple[PreparedDirectorShotReceipt, ...], graphs: tuple[_GraphPin, ...],
    nonce: str, expires_ms: int,
) -> PreparedDirectorClaimUnsigned:
    if len(shots) != len(graphs) or any(
        shot.shot_task_id != graph.shot_task_id
        for shot, graph in zip(shots, graphs, strict=True)
    ):
        raise ValueError("claim graph mapping mismatch")
    # All authority facts come from the sealed accepted availability proof,
    # not from request-supplied pins. The latter are checked against issued IDs.
    context = availability.model_dump(
        mode="json", by_alias=True, exclude={"revision", "signature", "schema",
                                             "nonce", "expires_unix_ms"},
    )
    return PreparedDirectorClaimUnsigned.model_validate({
        **context, "schema": CLAIM_SCHEMA, "nonce": nonce, "expires_unix_ms": expires_ms,
        "project_task_id": submission["task_id"],
        "accepted_witness_sha256": submission["accepted_witness_sha256"],
        "shot_mapping_sha256": submission["shot_mapping_sha256"],
        "shots": [{**shot.model_dump(mode="json", exclude={"state"}),
                   "graph_sha256": graph.graph_sha256}
                  for shot, graph in zip(shots, graphs, strict=True)],
    })


def _stored_expected(
    connection: Connection, submission: Row,
    availability: PreparedDirectorAvailabilityUnsigned, availability_challenge: Row,
    shots: tuple[PreparedDirectorShotReceipt, ...], challenge: Row,
    witness: PreparedDirectorClaimWitness,
) -> PreparedDirectorClaimUnsigned:
    graphs = tuple(_GraphPin.model_validate(pin) for pin in json.loads(challenge["graphs_json"]))
    expected = _expected(availability, submission, shots, graphs, witness.nonce,
                         challenge["expires_unix_ms"])
    if (
        challenge["nonce_digest"] != _sha(witness.nonce.encode("ascii"))
        or challenge["project_task_id"] != expected.project_task_id
        or challenge["revision_digest"] != expected.revision_digest
        or challenge["approval_id"] != expected.approval_id
        or challenge["capability_id"] != expected.capability_id
        or challenge["worker_key_id"] != expected.worker_key_id
        or challenge["executor_id"] != expected.executor_id
        or challenge["worker_public_key_hex"] != availability_challenge["worker_public_key_hex"]
        or challenge["approval_scope_sha256"] != expected.approval_scope_sha256
        or challenge["capability_receipt_sha256"] != availability_challenge[
            "capability_receipt_sha256"
        ]
        or challenge["accepted_availability_sha256"] != expected.accepted_witness_sha256
        or challenge["shot_mapping_sha256"] != expected.shot_mapping_sha256
        or challenge["graphs_json"] != _graph_json(graphs)
        or challenge["expires_unix_ms"] != witness.expires_unix_ms
        or _unsigned_raw(expected) != _unsigned_raw(witness)
        or challenge["expected_payload_sha256"] != _sha(
            encode_unsigned_claim_payload(_unsigned_raw(expected))
        )
        or _nonce_in_other_purpose(connection, challenge["nonce_digest"], _CHALLENGES)
    ):
        raise ValueError("stored claim challenge mismatch")
    return expected


def _identity(witness: PreparedDirectorClaimWitness, row: Row | dict) -> _LeaseIdentity:
    return _LeaseIdentity.model_validate({
        **{name: getattr(witness, name) for name in (
            "project_task_id", "revision_digest", "approval_id", "approval_scope_sha256",
            "capability_id", "worker_key_id", "executor_id", "accepted_witness_sha256",
            "shot_mapping_sha256",
        )},
        **{name: row[name] for name in (
            "claim_witness_sha256", "lease_id", "attempt_id", "lease_token_sha256",
            "claimed_at_unix_ms", "lease_expires_unix_ms",
        )},
    })


def _lease_sha(identity: _LeaseIdentity) -> str:
    return _sha(_canonical({
        "schema": "picotoopet.prepared-director-project-lease/1",
        **identity.model_dump(mode="json"),
    }))


def read_claim_history_locked(
    connection: Connection, submission: Row,
    availability: PreparedDirectorAvailabilityUnsigned, availability_challenge: Row,
    task: Row, shots: tuple[PreparedDirectorShotReceipt, ...], hold: str | None,
) -> tuple[PreparedDirectorClaimReceipt | None, tuple[PreparedDirectorContinuationReceipt, ...]]:
    """Validate existing queue and immutable signed history, not a fresh lease grant."""
    from .prepared_director_continuation import effective_lease, read_continuation_chain_locked
    row = connection.execute(
        f"SELECT * FROM {_CLAIMS} WHERE project_task_id=?", (submission["task_id"],),
    ).fetchone()
    attempts = connection.execute(
        "SELECT * FROM task_attempts WHERE task_id=?", (submission["task_id"],),
    ).fetchall()
    if row is None:
        if (
            task["status"] != TaskStatus.QUEUED.value or task["attempt_count"] != 0
            or task["lease_owner"] is not None or task["lease_expires_at"] is not None
            or attempts
        ):
            raise ValueError("unclaimed task has lease facts")
        return None, ()
    raw = row["claim_witness_json"].encode("utf-8")
    witness = parse_claim_witness(raw)
    challenge = connection.execute(
        f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?", (row["accepted_nonce_digest"],),
    ).fetchone()
    if challenge is None:
        raise ValueError("stored claim challenge missing")
    expected = _stored_expected(connection, submission, availability, availability_challenge,
                                shots, challenge, witness)
    if (
        _envelope(witness) != raw or _sha(raw) != row["claim_witness_sha256"]
        or challenge["accepted_witness_sha256"] != row["claim_witness_sha256"]
        or challenge["consumed_at_unix_ms"] != row["claimed_at_unix_ms"]
        or not challenge["issued_at_unix_ms"] <= row["claimed_at_unix_ms"]
        < challenge["expires_unix_ms"]
        or challenge["expected_payload_sha256"] != _sha(encode_signed_claim_payload(raw))
    ):
        raise ValueError("stored claim proof mismatch")
    verify_claim_witness(raw, _unsigned_raw(expected),
                         bytes.fromhex(challenge["worker_public_key_hex"]),
                         row["claimed_at_unix_ms"])
    identity = _identity(witness, row)
    claimed = _from_ms(identity.claimed_at_unix_ms)
    chain = read_continuation_chain_locked(
        connection, availability, availability_challenge, identity, row["lease_receipt_sha256"],
    )
    effective = effective_lease(identity, row["lease_receipt_sha256"], chain)
    expires = _from_ms(effective.expires_ms)
    completed = task["status"] == TaskStatus.COMPLETED.value
    if (
        completed and (
            task["lease_owner"] is not None or task["lease_expires_at"] is not None
            or task["finished_at"] is None or task["updated_at"] != task["finished_at"]
        )
        or not completed and (
            task["status"] != TaskStatus.RUNNING.value
            or task["lease_owner"] != witness.executor_id
            or task["lease_expires_at"] != expires.isoformat()
            or task["updated_at"] != _from_ms(effective.accepted_ms).isoformat()
            or task["finished_at"] is not None
        )
    ):
        raise ValueError("stored project queue status mismatch")
    if (
        not 0 < identity.lease_expires_unix_ms - identity.claimed_at_unix_ms <= _LEASE_TTL_MS
        or identity.claimed_at_unix_ms < submission["submitted_at_unix_ms"]
        or identity.lease_id == identity.attempt_id
        or _lease_sha(identity) != row["lease_receipt_sha256"]
        or task["attempt_count"] != 1
        or task["started_at"] != claimed.isoformat() or len(attempts) != 1
    ):
        raise ValueError("stored project lease mismatch")
    attempt = attempts[0]
    if (
        attempt["attempt_id"] != identity.attempt_id or attempt["attempt_number"] != 1
        or attempt["worker_id"] != witness.executor_id
        or attempt["status"] != task["status"]
        or attempt["started_at"] != claimed.isoformat()
        or attempt["finished_at"] != task["finished_at"]
    ):
        raise ValueError("stored project attempt mismatch")
    events = connection.execute(
        "SELECT * FROM task_events WHERE task_id=? AND reason=?",
        (identity.project_task_id, _CLAIM_REASON),
    ).fetchall()
    if (
        len(events) != 1 or events[0]["from_status"] != TaskStatus.QUEUED.value
        or events[0]["to_status"] != TaskStatus.RUNNING.value
        or events[0]["created_at"] != claimed.isoformat()
    ):
        raise ValueError("stored project claim event mismatch")
    if hold is None:
        observed_now = _utc_now()
        if observed_now < _from_ms(effective.accepted_ms):
            hold = "LEASE_CLOCK_REGRESSION"
        elif observed_now >= expires:
            hold = "LEASE_EXPIRED"
    return PreparedDirectorClaimReceipt(
        **identity.model_dump(), lease_receipt_sha256=row["lease_receipt_sha256"],
        shots=witness.shots, state="CLAIMED_HELD" if hold else "CLAIMED_AWAITING_RESERVATION",
        hold_reason=hold,
    ), chain


class PreparedDirectorClaimService:
    """No generic task or runtime authority: one exact historical lease and graph binding."""

    def __init__(self, submission: PreparedDirectorSubmissionService) -> None:
        self.submission = submission
        self.database = submission.database
        self.queue = submission.queue

    def _read(
        self, connection: Connection, digest: str,
    ) -> tuple[Row, PreparedDirectorSubmissionReceipt, PreparedDirectorClaimReceipt | None]:
        self.submission.authority._load(connection, digest)
        row = self.submission._submission_row(connection, digest)
        if row is None:
            raise _error(404, "SUBMISSION_NOT_FOUND")
        observed, claimed, _, _, _, _ = self.submission._history_with_claim(connection, digest, row)
        return row, observed, claimed

    def _active(
        self, connection: Connection, row: Row, observed: PreparedDirectorSubmissionReceipt,
        request: PreparedDirectorClaimRequest | PreparedDirectorClaimWitness,
    ) -> tuple[_CurrentScope, PreparedDirectorAvailabilityUnsigned, Row]:
        if observed.state != "SUBMITTED_AWAITING_CLAIM":
            raise _error(409, "SUBMISSION_NOT_AWAITING_CLAIM")
        if (
            request.project_task_id != row["task_id"]
            or request.revision_digest != row["revision_digest"]
            or request.approval_id != row["approval_id"]
            or request.capability_id != row["capability_id"]
            or request.accepted_witness_sha256 != row["accepted_witness_sha256"]
            or request.shot_mapping_sha256 != row["shot_mapping_sha256"]
        ):
            raise _error(409, "CLAIM_SUBMISSION_MISMATCH")
        scope = self.submission._active_scope(
            connection, request.revision_digest, request.approval_id, request.capability_id,
            request.worker_key_id, request.executor_id,
        )
        availability, challenge = self.submission._historical_witness(
            connection, row, scope.revision,
        )
        cap = scope.capability
        if (
            availability.approval_scope_sha256 != scope.approval_scope_sha256
            or availability.worker_key_id != request.worker_key_id
            or availability.executor_id != request.executor_id
            or availability.producer_profile != cap.producer_profile
            or availability.build_sha256 != cap.build_sha256
            or availability.renderer_contract_sha256 != cap.renderer_contract_sha256
            or availability.runtime_manifest_sha256 != cap.runtime_manifest_sha256
            or challenge["worker_public_key_hex"] != scope.public_key_hex
            or challenge["capability_receipt_sha256"] != cap.operator_receipt_sha256
        ):
            raise _error(409, "CLAIM_SCOPE_CHANGED")
        return scope, availability, challenge

    def issue(self, digest: str, raw: bytes) -> PreparedDirectorClaimUnsigned:
        try:
            request = PreparedDirectorClaimRequest.model_validate(
                _strict_object(raw, maximum_bytes=MAX_CLAIM_BYTES, require_revision_span=False)
            )
        except ValueError as error:
            raise _error(422, "CLAIM_REQUEST_INVALID") from error
        self.submission.authority._match_digest(digest, request.revision_digest)
        try:
            with self.database.transaction() as connection:
                row, observed, claimed = self._read(connection, digest)
                if claimed is not None:
                    raise _error(409, "PROJECT_ALREADY_CLAIMED")
                scope, availability, prior = self._active(connection, row, observed, request)
                now_ms = _unix_ms(scope.now)
                expires_ms = min(now_ms + CHALLENGE_TTL_MS,
                                 _unix_ms(datetime.fromisoformat(scope.approval["expires_at"])))
                if expires_ms <= now_ms:
                    raise _error(409, "APPROVAL_NOT_ACTIVE")
                if connection.execute(
                    f"SELECT 1 FROM {_CHALLENGES} WHERE project_task_id=? "
                    "AND consumed_at_unix_ms IS NULL AND expires_unix_ms>?",
                    (request.project_task_id, now_ms),
                ).fetchone() is not None:
                    raise _error(409, "CLAIM_CHALLENGE_ALREADY_ACTIVE")
                count = connection.execute(
                    f"SELECT COUNT(*) FROM {_CHALLENGES} WHERE capability_id=? "
                    "AND consumed_at_unix_ms IS NULL AND expires_unix_ms>?",
                    (request.capability_id, now_ms),
                ).fetchone()[0]
                if count >= 3:
                    raise _error(409, "CLAIM_CHALLENGE_RATE_LIMITED")
                nonce = secrets.token_hex(32)
                nonce_hash = _sha(nonce.encode("ascii"))
                if _nonce_in_other_purpose(connection, nonce_hash, _CHALLENGES):
                    raise _error(409, "CLAIM_NONCE_CONFLICT")
                expected = _expected(availability, row, observed.shots, request.graphs,
                                     nonce, expires_ms)
                payload_sha = _sha(encode_unsigned_claim_payload(_unsigned_raw(expected)))
                connection.execute(
                    f"INSERT INTO {_CHALLENGES} "
                    "(nonce_digest,project_task_id,revision_digest,approval_id,capability_id,"
                    "worker_key_id,executor_id,worker_public_key_hex,approval_scope_sha256,"
                    "capability_receipt_sha256,accepted_availability_sha256,shot_mapping_sha256,"
                    "graphs_json,expected_payload_sha256,issued_at_unix_ms,expires_unix_ms) "
                    "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    (nonce_hash, request.project_task_id, digest, request.approval_id,
                     request.capability_id, request.worker_key_id, request.executor_id,
                     scope.public_key_hex, scope.approval_scope_sha256,
                     prior["capability_receipt_sha256"], request.accepted_witness_sha256,
                     request.shot_mapping_sha256, _graph_json(request.graphs), payload_sha,
                     now_ms, expires_ms),
                )
                return expected
        except (ValueError, sqlite3.IntegrityError) as error:
            raise _error(409, "CLAIM_CHALLENGE_CONFLICT") from error

    def accept(
        self, digest: str, raw: bytes,
    ) -> PreparedDirectorClaimReceipt | FreshPreparedDirectorClaimReceipt:
        try:
            witness = parse_claim_witness(raw)
            envelope = _envelope(witness)
            witness_sha = _sha(envelope)
        except ValueError as error:
            raise _error(422, "CLAIM_WITNESS_INVALID") from error
        self.submission.authority._match_digest(digest, witness.revision_digest)
        nonce_hash = _sha(witness.nonce.encode("ascii"))
        try:
            with self.database.transaction() as connection:
                row, observed, claimed = self._read(connection, digest)
                if claimed is not None:
                    prior = connection.execute(
                        f"SELECT * FROM {_CLAIMS} WHERE project_task_id=?", (row["task_id"],),
                    ).fetchone()
                    if (
                        prior is None or prior["claim_witness_sha256"] != witness_sha
                        or prior["claim_witness_json"].encode("utf-8") != envelope
                    ):
                        raise _error(409, "PROJECT_ALREADY_CLAIMED")
                    return claimed
                scope, availability, prior = self._active(connection, row, observed, witness)
                challenge = connection.execute(
                    f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?", (nonce_hash,),
                ).fetchone()
                if challenge is None or challenge["consumed_at_unix_ms"] is not None:
                    raise _error(409, "CLAIM_NONCE_UNAVAILABLE")
                expected = _stored_expected(connection, row, availability, prior,
                                            observed.shots, challenge, witness)
                now_ms = _unix_ms(_utc_now())
                if not challenge["issued_at_unix_ms"] <= now_ms < challenge["expires_unix_ms"]:
                    raise _error(409, "CLAIM_NONCE_EXPIRED")
                try:
                    verify_claim_witness(raw, _unsigned_raw(expected),
                                         bytes.fromhex(scope.public_key_hex), now_ms)
                except ValueError as error:
                    raise _error(403, "CLAIM_WITNESS_VERIFICATION_FAILED") from error
                # Fresh current scope under the same transaction, before any new queue facts.
                scope, availability, prior = self._active(connection, row, observed, witness)
                expected = _stored_expected(connection, row, availability, prior,
                                            observed.shots, challenge, witness)
                return self._commit_claim(connection, row, scope, witness, envelope,
                                          witness_sha, nonce_hash, expected)
        except (ValueError, TypeError, KeyError, AttributeError, sqlite3.IntegrityError) as error:
            raise _error(409, "CLAIM_CONFLICT") from error

    def _commit_claim(
        self, connection: Connection, row: Row, scope: _CurrentScope,
        witness: PreparedDirectorClaimWitness, envelope: bytes, witness_sha: str,
        nonce_hash: str, expected: PreparedDirectorClaimUnsigned,
    ) -> FreshPreparedDirectorClaimReceipt:
        verification_ms = _unix_ms(_utc_now())
        verify_claim_witness(envelope, _unsigned_raw(expected),
                             bytes.fromhex(scope.public_key_hex), verification_ms)
        # Verification may cross the expiry boundary. The time recorded for
        # consumption and lease is a fresh measurement after successful verification.
        now_ms = _unix_ms(_utc_now())
        if (
            now_ms < verification_ms
            or not 0 < expected.expires_unix_ms - now_ms <= CHALLENGE_TTL_MS
        ):
            raise _error(409, "CLAIM_NONCE_EXPIRED_OR_CLOCK_REGRESSED")
        lease_end = min(now_ms + _LEASE_TTL_MS,
                        _unix_ms(datetime.fromisoformat(scope.approval["expires_at"])))
        if lease_end <= now_ms:
            raise _error(409, "APPROVAL_NOT_ACTIVE")
        changed = connection.execute(
            f"UPDATE {_CHALLENGES} SET consumed_at_unix_ms=?,accepted_witness_sha256=? "
            "WHERE nonce_digest=? AND consumed_at_unix_ms IS NULL "
            "AND issued_at_unix_ms<=? AND expires_unix_ms>?",
            (now_ms, witness_sha, nonce_hash, now_ms, now_ms),
        )
        if changed.rowcount != 1:
            raise _error(409, "CLAIM_NONCE_ALREADY_CONSUMED_OR_EXPIRED")
        token = secrets.token_hex(32)
        facts = {
            "claim_witness_sha256": witness_sha, "lease_id": str(uuid4()),
            "attempt_id": str(uuid4()), "lease_token_sha256": _sha(token.encode("ascii")),
            "claimed_at_unix_ms": now_ms, "lease_expires_unix_ms": lease_end,
        }
        identity = _identity(witness, facts)
        task_id = row["task_id"]
        now = _from_ms(now_ms)
        expiry = _from_ms(lease_end)
        ensure_transition(TaskStatus.QUEUED, TaskStatus.RUNNING)
        updated = connection.execute(
            "UPDATE tasks SET status=?,attempt_count=1,lease_owner=?,lease_expires_at=?,"
            "started_at=?,updated_at=? WHERE task_id=? AND task_type=? AND status=? "
            "AND attempt_count=0 AND lease_owner IS NULL AND lease_expires_at IS NULL",
            (TaskStatus.RUNNING.value, witness.executor_id, expiry.isoformat(), now.isoformat(),
             now.isoformat(), task_id, PREPARED_PROJECT_TASK_TYPE, TaskStatus.QUEUED.value),
        )
        if updated.rowcount != 1:
            raise _error(409, "CLAIM_TASK_CONFLICT")
        connection.execute(
            "INSERT INTO task_attempts(attempt_id,task_id,attempt_number,worker_id,"
            "started_at,status,metrics_json) VALUES (?,?,?,?,?,?,?)",
            (identity.attempt_id, task_id, 1, witness.executor_id, now.isoformat(),
             TaskStatus.RUNNING.value, "{}"),
        )
        connection.execute(
            f"INSERT INTO {_CLAIMS}(project_task_id,accepted_nonce_digest,claim_witness_sha256,"
            "claim_witness_json,lease_id,attempt_id,lease_token_sha256,lease_receipt_sha256,"
            "claimed_at_unix_ms,lease_expires_unix_ms) VALUES (?,?,?,?,?,?,?,?,?,?)",
            (task_id, nonce_hash, witness_sha, envelope.decode("utf-8"), identity.lease_id,
             identity.attempt_id, identity.lease_token_sha256, _lease_sha(identity),
             now_ms, lease_end),
        )
        self.queue._insert_event(
            connection, task_id=task_id, from_status=TaskStatus.QUEUED,
            to_status=TaskStatus.RUNNING, reason=_CLAIM_REASON, trace_id=None, created_at=now,
        )
        task = connection.execute("SELECT * FROM tasks WHERE task_id=?", (task_id,)).fetchone()
        assert task is not None
        self.queue._append_task_update(
            connection, record=self.queue._row_to_record(task), reason=_CLAIM_REASON,
            trace_id=None, created_at=now,
        )
        # History rechecks current owner/key/capability; any loss aborts every staged fact.
        _, receipt, _, _, _, _ = self.submission._history_with_claim(
            connection, witness.revision_digest, row,
        )
        if receipt is None or receipt.state != "CLAIMED_AWAITING_RESERVATION":
            raise _error(409, "CLAIM_SCOPE_CHANGED_BEFORE_COMMIT")
        return FreshPreparedDirectorClaimReceipt(**receipt.model_dump(), lease_token=token)

    def history(self, digest: str) -> PreparedDirectorClaimReceipt:
        with self.database.transaction() as connection:
            _, _, claimed = self._read(connection, digest)
            if claimed is None:
                raise _error(404, "CLAIM_NOT_FOUND")
            return claimed
