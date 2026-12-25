"""Exact positive historical terminal receipts; never a renewal or new POST grant."""

from __future__ import annotations

import secrets
import sqlite3
from datetime import UTC, datetime
from sqlite3 import Connection, Row
from typing import Annotated, Literal
from uuid import uuid4

from pydantic import BaseModel, ConfigDict, Field, StrictInt

from picotoopet_core.domain.enums import TaskStatus
from picotoopet_core.queue.protected_task_types import PREPARED_PROJECT_TASK_TYPE
from picotoopet_core.queue.state_machine import ensure_transition

from .prepared_director_availability import (
    CHALLENGE_TTL_MS,
    MAX_UNIX_MS,
    ExactUuid,
    NonzeroSha256,
    _strict_object,
)
from .prepared_director_claim import PreparedDirectorClaimReceipt, _from_ms
from .prepared_director_reservation import PreparedDirectorReservationReceipt
from .prepared_director_submission import (
    PreparedDirectorSubmissionService,
    _canonical,
    _error,
    _nonce_in_other_purpose,
    _sha,
    _unix_ms,
)
from .prepared_director_terminal_codec import (
    MAX_TERMINAL_BYTES,
    TERMINAL_SCHEMA,
    PreparedDirectorTerminalScope,
    PreparedDirectorTerminalUnsigned,
    PreparedDirectorTerminalWitness,
    encode_unsigned_terminal_payload,
    parse_terminal_unsigned,
    parse_terminal_witness,
    verify_terminal_witness,
)

_CHALLENGES = "prepared_director_terminal_challenges"
_TERMINALS = "prepared_director_shot_terminals"
_COMPLETE_REASON = "prepared_director_all_shots_succeeded_awaiting_editorial_qa"
_ID_NAMES = (
    "revision_digest", "project_task_id", "reservation_id", "reservation_witness_sha256",
    "reservation_receipt_sha256", "shot_task_id", "run_id",
)
_EVIDENCE_NAMES = {"prompt_id", "submitted_journal_sha256", "history_sha256", "outcome"}
_SUCCESS_NAMES = {
    "output_sha256", "output_bytes", "output_width", "output_height", "output_frames",
    "output_fps", "output_mime_type", "media_probe_sha256",
}
_FAILURE_NAMES = {"failure_code"}
_RESERVATION_PROJECTION = {
    "state", "hold_reason", "can_post", "can_publish", "reserved_at_unix_ms",
    "reservation_expires_unix_ms",
}


def _utc_now() -> datetime:
    return datetime.now(UTC)


class _TerminalReceipt(PreparedDirectorTerminalScope):
    terminal_id: ExactUuid
    terminal_witness_sha256: NonzeroSha256
    settled_at_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)
    terminal_receipt_sha256: NonzeroSha256
    hold_reason: str | None
    can_continue: Literal[False] = False
    can_post: Literal[False] = False
    can_publish: Literal[False] = False


class PreparedDirectorTerminalSuccessReceipt(_TerminalReceipt):
    state: Literal["TERMINAL_SUCCEEDED"]
    outcome: Literal["succeeded"]
    output_sha256: NonzeroSha256
    output_bytes: StrictInt = Field(ge=1, lt=128 << 20)
    output_width: StrictInt = Field(ge=576, le=576)
    output_height: StrictInt = Field(ge=1024, le=1024)
    output_frames: StrictInt
    output_fps: StrictInt = Field(ge=24, le=24)
    output_mime_type: Literal["video/mp4"]
    media_probe_sha256: NonzeroSha256


class PreparedDirectorTerminalFailureReceipt(_TerminalReceipt):
    state: Literal["TERMINAL_KNOWN_FAILURE"]
    outcome: Literal["known_failure"]
    failure_code: Literal["COMFY_EXECUTION_FAILED"]


PreparedDirectorTerminalReceipt = Annotated[
    PreparedDirectorTerminalSuccessReceipt | PreparedDirectorTerminalFailureReceipt,
    Field(discriminator="outcome"),
]


class PreparedDirectorTerminalProof(BaseModel):
    """Exact already accepted history. No new signature, nonce, lease or permission."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    receipt: PreparedDirectorTerminalReceipt
    witness: PreparedDirectorTerminalWitness


def _envelope(witness: PreparedDirectorTerminalWitness) -> bytes:
    return _canonical(witness.model_dump(mode="json", by_alias=True))


def _unsigned_raw(value: PreparedDirectorTerminalUnsigned) -> bytes:
    return _canonical(value.model_dump(mode="json", by_alias=True, exclude={"signature"}))


def _evidence_names(request: dict[str, object]) -> set[str]:
    if request.get("outcome") == "succeeded":
        return _EVIDENCE_NAMES | _SUCCESS_NAMES
    if request.get("outcome") == "known_failure":
        return _EVIDENCE_NAMES | _FAILURE_NAMES
    raise ValueError("terminal outcome invalid")


def _request(raw: bytes) -> dict[str, object]:
    request = _strict_object(raw, maximum_bytes=MAX_TERMINAL_BYTES, require_revision_span=False)
    if set(request) != set(_ID_NAMES) | _evidence_names(request):
        raise ValueError("terminal request shape invalid")
    return request


def _expected(
    reservation: PreparedDirectorReservationReceipt, evidence: dict[str, object], nonce: str,
    expires_ms: int,
) -> PreparedDirectorTerminalUnsigned:
    if set(evidence) != _evidence_names(evidence):
        raise ValueError("terminal evidence fields invalid")
    # Only positive outcome evidence is supplied by the paired worker. The closed shot,
    # graph, recipe, frames and lease scope come from independently verified history.
    value = {
        **reservation.model_dump(mode="json", exclude=_RESERVATION_PROJECTION),
        "schema": TERMINAL_SCHEMA, "nonce": nonce, "expires_unix_ms": expires_ms,
        **evidence,
    }
    return parse_terminal_unsigned(_canonical(value))


def _stored_expected(
    connection: Connection, reservation: PreparedDirectorReservationReceipt,
    prior_challenge: Row, challenge: Row, witness: PreparedDirectorTerminalWitness,
) -> PreparedDirectorTerminalUnsigned:
    evidence = _strict_object(challenge["evidence_json"].encode("utf-8"),
                              maximum_bytes=MAX_TERMINAL_BYTES, require_revision_span=False)
    expected = _expected(reservation, evidence, witness.nonce, challenge["expires_unix_ms"])
    if (
        challenge["nonce_digest"] != _sha(witness.nonce.encode("ascii"))
        or challenge["project_task_id"] != reservation.project_task_id
        or challenge["reservation_id"] != reservation.reservation_id
        or challenge["capability_id"] != reservation.capability_id
        or challenge["reservation_receipt_sha256"] != reservation.reservation_receipt_sha256
        or challenge["reservation_witness_sha256"] != reservation.reservation_witness_sha256
        or challenge["approval_scope_sha256"] != reservation.approval_scope_sha256
        or challenge["worker_public_key_hex"] != prior_challenge["worker_public_key_hex"]
        or challenge["capability_receipt_sha256"] != prior_challenge["capability_receipt_sha256"]
        or challenge["issued_at_unix_ms"] < reservation.reserved_at_unix_ms
        or not 0 < challenge["expires_unix_ms"] - challenge["issued_at_unix_ms"] <= CHALLENGE_TTL_MS
        or challenge["evidence_json"] != _canonical(evidence).decode("utf-8")
        or _unsigned_raw(expected) != _unsigned_raw(witness)
        or challenge["expected_payload_sha256"] != _sha(
            encode_unsigned_terminal_payload(_unsigned_raw(expected))
        )
        or _nonce_in_other_purpose(connection, challenge["nonce_digest"], _CHALLENGES)
    ):
        raise ValueError("stored terminal challenge mismatch")
    return expected


def _identity(witness: PreparedDirectorTerminalWitness, row: Row | dict) -> dict:
    return {
        **witness.model_dump(mode="json", exclude={
            "schema_id", "nonce", "expires_unix_ms", "signature",
        }),
        **{name: row[name] for name in (
            "terminal_id", "terminal_witness_sha256", "settled_at_unix_ms",
        )},
    }


def _receipt_sha(identity: dict) -> str:
    return _sha(_canonical({"schema": "picotoopet.prepared-director-shot-terminal/1", **identity}))


def read_terminal_history_locked(
    connection: Connection, submission: Row, prior_challenge: Row,
    reservation: PreparedDirectorReservationReceipt,
) -> PreparedDirectorTerminalReceipt | None:
    rows = connection.execute(
        f"SELECT * FROM {_TERMINALS} WHERE reservation_id=?", (reservation.reservation_id,),
    ).fetchall()
    consumed = connection.execute(
        f"SELECT nonce_digest,project_task_id FROM {_CHALLENGES} WHERE reservation_id=? "
        "AND (consumed_at_unix_ms IS NOT NULL OR accepted_witness_sha256 IS NOT NULL)",
        (reservation.reservation_id,),
    ).fetchall()
    if not rows:
        if consumed:
            raise ValueError("terminal consumed proof missing receipt")
        return None
    if (
        len(rows) != 1 or len(consumed) != 1
        or rows[0]["accepted_nonce_digest"] != consumed[0]["nonce_digest"]
        or rows[0]["project_task_id"] != submission["task_id"]
        or consumed[0]["project_task_id"] != submission["task_id"]
    ):
        raise ValueError("terminal receipt identity conflict")
    row = rows[0]
    raw = row["terminal_witness_json"].encode("utf-8")
    witness = parse_terminal_witness(raw)
    challenge = connection.execute(
        f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?", (row["accepted_nonce_digest"],),
    ).fetchone()
    if challenge is None:
        raise ValueError("stored terminal challenge missing")
    expected = _stored_expected(connection, reservation, prior_challenge, challenge, witness)
    if (
        _envelope(witness) != raw or _sha(raw) != row["terminal_witness_sha256"]
        or row["project_task_id"] != expected.project_task_id
        or row["reservation_id"] != expected.reservation_id
        or row["outcome"] != expected.outcome
        or challenge["accepted_witness_sha256"] != row["terminal_witness_sha256"]
        or challenge["consumed_at_unix_ms"] != row["settled_at_unix_ms"]
        or not challenge["issued_at_unix_ms"] <= row["settled_at_unix_ms"]
        < challenge["expires_unix_ms"]
    ):
        raise ValueError("stored terminal proof mismatch")
    verify_terminal_witness(
        raw, _unsigned_raw(expected), bytes.fromhex(challenge["worker_public_key_hex"]),
        row["settled_at_unix_ms"],
    )
    identity = _identity(witness, row)
    if (
        row["terminal_id"] in {witness.project_task_id, witness.shot_task_id, witness.lease_id,
                               witness.project_attempt_id, witness.run_id, witness.reservation_id}
        or row["settled_at_unix_ms"] < reservation.reserved_at_unix_ms
        or _receipt_sha(identity) != row["terminal_receipt_sha256"]
    ):
        raise ValueError("stored terminal receipt mismatch")
    hold = (None if reservation.hold_reason == "RESERVATION_POST_CUTOFF_EXPIRED"
            else reservation.hold_reason)
    if hold is None and _unix_ms(_utc_now()) < row["settled_at_unix_ms"]:
        hold = "TERMINAL_CLOCK_REGRESSION"
    fields = {
        **identity, "terminal_receipt_sha256": row["terminal_receipt_sha256"], "hold_reason": hold,
    }
    if witness.outcome == "succeeded":
        return PreparedDirectorTerminalSuccessReceipt(**fields, state="TERMINAL_SUCCEEDED")
    return PreparedDirectorTerminalFailureReceipt(**fields, state="TERMINAL_KNOWN_FAILURE")


class PreparedDirectorTerminalService:
    """Current same trusted scope records history only; no new lease or renderer permission."""

    def __init__(self, submission: PreparedDirectorSubmissionService) -> None:
        self.submission = submission
        self.database = submission.database

    def _read(
        self, connection: Connection, digest: str, reservation_id: str | None = None,
    ) -> tuple[Row, PreparedDirectorClaimReceipt, PreparedDirectorReservationReceipt,
               PreparedDirectorTerminalReceipt | None]:
        self.submission.authority._load(connection, digest)
        row = self.submission._submission_row(connection, digest)
        if row is None:
            raise _error(404, "SUBMISSION_NOT_FOUND")
        _, claim, _, _, _, history = self.submission._history_with_claim(connection, digest, row)
        if claim is not None:
            for entry in reversed(history):
                if reservation_id is None or entry.reservation.reservation_id == reservation_id:
                    return row, claim, entry.reservation, entry.terminal
        raise _error(409, "RESERVATION_REQUIRED")

    def _finish_project(
        self, connection: Connection, claim: PreparedDirectorClaimReceipt, settled_ms: int,
    ) -> None:
        # Private protected queue completion only, all earlier ordered shots were
        # positively verified before this exact last-shot receipt was accepted.
        now = _from_ms(settled_ms)
        ensure_transition(TaskStatus.RUNNING, TaskStatus.COMPLETED)
        changed = connection.execute(
            "UPDATE tasks SET status=?,finished_at=?,updated_at=?,lease_owner=NULL,"
            "lease_expires_at=NULL WHERE task_id=? AND task_type=? AND status=? "
            "AND attempt_count=1 AND finished_at IS NULL AND lease_owner=?",
            (TaskStatus.COMPLETED.value, now.isoformat(), now.isoformat(), claim.project_task_id,
             PREPARED_PROJECT_TASK_TYPE, TaskStatus.RUNNING.value, claim.executor_id),
        )
        attempt = connection.execute(
            "UPDATE task_attempts SET status=?,finished_at=? WHERE attempt_id=? AND task_id=? "
            "AND attempt_number=1 AND status=? AND finished_at IS NULL AND worker_id=?",
            (TaskStatus.COMPLETED.value, now.isoformat(), claim.attempt_id, claim.project_task_id,
             TaskStatus.RUNNING.value, claim.executor_id),
        )
        if changed.rowcount != 1 or attempt.rowcount != 1:
            raise _error(409, "PROJECT_COMPLETION_CONFLICT")
        queue = self.submission.queue
        queue._insert_event(
            connection, task_id=claim.project_task_id, from_status=TaskStatus.RUNNING,
            to_status=TaskStatus.COMPLETED, reason=_COMPLETE_REASON, trace_id=None, created_at=now,
        )
        task = connection.execute(
            "SELECT * FROM tasks WHERE task_id=?", (claim.project_task_id,),
        ).fetchone()
        assert task is not None
        queue._append_task_update(
            connection, record=queue._row_to_record(task), reason=_COMPLETE_REASON,
            trace_id=None, created_at=now,
        )

    def _active(
        self, connection: Connection, row: Row, reservation: PreparedDirectorReservationReceipt,
    ) -> tuple[Row, int]:
        # This is a historical reconciliation boundary, NOT a current project lease
        # check. A still-approved and identically trusted producer can report its
        # already-submitted run after lease expiry, even if raw bearer was lost.
        scope = self.submission._active_scope(
            connection, reservation.revision_digest, reservation.approval_id,
            reservation.capability_id, reservation.worker_key_id, reservation.executor_id,
        )
        availability, prior = self.submission._historical_witness(connection, row, scope.revision)
        cap = scope.capability
        if (
            scope.approval_scope_sha256 != reservation.approval_scope_sha256
            or availability.build_sha256 != cap.build_sha256
            or availability.renderer_contract_sha256 != cap.renderer_contract_sha256
            or availability.runtime_manifest_sha256 != cap.runtime_manifest_sha256
            or prior["worker_public_key_hex"] != scope.public_key_hex
            or prior["capability_receipt_sha256"] != cap.operator_receipt_sha256
        ):
            raise _error(409, "TERMINAL_SCOPE_CHANGED")
        cutoff = _unix_ms(datetime.fromisoformat(scope.approval["expires_at"]))
        now_ms = _unix_ms(_utc_now())
        if not reservation.reserved_at_unix_ms <= now_ms < cutoff:
            raise _error(409, "TERMINAL_SCOPE_NOT_ACTIVE_OR_CLOCK_REGRESSED")
        return prior, cutoff

    def issue(self, digest: str, raw: bytes) -> PreparedDirectorTerminalUnsigned:
        try:
            request = _request(raw)
        except ValueError as error:
            raise _error(422, "TERMINAL_REQUEST_INVALID") from error
        try:
            with self.database.transaction() as connection:
                row, _, reservation, terminal = self._read(
                    connection, digest, request["reservation_id"],
                )
                if terminal is not None:
                    raise _error(409, "TERMINAL_ALREADY_RECORDED")
                if any(request[name] != getattr(reservation, name) for name in _ID_NAMES):
                    raise _error(409, "TERMINAL_RESERVATION_MISMATCH")
                prior, cutoff = self._active(connection, row, reservation)
                now_ms = _unix_ms(_utc_now())
                if connection.execute(
                    f"SELECT 1 FROM {_CHALLENGES} WHERE reservation_id=? "
                    "AND consumed_at_unix_ms IS NULL AND expires_unix_ms>?",
                    (reservation.reservation_id, now_ms),
                ).fetchone() is not None:
                    raise _error(409, "TERMINAL_CHALLENGE_ALREADY_ACTIVE")
                # Only a paired signature commits evidence. An expired UNUSED
                # device-authenticated proposal cannot permanently pin an outcome.
                evidence = {name: request[name] for name in _evidence_names(request)}
                expires_ms = min(now_ms + CHALLENGE_TTL_MS, cutoff)
                if not reservation.reserved_at_unix_ms <= now_ms < expires_ms:
                    raise _error(409, "TERMINAL_SCOPE_NOT_ACTIVE")
                nonce = secrets.token_hex(32)
                nonce_digest = _sha(nonce.encode("ascii"))
                if _nonce_in_other_purpose(connection, nonce_digest, _CHALLENGES):
                    raise _error(409, "TERMINAL_NONCE_CONFLICT")
                try:
                    expected = _expected(reservation, evidence, nonce, expires_ms)
                except ValueError as error:
                    raise _error(422, "TERMINAL_EVIDENCE_INVALID") from error
                connection.execute(
                    f"INSERT INTO {_CHALLENGES}(nonce_digest,project_task_id,reservation_id,"
                    "capability_id,reservation_receipt_sha256,reservation_witness_sha256,"
                    "approval_scope_sha256,worker_public_key_hex,capability_receipt_sha256,"
                    "evidence_json,expected_payload_sha256,issued_at_unix_ms,expires_unix_ms) "
                    "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    (nonce_digest, reservation.project_task_id, reservation.reservation_id,
                     reservation.capability_id, reservation.reservation_receipt_sha256,
                     reservation.reservation_witness_sha256, reservation.approval_scope_sha256,
                     prior["worker_public_key_hex"], prior["capability_receipt_sha256"],
                     _canonical(evidence).decode("utf-8"),
                     _sha(encode_unsigned_terminal_payload(_unsigned_raw(expected))),
                     now_ms, expires_ms),
                )
                return expected
        except (ValueError, TypeError, KeyError, sqlite3.IntegrityError) as error:
            raise _error(409, "TERMINAL_CHALLENGE_CONFLICT") from error

    def accept(self, digest: str, raw: bytes) -> PreparedDirectorTerminalReceipt:
        try:
            witness = parse_terminal_witness(raw)
            envelope = _envelope(witness)
            witness_sha = _sha(envelope)
        except ValueError as error:
            raise _error(422, "TERMINAL_WITNESS_INVALID") from error
        self.submission.authority._match_digest(digest, witness.revision_digest)
        nonce_hash = _sha(witness.nonce.encode("ascii"))
        try:
            with self.database.transaction() as connection:
                row, claim, reservation, terminal = self._read(
                    connection, digest, witness.reservation_id,
                )
                if terminal is not None:
                    accepted = connection.execute(
                        f"SELECT * FROM {_TERMINALS} WHERE reservation_id=?",
                        (reservation.reservation_id,),
                    ).fetchone()
                    if (
                        accepted is None or accepted["terminal_witness_sha256"] != witness_sha
                        or accepted["terminal_witness_json"].encode("utf-8") != envelope
                    ):
                        raise _error(409, "TERMINAL_ALREADY_RECORDED")
                    return terminal
                prior, _ = self._active(connection, row, reservation)
                challenge = connection.execute(
                    f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?", (nonce_hash,),
                ).fetchone()
                if challenge is None or challenge["consumed_at_unix_ms"] is not None:
                    raise _error(409, "TERMINAL_NONCE_UNAVAILABLE")
                expected = _stored_expected(connection, reservation, prior, challenge, witness)
                checked_ms = _unix_ms(_utc_now())
                try:
                    verify_terminal_witness(
                        raw, _unsigned_raw(expected), bytes.fromhex(prior["worker_public_key_hex"]),
                        checked_ms,
                    )
                except ValueError as error:
                    raise _error(403, "TERMINAL_WITNESS_VERIFICATION_FAILED") from error
                prior, cutoff = self._active(connection, row, reservation)
                _stored_expected(connection, reservation, prior, challenge, witness)
                now_ms = _unix_ms(_utc_now())
                if (
                    now_ms < checked_ms or not reservation.reserved_at_unix_ms <= now_ms < cutoff
                    or not challenge["issued_at_unix_ms"] <= now_ms < challenge["expires_unix_ms"]
                    or challenge["expires_unix_ms"] - now_ms > CHALLENGE_TTL_MS
                ):
                    raise _error(409, "TERMINAL_NONCE_OR_SCOPE_EXPIRED")
                changed = connection.execute(
                    f"UPDATE {_CHALLENGES} SET consumed_at_unix_ms=?,accepted_witness_sha256=? "
                    "WHERE nonce_digest=? AND consumed_at_unix_ms IS NULL "
                    "AND issued_at_unix_ms<=? AND expires_unix_ms>?",
                    (now_ms, witness_sha, nonce_hash, now_ms, now_ms),
                )
                if changed.rowcount != 1:
                    raise _error(409, "TERMINAL_NONCE_ALREADY_CONSUMED_OR_EXPIRED")
                identity = _identity(witness, {
                    "terminal_id": str(uuid4()), "terminal_witness_sha256": witness_sha,
                    "settled_at_unix_ms": now_ms,
                })
                connection.execute(
                    f"INSERT INTO {_TERMINALS}(terminal_id,reservation_id,project_task_id,"
                    "accepted_nonce_digest,terminal_witness_sha256,terminal_witness_json,"
                    "terminal_receipt_sha256,outcome,settled_at_unix_ms) "
                    "VALUES (?,?,?,?,?,?,?,?,?)",
                    (identity["terminal_id"], reservation.reservation_id,
                     reservation.project_task_id,
                     nonce_hash, witness_sha, envelope.decode("utf-8"), _receipt_sha(identity),
                     witness.outcome, now_ms),
                )
                if witness.outcome == "succeeded" and reservation.ordinal == len(claim.shots):
                    self._finish_project(connection, claim, now_ms)
                _, _, _, receipt, _, _ = self.submission._history_with_claim(
                    connection, digest, row,
                )
                if receipt is None or receipt.reservation_id != reservation.reservation_id:
                    raise _error(409, "TERMINAL_RECEIPT_MISSING")
                # History after the staged writes must be intact. Unlike reservation,
                # expired project lease is allowed; recheck still-active owner/cap
                # directly so a concurrent registry change cannot commit new facts.
                _, final_cutoff = self._active(connection, row, reservation)
                if not now_ms <= _unix_ms(_utc_now()) < final_cutoff:
                    raise _error(409, "TERMINAL_SCOPE_CHANGED_OR_CLOCK_REGRESSED")
                return receipt
        except (ValueError, TypeError, KeyError, AttributeError, sqlite3.IntegrityError) as error:
            raise _error(409, "TERMINAL_CONFLICT") from error

    def history(
        self, digest: str, reservation_id: str | None = None,
    ) -> PreparedDirectorTerminalReceipt:
        with self.database.transaction() as connection:
            _, _, _, terminal = self._read(connection, digest, reservation_id)
            if terminal is None:
                raise _error(404, "TERMINAL_NOT_FOUND")
            return terminal


    def history_proof(
        self, digest: str, reservation_id: str | None = None,
    ) -> PreparedDirectorTerminalProof:
        with self.database.transaction() as connection:
            row, _, reservation, terminal = self._read(connection, digest, reservation_id)
            if terminal is None:
                raise _error(404, "TERMINAL_NOT_FOUND")
            # _read verified the stored proof, receipt and linkage at the original
            # acceptance instant. Do not renew or verify an old nonce as if fresh.
            recorded = connection.execute(
                f"SELECT * FROM {_TERMINALS} WHERE reservation_id=?",
                (reservation.reservation_id,),
            ).fetchone()
            if recorded is None:
                raise _error(409, "TERMINAL_PROOF_MISSING")
            raw = recorded["terminal_witness_json"].encode("utf-8")
            witness = parse_terminal_witness(raw)
            if _envelope(witness) != raw or _sha(raw) != terminal.terminal_witness_sha256:
                raise _error(409, "TERMINAL_PROOF_MISMATCH")
            # More sensitive than the receipt-only historical view: still require
            # the exact current owner and same trusted paired capability, even
            # when recovering after the original lease AND terminal nonce expiry.
            _, cutoff = self._active(connection, row, reservation)
            if not terminal.settled_at_unix_ms <= _unix_ms(_utc_now()) < cutoff:
                raise _error(409, "TERMINAL_PROOF_SCOPE_NOT_ACTIVE")
            return PreparedDirectorTerminalProof(receipt=terminal, witness=witness)
