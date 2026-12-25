"""Pure separate claim witness; no signer, nonce, lease, DB or runtime authority."""

from __future__ import annotations

import hashlib
import hmac
import json
from typing import Literal

from pydantic import BaseModel, ConfigDict, Field, StrictInt, model_validator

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
from .prepared_project_models import MAX_SHOTS, RequestId, ShotId

CLAIM_SCHEMA = "picotoopet.prepared-director-claim-witness/1"
MAX_CLAIM_BYTES = 64 << 10


class PreparedDirectorClaimShot(BaseModel):
    """Claim actual graph identity only after the stable Core shot UUID exists."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    shot_task_id: ExactUuid
    shot_id: ShotId
    ordinal: StrictInt = Field(ge=1, le=MAX_SHOTS)
    request_id: RequestId
    recipe_sha256: NonzeroSha256
    dispatcher_fingerprint: NonzeroSha256
    graph_sha256: NonzeroSha256


class PreparedDirectorClaimUnsigned(BaseModel):
    model_config = ConfigDict(
        extra="forbid", frozen=True, validate_by_alias=True,
        validate_by_name=False, serialize_by_alias=True,
    )
    schema_id: Literal["picotoopet.prepared-director-claim-witness/1"] = Field(alias="schema")
    nonce: NonzeroSha256
    expires_unix_ms: StrictInt = Field(ge=1, le=MAX_UNIX_MS)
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
    shots: tuple[PreparedDirectorClaimShot, ...] = Field(min_length=1, max_length=MAX_SHOTS)

    @model_validator(mode="after")
    def _exact_ordered_shots(self) -> PreparedDirectorClaimUnsigned:
        ids: set[str] = set()
        names: set[str] = set()
        requests: set[str] = set()
        recipes: set[str] = set()
        fingerprints: set[str] = set()
        graphs: set[str] = set()
        for ordinal, shot in enumerate(self.shots, start=1):
            if (
                shot.ordinal != ordinal or shot.shot_task_id == self.project_task_id
                or shot.shot_task_id in ids or shot.shot_id.casefold() in names
                or shot.request_id in requests or shot.recipe_sha256 in recipes
                or shot.dispatcher_fingerprint in fingerprints or shot.graph_sha256 in graphs
            ):
                raise ValueError("PREPARED_DIRECTOR_CLAIM_SHOT_IDENTITY_INVALID")
            ids.add(shot.shot_task_id)
            names.add(shot.shot_id.casefold())
            requests.add(shot.request_id)
            recipes.add(shot.recipe_sha256)
            fingerprints.add(shot.dispatcher_fingerprint)
            graphs.add(shot.graph_sha256)
        if not hmac.compare_digest(_mapping_sha(self), self.shot_mapping_sha256):
            raise ValueError("PREPARED_DIRECTOR_CLAIM_MAPPING_MISMATCH")
        return self


class PreparedDirectorClaimWitness(PreparedDirectorClaimUnsigned):
    signature: ExactSignature


def _mapping_sha(value: PreparedDirectorClaimUnsigned) -> str:
    # Exact historical Core receipt identity, graph identities are additional signed facts.
    mapping = {
        "schema": "picotoopet.prepared-director-shot-mapping/1",
        "revision_digest": value.revision_digest, "approval_id": value.approval_id,
        "capability_id": value.capability_id, "project_task_id": value.project_task_id,
        "shots": [shot.model_dump(mode="json", exclude={"graph_sha256"})
                  for shot in value.shots],
    }
    canonical = json.dumps(
        mapping, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False,
    ).encode("utf-8")
    return hashlib.sha256(canonical).hexdigest()


def _parse_claim(raw: bytes) -> dict[str, object]:
    return _strict_object(raw, maximum_bytes=MAX_CLAIM_BYTES, require_revision_span=False)


def parse_claim_witness(raw: bytes) -> PreparedDirectorClaimWitness:
    """Parse only, no authority from raw claim data."""
    return PreparedDirectorClaimWitness.model_validate(_parse_claim(raw))


def encode_unsigned_claim_payload(raw: bytes) -> bytes:
    value = PreparedDirectorClaimUnsigned.model_validate(_parse_claim(raw))
    return _domain_payload(value, CLAIM_SCHEMA)


def encode_signed_claim_payload(raw: bytes) -> bytes:
    return _domain_payload(parse_claim_witness(raw), CLAIM_SCHEMA)


def verify_claim_witness(
    raw: bytes, expected_unsigned: bytes, registered_public_key: bytes, now_unix_ms: int,
) -> PreparedDirectorClaimWitness:
    """Verify exact independently supplied expectation and signature, not live readiness."""
    witness = parse_claim_witness(raw)
    expected = PreparedDirectorClaimUnsigned.model_validate(_parse_claim(expected_unsigned))
    _verify_exact_signature(
        _domain_payload(witness, CLAIM_SCHEMA), _domain_payload(expected, CLAIM_SCHEMA),
        witness.worker_key_id, witness.signature, witness.expires_unix_ms,
        registered_public_key, now_unix_ms, error_prefix="PREPARED_DIRECTOR_CLAIM",
    )
    return witness
