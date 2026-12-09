"""Narrow continuation of an Owner-committed dynamic scene projection failure."""
from __future__ import annotations

import json
from typing import Any

from picotoopet_core.domain.enums import TaskStatus
from picotoopet_core.domain.storypack_scoped_goal import (
    effective_storypack_binding, reverify_scoped_story_assets,
)

from .dynamic_pet_story import (
    DYNAMIC_OUTPUT_PROFILES, build_dynamic_motion_proposal, compose_dynamic_environment,
)
from .execution import (
    CreativeIntelligenceCoordinator, DynamicProjectionResumeV1,
    TrustedPetCreativeBinding, verify_current_pet_binding,
)
from .models import (
    CreativeBriefResult, CreativeJobRecord, CreativeJobStatus, CreativeQualityOutcome,
    CreativeScriptResult, CreativeStageKind,
)
from .profiles import (
    creative_profile_definition, pet_only_creative_stage, trusted_pet_only_video_bible_stage,
)
from .quality import CreativeQualityGate
from .service import creative_task_request
from .state_spine import canonical_sha256
from .video_bible import VideoBible, build_keyframe_kit, derive_shot_plan

_PRIOR_STAGES = (
    CreativeStageKind.IDEA_RANKING, CreativeStageKind.CREATIVE_BRIEF, CreativeStageKind.SCRIPT,
)
_FAILURE = "CREATIVE_DYNAMIC_PROJECTION_REJECTED"


def _prior_stages(failed_kind):
    return _PRIOR_STAGES[:2] if failed_kind is CreativeStageKind.SCRIPT else _PRIOR_STAGES


def _resume_key(job, commitment_id):
    return f"creative:{job.creative_job_id}:projection-resume-v1:{commitment_id}"


def verify_resume_task(database, task, job, marker: DynamicProjectionResumeV1) -> bool:
    """Require the durable child-task identity; generic task intake cannot set its parent."""
    if not task.parent_task_id:
        return False
    row = database.fetchone(
        "SELECT t.idempotency_key,t.parent_task_id,p.idempotency_key AS parent_key,"
        "p.status AS parent_status FROM tasks t JOIN tasks p ON p.task_id=t.parent_task_id "
        "WHERE t.task_id=?", (task.task_id,),
    )
    return bool(
        row is not None and row["parent_task_id"] == task.parent_task_id
        and row["idempotency_key"] == _resume_key(job, marker.commitment_id)
        and row["parent_key"] == creative_task_request(job).idempotency_key
        and row["parent_status"] in {"Completed", "Failed"}
    )


def verify_resume_stage_records(repository, job, marker: DynamicProjectionResumeV1) -> bool:
    """Check completed rows and exact failed-stage identity at Worker entry."""
    failed = marker.failed_stage
    kind = failed.stage_kind
    if (kind not in {CreativeStageKind.SCRIPT, CreativeStageKind.VIDEO_BIBLE}
        or (marker.corrected_brief_digest is not None) != (kind is CreativeStageKind.SCRIPT)):
        return False
    prior_stages = _prior_stages(kind)
    if set(marker.prior_stage_record_digests) != {item.value for item in prior_stages}:
        return False
    for kind in prior_stages:
        stage = repository.get_stage(job.creative_job_id, kind)
        if (
            stage is None or stage.status != "Completed" or stage.result is None
            or stage.quality_outcome is not CreativeQualityOutcome.PASS
            or canonical_sha256(stage.model_dump(mode="json"))
            != marker.prior_stage_record_digests[kind.value]
        ):
            return False
    current = repository.get_stage(job.creative_job_id, failed.stage_kind)
    return bool(
        failed.creative_job_id == job.creative_job_id
        and failed.status == "NeedsHuman" and failed.failure_code == _FAILURE
        and failed.model_attempts == 0 and failed.result == {}
        and current is not None and current.stage_run_id == failed.stage_run_id
        and current.input_digest == failed.input_digest
        and current.template_version == failed.template_version
        and current.model_attempts == 0
        and (
            current.status == "Completed"
            or (current.status == "NeedsHuman" and current.failure_code == _FAILURE)
        )
    )


def _preflight(services, job, binding, failed) -> DynamicProjectionResumeV1:
    """Read-only deterministic compilation before a continuation is queued."""
    repository = services.creative_repository
    source = services.creative_source.load_persisted_source_set(job.creative_job_id)
    if source.source_set_digest != job.source_set_digest:
        raise ValueError("CREATIVE_PROJECTION_SOURCE_CHANGED")
    pack = binding.dynamic_pack
    if pack is None or pack.dynamic_motion is None:
        raise ValueError("CREATIVE_PROJECTION_SCOPE_MISSING")
    environment = compose_dynamic_environment(
        binding.facts.scene_lock.environment,
        binding.facts.scene_lock.temporary_accessories, pack.dynamic_motion,
    )
    # 01. Accept only the exact historical scene overflow or wrong-profile Script failure.
    profile_repair = failed.stage_kind is CreativeStageKind.SCRIPT
    if not profile_repair and len(environment) <= 300:
        raise ValueError("CREATIVE_PROJECTION_NOT_LEGACY_SCENE_OVERFLOW")
    corrected_brief_digest = None
    profile = creative_profile_definition(job.creative_profile.value)
    quality = CreativeQualityGate()
    previous: dict[str, dict[str, Any]] = {}
    prior_digests = {}
    for definition in profile.stages:
        kind = definition.stage_kind
        if kind is CreativeStageKind.SHOT_PLAN:
            break
        stage = repository.get_stage(job.creative_job_id, kind)
        if stage is None and not (profile_repair and kind is CreativeStageKind.VIDEO_BIBLE):
            raise ValueError("CREATIVE_PROJECTION_PRIOR_STAGE_MISSING")
        definition = (
            trusted_pet_only_video_bible_stage(definition)
            if kind is CreativeStageKind.VIDEO_BIBLE else pet_only_creative_stage(definition)
        )
        context = CreativeIntelligenceCoordinator._stage_context(
            job.creative_objective, source, previous, kind, profile_id=profile.profile_id,
        )
        if binding.research_guidance is not None:
            context["reviewed_research_guidance"] = binding.research_guidance.model_context()
        context["trusted_dynamic_story"] = {
            "commitment_id": binding.commitment_id, "review_digest": binding.review_digest,
            "facts_digest": binding.facts.facts_digest,
            "motion": build_dynamic_motion_proposal(pack),
        }
        if stage is not None and (
            stage.input_digest != CreativeIntelligenceCoordinator._digest(
                CreativeIntelligenceCoordinator._digest_view(context)
            )
            or stage.template_version != definition.template_version
        ):
            raise ValueError("CREATIVE_PROJECTION_STAGE_INPUT_CHANGED")
        if kind is failed.stage_kind:
            if stage != failed:
                raise ValueError("CREATIVE_PROJECTION_FAILED_STAGE_CHANGED")
            if profile_repair:
                original = CreativeBriefResult.model_validate(previous[CreativeStageKind.CREATIVE_BRIEF.value])
                if (original.output_profile_id.value == DYNAMIC_OUTPUT_PROFILES.get(pack.output_profile)
                    or not original.duration_min_seconds <= 12 <= original.duration_max_seconds):
                    raise ValueError("CREATIVE_PROJECTION_NOT_LEGACY_PROFILE_MISMATCH")
                corrected = CreativeIntelligenceCoordinator._lock_dynamic_brief(
                    binding, original.model_dump(mode="json"),
                )
                decision, parsed = quality.evaluate(
                    stage_kind=CreativeStageKind.CREATIVE_BRIEF, profile=profile, source_set=source,
                    previous_stages=previous, raw_result=corrected, objective=job.creative_objective,
                )
                if decision.outcome is not CreativeQualityOutcome.PASS or parsed is None:
                    raise ValueError("CREATIVE_PROJECTION_PREFLIGHT_QUALITY_REJECTED")
                previous[CreativeStageKind.CREATIVE_BRIEF.value] = parsed.model_dump(mode="json")
                corrected_brief_digest = canonical_sha256(previous[CreativeStageKind.CREATIVE_BRIEF.value])
            raw = CreativeIntelligenceCoordinator._dynamic_stage_payload(kind, binding, source, previous)
        elif profile_repair and kind is CreativeStageKind.VIDEO_BIBLE:
            if stage is not None:
                raise ValueError("CREATIVE_PROJECTION_LATER_STAGE_EXISTS")
            raw = CreativeIntelligenceCoordinator._dynamic_stage_payload(kind, binding, source, previous)
        else:
            if (
                stage.status != "Completed" or stage.quality_outcome is not CreativeQualityOutcome.PASS
                or stage.result is None or not stage.result_digest or stage.finished_at is None
            ):
                raise ValueError("CREATIVE_PROJECTION_PRIOR_STAGE_NOT_PASS")
            if kind is CreativeStageKind.SCRIPT:
                raw = CreativeIntelligenceCoordinator._dynamic_stage_payload(
                    kind, binding, source, previous,
                )
            else:
                raw = stage.result
        decision, parsed = quality.evaluate(
            stage_kind=kind, profile=profile, source_set=source,
            previous_stages=previous, raw_result=raw, objective=job.creative_objective,
            dynamic_projection=True,
        )
        if decision.outcome is not CreativeQualityOutcome.PASS or parsed is None:
            raise ValueError("CREATIVE_PROJECTION_PREFLIGHT_QUALITY_REJECTED")
        projected = parsed.model_dump(mode="json")
        if kind in _prior_stages(failed.stage_kind):
            if projected != stage.result:
                raise ValueError("CREATIVE_PROJECTION_PRIOR_STAGE_CHANGED")
            prior_digests[kind.value] = canonical_sha256(stage.model_dump(mode="json"))
        previous[kind.value] = projected

    # 02. Check the actual shot-plan and keyframe prompt budgets before queueing.
    bible = VideoBible.model_validate(previous[CreativeStageKind.VIDEO_BIBLE.value])
    script = CreativeScriptResult.model_validate(previous[CreativeStageKind.SCRIPT.value])
    brief = CreativeBriefResult.model_validate(previous[CreativeStageKind.CREATIVE_BRIEF.value])
    decision, parsed = quality.evaluate(
        stage_kind=CreativeStageKind.SHOT_PLAN, profile=profile, source_set=source,
        previous_stages=previous, raw_result=derive_shot_plan(bible, script),
        objective=job.creative_objective,
    )
    if decision.outcome is not CreativeQualityOutcome.PASS or parsed is None:
        raise ValueError("CREATIVE_PROJECTION_SHOT_PLAN_REJECTED")
    kit = build_keyframe_kit(bible, script, output_profile_id=brief.output_profile_id.value)
    if len(kit.keyframes) != 3:
        raise ValueError("CREATIVE_PROJECTION_KEYFRAME_KIT_REJECTED")
    return DynamicProjectionResumeV1(
        commitment_id=binding.commitment_id, failed_stage=failed,
        prior_stage_record_digests=prior_digests, corrected_brief_digest=corrected_brief_digest,
    )


def enqueue_projection_resume(
    services, connection, job: CreativeJobRecord, binding: TrustedPetCreativeBinding,
):
    """Create one child in the existing transaction; no manual status reset."""
    if not verify_current_pet_binding(services.database, job, binding):
        raise ValueError("CREATIVE_PROJECTION_COMMITMENT_CHANGED")
    row = connection.execute(
        "SELECT constraints_json FROM autonomous_goals WHERE goal_id=?", (binding.goal_id,),
    ).fetchone()
    if row is None:
        raise ValueError("CREATIVE_PROJECTION_GOAL_MISSING")
    scope = effective_storypack_binding(json.loads(row["constraints_json"]))
    reverify_scoped_story_assets(services.database, services.settings.paths.objects_dir, scope)
    repository = services.creative_repository
    queue = services.queue
    original_request = creative_task_request(job)
    key = _resume_key(job, binding.commitment_id)
    existing = connection.execute(
        "SELECT * FROM tasks WHERE idempotency_key=?", (key,),
    ).fetchone()
    if existing is not None:
        task = queue._row_to_record(existing)
        marker = DynamicProjectionResumeV1.model_validate(task.payload.get("projection_resume"))
        if (
            not verify_resume_task(services.database, task, job, marker)
            or task.task_type != original_request.task_type
            or task.resource_tag != original_request.resource_tag
            or marker.commitment_id != binding.commitment_id
            or {k: v for k, v in task.payload.items() if k != "projection_resume"}
            != original_request.payload
        ):
            raise ValueError("CREATIVE_PROJECTION_RESUME_REPLAY_CONFLICT")
        return task, marker

    # 03. Admit only the exact failed stage with no later result or active duplicate.
    failed_kind = job.current_stage
    failed = repository.get_stage(job.creative_job_id, failed_kind) if failed_kind in {
        CreativeStageKind.SCRIPT, CreativeStageKind.VIDEO_BIBLE,
    } else None
    if (
        job.status is not CreativeJobStatus.NEEDS_HUMAN
        or failed_kind not in {CreativeStageKind.SCRIPT, CreativeStageKind.VIDEO_BIBLE}
        or (failed_kind is CreativeStageKind.SCRIPT and
            repository.get_stage(job.creative_job_id, CreativeStageKind.VIDEO_BIBLE) is not None)
        or job.creative_package_id is not None or job.deep_ai_handoff_id is not None
        or repository.package_for(job.creative_job_id) is not None
        or repository.handoff_history_for(job.creative_job_id) is not None
        or repository.get_stage(job.creative_job_id, CreativeStageKind.SHOT_PLAN) is not None
        or failed is None or failed.status != "NeedsHuman" or failed.failure_code != _FAILURE
        or failed.model_attempts != 0 or failed.result != {}
        or failed.result_digest != canonical_sha256({})
        or failed.quality_outcome is not CreativeQualityOutcome.NEEDS_HUMAN
        or failed.finished_at is None
    ):
        raise ValueError("CREATIVE_PROJECTION_RESUME_NOT_ELIGIBLE")
    prior = connection.execute(
        "SELECT * FROM tasks WHERE resource_tag=? OR "
        "(task_type=? AND json_extract(payload_json,'$.creative_job_id')=?)",
        (original_request.resource_tag, original_request.task_type, job.creative_job_id),
    ).fetchall()
    if len(prior) != 1:
        raise ValueError("CREATIVE_PROJECTION_PRIOR_TASK_CONFLICT")
    parent = queue._row_to_record(prior[0])
    if (
        parent.status not in {TaskStatus.COMPLETED, TaskStatus.FAILED}
        or parent.task_type != original_request.task_type
        or parent.resource_tag != original_request.resource_tag
        or parent.payload != original_request.payload
        or prior[0]["idempotency_key"] != original_request.idempotency_key
    ):
        raise ValueError("CREATIVE_PROJECTION_PRIOR_TASK_NOT_TERMINAL")
    marker = _preflight(services, job, binding, failed)
    if not verify_resume_stage_records(repository, job, marker):
        raise ValueError("CREATIVE_PROJECTION_RESUME_STALE")
    request = original_request.model_copy(update={
        "idempotency_key": key, "max_attempts": 1,
        "payload": {**original_request.payload, "projection_resume": marker.model_dump(mode="json")},
    })
    task = queue._create_in_transaction(connection, request=request, parent_task_id=parent.task_id)
    return task, marker
