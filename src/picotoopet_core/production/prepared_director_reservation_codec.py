"""Pure single-shot reservation proof; no signer, bearer, DB or renderer authority."""

from __future__ import annotations

from typing import Literal

from pydantic import ConfigDict, Field, StrictInt, field_validator, model_validator

from .prepared_director_availability import (
    MAX_UNIX_MS,
    ExactSignature,
    ExactUuid,
    ExecutorId,
    NonzeroSha256,
    WorkerKeyId,
    _domain_payload,
    _strict_object,
    _verify_exact_signature,
)
from .prepared_director_claim_codec import PreparedDirectorClaimShot

RESERVATION_SCHEMA = "picotoopet.prepared-director-reservation-witness/1"
MAX_RESERVATION_BYTES = 64 << 10
_PREVIOUS_FIELDS = {
    "previous_terminal_receipt_sha256", "previous_reservation_receipt_sha256",
    "previous_run_id", "previous_prompt_id",
}


def _omitted(value: object) -> bool:
    return value is None


class PreparedDirectorReservationScope(PreparedDirectorClaimShot):
    """One exact issued shot and native logical run under the prior claim and lease."""

    project_task_id: ExactUuid
    revision_digest: NonzeroSha256
    approval_id: ExactUuid
    approval_scope_sha256: NonzeroSha256
    capability_id: ExactUuid
    worker_key_id: WorkerKeyId
    executor_id: ExecutorId
    producer_profile: Literal["production.prepared-director-comfyui.v1"]
    build_sha256: NonzeroSha256
    renderer_contract_sha256: NonzeroSha256
    runtime_manifest_sha256: NonzeroSha256
    accepted_witness_sha256: NonzeroSha256
    shot_mapping_sha256: NonzeroSha256
    claim_witness_sha256: NonzeroSha256
    lease_receipt_sha256: NonzeroSha256
    lease_id: ExactUuid
    project_attempt_id: ExactUuid
    lease_token_sha256: NonzeroSha256
    frames: StrictInt
    shot_attempt: StrictInt = Field(ge=1, le=2)
    run_id: ExactUuid
    # Pydantic>=2.12 (declared requirement): absent fields do not serialize
    # as null, preserving byte-exact first-attempt canonical signed proofs.
    previous_terminal_receipt_sha256: NonzeroSha256 | None = Field(
        default=None, exclude_if=_omitted,
    )
    previous_reservation_receipt_sha256: NonzeroSha256 | None = Field(
        default=None, exclude_if=_omitted,
    )
    previous_run_id: ExactUuid | None = Field(default=None, exclude_if=_omitted)
    previous_prompt_id: ExactUuid | None = Field(default=None, exclude_if=_omitted)

    @model_validator(mode="before")
    @classmethod
    def _closed_attempt_shape(cls, value: object) -> object:
        if isinstance(value, dict):
            attempt = value.get("shot_attempt")
            present = _PREVIOUS_FIELDS & value.keys()
            if (
                type(attempt) is not int or attempt not in (1, 2)
                or (attempt == 1 and present)
                or (attempt == 2 and present != _PREVIOUS_FIELDS)
            ):
                raise ValueError("PREPARED_DIRECTOR_RESERVATION_ATTEMPT_SHAPE_INVALID")
        return value

    @field_validator("frames")
    @classmethod
    def _frame_budget(cls, frames: int) -> int:
        if frames not in (49, 65, 97, 121):
            raise ValueError("PREPARED_DIRECTOR_RESERVATION_FRAMES_INVALID")
        return frames

    @model_validator(mode="after")
    def _distinct_execution_ids(self) -> PreparedDirectorReservationScope:
        current_ids = {self.project_task_id, self.shot_task_id, self.lease_id,
                       self.project_attempt_id, self.run_id}
        if len(current_ids) != 5:
            raise ValueError("PREPARED_DIRECTOR_RESERVATION_EXECUTION_ID_ALIAS")
        if self.shot_attempt == 2 and (
            self.previous_terminal_receipt_sha256 is None
            or self.previous_reservation_receipt_sha256 is None
            or self.previous_terminal_receipt_sha256 == self.previous_reservation_receipt_sha256
            or self.previous_run_id is None or self.previous_prompt_id != self.previous_run_id
            or self.previous_run_id in current_ids
        ):
            raise ValueError("PREPARED_DIRECTOR_RESERVATION_RETRY_PROOF_INVALID")
        return self


class PreparedDirectorReservationUnsigned(PreparedDirectorReservationScope):
    model_config = ConfigDict(
        extra="forbid", frozen=True, validate_by_alias=True,
        validate_by_name=False, serialize_by_alias=True,
    )
    schema_id: Literal["picotoopet.prepared-director-reservation-witness/1"] = Field(alias="schema")
    nonce: NonzeroSha256
    expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)


class PreparedDirectorReservationWitness(PreparedDirectorReservationUnsigned):
    signature: ExactSignature


def _parse_reservation(raw: bytes) -> dict[str, object]:
    return _strict_object(
        raw, maximum_bytes=MAX_RESERVATION_BYTES, require_revision_span=False,
    )


def parse_reservation_witness(raw: bytes) -> PreparedDirectorReservationWitness:
    """Strict parse only; never verify actual runtime or current reservation authority."""
    return PreparedDirectorReservationWitness.model_validate(_parse_reservation(raw))


def encode_unsigned_reservation_payload(raw: bytes) -> bytes:
    value = PreparedDirectorReservationUnsigned.model_validate(_parse_reservation(raw))
    return _domain_payload(value, RESERVATION_SCHEMA)


def encode_signed_reservation_payload(raw: bytes) -> bytes:
    return _domain_payload(parse_reservation_witness(raw), RESERVATION_SCHEMA)


def verify_reservation_witness(
    raw: bytes, expected_unsigned: bytes, registered_public_key: bytes, now_unix_ms: int,
) -> PreparedDirectorReservationWitness:
    """Verify an independently expected exact proof, not the grant/lease or bearer itself."""
    witness = parse_reservation_witness(raw)
    expected = PreparedDirectorReservationUnsigned.model_validate(
        _parse_reservation(expected_unsigned)
    )
    _verify_exact_signature(
        _domain_payload(witness, RESERVATION_SCHEMA), _domain_payload(expected, RESERVATION_SCHEMA),
        witness.worker_key_id, witness.signature, witness.expires_unix_ms,
        registered_public_key, now_unix_ms, error_prefix="PREPARED_DIRECTOR_RESERVATION",
    )
    return witness
