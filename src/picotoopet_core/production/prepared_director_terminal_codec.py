"""Pure historical terminal proof; no journal reader, signer, settlement or renderer."""

from __future__ import annotations

from typing import Annotated, Literal

from pydantic import ConfigDict, Field, StrictInt, TypeAdapter, model_validator

from .prepared_director_availability import (
    MAX_UNIX_MS,
    ExactSignature,
    ExactUuid,
    NonzeroSha256,
    _domain_payload,
    _strict_object,
    _verify_exact_signature,
)
from .prepared_director_reservation_codec import PreparedDirectorReservationScope

TERMINAL_SCHEMA = "picotoopet.prepared-director-terminal-witness/1"
MAX_TERMINAL_BYTES = 64 << 10


class PreparedDirectorTerminalScope(PreparedDirectorReservationScope):
    """Prior exact reservation and historical submitted marker/run evidence."""

    reservation_id: ExactUuid
    reservation_witness_sha256: NonzeroSha256
    reservation_receipt_sha256: NonzeroSha256
    prompt_id: ExactUuid
    submitted_journal_sha256: NonzeroSha256
    history_sha256: NonzeroSha256

    @model_validator(mode="after")
    def _exact_prompt_identity(self) -> PreparedDirectorTerminalScope:
        if (
            self.prompt_id != self.run_id
            or self.reservation_id in {self.project_task_id, self.shot_task_id, self.lease_id,
                                       self.project_attempt_id, self.run_id}
            or (self.shot_attempt == 2 and (
                self.reservation_id == self.previous_run_id
                or self.reservation_receipt_sha256 in {
                    self.previous_terminal_receipt_sha256, self.previous_reservation_receipt_sha256,
                }
            ))
        ):
            raise ValueError("PREPARED_DIRECTOR_TERMINAL_EXECUTION_ID_INVALID")
        return self


class _TerminalUnsigned(PreparedDirectorTerminalScope):
    model_config = ConfigDict(
        extra="forbid", frozen=True, validate_by_alias=True,
        validate_by_name=False, serialize_by_alias=True,
    )
    schema_id: Literal["picotoopet.prepared-director-terminal-witness/1"] = Field(alias="schema")
    nonce: NonzeroSha256
    expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)


class PreparedDirectorTerminalSuccess(_TerminalUnsigned):
    outcome: Literal["succeeded"]
    output_sha256: NonzeroSha256
    output_bytes: StrictInt = Field(ge=1, lt=128 << 20)
    output_width: StrictInt = Field(ge=576, le=576)
    output_height: StrictInt = Field(ge=1024, le=1024)
    output_frames: StrictInt
    output_fps: StrictInt = Field(ge=24, le=24)
    output_mime_type: Literal["video/mp4"]
    media_probe_sha256: NonzeroSha256

    @model_validator(mode="after")
    def _exact_frame_budget(self) -> PreparedDirectorTerminalSuccess:
        if self.output_frames != self.frames:
            raise ValueError("PREPARED_DIRECTOR_TERMINAL_FRAME_MISMATCH")
        return self


class PreparedDirectorTerminalFailure(_TerminalUnsigned):
    outcome: Literal["known_failure"]
    failure_code: Literal["COMFY_EXECUTION_FAILED"]


class PreparedDirectorTerminalSuccessWitness(PreparedDirectorTerminalSuccess):
    signature: ExactSignature


class PreparedDirectorTerminalFailureWitness(PreparedDirectorTerminalFailure):
    signature: ExactSignature


PreparedDirectorTerminalUnsigned = Annotated[
    PreparedDirectorTerminalSuccess | PreparedDirectorTerminalFailure,
    Field(discriminator="outcome"),
]
PreparedDirectorTerminalWitness = Annotated[
    PreparedDirectorTerminalSuccessWitness | PreparedDirectorTerminalFailureWitness,
    Field(discriminator="outcome"),
]
_UNSIGNED = TypeAdapter(PreparedDirectorTerminalUnsigned)
_WITNESS = TypeAdapter(PreparedDirectorTerminalWitness)


def _parse_terminal(raw: bytes) -> dict[str, object]:
    return _strict_object(raw, maximum_bytes=MAX_TERMINAL_BYTES, require_revision_span=False)


def parse_terminal_unsigned(raw: bytes) -> PreparedDirectorTerminalUnsigned:
    return _UNSIGNED.validate_python(_parse_terminal(raw))


def parse_terminal_witness(raw: bytes) -> PreparedDirectorTerminalWitness:
    """Strict parse only; no assertion of actual historical evidence or current authority."""
    return _WITNESS.validate_python(_parse_terminal(raw))


def encode_unsigned_terminal_payload(raw: bytes) -> bytes:
    return _domain_payload(parse_terminal_unsigned(raw), TERMINAL_SCHEMA)


def encode_signed_terminal_payload(raw: bytes) -> bytes:
    return _domain_payload(parse_terminal_witness(raw), TERMINAL_SCHEMA)


def verify_terminal_witness(
    raw: bytes, expected_unsigned: bytes, registered_public_key: bytes, now_unix_ms: int,
) -> PreparedDirectorTerminalWitness:
    """Verify exact independently expected historical proof, not the renderer/output itself."""
    witness = parse_terminal_witness(raw)
    expected = parse_terminal_unsigned(expected_unsigned)
    _verify_exact_signature(
        _domain_payload(witness, TERMINAL_SCHEMA), _domain_payload(expected, TERMINAL_SCHEMA),
        witness.worker_key_id, witness.signature, witness.expires_unix_ms,
        registered_public_key, now_unix_ms, error_prefix="PREPARED_DIRECTOR_TERMINAL",
    )
    return witness
