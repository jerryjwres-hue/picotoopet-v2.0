"""Dedicated signed effective project lease chain; no original cutoff extension or POST."""

from __future__ import annotations

import hmac
import secrets
import sqlite3
from dataclasses import dataclass
from datetime import UTC, datetime
from sqlite3 import Connection, Row
from typing import TYPE_CHECKING, Literal
from uuid import uuid4

from pydantic import Field, StrictInt

from picotoopet_core.domain.enums import TaskStatus
from picotoopet_core.queue.protected_task_types import PREPARED_PROJECT_TASK_TYPE

from .prepared_director_availability import (
    CHALLENGE_TTL_MS,
    MAX_UNIX_MS,
    ExactUuid,
    NonzeroSha256,
    PreparedDirectorAvailabilityUnsigned,
    _strict_object,
)
from .prepared_director_claim import PreparedDirectorClaimReceipt, _from_ms, _LeaseIdentity
from .prepared_director_continuation_codec import (
    CONTINUATION_SCHEMA,
    MAX_CONTINUATION_BYTES,
    MAX_CONTINUATIONS,
    MAX_EFFECTIVE_LEASE_MS,
    PreparedDirectorContinuationScope,
    PreparedDirectorContinuationUnsigned,
    PreparedDirectorContinuationWitness,
    encode_unsigned_continuation_payload,
    parse_continuation_unsigned,
    parse_continuation_witness,
    verify_continuation_witness,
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
    from .prepared_director_reservation import ShotExecution
    from .prepared_director_terminal import PreparedDirectorTerminalReceipt

_CHALLENGES = "prepared_director_continuation_challenges"
_CONTINUATIONS = "prepared_director_lease_continuations"
_REQUEST_FIELDS = {
    "mode",
    "revision_digest",
    "project_task_id",
    "initial_lease_receipt_sha256",
    "prior_effective_lease_receipt_sha256",
    "prior_effective_lease_expires_unix_ms",
    "prior_lease_id",
    "continuation_index",
}


def _utc_now() -> datetime:
    return datetime.now(UTC)


def _omitted(value: object) -> bool:
    return value is None


class PreparedDirectorContinuationReceipt(PreparedDirectorContinuationScope):
    mode: Literal["heartbeat", "recover_after_terminal"]
    settled_terminal_receipt_sha256: NonzeroSha256 | None = Field(
        default=None,
        exclude_if=_omitted,
    )
    continuation_id: ExactUuid
    continuation_witness_sha256: NonzeroSha256
    accepted_at_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)
    effective_lease_token_sha256: NonzeroSha256
    continuation_receipt_sha256: NonzeroSha256
    state: Literal["LEASE_CONTINUATION_ACTIVE", "LEASE_CONTINUATION_HELD"]
    hold_reason: str | None
    can_post: Literal[False] = False
    can_publish: Literal[False] = False


class FreshPreparedDirectorContinuationReceipt(PreparedDirectorContinuationReceipt):
    lease_token: NonzeroSha256


@dataclass(frozen=True, slots=True)
class EffectiveLease:
    receipt_sha256: str
    lease_id: str
    token_sha256: str
    expires_ms: int
    accepted_ms: int
    index: int


def effective_lease(
    initial: _LeaseIdentity,
    initial_sha: str,
    chain: tuple[PreparedDirectorContinuationReceipt, ...],
) -> EffectiveLease:
    if not chain:
        return EffectiveLease(
            initial_sha,
            initial.lease_id,
            initial.lease_token_sha256,
            initial.lease_expires_unix_ms,
            initial.claimed_at_unix_ms,
            0,
        )
    last = chain[-1]
    return EffectiveLease(
        last.continuation_receipt_sha256,
        last.next_lease_id,
        last.effective_lease_token_sha256,
        last.next_lease_expires_unix_ms,
        last.accepted_at_unix_ms,
        last.continuation_index,
    )


def _envelope(witness: PreparedDirectorContinuationWitness) -> bytes:
    return _canonical(witness.model_dump(mode="json", by_alias=True))


def _unsigned_raw(value: PreparedDirectorContinuationUnsigned) -> bytes:
    return _canonical(value.model_dump(mode="json", by_alias=True, exclude={"signature"}))


def _expected(
    availability: PreparedDirectorAvailabilityUnsigned,
    initial: _LeaseIdentity,
    initial_sha: str,
    prior: EffectiveLease,
    *,
    mode: str,
    nonce: str,
    expires_ms: int,
    next_id: str,
    next_expiry: int,
    terminal_sha: str | None,
) -> PreparedDirectorContinuationUnsigned:
    context = availability.model_dump(
        mode="json",
        by_alias=True,
        exclude={
            "schema_id",
            "nonce",
            "expires_unix_ms",
            "revision",
            "signature",
        },
    )
    evidence = (
        {"settled_terminal_receipt_sha256": terminal_sha}
        if mode == "recover_after_terminal"
        else {}
    )
    return parse_continuation_unsigned(
        _canonical(
            {
                **context,
                "schema": CONTINUATION_SCHEMA,
                "nonce": nonce,
                "expires_unix_ms": expires_ms,
                "mode": mode,
                "project_task_id": initial.project_task_id,
                "accepted_witness_sha256": initial.accepted_witness_sha256,
                "shot_mapping_sha256": initial.shot_mapping_sha256,
                "claim_witness_sha256": initial.claim_witness_sha256,
                "project_attempt_id": initial.attempt_id,
                "initial_lease_receipt_sha256": initial_sha,
                "prior_effective_lease_receipt_sha256": prior.receipt_sha256,
                "prior_lease_id": prior.lease_id,
                "prior_lease_token_sha256": prior.token_sha256,
                "prior_effective_lease_expires_unix_ms": prior.expires_ms,
                "continuation_index": prior.index + 1,
                "next_lease_id": next_id,
                "next_lease_expires_unix_ms": next_expiry,
                **evidence,
            }
        )
    )


def _stored_expected(
    connection: Connection,
    availability: PreparedDirectorAvailabilityUnsigned,
    availability_challenge: Row,
    initial: _LeaseIdentity,
    initial_sha: str,
    prior: EffectiveLease,
    challenge: Row,
    witness: PreparedDirectorContinuationWitness,
) -> PreparedDirectorContinuationUnsigned:
    expected = _expected(
        availability,
        initial,
        initial_sha,
        prior,
        mode=challenge["mode"],
        nonce=witness.nonce,
        expires_ms=challenge["expires_unix_ms"],
        next_id=challenge["next_lease_id"],
        next_expiry=challenge["next_lease_expires_unix_ms"],
        terminal_sha=challenge["settled_terminal_receipt_sha256"],
    )
    if (
        challenge["nonce_digest"] != _sha(witness.nonce.encode("ascii"))
        or challenge["project_task_id"] != initial.project_task_id
        or challenge["continuation_index"] != expected.continuation_index
        or challenge["prior_effective_lease_receipt_sha256"] != prior.receipt_sha256
        or challenge["approval_scope_sha256"] != initial.approval_scope_sha256
        or challenge["worker_public_key_hex"] != availability_challenge["worker_public_key_hex"]
        or challenge["capability_receipt_sha256"]
        != availability_challenge["capability_receipt_sha256"]
        or challenge["issued_at_unix_ms"] < prior.accepted_ms
        or not 0 < challenge["expires_unix_ms"] - challenge["issued_at_unix_ms"] <= CHALLENGE_TTL_MS
        or _unsigned_raw(expected) != _unsigned_raw(witness)
        or challenge["expected_payload_sha256"]
        != _sha(encode_unsigned_continuation_payload(_unsigned_raw(expected)))
        or _nonce_in_other_purpose(connection, challenge["nonce_digest"], _CHALLENGES)
    ):
        raise ValueError("stored continuation challenge mismatch")
    return expected


def _identity(witness: PreparedDirectorContinuationWitness, row: Row | dict) -> dict:
    return {
        **witness.model_dump(
            mode="json", exclude={"schema_id", "nonce", "expires_unix_ms", "signature"}
        ),
        **{
            name: row[name]
            for name in (
                "continuation_id",
                "continuation_witness_sha256",
                "accepted_at_unix_ms",
                "effective_lease_token_sha256",
            )
        },
    }


def _receipt_sha(identity: dict) -> str:
    return _sha(
        _canonical(
            {
                "schema": "picotoopet.prepared-director-project-lease-continuation-receipt/1",
                **identity,
            }
        )
    )


def read_continuation_chain_locked(
    connection: Connection,
    availability: PreparedDirectorAvailabilityUnsigned,
    availability_challenge: Row,
    initial: _LeaseIdentity,
    initial_sha: str,
) -> tuple[PreparedDirectorContinuationReceipt, ...]:
    """Verify the entire original chain. Recovery terminal linkage is checked separately
    in combined submission history AFTER the historical reservation/terminal is verified.
    """
    rows = connection.execute(
        f"SELECT * FROM {_CONTINUATIONS} WHERE project_task_id=? ORDER BY continuation_index",
        (initial.project_task_id,),
    ).fetchall()
    consumed = connection.execute(
        f"SELECT nonce_digest FROM {_CHALLENGES} WHERE project_task_id=? "
        "AND (consumed_at_unix_ms IS NOT NULL OR accepted_witness_sha256 IS NOT NULL)",
        (initial.project_task_id,),
    ).fetchall()
    if (
        len(rows) > MAX_CONTINUATIONS
        or {row["accepted_nonce_digest"] for row in rows}
        != {row["nonce_digest"] for row in consumed}
        or len(rows) != len(consumed)
    ):
        raise ValueError("continuation chain consumed proof mismatch")
    chain: list[PreparedDirectorContinuationReceipt] = []
    prior = effective_lease(initial, initial_sha, ())
    seen_leases = {initial.lease_id}
    for row in rows:
        raw = row["continuation_witness_json"].encode("utf-8")
        witness = parse_continuation_witness(raw)
        challenge = connection.execute(
            f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?",
            (row["accepted_nonce_digest"],),
        ).fetchone()
        if challenge is None:
            raise ValueError("stored continuation challenge missing")
        expected = _stored_expected(
            connection,
            availability,
            availability_challenge,
            initial,
            initial_sha,
            prior,
            challenge,
            witness,
        )
        if (
            _envelope(witness) != raw
            or _sha(raw) != row["continuation_witness_sha256"]
            or row["continuation_index"] != expected.continuation_index
            or challenge["accepted_witness_sha256"] != row["continuation_witness_sha256"]
            or challenge["consumed_at_unix_ms"] != row["accepted_at_unix_ms"]
            or not challenge["issued_at_unix_ms"]
            <= row["accepted_at_unix_ms"]
            < challenge["expires_unix_ms"]
        ):
            raise ValueError("stored continuation proof mismatch")
        verify_continuation_witness(
            raw,
            _unsigned_raw(expected),
            bytes.fromhex(challenge["worker_public_key_hex"]),
            row["accepted_at_unix_ms"],
        )
        identity = _identity(witness, row)
        if (
            row["continuation_id"]
            in seen_leases | {initial.project_task_id, initial.attempt_id, witness.next_lease_id}
            or row["accepted_at_unix_ms"] < prior.accepted_ms
            or _receipt_sha(identity) != row["continuation_receipt_sha256"]
            or (
                witness.mode == "heartbeat"
                and row["effective_lease_token_sha256"] != prior.token_sha256
            )
            or (
                witness.mode == "recover_after_terminal"
                and (
                    witness.next_lease_id in seen_leases
                    or row["effective_lease_token_sha256"]
                    in (
                        {initial.lease_token_sha256}
                        | {entry.effective_lease_token_sha256 for entry in chain}
                    )
                )
            )
        ):
            raise ValueError("stored continuation receipt mismatch")
        receipt = PreparedDirectorContinuationReceipt(
            **identity,
            continuation_receipt_sha256=row["continuation_receipt_sha256"],
            state="LEASE_CONTINUATION_ACTIVE",
            hold_reason=None,
        )
        chain.append(receipt)
        seen_leases.add(witness.next_lease_id)
        prior = effective_lease(initial, initial_sha, (receipt,))
    return tuple(chain)


def current_chain_projection(
    chain: tuple[PreparedDirectorContinuationReceipt, ...],
    hold: str | None,
) -> tuple[PreparedDirectorContinuationReceipt, ...]:
    return tuple(
        entry.model_copy(
            update={
                "state": "LEASE_CONTINUATION_HELD"
                if hold or index < len(chain) - 1
                else "LEASE_CONTINUATION_ACTIVE",
                "hold_reason": "SUPERSEDED_LEASE" if index < len(chain) - 1 else hold,
            }
        )
        for index, entry in enumerate(chain)
    )


def verify_recovery_terminal_linkage(
    chain: tuple[PreparedDirectorContinuationReceipt, ...],
    history: tuple[ShotExecution, ...],
) -> None:
    # A recovery must bind the latest exact positively settled run in a prior
    # effective lease epoch. A new reservation under this recovery may share the
    # same millisecond, but is never mistaken for its prerequisite.
    prior_receipts: set[str] = set()
    if chain:
        prior_receipts.add(chain[0].initial_lease_receipt_sha256)
    for entry in chain:
        if entry.mode == "recover_after_terminal":
            earlier = [attempt for attempt in history
                       if attempt.reservation.lease_receipt_sha256 in prior_receipts]
            if not earlier or any(
                attempt.terminal is None
                or attempt.terminal.settled_at_unix_ms > entry.accepted_at_unix_ms
                for attempt in earlier
            ):
                raise ValueError("project recovery lacks settled prior run coverage")
            terminal = earlier[-1].terminal
            assert terminal is not None
            if (
                entry.settled_terminal_receipt_sha256 != terminal.terminal_receipt_sha256
                or terminal.project_task_id != entry.project_task_id
            ):
                raise ValueError("project recovery lacks exact prior positive terminal proof")
        prior_receipts.add(entry.continuation_receipt_sha256)


class PreparedDirectorContinuationService:
    """Current scope and signed chain; never extend a past one-shot reservation cutoff."""

    def __init__(self, submission: PreparedDirectorSubmissionService) -> None:
        self.submission = submission
        self.database = submission.database

    def _read(self, connection: Connection, digest: str):
        self.submission.authority._load(connection, digest)
        row = self.submission._submission_row(connection, digest)
        if row is None:
            raise _error(404, "SUBMISSION_NOT_FOUND")
        _, claim, _, terminal, chain, _ = self.submission._history_with_claim(
            connection, digest, row,
        )
        if claim is None:
            raise _error(409, "PROJECT_CLAIM_REQUIRED")
        return (
            row,
            claim,
            terminal,
            chain,
            effective_lease(claim, claim.lease_receipt_sha256, chain),
        )

    def _current_scope(self, connection: Connection, row: Row, claim: PreparedDirectorClaimReceipt):
        scope = self.submission._active_scope(
            connection,
            claim.revision_digest,
            claim.approval_id,
            claim.capability_id,
            claim.worker_key_id,
            claim.executor_id,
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
            raise _error(409, "CONTINUATION_SCOPE_CHANGED")
        cutoff = _unix_ms(datetime.fromisoformat(scope.approval["expires_at"]))
        return availability, prior, cutoff

    @staticmethod
    def _check_prior(
        claim: PreparedDirectorClaimReceipt,
        prior: EffectiveLease,
        request: dict[str, object],
    ) -> None:
        expected = {
            "project_task_id": claim.project_task_id,
            "revision_digest": claim.revision_digest,
            "initial_lease_receipt_sha256": claim.lease_receipt_sha256,
            "prior_effective_lease_receipt_sha256": prior.receipt_sha256,
            "prior_effective_lease_expires_unix_ms": prior.expires_ms,
            "prior_lease_id": prior.lease_id,
            "continuation_index": prior.index + 1,
        }
        if (
            type(request.get("continuation_index")) is not int
            or type(request.get("prior_effective_lease_expires_unix_ms")) is not int
            or any(request.get(name) != value for name, value in expected.items())
        ):
            raise _error(409, "CONTINUATION_PRIOR_SCOPE_MISMATCH")

    def _active(
        self,
        connection: Connection,
        row: Row,
        claim: PreparedDirectorClaimReceipt,
        terminal: PreparedDirectorTerminalReceipt | None,
        prior: EffectiveLease,
        mode: str,
        terminal_sha: str | None,
        token_digest: str | None,
    ):
        availability, prior_challenge, cutoff = self._current_scope(connection, row, claim)
        now_ms = _unix_ms(_utc_now())
        if (
            prior.index >= MAX_CONTINUATIONS
            or not prior.accepted_ms <= now_ms < cutoff
            or claim.state == "SHOTS_SUCCEEDED_AWAITING_EDITORIAL_QA"
            or claim.hold_reason == "SHOT_RETRY_EXHAUSTED"
        ):
            raise _error(409, "CONTINUATION_SCOPE_NOT_ACTIVE")
        if mode == "heartbeat":
            if token_digest is None or not hmac.compare_digest(token_digest, prior.token_sha256):
                raise _error(403, "CONTINUATION_BEARER_INVALID")
            if now_ms >= prior.expires_ms or claim.hold_reason is not None:
                raise _error(409, "CONTINUATION_LEASE_NOT_ACTIVE")
        elif mode == "recover_after_terminal":
            if (
                token_digest is not None
                or now_ms < prior.expires_ms
                or terminal is None
                or terminal_sha != terminal.terminal_receipt_sha256
                or terminal.settled_at_unix_ms > now_ms
            ):
                raise _error(409, "CONTINUATION_EXPIRED_UNSETTLED_OR_BEARER_INVALID")
        else:
            raise _error(422, "CONTINUATION_MODE_INVALID")
        return availability, prior_challenge, cutoff

    def issue(self, digest: str, raw: bytes, token_digest: str | None):
        try:
            request = _strict_object(
                raw, maximum_bytes=MAX_CONTINUATION_BYTES, require_revision_span=False
            )
            mode = request.get("mode")
            extra = (
                {"settled_terminal_receipt_sha256"} if mode == "recover_after_terminal" else set()
            )
            if (
                mode not in ("heartbeat", "recover_after_terminal")
                or set(request) != _REQUEST_FIELDS | extra
            ):
                raise ValueError("continuation request shape")
        except ValueError as error:
            raise _error(422, "CONTINUATION_REQUEST_INVALID") from error
        try:
            with self.database.transaction() as connection:
                row, claim, terminal, chain, prior = self._read(connection, digest)
                self._check_prior(claim, prior, request)
                terminal_sha = request.get("settled_terminal_receipt_sha256")
                availability, prior_challenge, cutoff = self._active(
                    connection,
                    row,
                    claim,
                    terminal,
                    prior,
                    mode,
                    terminal_sha,
                    token_digest,
                )
                now_ms = _unix_ms(_utc_now())
                if (
                    connection.execute(
                        f"SELECT 1 FROM {_CHALLENGES} WHERE project_task_id=? "
                        "AND consumed_at_unix_ms IS NULL AND expires_unix_ms>?",
                        (claim.project_task_id, now_ms),
                    ).fetchone()
                    is not None
                ):
                    raise _error(409, "CONTINUATION_CHALLENGE_ALREADY_ACTIVE")
                next_expiry = min(now_ms + MAX_EFFECTIVE_LEASE_MS, cutoff)
                expires = min(
                    now_ms + CHALLENGE_TTL_MS,
                    next_expiry,
                    prior.expires_ms if mode == "heartbeat" else cutoff,
                )
                if not prior.accepted_ms <= now_ms < expires or next_expiry <= prior.expires_ms:
                    raise _error(409, "CONTINUATION_DEADLINE_NOT_ADVANCED")
                next_id = prior.lease_id if mode == "heartbeat" else str(uuid4())
                nonce = secrets.token_hex(32)
                nonce_digest = _sha(nonce.encode("ascii"))
                if _nonce_in_other_purpose(connection, nonce_digest, _CHALLENGES):
                    raise _error(409, "CONTINUATION_NONCE_CONFLICT")
                expected = _expected(
                    availability,
                    claim,
                    claim.lease_receipt_sha256,
                    prior,
                    mode=mode,
                    nonce=nonce,
                    expires_ms=expires,
                    next_id=next_id,
                    next_expiry=next_expiry,
                    terminal_sha=terminal_sha,
                )
                connection.execute(
                    f"INSERT INTO {_CHALLENGES}(nonce_digest,project_task_id,mode,"
                    "continuation_index,"
                    "prior_effective_lease_receipt_sha256,next_lease_id,next_lease_expires_unix_ms,"
                    "settled_terminal_receipt_sha256,approval_scope_sha256,worker_public_key_hex,"
                    "capability_receipt_sha256,expected_payload_sha256,issued_at_unix_ms,"
                    "expires_unix_ms) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    (
                        nonce_digest,
                        claim.project_task_id,
                        mode,
                        expected.continuation_index,
                        prior.receipt_sha256,
                        next_id,
                        next_expiry,
                        terminal_sha,
                        claim.approval_scope_sha256,
                        prior_challenge["worker_public_key_hex"],
                        prior_challenge["capability_receipt_sha256"],
                        _sha(encode_unsigned_continuation_payload(_unsigned_raw(expected))),
                        now_ms,
                        expires,
                    ),
                )
                return expected
        except (ValueError, TypeError, KeyError, sqlite3.IntegrityError) as error:
            raise _error(409, "CONTINUATION_CHALLENGE_CONFLICT") from error

    def accept(self, digest: str, raw: bytes, token_digest: str | None):
        try:
            witness = parse_continuation_witness(raw)
            envelope = _envelope(witness)
            witness_sha = _sha(envelope)
        except ValueError as error:
            raise _error(422, "CONTINUATION_WITNESS_INVALID") from error
        self.submission.authority._match_digest(digest, witness.revision_digest)
        nonce_hash = _sha(witness.nonce.encode("ascii"))
        try:
            with self.database.transaction() as connection:
                row, claim, terminal, chain, prior = self._read(connection, digest)
                if witness.continuation_index <= len(chain):
                    historical = chain[witness.continuation_index - 1]
                    accepted = connection.execute(
                        f"SELECT * FROM {_CONTINUATIONS} WHERE project_task_id=? "
                        "AND continuation_index=?",
                        (claim.project_task_id, witness.continuation_index),
                    ).fetchone()
                    if (
                        accepted is None
                        or accepted["continuation_witness_sha256"] != witness_sha
                        or accepted["continuation_witness_json"].encode("utf-8") != envelope
                        or (
                            witness.mode == "heartbeat"
                            and (
                                token_digest is None
                                or not hmac.compare_digest(
                                    token_digest,
                                    witness.prior_lease_token_sha256,
                                )
                            )
                        )
                        or (witness.mode == "recover_after_terminal" and token_digest is not None)
                    ):
                        raise _error(409, "CONTINUATION_ALREADY_RECORDED")
                    return historical
                self._check_prior(claim, prior, witness.model_dump())
                terminal_sha = getattr(witness, "settled_terminal_receipt_sha256", None)
                availability, prior_challenge, _ = self._active(
                    connection,
                    row,
                    claim,
                    terminal,
                    prior,
                    witness.mode,
                    terminal_sha,
                    token_digest,
                )
                challenge = connection.execute(
                    f"SELECT * FROM {_CHALLENGES} WHERE nonce_digest=?",
                    (nonce_hash,),
                ).fetchone()
                if challenge is None or challenge["consumed_at_unix_ms"] is not None:
                    raise _error(409, "CONTINUATION_NONCE_UNAVAILABLE")
                expected = _stored_expected(
                    connection,
                    availability,
                    prior_challenge,
                    claim,
                    claim.lease_receipt_sha256,
                    prior,
                    challenge,
                    witness,
                )
                checked_ms = _unix_ms(_utc_now())
                try:
                    verify_continuation_witness(
                        raw,
                        _unsigned_raw(expected),
                        bytes.fromhex(prior_challenge["worker_public_key_hex"]),
                        checked_ms,
                    )
                except ValueError as error:
                    raise _error(403, "CONTINUATION_WITNESS_VERIFICATION_FAILED") from error
                availability, prior_challenge, cutoff = self._active(
                    connection,
                    row,
                    claim,
                    terminal,
                    prior,
                    witness.mode,
                    terminal_sha,
                    token_digest,
                )
                _stored_expected(
                    connection,
                    availability,
                    prior_challenge,
                    claim,
                    claim.lease_receipt_sha256,
                    prior,
                    challenge,
                    witness,
                )
                now_ms = _unix_ms(_utc_now())
                if (
                    now_ms < checked_ms
                    or not prior.accepted_ms <= now_ms < cutoff
                    or not challenge["issued_at_unix_ms"] <= now_ms < challenge["expires_unix_ms"]
                    or not 0 < witness.next_lease_expires_unix_ms - now_ms <= MAX_EFFECTIVE_LEASE_MS
                    or witness.next_lease_expires_unix_ms > cutoff
                ):
                    raise _error(409, "CONTINUATION_NONCE_OR_SCOPE_EXPIRED")
                changed = connection.execute(
                    f"UPDATE {_CHALLENGES} SET consumed_at_unix_ms=?,accepted_witness_sha256=? "
                    "WHERE nonce_digest=? AND consumed_at_unix_ms IS NULL "
                    "AND issued_at_unix_ms<=? AND expires_unix_ms>?",
                    (now_ms, witness_sha, nonce_hash, now_ms, now_ms),
                )
                if changed.rowcount != 1:
                    raise _error(409, "CONTINUATION_NONCE_ALREADY_CONSUMED_OR_EXPIRED")
                token = secrets.token_hex(32) if witness.mode == "recover_after_terminal" else None
                token_hash = (
                    _sha(token.encode("ascii")) if token is not None else prior.token_sha256
                )
                identity = _identity(
                    witness,
                    {
                        "continuation_id": str(uuid4()),
                        "continuation_witness_sha256": witness_sha,
                        "accepted_at_unix_ms": now_ms,
                        "effective_lease_token_sha256": token_hash,
                    },
                )
                connection.execute(
                    f"INSERT INTO {_CONTINUATIONS}(continuation_id,project_task_id,"
                    "continuation_index,"
                    "accepted_nonce_digest,continuation_witness_sha256,continuation_witness_json,"
                    "accepted_at_unix_ms,effective_lease_token_sha256,continuation_receipt_sha256) "
                    "VALUES (?,?,?,?,?,?,?,?,?)",
                    (
                        identity["continuation_id"],
                        claim.project_task_id,
                        witness.continuation_index,
                        nonce_hash,
                        witness_sha,
                        envelope.decode("utf-8"),
                        now_ms,
                        token_hash,
                        _receipt_sha(identity),
                    ),
                )
                # Same narrow mutation as generic renew_lease, but guarded by
                # dedicated protected proof and actual prior queue receipt.
                updated = connection.execute(
                    "UPDATE tasks SET lease_expires_at=?,updated_at=? "
                    "WHERE task_id=? AND task_type=? "
                    "AND status=? AND lease_owner=? AND attempt_count=1 "
                    "AND lease_expires_at=? AND updated_at=?",
                    (
                        _from_ms(witness.next_lease_expires_unix_ms).isoformat(),
                        _from_ms(now_ms).isoformat(),
                        claim.project_task_id,
                        PREPARED_PROJECT_TASK_TYPE,
                        TaskStatus.RUNNING.value,
                        claim.executor_id,
                        _from_ms(prior.expires_ms).isoformat(),
                        _from_ms(prior.accepted_ms).isoformat(),
                    ),
                )
                if updated.rowcount != 1:
                    raise _error(409, "CONTINUATION_QUEUE_LEASE_CONFLICT")
                _, _, _, _, validated, _ = self.submission._history_with_claim(
                    connection, digest, row,
                )
                if not validated or validated[-1].state != "LEASE_CONTINUATION_ACTIVE":
                    raise _error(409, "CONTINUATION_SCOPE_CHANGED_BEFORE_COMMIT")
                _, _, final_cutoff = self._current_scope(connection, row, claim)
                if (
                    not now_ms
                    <= _unix_ms(_utc_now())
                    < min(final_cutoff, witness.next_lease_expires_unix_ms)
                ):
                    raise _error(409, "CONTINUATION_SCOPE_OR_CLOCK_CHANGED_BEFORE_COMMIT")
                receipt = validated[-1]
                if token is not None:
                    return FreshPreparedDirectorContinuationReceipt(
                        **receipt.model_dump(), lease_token=token
                    )
                return receipt
        except (ValueError, TypeError, KeyError, AttributeError, sqlite3.IntegrityError) as error:
            raise _error(409, "CONTINUATION_CONFLICT") from error

    def history(self, digest: str) -> PreparedDirectorContinuationReceipt:
        with self.database.transaction() as connection:
            _, _, _, chain, _ = self._read(connection, digest)
            if not chain:
                raise _error(404, "CONTINUATION_NOT_FOUND")
            return chain[-1]
