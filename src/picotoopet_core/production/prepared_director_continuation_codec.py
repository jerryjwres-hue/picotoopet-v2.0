"""Pure project lease continuation proof; no bearer, lease mutation or POST authority."""

from __future__ import annotations

from typing import Annotated, Literal

from pydantic import BaseModel, ConfigDict, Field, StrictInt, TypeAdapter, model_validator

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

CONTINUATION_SCHEMA = "picotoopet.prepared-director-project-lease-continuation/1"
MAX_CONTINUATION_BYTES = 64 << 10
MAX_EFFECTIVE_LEASE_MS = 120_000
MAX_CONTINUATIONS = 2048


class PreparedDirectorContinuationScope(BaseModel):
    """Exact original project and prior effective lease, not the raw bearer."""

    model_config = ConfigDict(extra="forbid", frozen=True)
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
    project_attempt_id: ExactUuid
    initial_lease_receipt_sha256: NonzeroSha256
    prior_effective_lease_receipt_sha256: NonzeroSha256
    prior_lease_id: ExactUuid
    prior_lease_token_sha256: NonzeroSha256
    prior_effective_lease_expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)
    continuation_index: StrictInt = Field(ge=1, le=MAX_CONTINUATIONS)
    next_lease_id: ExactUuid
    next_lease_expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)

    @model_validator(mode="after")
    def _original_and_chain_identity(self) -> PreparedDirectorContinuationScope:
        if (
            len({self.project_task_id, self.project_attempt_id, self.prior_lease_id}) != 3
            or self.next_lease_id in {self.project_task_id, self.project_attempt_id}
            or (self.continuation_index == 1) != (
                self.prior_effective_lease_receipt_sha256 == self.initial_lease_receipt_sha256
            )
            or self.next_lease_expires_unix_ms <= self.prior_effective_lease_expires_unix_ms
        ):
            raise ValueError("PREPARED_DIRECTOR_CONTINUATION_CHAIN_INVALID")
        return self


class _ContinuationUnsigned(PreparedDirectorContinuationScope):
    model_config = ConfigDict(
        extra="forbid", frozen=True, validate_by_alias=True,
        validate_by_name=False, serialize_by_alias=True,
    )
    schema_id: Literal["picotoopet.prepared-director-project-lease-continuation/1"] = Field(
        alias="schema",
    )
    nonce: NonzeroSha256
    expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)

    @model_validator(mode="after")
    def _challenge_within_next_lease(self) -> _ContinuationUnsigned:
        if self.expires_unix_ms > self.next_lease_expires_unix_ms:
            raise ValueError("PREPARED_DIRECTOR_CONTINUATION_CHALLENGE_CUTOFF_INVALID")
        return self


class PreparedDirectorHeartbeat(_ContinuationUnsigned):
    mode: Literal["heartbeat"]

    @model_validator(mode="after")
    def _same_active_lease(self) -> PreparedDirectorHeartbeat:
        if (
            self.next_lease_id != self.prior_lease_id
            or self.expires_unix_ms > self.prior_effective_lease_expires_unix_ms
            or self.next_lease_expires_unix_ms - self.prior_effective_lease_expires_unix_ms
            > MAX_EFFECTIVE_LEASE_MS
        ):
            raise ValueError("PREPARED_DIRECTOR_HEARTBEAT_SCOPE_INVALID")
        return self


class PreparedDirectorTerminalRecovery(_ContinuationUnsigned):
    mode: Literal["recover_after_terminal"]
    settled_terminal_receipt_sha256: NonzeroSha256

    @model_validator(mode="after")
    def _different_expired_lease(self) -> PreparedDirectorTerminalRecovery:
        if (
            self.next_lease_id == self.prior_lease_id
            or self.expires_unix_ms <= self.prior_effective_lease_expires_unix_ms
        ):
            raise ValueError("PREPARED_DIRECTOR_RECOVERY_SCOPE_INVALID")
        return self


class PreparedDirectorHeartbeatWitness(PreparedDirectorHeartbeat):
    signature: ExactSignature


class PreparedDirectorTerminalRecoveryWitness(PreparedDirectorTerminalRecovery):
    signature: ExactSignature


PreparedDirectorContinuationUnsigned = Annotated[
    PreparedDirectorHeartbeat | PreparedDirectorTerminalRecovery, Field(discriminator="mode"),
]
PreparedDirectorContinuationWitness = Annotated[
    PreparedDirectorHeartbeatWitness | PreparedDirectorTerminalRecoveryWitness,
    Field(discriminator="mode"),
]
_UNSIGNED = TypeAdapter(PreparedDirectorContinuationUnsigned)
_WITNESS = TypeAdapter(PreparedDirectorContinuationWitness)


def _parse_continuation(raw: bytes) -> dict[str, object]:
    return _strict_object(raw, maximum_bytes=MAX_CONTINUATION_BYTES, require_revision_span=False)


def parse_continuation_unsigned(raw: bytes) -> PreparedDirectorContinuationUnsigned:
    return _UNSIGNED.validate_python(_parse_continuation(raw))


def parse_continuation_witness(raw: bytes) -> PreparedDirectorContinuationWitness:
    """Strict parse only; no actual prior lease, terminal receipt or current authorization."""
    return _WITNESS.validate_python(_parse_continuation(raw))


def encode_unsigned_continuation_payload(raw: bytes) -> bytes:
    return _domain_payload(parse_continuation_unsigned(raw), CONTINUATION_SCHEMA)


def encode_signed_continuation_payload(raw: bytes) -> bytes:
    return _domain_payload(parse_continuation_witness(raw), CONTINUATION_SCHEMA)


def verify_continuation_witness(
    raw: bytes, expected_unsigned: bytes, registered_public_key: bytes, now_unix_ms: int,
) -> PreparedDirectorContinuationWitness:
    """Verify exact expected proof and time mode, not the DB lease/terminal or bearer itself."""
    witness = parse_continuation_witness(raw)
    expected = parse_continuation_unsigned(expected_unsigned)
    _verify_exact_signature(
        _domain_payload(witness, CONTINUATION_SCHEMA),
        _domain_payload(expected, CONTINUATION_SCHEMA),
        witness.worker_key_id, witness.signature, witness.expires_unix_ms,
        registered_public_key, now_unix_ms, error_prefix="PREPARED_DIRECTOR_CONTINUATION",
    )
    if (
        not 0 < witness.next_lease_expires_unix_ms - now_unix_ms <= MAX_EFFECTIVE_LEASE_MS
        or (witness.mode == "heartbeat"
            and now_unix_ms >= witness.prior_effective_lease_expires_unix_ms)
        or (witness.mode == "recover_after_terminal"
            and now_unix_ms < witness.prior_effective_lease_expires_unix_ms)
    ):
        raise ValueError("PREPARED_DIRECTOR_CONTINUATION_TIME_INVALID")
    return witness
