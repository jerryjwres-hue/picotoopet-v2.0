"""Pure closed availability witness codec; no signer, provenance or execution authority."""

from __future__ import annotations

import hashlib
import hmac
import json
from typing import Annotated, Literal

from pydantic import (
    AfterValidator,
    BaseModel,
    ConfigDict,
    Field,
    StrictInt,
    StrictStr,
    model_validator,
)

from picotoopet_core.security.worker_pairing import _verify_ed25519

from .prepared_project_models import (
    MAX_REVISION_BYTES,
    PreparedProjectRevision,
    Sha256,
    _exact_ascii,
    _reject_number,
    _unique_pairs,
    canonical_project_bytes,
)

AVAILABILITY_SCHEMA = "picotoopet.prepared-director-availability-witness/1"
MAX_AVAILABILITY_BYTES = 160 << 10
MAX_UNIX_MS = 253402300799999
CHALLENGE_TTL_MS = 30_000


def _nonzero(value: str) -> str:
    if not any(character != "0" for character in value):
        raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_ZERO_DIGEST")
    return value


def _non_nil_uuid(value: str) -> str:
    if value == "00000000-0000-0000-0000-000000000000":
        raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_UUID_INVALID")
    return value


NonzeroSha256 = Annotated[Sha256, AfterValidator(_nonzero)]
ExactUuid = Annotated[
    StrictStr,
    _exact_ascii(
        r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
        "PREPARED_DIRECTOR_AVAILABILITY_UUID_INVALID",
    ),
    AfterValidator(_non_nil_uuid),
]
WorkerKeyId = Annotated[
    StrictStr, _exact_ascii(r"wk-[0-9a-f]{40}", "PREPARED_DIRECTOR_AVAILABILITY_KEY_INVALID")
]
ExecutorId = Annotated[
    StrictStr, _exact_ascii(r"[A-Za-z0-9_.-]{1,120}", "PREPARED_DIRECTOR_AVAILABILITY_EXECUTOR")
]
ExactSignature = Annotated[
    StrictStr, _exact_ascii(r"[0-9a-f]{128}", "PREPARED_DIRECTOR_AVAILABILITY_SIGNATURE_INVALID"),
    AfterValidator(_nonzero),
]


class PreparedDirectorAvailabilityUnsigned(BaseModel):
    """Expected facts must eventually come from Core's locked challenge, not this codec."""

    model_config = ConfigDict(
        extra="forbid", frozen=True, validate_by_alias=True,
        validate_by_name=False, serialize_by_alias=True,
    )
    schema_id: Literal["picotoopet.prepared-director-availability-witness/1"] = Field(
        alias="schema",
    )
    nonce: NonzeroSha256
    expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)
    capability_id: ExactUuid
    approval_id: ExactUuid
    approval_scope_sha256: NonzeroSha256
    worker_key_id: WorkerKeyId
    executor_id: ExecutorId
    producer_profile: Literal["production.prepared-director-comfyui.v1"]
    build_sha256: NonzeroSha256
    renderer_contract_sha256: NonzeroSha256
    runtime_manifest_sha256: NonzeroSha256
    revision_digest: NonzeroSha256
    revision: PreparedProjectRevision

    @model_validator(mode="after")
    def _revision_identity(self) -> PreparedDirectorAvailabilityUnsigned:
        canonical = canonical_project_bytes(self.revision)
        if (
            len(canonical) > MAX_REVISION_BYTES
            or not hmac.compare_digest(hashlib.sha256(canonical).hexdigest(), self.revision_digest)
        ):
            raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_REVISION_MISMATCH")
        return self


class PreparedDirectorAvailabilityWitness(PreparedDirectorAvailabilityUnsigned):
    signature: ExactSignature


def _skip_json_space(text: str, offset: int) -> int:
    while offset < len(text) and text[offset] in " \t\r\n":
        offset += 1
    return offset


def _check_revision_raw_span(text: str, decoder: json.JSONDecoder) -> None:
    """Input already strict JSON. Use stdlib raw_decode to measure the exact nested value."""
    cursor = _skip_json_space(text, 0) + 1  # opening object brace
    while True:
        cursor = _skip_json_space(text, cursor)
        if text[cursor] == "}":
            break
        key, key_end = decoder.raw_decode(text, cursor)
        value_start = _skip_json_space(text, _skip_json_space(text, key_end) + 1)
        _, value_end = decoder.raw_decode(text, value_start)
        if key == "revision":
            if len(text[value_start:value_end].encode("utf-8")) > MAX_REVISION_BYTES:
                raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_NESTED_BYTES_INVALID")
            return
        cursor = _skip_json_space(text, value_end)
        if text[cursor] == "}":
            break
        cursor += 1  # comma; entire document already parsed
    raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_REVISION_MISSING")


def _strict_object(
    raw: bytes, *, maximum_bytes: int = MAX_AVAILABILITY_BYTES,
    require_revision_span: bool = True,
) -> dict[str, object]:
    if type(raw) is not bytes or not 0 < len(raw) <= maximum_bytes:
        raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_BYTES_INVALID")
    try:
        text = raw.decode("utf-8")
        decoder = json.JSONDecoder(
            object_pairs_hook=_unique_pairs,
            parse_float=_reject_number,
            parse_constant=_reject_number,
        )
        parsed = decoder.decode(text)
        if type(parsed) is not dict:
            raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_OBJECT_INVALID")
        if require_revision_span:
            _check_revision_raw_span(text, decoder)
        return parsed
    except RecursionError as error:
        raise ValueError("PREPARED_DIRECTOR_AVAILABILITY_DEPTH_INVALID") from error


def _domain_payload(value: BaseModel, schema: str) -> bytes:
    body = json.dumps(
        value.model_dump(mode="json", by_alias=True, exclude={"signature"}),
        ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False,
    ).encode("utf-8")
    return (schema + "\n").encode("ascii") + body


def _payload(value: PreparedDirectorAvailabilityUnsigned) -> bytes:
    return _domain_payload(value, AVAILABILITY_SCHEMA)


def encode_unsigned_availability_payload(raw: bytes) -> bytes:
    return _payload(PreparedDirectorAvailabilityUnsigned.model_validate(_strict_object(raw)))


def parse_availability_witness(raw: bytes) -> PreparedDirectorAvailabilityWitness:
    """Strict parse only, not verified signature or authority."""
    return PreparedDirectorAvailabilityWitness.model_validate(_strict_object(raw))


def encode_signed_availability_payload(raw: bytes) -> bytes:
    """Parse an envelope for canonical payload only, never validate its signature."""
    return _payload(parse_availability_witness(raw))


def verify_availability_witness(
    raw: bytes, expected_unsigned: bytes, registered_public_key: bytes, now_unix_ms: int,
) -> PreparedDirectorAvailabilityWitness:
    """Verify bytes and signature only; the caller must establish current expected authority."""
    witness = parse_availability_witness(raw)
    expected = PreparedDirectorAvailabilityUnsigned.model_validate(
        _strict_object(expected_unsigned)
    )
    _verify_exact_signature(
        _payload(witness), _payload(expected), witness.worker_key_id,
        witness.signature, witness.expires_unix_ms, registered_public_key, now_unix_ms,
        error_prefix="PREPARED_DIRECTOR_AVAILABILITY",
    )
    return witness


def _verify_exact_signature(
    payload: bytes, expected_payload: bytes, worker_key_id: str, signature: str,
    expires_unix_ms: int, registered_public_key: bytes, now_unix_ms: int, *,
    error_prefix: str,
) -> None:
    """Pure shared verification primitive, called only after domain-specific strict parsing."""
    if not hmac.compare_digest(payload, expected_payload):
        raise ValueError(error_prefix + "_EXPECTATION_MISMATCH")
    if (
        type(now_unix_ms) is not int or not 1 <= now_unix_ms <= MAX_UNIX_MS
        or not 0 < expires_unix_ms - now_unix_ms <= CHALLENGE_TTL_MS
    ):
        raise ValueError(error_prefix + "_EXPIRED_OR_UNBOUNDED")
    if (
        type(registered_public_key) is not bytes
        or len(registered_public_key) != 32 or registered_public_key == bytes(32)
        or worker_key_id != "wk-" + hashlib.sha256(registered_public_key).hexdigest()[:40]
    ):
        raise ValueError(error_prefix + "_KEY_MISMATCH")
    try:
        _verify_ed25519(registered_public_key.hex(), signature, payload)
    except ValueError as error:
        raise ValueError(error_prefix + "_SIGNATURE_INVALID") from error
