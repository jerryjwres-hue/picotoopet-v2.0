"""Exact metadata identities for a reviewed prepared project; no execution authority."""

from __future__ import annotations

import hashlib
import json
import re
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

MAX_REVISION_BYTES = 128 << 10
MAX_PLAN_BYTES = 1 << 20
MAX_RECIPE_BYTES = 16384
MAX_GUIDE_BYTES = 24 << 20
MAX_VOICE_BYTES = 4 << 20
MAX_SHOTS = 36
MAX_PLANNED_FRAMES = 24 * 120

PROJECT_SCHEMA = "picotoopet.prepared-director-project/1"
RECIPE_SCHEMA = "picotoopet.local-director-shot/1"
PRODUCER_PROFILE = "production.prepared-director-comfyui.v1"

_TEMPLATE_FRAMES: dict[str, tuple[int, ...]] = {
    "first": (49, 97, 121),
    "first-last": (121,),
    "audio": (65,),
}
_TEMPLATE_ROLES: dict[str, tuple[str, ...]] = {
    "first": ("guide",),
    "first-last": ("guide", "end_guide"),
    "audio": ("guide", "voice"),
}


def _exact_ascii(pattern: str, code: str) -> AfterValidator:
    """Use fullmatch to reject newline, Unicode and partial aliases."""

    def check(value: str) -> str:
        if re.fullmatch(pattern, value, flags=re.ASCII) is None:
            raise ValueError(code)
        return value

    return AfterValidator(check)


Sha256 = Annotated[
    StrictStr, _exact_ascii(r"[a-f0-9]{64}", "PREPARED_PROJECT_SHA256_INVALID")
]
ProjectKey = Annotated[
    StrictStr, _exact_ascii(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,79}", "PREPARED_PROJECT_KEY_INVALID")
]
SubjectKey = Annotated[
    StrictStr, _exact_ascii(r"pet:[a-z0-9][a-z0-9-]{1,63}", "PREPARED_PROJECT_SUBJECT_INVALID")
]
RequestId = Annotated[
    StrictStr, _exact_ascii(r"[a-z0-9][a-z0-9._-]{2,96}", "PREPARED_PROJECT_REQUEST_INVALID")
]
ShotId = Annotated[
    StrictStr, _exact_ascii(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,79}", "PREPARED_PROJECT_SHOT_INVALID")
]


class _Identity(BaseModel):
    # Schema aliases preserve the wire key without shadowing BaseModel.schema.
    # Only precise field names accepted; nested containers are immutable tuples.
    model_config = ConfigDict(
        extra="forbid",
        frozen=True,
        validate_by_alias=True,
        validate_by_name=False,
        serialize_by_alias=True,
    )


class PreparedMaterial(_Identity):
    role: Literal["guide", "end_guide", "voice"]
    sha256: Sha256
    bytes: StrictInt = Field(ge=1, le=MAX_GUIDE_BYTES)

    @model_validator(mode="after")
    def _voice_bound(self) -> PreparedMaterial:
        if self.role == "voice" and self.bytes > MAX_VOICE_BYTES:
            raise ValueError("PREPARED_PROJECT_MATERIAL_BYTES_INVALID")
        return self


class PreparedRecipe(_Identity):
    schema_id: Literal["picotoopet.local-director-shot/1"] = Field(alias="schema")
    request_id: RequestId
    recipe_sha256: Sha256
    recipe_bytes: StrictInt = Field(ge=1, le=MAX_RECIPE_BYTES)
    dispatcher_fingerprint: Sha256
    direction_sha256: Sha256
    seed: StrictInt = Field(ge=0, le=(1 << 64) - 1)
    type: Literal["first", "first-last", "audio"]
    frames: StrictInt
    materials: tuple[PreparedMaterial, ...] = Field(min_length=1, max_length=2)

    @model_validator(mode="after")
    def _exact_template(self) -> PreparedRecipe:
        if self.frames not in _TEMPLATE_FRAMES[self.type]:
            raise ValueError("PREPARED_PROJECT_TEMPLATE_FRAMES_INVALID")
        if tuple(item.role for item in self.materials) != _TEMPLATE_ROLES[self.type]:
            raise ValueError("PREPARED_PROJECT_MATERIAL_ROLES_INVALID")
        return self


class PreparedShot(_Identity):
    shot_id: ShotId
    ordinal: StrictInt = Field(ge=1, le=MAX_SHOTS)
    start_frame: StrictInt = Field(ge=0, lt=MAX_PLANNED_FRAMES)
    end_frame: StrictInt = Field(ge=1, le=MAX_PLANNED_FRAMES)
    recipe: PreparedRecipe

    @model_validator(mode="after")
    def _nonempty_author_span(self) -> PreparedShot:
        if self.end_frame <= self.start_frame:
            raise ValueError("PREPARED_PROJECT_SHOT_RANGE_INVALID")
        return self


class PreparedProjectRevision(_Identity):
    """Canonical immutable selection, never a Creative Package, job or approval."""

    schema_id: Literal["picotoopet.prepared-director-project/1"] = Field(alias="schema")
    producer_profile: Literal["production.prepared-director-comfyui.v1"]
    project_key: ProjectKey
    subject_key: SubjectKey
    plan_sha256: Sha256
    plan_bytes: StrictInt = Field(ge=1, le=MAX_PLAN_BYTES)
    fps: StrictInt = Field(ge=24, le=24)
    planned_frames: StrictInt = Field(ge=1, le=MAX_PLANNED_FRAMES)
    shots: tuple[PreparedShot, ...] = Field(min_length=1, max_length=MAX_SHOTS)

    @model_validator(mode="after")
    def _exact_order_and_identity(self) -> PreparedProjectRevision:
        shot_ids: set[str] = set()
        request_ids: set[str] = set()
        recipe_digests: set[str] = set()
        fingerprints: set[str] = set()
        cursor = 0
        for ordinal, shot in enumerate(self.shots, start=1):
            if shot.ordinal != ordinal or shot.start_frame != cursor:
                raise ValueError("PREPARED_PROJECT_TIMELINE_INVALID")
            if shot.shot_id.casefold() in shot_ids:
                raise ValueError("PREPARED_PROJECT_SHOT_DUPLICATE")
            recipe = shot.recipe
            if (
                recipe.request_id in request_ids
                or recipe.recipe_sha256 in recipe_digests
                or recipe.dispatcher_fingerprint in fingerprints
            ):
                raise ValueError("PREPARED_PROJECT_RECIPE_DUPLICATE")
            shot_ids.add(shot.shot_id.casefold())
            request_ids.add(recipe.request_id)
            recipe_digests.add(recipe.recipe_sha256)
            fingerprints.add(recipe.dispatcher_fingerprint)
            cursor = shot.end_frame
        if cursor != self.planned_frames:
            raise ValueError("PREPARED_PROJECT_TIMELINE_TOTAL_INVALID")
        return self


def _unique_pairs(items: list[tuple[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for key, value in items:
        if key in result:
            raise ValueError("PREPARED_PROJECT_DUPLICATE_JSON_KEY")
        result[key] = value
    return result


def _reject_number(_text: str) -> object:
    # No floating point or nonfinite values in the identity protocol.
    raise ValueError("PREPARED_PROJECT_NONINTEGER_JSON_NUMBER")


def parse_prepared_project_revision(raw: bytes) -> PreparedProjectRevision:
    """Check bounded raw UTF-8 before Pydantic; do not silently last-win keys."""
    if type(raw) is not bytes or not 0 < len(raw) <= MAX_REVISION_BYTES:
        raise ValueError("PREPARED_PROJECT_JSON_BYTES_INVALID")
    try:
        parsed = json.loads(
            raw.decode("utf-8"),
            object_pairs_hook=_unique_pairs,
            parse_float=_reject_number,
            parse_constant=_reject_number,
        )
    except RecursionError as error:
        raise ValueError("PREPARED_PROJECT_JSON_DEPTH_INVALID") from error
    return PreparedProjectRevision.model_validate(parsed)


def canonical_project_bytes(revision: PreparedProjectRevision) -> bytes:
    """Exact compact sorted UTF-8 JSON shared with the native identity contract."""
    return json.dumps(
        revision.model_dump(mode="json", by_alias=True),
        ensure_ascii=False,
        sort_keys=True,
        separators=(",", ":"),
        allow_nan=False,
    ).encode("utf-8")


def canonical_project_digest(revision: PreparedProjectRevision) -> str:
    return hashlib.sha256(canonical_project_bytes(revision)).hexdigest()
