"""One durable shot reservation; post authority only in a fresh explicit enabled acceptance."""

from __future__ import annotations

import hmac
import secrets
import sqlite3
from dataclasses import dataclass
from datetime import UTC, datetime
from sqlite3 import Connection, Row
from typing import TYPE_CHECKING, Literal
from uuid import uuid4

from pydantic import BaseModel, ConfigDict, Field, StrictInt

from .prepared_director_availability import (
    CHALLENGE_TTL_MS,
    MAX_UNIX_MS,
    ExactUuid,
    NonzeroSha256,
    PreparedDirectorAvailabilityUnsigned,
    _strict_object,
)
from .prepared_director_claim import PreparedDirectorClaimReceipt
from .prepared_director_claim_codec import PreparedDirectorClaimShot
from .prepared_director_reservation_codec import (
    MAX_RESERVATION_BYTES,
    RESERVATION_SCHEMA,
    PreparedDirectorReservationScope,
    PreparedDirectorReservationUnsigned,
    PreparedDirectorReservationWitness,
    encode_unsigned_reservation_payload,
    parse_reservation_witness,
    verify_reservation_witness,
)
from .prepared_director_submission import (
    PreparedDirectorSubmissionService,
    _canonical,
    _error,
    _nonce_in_other_purpose,
    _sha,
    _unix_ms,
)

if TYPE_CHECKING:
    from .prepared_director_continuation import EffectiveLease, PreparedDirectorContinuationReceipt
    from .prepared_director_terminal import PreparedDirectorTerminalReceipt


_CHALLENGES = "prepared_director_reservation_challenges"
_RESERVATIONS = "prepared_director_shot_reservations"


def _utc_now() -> datetime:
    return datetime.now(UTC)


class PreparedDirectorReservationRequest(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    revision_digest: NonzeroSha256
    project_task_id: ExactUuid
    lease_id: ExactUuid
    project_attempt_id: ExactUuid
    claim_witness_sha256: NonzeroSha256
    lease_receipt_sha256: NonzeroSha256
    shot_task_id: ExactUuid
    run_id: ExactUuid
    shot_attempt: StrictInt = Field(ge=1, le=2)


class _ReservationIdentity(PreparedDirectorReservationScope):
    reservation_id: ExactUuid
    reservation_witness_sha256: NonzeroSha256
    reserved_at_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)
    reservation_expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)


class PreparedDirectorReservationReceipt(_ReservationIdentity):
    reservation_receipt_sha256: NonzeroSha256
    state: Literal[
        "RESERVED_AWAITING_RENDERER", "RESERVATION_HELD",
        "RESERVATION_SETTLED_SUCCEEDED", "RESERVATION_SETTLED_KNOWN_FAILURE",
    ]
    hold_reason: str | None
    can_post: Literal[False] = False
    can_publish: Literal[False] = False


class FreshPreparedDirectorPostReceipt(_ReservationIdentity):
    """Fresh authenticated accepted response only; never persisted or replayed."""

    reservation_receipt_sha256: NonzeroSha256
    state: Literal["RESERVED_AWAITING_RENDERER"] = "RESERVED_AWAITING_RENDERER"
    hold_reason: None = None
    can_post: Literal[True] = True
    can_publish: Literal[False] = False


def _envelope(witness: PreparedDirectorReservationWitness) -> bytes:
    return _canonical(witness.model_dump(mode="json", by_alias=True))


def _unsigned_raw(value: PreparedDirectorReservationUnsigned) -> bytes:
    return _canonical(value.model_dump(mode="json", by_alias=True, exclude={"signature"}))


@dataclass(frozen=True, slots=True)
class ShotExecution:
    reservation: PreparedDirectorReservationReceipt
    terminal: PreparedDirectorTerminalReceipt | None


@dataclass(frozen=True, slots=True)
class ShotTarget:
    shot: PreparedDirectorClaimShot
    attempt: int
    previous: ShotExecution | None = None


def next_target(
    claim: PreparedDirectorClaimReceipt, history: tuple[ShotExecution, ...],
) -> ShotTarget | None:
    if not history:
        return ShotTarget(claim.shots[0], 1)
    last = history[-1]
    if last.terminal is None:
        return None
    ordinal = last.reservation.ordinal
    if last.terminal.outcome == "succeeded":
        return ShotTarget(claim.shots[ordinal], 1) if ordinal < len(claim.shots) else None
    if last.reservation.shot_attempt == 1:
        return ShotTarget(claim.shots[ordinal - 1], 2, last)
    return None


def _expected(
    availability: PreparedDirectorAvailabilityUnsigned, claim: PreparedDirectorClaimReceipt,
    lease: EffectiveLease, target: ShotTarget, run_id: str, nonce: str, expires_ms: int,
) -> PreparedDirectorReservationUnsigned:
    context = availability.model_dump(
        mode="json", by_alias=True, exclude={"schema_id", "revision", "signature",
                                             "nonce", "expires_unix_ms"},
    )
    shot = target.shot
    retry = {}
    if target.previous is not None:
        prior = target.previous
        assert prior.terminal is not None and prior.terminal.outcome == "known_failure"
        retry = {
            "previous_terminal_receipt_sha256": prior.terminal.terminal_receipt_sha256,
            "previous_reservation_receipt_sha256": prior.reservation.reservation_receipt_sha256,
            "previous_run_id": prior.reservation.run_id,
            "previous_prompt_id": prior.terminal.prompt_id,
        }
    return PreparedDirectorReservationUnsigned.model_validate({
        **context, "schema": RESERVATION_SCHEMA, "nonce": nonce, "expires_unix_ms": expires_ms,
        **{name: getattr(claim, name) for name in (
            "project_task_id", "accepted_witness_sha256", "shot_mapping_sha256",
            "claim_witness_sha256",
        )},
        "lease_receipt_sha256": lease.receipt_sha256, "lease_id": lease.lease_id,
        "lease_token_sha256": lease.token_sha256,
        "project_attempt_id": claim.attempt_id, **shot.model_dump(mode="json"),
        "frames": availability.revision.shots[shot.ordinal - 1].recipe.frames,
        "shot_attempt": target.attempt, "run_id": run_id, **retry,
    })


def _stored_expected(
    connection: Connection, availability: PreparedDirectorAvailabilityUnsigned,
    prior_challenge: Row, claim: PreparedDirectorClaimReceipt, lease: EffectiveLease,
    target: ShotTarget, challenge: Row, witness: PreparedDirectorReservationWitness,
) -> PreparedDirectorReservationUnsigned:
    expected = _expected(availability, claim, lease, target, challenge["run_id"], witness.nonce,
                         challenge["expires_unix_ms"])
    if (
        challenge["nonce_digest"] != _sha(witness.nonce.encode("ascii"))
        or challenge["project_task_id"] != claim.project_task_id
        or challenge["shot_task_id"] != expected.shot_task_id
        or challenge["shot_attempt"] != expected.shot_attempt
        or challenge["capability_id"] != claim.capability_id
        or challenge["claim_witness_sha256"] != claim.claim_witness_sha256
        or challenge["lease_receipt_sha256"] != lease.receipt_sha256
        or challenge["lease_token_sha256"] != lease.token_sha256
        or challenge["approval_scope_sha256"] != claim.approval_scope_sha256
        or challenge["worker_public_key_hex"] != prior_challenge["worker_public_key_hex"]
        or challenge["issued_at_unix_ms"] < lease.accepted_ms
        or not 0 < challenge["expires_unix_ms"] - challenge["issued_at_unix_ms"] <= CHALLENGE_TTL_MS
        or challenge["expires_unix_ms"] > lease.expires_ms
        or _unsigned_raw(expected) != _unsigned_raw(witness)
        or challenge["expected_payload_sha256"] != _sha(
            encode_unsigned_reservation_payload(_unsigned_raw(expected))
        )
        or _nonce_in_other_purpose(connection, challenge["nonce_digest"], _CHALLENGES)
    ):
        raise ValueError("stored reservation challenge mismatch")
    return expected


def _identity(witness: PreparedDirectorReservationWitness, row: Row | dict) -> _ReservationIdentity:
    return _ReservationIdentity.model_validate({
        **witness.model_dump(mode="json", exclude={
            "schema_id", "nonce", "expires_unix_ms", "signature",
        }),
        **{name: row[name] for name in (
            "reservation_id", "reservation_witness_sha256", "reserved_at_unix_ms",
            "reservation_expires_unix_ms",
        )},
    })


def _receipt_sha(identity: _ReservationIdentity) -> str:
    return _sha(_canonical({
        "schema": "picotoopet.prepared-director-shot-reservation/1",
        **identity.model_dump(mode="json"),
    }))


def _validate_global_links(connection: Connection, project_id: str | None = None) -> None:
    """Validate local history; before new authority, validate every producer's lineage."""
    reserved = connection.execute(
        f"SELECT reservation_id,project_task_id,shot_task_id,shot_attempt,run_id,"
        f"accepted_nonce_digest FROM {_RESERVATIONS}",
    ).fetchall()
    consumed = connection.execute(
        f"SELECT project_task_id,shot_task_id,shot_attempt,run_id,nonce_digest FROM {_CHALLENGES} "
        "WHERE consumed_at_unix_ms IS NOT NULL OR accepted_witness_sha256 IS NOT NULL",
    ).fetchall()
    if project_id is not None:
        # Include any row moved away from this project but still naming one
        # of its stable shot identities. An independently intact unrelated
        # claim remains readable; only the new execution gate is global.
        shot_ids = {row["shot_task_id"] for row in connection.execute(
            "SELECT shot_task_id FROM prepared_director_shots WHERE project_task_id=?",
            (project_id,),
        )}
        reserved = [row for row in reserved if row["project_task_id"] == project_id
                    or row["shot_task_id"] in shot_ids]
        consumed = [row for row in consumed if row["project_task_id"] == project_id
                    or row["shot_task_id"] in shot_ids]
        if any(row["project_task_id"] != project_id for row in (*reserved, *consumed)):
            raise ValueError("foreign project holds local reservation proof")
    if len(reserved) != len(consumed) or {
        tuple(row)[1:] for row in reserved
    } != {tuple(row) for row in consumed}:
        raise ValueError("global reservation consumed proof mismatch")
    terminals = connection.execute(
        "SELECT reservation_id,project_task_id,accepted_nonce_digest "
        "FROM prepared_director_shot_terminals",
    ).fetchall()
    terminal_consumed = connection.execute(
        "SELECT reservation_id,project_task_id,nonce_digest "
        "FROM prepared_director_terminal_challenges "
        "WHERE consumed_at_unix_ms IS NOT NULL OR accepted_witness_sha256 IS NOT NULL",
    ).fetchall()
    if project_id is not None:
        reservation_ids = {row["reservation_id"] for row in reserved}
        terminals = [row for row in terminals if row["project_task_id"] == project_id
                     or row["reservation_id"] in reservation_ids]
        terminal_consumed = [row for row in terminal_consumed
                             if row["project_task_id"] == project_id
                             or row["reservation_id"] in reservation_ids]
    if len(terminals) != len(terminal_consumed) or {
        tuple(row) for row in terminals
    } != {tuple(row) for row in terminal_consumed}:
        raise ValueError("global terminal consumed proof mismatch")
    reserved_projects = {row["reservation_id"]: row["project_task_id"] for row in reserved}
    if any(reserved_projects.get(row["reservation_id"]) != row["project_task_id"]
           for row in terminals):
        raise ValueError("global terminal reservation identity mismatch")
    if len(reserved) - len(terminals) > 1:
        raise ValueError("multiple unresolved producer reservations")


def _read_one_reservation(
    connection: Connection, availability: PreparedDirectorAvailabilityUnsigned,
    prior_challenge: Row, claim: PreparedDirectorClaimReceipt, lease: EffectiveLease,
    target: ShotTarget, row: Row, witness: PreparedDirectorReservationWitness,
    raw: bytes, previous_settled_ms: int,
) -> PreparedDirectorReservationReceipt:
    challenge = connection.execute(
        f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?", (row["accepted_nonce_digest"],),
    ).fetchone()
    if challenge is None:
        raise ValueError("stored reservation challenge missing")
    expected = _stored_expected(
        connection, availability, prior_challenge, claim, lease, target, challenge, witness,
    )
    if (
        _envelope(witness) != raw or _sha(raw) != row["reservation_witness_sha256"]
        or row["project_task_id"] != expected.project_task_id
        or row["shot_task_id"] != expected.shot_task_id or row["run_id"] != expected.run_id
        or row["capability_id"] != expected.capability_id
        or row["shot_attempt"] != expected.shot_attempt
        or challenge["accepted_witness_sha256"] != row["reservation_witness_sha256"]
        or challenge["consumed_at_unix_ms"] != row["reserved_at_unix_ms"]
        or not previous_settled_ms <= challenge["issued_at_unix_ms"] <= row["reserved_at_unix_ms"]
        < challenge["expires_unix_ms"]
        or row["reservation_expires_unix_ms"] != lease.expires_ms
    ):
        raise ValueError("stored reservation proof mismatch")
    verify_reservation_witness(raw, _unsigned_raw(expected),
                               bytes.fromhex(challenge["worker_public_key_hex"]),
                               row["reserved_at_unix_ms"])
    identity = _identity(witness, row)
    if (
        identity.reservation_id in {identity.project_task_id, identity.shot_task_id,
                                    identity.lease_id, identity.project_attempt_id, identity.run_id}
        or not lease.accepted_ms <= identity.reserved_at_unix_ms
        < identity.reservation_expires_unix_ms
        or _receipt_sha(identity) != row["reservation_receipt_sha256"]
    ):
        raise ValueError("stored reservation receipt mismatch")
    hold = claim.hold_reason
    if hold is None:
        now_ms = _unix_ms(_utc_now())
        if now_ms < identity.reserved_at_unix_ms:
            hold = "RESERVATION_CLOCK_REGRESSION"
        elif now_ms >= identity.reservation_expires_unix_ms:
            hold = "RESERVATION_POST_CUTOFF_EXPIRED"
    return PreparedDirectorReservationReceipt(
        **identity.model_dump(), reservation_receipt_sha256=row["reservation_receipt_sha256"],
        state="RESERVATION_HELD" if hold else "RESERVED_AWAITING_RENDERER", hold_reason=hold,
    )


def read_execution_history_locked(
    connection: Connection, submission: Row, availability: PreparedDirectorAvailabilityUnsigned,
    prior_challenge: Row, claim: PreparedDirectorClaimReceipt | None,
    chain: tuple[PreparedDirectorContinuationReceipt, ...],
) -> tuple[ShotExecution, ...]:
    from .prepared_director_continuation import effective_lease
    from .prepared_director_terminal import read_terminal_history_locked

    _validate_global_links(connection, submission["task_id"])
    rows = connection.execute(
        f"SELECT * FROM {_RESERVATIONS} WHERE project_task_id=?", (submission["task_id"],),
    ).fetchall()
    if not rows:
        return ()
    if claim is None or len(rows) > 2 * len(claim.shots):
        raise ValueError("stored reservation coverage mismatch")
    order = {shot.shot_task_id: shot.ordinal for shot in claim.shots}
    rows = sorted(rows, key=lambda row: (order[row["shot_task_id"]], row["shot_attempt"]))
    epochs = [effective_lease(claim, claim.lease_receipt_sha256, ())]
    epochs.extend(effective_lease(claim, claim.lease_receipt_sha256, (entry,)) for entry in chain)
    leases = {epoch.receipt_sha256: epoch for epoch in epochs}
    history: list[ShotExecution] = []
    previous_settled_ms = claim.claimed_at_unix_ms
    for row in rows:
        target = next_target(claim, tuple(history))
        if target is None or row["shot_task_id"] != target.shot.shot_task_id or (
            row["shot_attempt"] != target.attempt
        ):
            raise ValueError("stored reservation violates exact shot order or retry limit")
        raw = row["reservation_witness_json"].encode("utf-8")
        witness = parse_reservation_witness(raw)
        epoch = leases[witness.lease_receipt_sha256]
        if any(other.accepted_ms < row["reserved_at_unix_ms"] and other.index > epoch.index
               for other in epochs):
            raise ValueError("stored reservation used superseded effective lease")
        reservation = _read_one_reservation(
            connection, availability, prior_challenge, claim, epoch, target, row, witness,
            raw, previous_settled_ms,
        )
        terminal = read_terminal_history_locked(
            connection, submission, prior_challenge, reservation,
        )
        if terminal is not None:
            previous_settled_ms = terminal.settled_at_unix_ms
            reservation = reservation.model_copy(update={
                "state": ("RESERVATION_SETTLED_SUCCEEDED" if terminal.outcome == "succeeded"
                          else "RESERVATION_SETTLED_KNOWN_FAILURE"),
                "hold_reason": terminal.hold_reason,
            })
        history.append(ShotExecution(reservation, terminal))
    return tuple(history)


class PreparedDirectorReservationService:
    """Current reviewed scope + immutable claim + one-shot acceptance, no renderer transport."""

    def __init__(self, submission: PreparedDirectorSubmissionService) -> None:
        self.submission = submission
        self.database = submission.database

    def _read(
        self, connection: Connection, digest: str,
    ) -> tuple[Row, PreparedDirectorClaimReceipt, tuple[ShotExecution, ...], EffectiveLease]:
        from .prepared_director_continuation import effective_lease

        self.submission.authority._load(connection, digest)
        row = self.submission._submission_row(connection, digest)
        if row is None:
            raise _error(404, "SUBMISSION_NOT_FOUND")
        _, claim, _, _, chain, history = self.submission._history_with_claim(
            connection, digest, row,
        )
        if claim is None:
            raise _error(409, "PROJECT_CLAIM_REQUIRED")
        return row, claim, history, effective_lease(claim, claim.lease_receipt_sha256, chain)

    @staticmethod
    def _bearer(expected_digest: str, token_digest: str) -> None:
        if not hmac.compare_digest(token_digest, expected_digest):
            raise _error(403, "RESERVATION_LEASE_BEARER_INVALID")

    def _verify_global_release(self, connection: Connection, project_id: str,
                               history: tuple[ShotExecution, ...]) -> None:
        # Reverify actual historical signatures for every prior producer run before
        # treating a terminal row as a settled slot. Mere row presence is not proof.
        _validate_global_links(connection)
        projects = connection.execute(
            f"SELECT DISTINCT project_task_id FROM {_RESERVATIONS}",
        ).fetchall()
        for project in projects:
            other_id = project["project_task_id"]
            if other_id == project_id:
                prior = history
            else:
                row = connection.execute(
                    "SELECT * FROM prepared_director_submissions WHERE task_id=?", (other_id,),
                ).fetchone()
                if row is None:
                    raise _error(409, "UNRESOLVED_PRODUCER_RESERVATION")
                *_, prior = self.submission._history_with_claim(
                    connection, row["revision_digest"], row,
                )
            if not prior or prior[-1].terminal is None:
                raise _error(409, "UNRESOLVED_PRODUCER_RESERVATION")

    def _active(
        self, connection: Connection, row: Row, claim: PreparedDirectorClaimReceipt,
        history: tuple[ShotExecution, ...], lease: EffectiveLease,
        request: PreparedDirectorReservationRequest | PreparedDirectorReservationWitness,
    ) -> tuple[PreparedDirectorAvailabilityUnsigned, Row, int, ShotTarget]:
        if claim.state not in ("CLAIMED_AWAITING_RESERVATION", "CLAIMED_SHOT_TERMINAL") or (
            claim.hold_reason is not None
        ):
            raise _error(409, "CLAIM_NOT_AWAITING_RESERVATION")
        target = next_target(claim, history)
        if target is None:
            raise _error(409, "CLAIM_NOT_AWAITING_RESERVATION")
        self._verify_global_release(connection, claim.project_task_id, history)
        if (
            request.revision_digest != claim.revision_digest
            or request.project_task_id != claim.project_task_id
            or request.lease_id != lease.lease_id or request.project_attempt_id != claim.attempt_id
            or request.claim_witness_sha256 != claim.claim_witness_sha256
            or request.lease_receipt_sha256 != lease.receipt_sha256
            or request.shot_task_id != target.shot.shot_task_id
            or request.shot_attempt != target.attempt
            or request.run_id in {claim.project_task_id, lease.lease_id, claim.attempt_id}
            or any(request.run_id == shot.shot_task_id for shot in claim.shots)
        ):
            raise _error(409, "EXACT_RESERVATION_SCOPE_MISMATCH")
        scope = self.submission._active_scope(
            connection, claim.revision_digest, claim.approval_id, claim.capability_id,
            claim.worker_key_id, claim.executor_id,
        )
        availability, prior = self.submission._historical_witness(connection, row, scope.revision)
        cap = scope.capability
        if (
            scope.approval_scope_sha256 != claim.approval_scope_sha256
            or availability.build_sha256 != cap.build_sha256
            or availability.renderer_contract_sha256 != cap.renderer_contract_sha256
            or availability.runtime_manifest_sha256 != cap.runtime_manifest_sha256
            or prior["worker_public_key_hex"] != scope.public_key_hex
            or prior["capability_receipt_sha256"] != cap.operator_receipt_sha256
        ):
            raise _error(409, "RESERVATION_SCOPE_CHANGED")
        cutoff_ms = min(lease.expires_ms,
                        _unix_ms(datetime.fromisoformat(scope.approval["expires_at"])))
        now_ms = _unix_ms(_utc_now())
        if not lease.accepted_ms <= now_ms < cutoff_ms:
            raise _error(409, "RESERVATION_LEASE_NOT_ACTIVE")
        return availability, prior, cutoff_ms, target

    def issue(
        self, digest: str, raw: bytes, token_digest: str,
    ) -> PreparedDirectorReservationUnsigned:
        try:
            request = PreparedDirectorReservationRequest.model_validate(
                _strict_object(raw, maximum_bytes=MAX_RESERVATION_BYTES,
                               require_revision_span=False)
            )
        except ValueError as error:
            raise _error(422, "RESERVATION_REQUEST_INVALID") from error
        self.submission.authority._match_digest(digest, request.revision_digest)
        try:
            with self.database.transaction() as connection:
                row, claim, history, lease = self._read(connection, digest)
                self._bearer(lease.token_sha256, token_digest)
                availability, prior, cutoff, target = self._active(
                    connection, row, claim, history, lease, request,
                )
                # The same run/shot/attempt can refresh its expired UNUSED challenge
                # under the current effective lease; no consumed proof or different run.
                old = connection.execute(
                    f"SELECT * FROM {_CHALLENGES} WHERE (project_task_id=? AND shot_task_id=? "
                    "AND shot_attempt=?) OR run_id=?",
                    (request.project_task_id, request.shot_task_id, request.shot_attempt,
                     request.run_id),
                ).fetchall()
                now_ms = _unix_ms(_utc_now())
                if any(
                    entry["project_task_id"] != claim.project_task_id
                    or entry["run_id"] != request.run_id
                    or entry["shot_task_id"] != request.shot_task_id
                    or entry["shot_attempt"] != request.shot_attempt
                    or entry["capability_id"] != claim.capability_id
                    or entry["claim_witness_sha256"] != claim.claim_witness_sha256
                    or entry["approval_scope_sha256"] != claim.approval_scope_sha256
                    or entry["worker_public_key_hex"] != prior["worker_public_key_hex"]
                    or entry["consumed_at_unix_ms"] is not None
                    or entry["expires_unix_ms"] > now_ms
                    for entry in old
                ):
                    raise _error(409, "RESERVATION_RUN_OR_NONCE_CONFLICT")
                count = connection.execute(
                    f"SELECT COUNT(*) FROM {_CHALLENGES} WHERE consumed_at_unix_ms IS NULL "
                    "AND expires_unix_ms>?", (now_ms,),
                ).fetchone()[0]
                if count >= 3:
                    raise _error(409, "RESERVATION_CHALLENGE_RATE_LIMITED")
                expires_ms = min(now_ms + CHALLENGE_TTL_MS, cutoff)
                if not lease.accepted_ms <= now_ms < expires_ms:
                    raise _error(409, "RESERVATION_LEASE_NOT_ACTIVE")
                nonce = secrets.token_hex(32)
                nonce_digest = _sha(nonce.encode("ascii"))
                if _nonce_in_other_purpose(connection, nonce_digest, _CHALLENGES):
                    raise _error(409, "RESERVATION_NONCE_CONFLICT")
                expected = _expected(
                    availability, claim, lease, target, request.run_id, nonce, expires_ms,
                )
                connection.execute(
                    f"INSERT INTO {_CHALLENGES}(nonce_digest,project_task_id,shot_task_id,"
                    "shot_attempt,run_id,capability_id,claim_witness_sha256,"
                    "lease_receipt_sha256,"
                    "lease_token_sha256,approval_scope_sha256,worker_public_key_hex,"
                    "expected_payload_sha256,issued_at_unix_ms,expires_unix_ms) "
                    "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    (nonce_digest, claim.project_task_id, request.shot_task_id,
                     request.shot_attempt, request.run_id, claim.capability_id,
                     claim.claim_witness_sha256,
                     lease.receipt_sha256, lease.token_sha256,
                     claim.approval_scope_sha256,
                     prior["worker_public_key_hex"],
                     _sha(encode_unsigned_reservation_payload(_unsigned_raw(expected))),
                     now_ms, expires_ms),
                )
                return expected
        except (ValueError, TypeError, KeyError, sqlite3.IntegrityError) as error:
            raise _error(409, "RESERVATION_CHALLENGE_CONFLICT") from error

    def accept(
        self, digest: str, raw: bytes, token_digest: str,
    ) -> PreparedDirectorReservationReceipt | FreshPreparedDirectorPostReceipt:
        try:
            witness = parse_reservation_witness(raw)
            envelope = _envelope(witness)
            witness_sha = _sha(envelope)
        except ValueError as error:
            raise _error(422, "RESERVATION_WITNESS_INVALID") from error
        self.submission.authority._match_digest(digest, witness.revision_digest)
        nonce_hash = _sha(witness.nonce.encode("ascii"))
        try:
            with self.database.transaction() as connection:
                row, claim, history, lease = self._read(connection, digest)
                for entry in history:
                    reservation = entry.reservation
                    if reservation.reservation_witness_sha256 == witness_sha:
                        self._bearer(reservation.lease_token_sha256, token_digest)
                        accepted = connection.execute(
                            f"SELECT reservation_witness_json FROM {_RESERVATIONS} "
                            "WHERE reservation_id=?",
                            (reservation.reservation_id,),
                        ).fetchone()
                        if accepted is None or (
                            accepted["reservation_witness_json"].encode("utf-8") != envelope
                        ):
                            raise _error(409, "SHOT_ALREADY_RESERVED")
                        return reservation
                self._bearer(lease.token_sha256, token_digest)
                availability, prior, _, target = self._active(
                    connection, row, claim, history, lease, witness,
                )
                challenge = connection.execute(
                    f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?", (nonce_hash,),
                ).fetchone()
                if challenge is None or challenge["consumed_at_unix_ms"] is not None:
                    raise _error(409, "RESERVATION_NONCE_UNAVAILABLE")
                expected = _stored_expected(
                    connection, availability, prior, claim, lease, target, challenge, witness,
                )
                checked_ms = _unix_ms(_utc_now())
                try:
                    verify_reservation_witness(raw, _unsigned_raw(expected),
                                               bytes.fromhex(prior["worker_public_key_hex"]),
                                               checked_ms)
                except ValueError as error:
                    raise _error(403, "RESERVATION_WITNESS_VERIFICATION_FAILED") from error
                # Re-read current external registry under the same transaction. Reconstruct
                # exactly the verified proof and measure actual time AFTER signature work.
                availability, prior, cutoff, target = self._active(
                    connection, row, claim, history, lease, witness,
                )
                _stored_expected(
                    connection, availability, prior, claim, lease, target, challenge, witness,
                )
                now_ms = _unix_ms(_utc_now())
                if (
                    now_ms < checked_ms or not lease.accepted_ms <= now_ms < cutoff
                    or not challenge["issued_at_unix_ms"] <= now_ms < challenge["expires_unix_ms"]
                    or challenge["expires_unix_ms"] - now_ms > CHALLENGE_TTL_MS
                ):
                    raise _error(409, "RESERVATION_NONCE_OR_LEASE_EXPIRED")
                changed = connection.execute(
                    f"UPDATE {_CHALLENGES} SET consumed_at_unix_ms=?,accepted_witness_sha256=? "
                    "WHERE nonce_digest=? AND consumed_at_unix_ms IS NULL "
                    "AND issued_at_unix_ms<=? AND expires_unix_ms>?",
                    (now_ms, witness_sha, nonce_hash, now_ms, now_ms),
                )
                if changed.rowcount != 1:
                    raise _error(409, "RESERVATION_NONCE_ALREADY_CONSUMED_OR_EXPIRED")
                identity = _identity(witness, {
                    "reservation_id": str(uuid4()), "reservation_witness_sha256": witness_sha,
                    "reserved_at_unix_ms": now_ms,
                    "reservation_expires_unix_ms": lease.expires_ms,
                })
                connection.execute(
                    f"INSERT INTO {_RESERVATIONS}(reservation_id,project_task_id,shot_task_id,"
                    "capability_id,run_id,shot_attempt,accepted_nonce_digest,reservation_witness_sha256,"
                    "reservation_witness_json,reservation_receipt_sha256,reserved_at_unix_ms,"
                    "reservation_expires_unix_ms) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)",
                    (identity.reservation_id, identity.project_task_id, identity.shot_task_id,
                     identity.capability_id, identity.run_id, identity.shot_attempt, nonce_hash,
                     witness_sha, envelope.decode("utf-8"), _receipt_sha(identity), now_ms,
                     identity.reservation_expires_unix_ms),
                )
                # Existing history checks current owner/key/lease after staged writes;
                # any loss rolls back nonce and reservation together.
                _, _, receipt, _, _, _ = self.submission._history_with_claim(
                    connection, digest, row,
                )
                if receipt is None or receipt.reservation_id != identity.reservation_id or (
                    receipt.state != "RESERVED_AWAITING_RENDERER"
                ):
                    raise _error(409, "RESERVATION_SCOPE_CHANGED_BEFORE_COMMIT")
                # Re-read the current owner, exact approval, paired key and immutable
                # capability receipt AFTER staged history validation. A late registry
                # change cannot emit a fresh send permit or consume the nonce.
                confirmed = self.submission._active_scope(
                    connection, claim.revision_digest, claim.approval_id, claim.capability_id,
                    claim.worker_key_id, claim.executor_id,
                )
                cap = confirmed.capability
                if (
                    confirmed.approval_scope_sha256 != claim.approval_scope_sha256
                    or confirmed.public_key_hex != prior["worker_public_key_hex"]
                    or cap.operator_receipt_sha256 != prior["capability_receipt_sha256"]
                    or cap.build_sha256 != witness.build_sha256
                    or cap.renderer_contract_sha256 != witness.renderer_contract_sha256
                    or cap.runtime_manifest_sha256 != witness.runtime_manifest_sha256
                ):
                    raise _error(409, "RESERVATION_SCOPE_CHANGED_BEFORE_COMMIT")
                final_ms = _unix_ms(_utc_now())
                final_cutoff = min(lease.expires_ms, _unix_ms(
                    datetime.fromisoformat(confirmed.approval["expires_at"]),
                ))
                if not now_ms <= final_ms < final_cutoff:
                    raise _error(409, "RESERVATION_SCOPE_CHANGED_BEFORE_COMMIT")
                if cap.post_enabled:
                    if final_ms >= challenge["expires_unix_ms"]:
                        raise _error(409, "RESERVATION_NONCE_EXPIRED_BEFORE_POST_AUTHORITY")
                    # No second durable authority or token. The accepted nonce has
                    # already been consumed; exact historical replay above always
                    # returns the false-only receipt. Native must journal BEFORE
                    # one actual POST and obey the immutable cutoff.
                    return FreshPreparedDirectorPostReceipt(
                        **receipt.model_dump(exclude={"can_post"}),
                    )
                return receipt
        except (ValueError, TypeError, KeyError, AttributeError, sqlite3.IntegrityError) as error:
            raise _error(409, "RESERVATION_CONFLICT") from error

    def history(
        self, digest: str, reservation_id: str | None = None,
    ) -> PreparedDirectorReservationReceipt:
        with self.database.transaction() as connection:
            _, _, history, _ = self._read(connection, digest)
            for entry in reversed(history):
                if reservation_id is None or entry.reservation.reservation_id == reservation_id:
                    return entry.reservation
            raise _error(404, "RESERVATION_NOT_FOUND")
