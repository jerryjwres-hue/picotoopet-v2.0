"""Read-only candidate scope for an Owner-committed waiting StoryPack.

This is not a graph executor, execution approval, reference approval or video plan.
"""
from __future__ import annotations

import hashlib
import json
import os
import stat
from typing import Annotated
from zipfile import BadZipFile, ZipFile

from pydantic import BaseModel, ConfigDict, Field

from picotoopet_core.creative.dynamic_pet_story import DYNAMIC_WAITING_POLICY
from picotoopet_core.creative.execution import load_trusted_pet_creative_binding
from picotoopet_core.creative.models import CreativeJobStatus, CreativeQualityOutcome
from picotoopet_core.creative.state_spine import canonical_sha256
from picotoopet_core.creative.video_bible import KeyframeKit, VideoBible
from picotoopet_core.domain.storypack_scoped_goal import load_bound_dynamic_storypack

Sha = Annotated[str, Field(pattern=r"^[0-9a-f]{64}$")]


class DraftAsset(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    artifact_id: str = Field(min_length=1, max_length=128)
    sha256: Sha


class WaitingCandidateSelection(BaseModel):
    # 00. Explicit independent candidate identity, not an attempt/recovery token.
    model_config = ConfigDict(extra="forbid", frozen=True)
    shot_id: str = Field(pattern=r"^[A-Za-z0-9][A-Za-z0-9_-]*$", max_length=80)
    order: int = Field(ge=1, le=3, strict=True)
    candidate_id: str = Field(pattern=r"^[0-9a-f]{32}$")


class WaitingDraftScopeRequest(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    creative_package_id: str = Field(min_length=1, max_length=128)
    creative_package_sha256: Sha
    kit_digest: Sha
    goal_id: str = Field(min_length=1, max_length=128)
    commitment_id: str = Field(min_length=1, max_length=128)
    motion_digest: Sha
    assets: dict[str, DraftAsset]
    selection: WaitingCandidateSelection | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )


def preview_waiting_draft_scope(services, request: WaitingDraftScopeRequest) -> dict:
    """Project the exact three B references and prompts from verified Core facts."""
    package = services.creative_repository.get_package(request.creative_package_id)
    job = services.creative_repository.get_job(package.creative_job_id)
    if (package.package_digest != request.creative_package_sha256
        or package.quality_outcome is not CreativeQualityOutcome.PASS
        or job.status is not CreativeJobStatus.CREATIVE_READY):
        raise ValueError("WAITING_DRAFT_PACKAGE_NOT_ELIGIBLE")

    # 01. Verify the actual immutable ZIP, not only the digest stored in SQLite.
    path = services.creative_store.resolve_managed_relative(package.package_relpath)
    try:
        if (not path.is_file() or path.stat().st_size > 16 * 1024 * 1024
            or services.creative_store.sha256_file(path) != package.package_digest):
            raise ValueError("WAITING_DRAFT_PACKAGE_BYTES_CHANGED")
        with ZipFile(path) as archive:
            members = archive.infolist()
            if (len(members) != 1
                or members[0].filename != f"{package.creative_package_id}/creative-package.json"
                or members[0].file_size > 16 * 1024 * 1024):
                raise ValueError("WAITING_DRAFT_PACKAGE_BYTES_CHANGED")
            if json.loads(archive.read(members[0])) != package.manifest:
                raise ValueError("WAITING_DRAFT_PACKAGE_BYTES_CHANGED")
    except (OSError, BadZipFile) as error:
        raise ValueError("WAITING_DRAFT_PACKAGE_BYTES_CHANGED") from error

    # 02. Reuse the existing reviewed-reference contract: it verifies current
    #     Owner commitment, three managed objects, sealed Bible and exact kit.
    production = services.production
    if not production._verify_dynamic_reference_scope(package):
        raise ValueError("WAITING_DRAFT_DYNAMIC_SCOPE_REQUIRED")
    scope = production._dynamic_scope(package)
    pack = load_bound_dynamic_storypack(scope)
    binding = load_trusted_pet_creative_binding(services.database, job)
    if (pack is None or pack.dynamic_motion is None
        or pack.dynamic_motion.policy != DYNAMIC_WAITING_POLICY
        or pack.output_profile != "design_portrait"
        or binding.goal_id != request.goal_id
        or binding.commitment_id != request.commitment_id
        or scope["dynamic_motion_digest"] != request.motion_digest):
        raise ValueError("WAITING_DRAFT_OWNER_SCOPE_MISMATCH")
    if set(request.assets) != {"character", "scene", "style"}:
        raise ValueError("WAITING_DRAFT_ASSET_SCOPE_MISMATCH")
    refs = []
    style_lock_text = None
    for role in ("character", "scene", "style"):
        requested = request.assets[role]
        frozen = scope["assets"][role]
        if (requested.artifact_id != frozen["artifact_id"]
            or requested.sha256 != frozen["sha256"]):
            raise ValueError("WAITING_DRAFT_ASSET_SCOPE_MISMATCH")
        row = services.database.fetchone(
            "SELECT size_bytes,media_type FROM artifacts WHERE artifact_id=?", (requested.artifact_id,),
        )
        if row is None or not 0 < row["size_bytes"] <= 32 * 1024 * 1024:
            raise ValueError("WAITING_DRAFT_ASSET_SCOPE_MISMATCH")
        refs.append({"role": role, **requested.model_dump(mode="json"),
                     "bytes": row["size_bytes"], "media_type": row["media_type"]})
        # A registered UTF-8 style lock is creative conditioning, not a fake
        # LoadImage input. Re-read the exact bounded, content-addressed bytes.
        if role == "style" and row["media_type"] == "text/plain":
            root = services.results.objects_dir
            shard = root / requested.sha256[:2]
            target = shard / requested.sha256[2:]
            try:
                if (row["size_bytes"] > 16 * 1024 or root.is_symlink()
                    or shard.is_symlink() or target.is_symlink()):
                    raise ValueError("WAITING_DRAFT_STYLE_TEXT_INVALID")
                with os.fdopen(os.open(target, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0)), "rb") as handle:
                    if not stat.S_ISREG(os.fstat(handle.fileno()).st_mode):
                        raise ValueError("WAITING_DRAFT_STYLE_TEXT_INVALID")
                    raw = handle.read(16 * 1024 + 1)
                if (len(raw) != row["size_bytes"]
                    or hashlib.sha256(raw).hexdigest() != requested.sha256):
                    raise ValueError("WAITING_DRAFT_STYLE_TEXT_INVALID")
                style_lock_text = raw.decode("utf-8")
                if not style_lock_text.strip() or any(
                    ord(char) < 32 and char not in "\r\n\t" for char in style_lock_text
                ):
                    raise ValueError("WAITING_DRAFT_STYLE_TEXT_INVALID")
            except (OSError, UnicodeError) as error:
                raise ValueError("WAITING_DRAFT_STYLE_TEXT_INVALID") from error

    # 03. Read the spatial anchor from the sealed Bible; never use a C8B constant
    #     or a caller-supplied bowl position, alternate camera or extra image.
    stages = package.manifest["stage_results"]
    bible = VideoBible.model_validate(stages["video_bible.v1"])
    kit = KeyframeKit.model_validate(stages["keyframe_kit.v1"])
    anchors = [item for item in bible.continuity_anchors if item.startswith("fixed bowl position: ")]
    if (len(anchors) != 1 or anchors[0] != f"fixed bowl position: {pack.dynamic_motion.bowl_location}"
        or kit.kit_digest != request.kit_digest or kit.locks.aspect_ratio != "9:16"
        or stages["creative_brief.v1"]["output_profile_id"] != "video.vertical.v1"
        or "dynamic_camera_policy=waiting_fixed_full_body" not in bible.global_continuity_notes
        or len(bible.shots) != 3 or len({shot.camera_framing for shot in bible.shots}) != 1
        or len({shot.scene_id for shot in bible.shots}) != 1
        or any(shot.camera_movement.value != "STATIC" for shot in bible.shots)
        or [frame.shot_id for frame in kit.keyframes] != [shot.shot_id for shot in bible.shots]
        or [frame.order for frame in kit.keyframes] != [1, 2, 3]
        or any(frame.approval_status.value != "PENDING_HUMAN_REVIEW" for frame in kit.keyframes)):
        raise ValueError("WAITING_DRAFT_KIT_SCOPE_MISMATCH")

    # 03a. An explicit single-shot candidate must name the exact sealed frame.
    #      Keep the whole Bible/Kit context in the scope; never edit its prompts.
    if request.selection is not None:
        selected = request.selection
        if not any(frame.shot_id == selected.shot_id and frame.order == selected.order
                   for frame in kit.keyframes):
            raise ValueError("WAITING_DRAFT_SELECTION_MISMATCH")

    # 04. One proposed candidate per shot. The exact graph/model/seed permit
    #     is a later, separate signed execution scope; this preview cannot run.
    body = {
        "schema_version": "waiting.keyframe.draft.scope.v1",
        "source": request.model_dump(mode="json"),
        "policy": DYNAMIC_WAITING_POLICY,
        "bowl_anchor": anchors[0],
        "assets": refs,
        **({"style_lock_text": style_lock_text} if style_lock_text is not None else {}),
        "width": 864,
        "height": 1536,
        "shots": [{
            "shot_id": frame.shot_id, "keyframe_id": frame.keyframe_id,
            "order": frame.order, "still_prompt": frame.still_prompt,
            "prompt_sha256": hashlib.sha256(frame.still_prompt.encode("utf-8")).hexdigest(),
            "camera_framing": frame.camera_framing, "candidate_count": 1,
            "approval_status": "PENDING_HUMAN_REVIEW",
        } for frame in kit.keyframes],
        "auto_retry": False,
        "execution_authorized": False,
        "reference_approved": False,
        "render_authorized": False,
        "gpu_post_authorized": False,
    }
    return {**body, "scope_digest": canonical_sha256(body)}


# A separate immutable execution scope; a draft-preview receipt alone cannot
# become a rendering permit. Full graph and local model hashes bind the grant.
class WaitingDraftRoundBinding(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    source: WaitingDraftScopeRequest
    scope_digest: Sha


def waiting_draft_task_contract(scope: dict) -> list[dict]:
    """Derive deterministic inputs shared by Core admission and Windows builder."""
    extensions = {"image/png": ".png", "image/jpeg": ".jpg", "image/webp": ".webp"}
    assets = []
    for ref in scope["assets"]:
        extension = extensions.get(ref["media_type"])
        if extension is None:
            if ref["role"] == "style" and ref["media_type"] == "text/plain" and "style_lock_text" in scope:
                # Its ID, SHA and exact text remain scope-bound; the prompt
                # hash binds the text to each signed two-image task.
                continue
            raise ValueError("WAITING_DRAFT_IMAGE_REFERENCE_REQUIRED")
        assets.append({"name": ref["role"] + extension, "sha256": ref["sha256"], "bytes": ref["bytes"]})
    if sum(item["bytes"] for item in assets) > 60 * 1024 * 1024:
        raise ValueError("WAITING_DRAFT_REFERENCE_BUNDLE_TOO_LARGE")
    result = []
    selection = scope["source"].get("selection")
    for shot in scope["shots"]:
        if selection is not None and shot["shot_id"] != selection["shot_id"]:
            continue
        # Frozen still prompt remains untouched in the kit. Add only a fixed
        # reference-role instruction to the independently reviewed render draft.
        text = (
            "First reference: exact character identity only. Second reference: "
            "exact room layout, fixed empty bowl and camera viewpoint only. "
            + ("Third reference: visual style only, not its subject or objects. "
               if "style_lock_text" not in scope else
               "Apply the following frozen visual style lock, not an additional image: "
               + scope["style_lock_text"] + "\n")
            + "One dog, fixed low full-body camera, same scene and lighting. "
            + scope["bowl_anchor"] + ". " + shot["still_prompt"]
        )
        result.append({
            "task_id": shot["shot_id"],
            "seed": int(canonical_sha256({
                "scope_digest": scope["scope_digest"], "shot_id": shot["shot_id"],
            })[:15], 16),
            "positive_prompt": text,
            "positive_prompt_sha256": hashlib.sha256(text.replace("\r\n", "\n").encode("utf-8")).hexdigest(),
            "negative_prompt_sha256": hashlib.sha256(b"").hexdigest(),
            "assets": assets,
        })
    return result


def waiting_draft_experiment_id(scope: dict) -> str:
    # 05. Same selection and candidate ID are idempotent; a fresh candidate
    #     has its own scope, seed, bundle, approval and immutable output.
    if scope["source"].get("selection") is not None:
        return "waiting-candidate-" + scope["scope_digest"]
    return "waiting-" + scope["source"]["creative_package_id"]


def verify_waiting_draft_round(services, request) -> dict:
    """Recompute the exact B scope; caller-provided hashes cannot replace Core facts."""
    if services is None or request.waiting_draft is None:
        raise ValueError("WAITING_DRAFT_SCOPE_REQUIRED")
    scope = preview_waiting_draft_scope(services, request.waiting_draft.source)
    if (request.waiting_draft.scope_digest != scope["scope_digest"]
        or request.experiment_id != waiting_draft_experiment_id(scope)):
        raise ValueError("WAITING_DRAFT_ROUND_SCOPE_MISMATCH")
    tasks = waiting_draft_task_contract(scope)
    if len(request.tasks) != len(tasks) or not tasks:
        raise ValueError("WAITING_DRAFT_ROUND_SCOPE_MISMATCH")
    # One closed scope, one graph per selected shot, same three model files.
    if (len({task.workflow_sha256 for task in request.tasks}) != len(tasks)
        or any(task.workflow_sha256 == "0" * 64 for task in request.tasks)
        or any(task.model_sha256 != request.tasks[0].model_sha256 for task in request.tasks)
        or set(request.tasks[0].model_sha256) != {
            "flux-2-klein-4b-fp8.safetensors", "qwen_3_4b.safetensors", "flux2-vae.safetensors",
        }
        or any(digest == "0" * 64 for digest in request.tasks[0].model_sha256.values())):
        raise ValueError("WAITING_DRAFT_ROUND_MODEL_SCOPE_MISMATCH")
    for task, expected in zip(request.tasks, tasks, strict=True):
        actual = task.model_dump(mode="json")
        if any(actual[key] != expected[key] for key in (
            "task_id", "seed", "positive_prompt_sha256", "negative_prompt_sha256", "assets",
        )):
            raise ValueError("WAITING_DRAFT_ROUND_TASK_SCOPE_MISMATCH")
    return scope
