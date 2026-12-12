"""Authenticated, source-bound owner review for the pure ``state_facts.v1`` contract."""

from __future__ import annotations

import hashlib
import json
import re
from datetime import UTC, datetime
from enum import StrEnum
from typing import Any, Literal

from pydantic import BaseModel, ConfigDict, Field, JsonValue, ValidationError, model_validator

from picotoopet_core.autonomous.evidence_ledger import (
    CanonicalEvidenceCreate,
    CanonicalEvidenceLedger,
    CanonicalEvidenceRecord,
    EvidenceOrigin,
    EvidenceTrust,
)
from picotoopet_core.creative.director import parse_goal_directives
from picotoopet_core.creative.dynamic_pet_story import (
    DYNAMIC_POLICIES, DYNAMIC_WAITING_POLICY, DynamicFeedingV1, DynamicWaitingV1,
    build_dynamic_motion_proposal,
    compose_dynamic_environment,
)
from picotoopet_core.domain.storypack_scoped_goal import (
    ScopedStoryGoalRequest,
    effective_storypack_binding,
    load_bound_dynamic_storypack,
    prepare_scoped_story_goal,
)
from picotoopet_core.autonomous.goal_recovery import (
    original_goal_constraints, verified_owner_recovery,
)
from picotoopet_core.creative.research_guidance import (
    ResearchGuidanceV1,
    recovered_research_guidance,
)
from picotoopet_core.creative.profiles import creative_profile_definition
from picotoopet_core.creative.service import schedule_after_owner_commit
from picotoopet_core.creative.source import NormalizedCreativeSourceSet
from picotoopet_core.creative.state_spine import (
    AllowedEvent,
    AuthorityKind,
    StateFactsV1,
    canonical_sha256,
    seal_state_facts,
)
from picotoopet_core.db.database import Database
from picotoopet_core.security.owner_principal import (
    OwnerAuthFailure,
    OwnerPrincipal,
    require_owner_actor,
    require_owner_scope,
)

_DIGEST = r"^[0-9a-f]{64}$"
_REQUIRED_FIELD_PATHS = (
    "subject_lock.subject_id",
    "subject_lock.species",
    "subject_lock.breed_or_type",
    "subject_lock.coat_or_appearance",
    "subject_lock.distinguishing_marks",
    "pose_lock.body_pose",
    "pose_lock.head_direction",
    "pose_lock.support_surface",
    "scene_lock.environment",
    "scene_lock.lighting",
    "scene_lock.temporary_accessories",
    "camera_lock.allowed_framings",
    "allowed_events",
)
_DERIVED_VALUES = {
    "pose_lock.fixed": True,
    "camera_lock.movement": "STATIC",
}


class _Strict(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)


class OwnerStructuredReviewError(RuntimeError):
    """Stable service error translated by the owner-review API only."""

    def __init__(self, status_code: int, code: str) -> None:
        super().__init__(code)
        self.status_code = status_code
        self.code = code


class ReviewDecision(StrEnum):
    CONFIRM = "CONFIRM"
    CORRECT = "CORRECT"
    UNKNOWN = "UNKNOWN"


class ProposalFieldStatus(StrEnum):
    EXPLICIT = "EXPLICIT"
    UNKNOWN = "UNKNOWN"
    CONFLICT = "CONFLICT"


class OwnerStructuredFieldDecision(_Strict):
    field_path: str
    decision: ReviewDecision
    corrected_value: JsonValue | None = None

    @model_validator(mode="after")
    def validate_decision(self) -> OwnerStructuredFieldDecision:
        if self.field_path not in _REQUIRED_FIELD_PATHS:
            raise ValueError("OWNER_REVIEW_FIELD_PATH_INVALID")
        if self.decision is ReviewDecision.CORRECT and self.corrected_value is None:
            raise ValueError("OWNER_REVIEW_CORRECTION_VALUE_REQUIRED")
        if self.decision is not ReviewDecision.CORRECT and self.corrected_value is not None:
            raise ValueError("OWNER_REVIEW_UNEXPECTED_CORRECTION_VALUE")
        return self


class OwnerStructuredReviewPreviewRequest(_Strict):
    model_config = ConfigDict(
        extra="forbid",
        frozen=True,
        json_schema_extra={
            "examples": [
                {
                    "goal_id": "goal-example",
                    "review_actor_id": "owner-local",
                    "proposal_digest": "a" * 64,
                    "decisions": [
                        {
                            "field_path": "subject_lock.species",
                            "decision": "CORRECT",
                            "corrected_value": "cat",
                        }
                    ],
                }
            ]
        },
    )

    goal_id: str = Field(min_length=1, max_length=128)
    review_actor_id: str = Field(min_length=1, max_length=80)
    proposal_digest: str = Field(pattern=_DIGEST)
    decisions: list[OwnerStructuredFieldDecision] = Field(max_length=64)
    story_policy_opt_in: Literal["static-pet-story-v1.0.0", "dynamic-pet-feeding-v1.0.0", "dynamic-pet-waiting-v1.0.0"] | None = None
    confirmed_motion_digest: str | None = Field(
        default=None, pattern=_DIGEST, exclude_if=lambda value: value is None,
    )
    confirmed_guidance_digest: str | None = Field(
        default=None, pattern=_DIGEST, exclude_if=lambda value: value is None,
    )

    @model_validator(mode="after")
    def unique_fields(self) -> OwnerStructuredReviewPreviewRequest:
        paths = [item.field_path for item in self.decisions]
        if len(paths) != len(set(paths)):
            raise ValueError("OWNER_REVIEW_DECISION_FIELDS_DUPLICATE")
        return self


class OwnerEvidenceSummary(_Strict):
    evidence_id: str
    evidence_type: str
    source: str
    trust_level: str
    raw_hash: str = Field(pattern=_DIGEST)
    authority_kind: AuthorityKind | None = None
    photo_bytes_verified: bool


class OwnerStructuredFieldProposal(_Strict):
    field_path: str
    status: ProposalFieldStatus
    value: JsonValue | None = None
    evidence_id: str | None = None
    authority_kind: AuthorityKind | None = None
    value_digest: str | None = Field(default=None, pattern=_DIGEST)


class OwnerStructuredReviewProposal(_Strict):
    schema_version: Literal["owner_structured_review.proposal.v1"] = (
        "owner_structured_review.proposal.v1"
    )
    goal_id: str
    creative_job_id: str
    review_actor_id: str
    registry_revision: int
    subject_key: str
    creative_profile: Literal["creative.content_plan.v2"]
    source_set_digest: str = Field(pattern=_DIGEST)
    objective_digest: str = Field(pattern=_DIGEST)
    source_revision_digest: str = Field(pattern=_DIGEST)
    source_evidence: tuple[OwnerEvidenceSummary, ...]
    fields: dict[str, OwnerStructuredFieldProposal]
    proposal_digest: str = Field(pattern=_DIGEST)
    dynamic_motion_proposal: dict[str, Any] | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )
    research_guidance: ResearchGuidanceV1 | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )
    research_guidance_digest: str | None = Field(
        default=None, pattern=_DIGEST, exclude_if=lambda value: value is None,
    )


class OwnerStructuredReviewPreview(_Strict):
    schema_version: Literal["owner_structured_review.preview.v1"] = (
        "owner_structured_review.preview.v1"
    )
    goal_id: str
    subject_key: str
    review_actor_id: str
    proposal_digest: str = Field(pattern=_DIGEST)
    source_revision_digest: str = Field(pattern=_DIGEST)
    review_digest: str = Field(pattern=_DIGEST)
    preview_digest: str = Field(pattern=_DIGEST)
    outcome: Literal["READY", "NEEDS_HUMAN"]
    reason_codes: tuple[str, ...]
    state_facts: StateFactsV1 | None
    model_calls: Literal[0] = 0
    confirmed_motion_digest: str | None = Field(
        default=None, pattern=_DIGEST, exclude_if=lambda value: value is None,
    )
    confirmed_guidance_digest: str | None = Field(
        default=None, pattern=_DIGEST, exclude_if=lambda value: value is None,
    )
    story_policy_opt_in: Literal["static-pet-story-v1.0.0", "dynamic-pet-feeding-v1.0.0", "dynamic-pet-waiting-v1.0.0"] | None = None


class OwnerStructuredReviewCommitRequest(_Strict):
    model_config = ConfigDict(
        extra="forbid",
        frozen=True,
        json_schema_extra={
            "examples": [
                {
                    "preview_request": {
                        "goal_id": "goal-example",
                        "review_actor_id": "owner-local",
                        "proposal_digest": "a" * 64,
                        "decisions": [],
                    },
                    "source_revision_digest": "b" * 64,
                    "review_digest": "c" * 64,
                    "preview_digest": "d" * 64,
                }
            ]
        },
    )

    preview_request: OwnerStructuredReviewPreviewRequest
    source_revision_digest: str = Field(pattern=_DIGEST)
    review_digest: str = Field(pattern=_DIGEST)
    preview_digest: str = Field(pattern=_DIGEST)


class OwnerStructuredReviewCommit(_Strict):
    schema_version: Literal["owner_structured_review.commit.v1"] = (
        "owner_structured_review.commit.v1"
    )
    commitment_id: str
    goal_id: str
    subject_key: str
    review_actor_id: str
    source_revision_digest: str = Field(pattern=_DIGEST)
    proposal_digest: str = Field(pattern=_DIGEST)
    review_digest: str = Field(pattern=_DIGEST)
    preview_digest: str = Field(pattern=_DIGEST)
    facts_id: str
    facts_digest: str = Field(pattern=_DIGEST)
    story_policy_opt_in: Literal["static-pet-story-v1.0.0", "dynamic-pet-feeding-v1.0.0", "dynamic-pet-waiting-v1.0.0"] | None = None
    confirmed_guidance_digest: str | None = Field(
        default=None, pattern=_DIGEST, exclude_if=lambda value: value is None,
    )


class _EvidenceCandidate(_Strict):
    evidence_id: str
    field_path: str
    value: JsonValue
    authority_kind: AuthorityKind
    trust_level: str
    review_digest: str


class _Snapshot(_Strict):
    goal_id: str
    creative_job_id: str
    subject_key: str
    creative_profile: str
    objective_digest: str
    source_set_digest: str
    source_revision_digest: str
    evidence: tuple[OwnerEvidenceSummary, ...]
    candidates: tuple[_EvidenceCandidate, ...]
    dynamic_motion_proposal: dict[str, Any] | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )
    research_guidance: ResearchGuidanceV1 | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )


class OwnerSubjectRecoveryRequest(_Strict):
    """Explicit, source-bound request; never an Owner facts commitment."""

    creative_job_id: str = Field(min_length=1, max_length=100)
    subject_key: str = Field(pattern=r"^pet:[a-z0-9][a-z0-9-]{1,63}$", max_length=68)
    source_set_digest: str = Field(pattern=_DIGEST)
    objective_digest: str = Field(pattern=_DIGEST)
    constraints_digest: str = Field(pattern=_DIGEST)
    research_guidance: ResearchGuidanceV1 | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )
    scoped_story: ScopedStoryGoalRequest | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )


class OwnerDynamicProjectionResumeRequest(_Strict):
    """Same-Job CPU continuation bound to the existing Owner commitment."""

    creative_job_id: str = Field(min_length=1, max_length=100)
    commitment_id: str = Field(min_length=1, max_length=160)
    source_set_digest: str = Field(pattern=_DIGEST)


class OwnerDynamicProjectionResumeResult(_Strict):
    goal_id: str
    creative_job_id: str
    commitment_id: str
    task_id: str
    parent_task_id: str
    failed_stage_run_id: str
    previous_failure: Literal["CREATIVE_DYNAMIC_PROJECTION_REJECTED"] = (
        "CREATIVE_DYNAMIC_PROJECTION_REJECTED"
    )
    new_model_calls_authorized: Literal[False] = False
    gpu_post_authorized: Literal[False] = False


class OwnerSubjectRecoveryResult(_Strict):
    goal_id: str
    creative_job_id: str
    subject_key: str
    recovery_digest: str = Field(pattern=_DIGEST)
    owner_commitment_created: Literal[False] = False
    creative_task_created: Literal[False] = False


class OwnerStructuredReviewService:
    """Resolve and review typed owner facts without running a model or a scheduler."""

    def __init__(self, database: Database, *, services: Any = None) -> None:
        self.database = database
        self._services = services

    def _validate_source_evidence(
        self, row: Any, source: NormalizedCreativeSourceSet, subject_key: str,
        *, services: Any = None,
    ) -> None:
        """Resolve canonical IDs and historical workflow-local search aliases separately."""
        aliases = {key for key in source.evidence_ids if re.fullmatch(r"search-[0-9]{2}", key)}
        # 01. Ledger records are authoritative only under their canonical IDs.
        #      A search alias must never resolve to another Goal's ledger record.
        for evidence_id in source.evidence_ids:
            evidence = self.database.fetchone(
                "SELECT subject_key FROM canonical_evidence WHERE evidence_id=?",
                (evidence_id,),
            )
            if evidence_id in aliases:
                if evidence is not None:
                    raise OwnerStructuredReviewError(409, "OWNER_REVIEW_SOURCE_EVIDENCE_MISSING")
                continue
            if evidence is None:
                raise OwnerStructuredReviewError(409, "OWNER_REVIEW_SOURCE_EVIDENCE_MISSING")
            key = evidence["subject_key"]
            if isinstance(key, str) and key.startswith("pet:") and key != subject_key:
                raise OwnerStructuredReviewError(409, "OWNER_SUBJECT_RECOVERY_CONFLICT")
        if not aliases:
            return

        # 02. Older ownerless Goals used search-NN within a single Discovery result.
        #      Validate both actual prior workflow results and the complete frozen
        #      source projection. Never insert aliases into canonical_evidence.
        services = services if services is not None else self._services
        try:
            from picotoopet_core.autonomous.human_pipeline import _handoff_evidence

            original = original_goal_constraints(
                json.loads(row["constraints_json"]), goal_id=row["goal_id"],
            )
            if (
                services is None or services.database is not self.database
                or not row["workflow_id"] or "owner_subject_key" in original
                or "storypack_binding" in original
                or source.result_package_ids or source.result_digests
                or source.project_key != f"goal-{row['goal_id']}"
            ):
                raise ValueError("LEGACY_SEARCH_SCOPE_INVALID")
            workflow = services.workflows.get_workflow(row["workflow_id"])
            documents = {}
            for step_key, result_type, digest in (
                ("research-evidence", "autonomous.discovery.v1", row["discovery_result_hash"]),
                ("evidence-synthesis", "autonomous.goal_synthesis.v1", row["synthesis_result_hash"]),
            ):
                steps = [step for step in workflow.steps if step.step_key == step_key]
                if len(steps) != 1 or not steps[0].task_id:
                    raise ValueError("LEGACY_SEARCH_STEP_MISSING")
                record = services.result_records.get_for_task(steps[0].task_id)
                if record.result_type != result_type or record.object_hash != digest:
                    raise ValueError("LEGACY_SEARCH_RESULT_MISMATCH")
                documents[step_key] = services.results.read_json(digest, max_bytes=256 * 1024)
            discovery, synthesis = documents["research-evidence"], documents["evidence-synthesis"]
            if discovery.get("objective") != row["objective"] or synthesis.get("goal_id") != row["goal_id"]:
                raise ValueError("LEGACY_SEARCH_GOAL_MISMATCH")
            raw_search = discovery.get("search_evidence")
            if not isinstance(raw_search, list):
                raise ValueError("LEGACY_SEARCH_RESULT_INVALID")
            for alias in aliases:
                matching = [
                    item for item in raw_search if isinstance(item, dict)
                    and item.get("evidence_id") == alias
                ]
                if len(matching) != 1 or any(
                    not isinstance(matching[0].get(field), str) or not matching[0][field].strip()
                    for field in ("query", "output_excerpt")
                ):
                    raise ValueError("LEGACY_SEARCH_REFERENCE_INVALID")
            _, usable = _handoff_evidence(discovery)
            used = synthesis.get("evidence_ids")
            statements = synthesis.get("findings")
            if (
                not isinstance(used, list) or not used
                or any(not isinstance(key, str) for key in used)
                or sorted(set(used)) != source.evidence_ids
                or not set(used).issubset({item["evidence_id"] for item in usable})
                or not isinstance(statements, list) or not statements
                or len(source.findings) != len(statements[:24])
            ):
                raise ValueError("LEGACY_SEARCH_SYNTHESIS_INVALID")
            synthesis_hash = row["synthesis_result_hash"]
            for rank, (statement, finding) in enumerate(zip(statements[:24], source.findings, strict=True), 1):
                if not isinstance(statement, str) or not statement.strip():
                    raise ValueError("LEGACY_SEARCH_FINDING_INVALID")
                expected = {
                    "rank": rank, "analysis": statement[:2000],
                    "claim_status": "unverified_inference", "evidence_ids": used,
                }
                if (
                    finding.finding != expected or finding.finding_digest != canonical_sha256(expected)
                    or finding.finding_rank != rank or finding.evidence_ids != used
                    or finding.source_finding_ref != f"goal-synthesis:{synthesis_hash}:finding:{rank}"
                    or finding.result_package_id != f"goal-synthesis:{synthesis_hash}"
                    or finding.result_digest != synthesis_hash
                    or finding.work_package_id != f"goal:{row['goal_id']}"
                ):
                    raise ValueError("LEGACY_SEARCH_FINDING_MISMATCH")
            # 03. The coordinator hashes the original results first; CreativeService
            #     then freezes a second digest with objective, profile and templates.
            #     Reproduce BOTH layers rather than comparing a raw digest to a job digest.
            prior_source_digest = canonical_sha256({
                "goal_id": row["goal_id"],
                "discovery_result_hash": row["discovery_result_hash"],
                "synthesis_result_hash": synthesis_hash,
                "findings": [item.finding_digest for item in source.findings],
                "evidence_ids": source.evidence_ids,
            })
            profile = creative_profile_definition(row["creative_profile"])
            combined_source_digest = canonical_sha256({
                "source_set_digest": prior_source_digest,
                "project_key": source.project_key,
                "profile": profile.profile_id,
                "objective_digest": row["objective_digest"],
                "templates": [stage.template_version for stage in profile.stages],
            })
            if combined_source_digest != source.source_set_digest:
                raise ValueError("LEGACY_SEARCH_SOURCE_DIGEST_MISMATCH")
        except (KeyError, TypeError, ValueError, RuntimeError, OSError) as error:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_SOURCE_EVIDENCE_MISSING") from error

        # 03. These verified references remain unverified research inference.
        #      They are not Owner facts, asset approvals, or new ledger records.

    def recover_subject(
        self,
        goal_id: str,
        request: OwnerSubjectRecoveryRequest,
        principal: OwnerPrincipal,
        *,
        services: Any = None,
    ) -> OwnerSubjectRecoveryResult:
        """Recover only an unstarted, explicitly selected local pet Goal.

        Source and objective identities remain immutable. The normal proposal,
        preview and Owner commitment still have to succeed before scheduling.
        """
        self._authorize_subject(principal, request.subject_key)
        recovery = {
            "schema": "owner_subject_recovery.v1",
            "goal_id": goal_id,
            "actor_id": principal.actor_id,
            "registry_revision": principal.registry_revision,
            **request.model_dump(mode="json"),
        }
        # 01. Acquire the same write lock used by queue and Owner commitments.
        with self.database.transaction() as connection:
            row = connection.execute(
                "SELECT g.*,s.creative_job_id,s.source_set_digest,s.source_set_json,"
                "s.discovery_result_hash,s.synthesis_result_hash,"
                "j.project_key,j.creative_profile,j.creative_objective,j.objective_digest,"
                "j.source_set_digest AS job_source_digest,j.status AS job_status,"
                "j.current_stage,j.creative_package_id,j.deep_ai_handoff_id,j.finished_at "
                "FROM autonomous_goals g "
                "JOIN creative_goal_source_sets s ON s.goal_id=g.goal_id "
                "JOIN creative_jobs j ON j.creative_job_id=s.creative_job_id "
                "WHERE g.goal_id=?",
                (goal_id,),
            ).fetchone()
            if row is None:
                raise OwnerStructuredReviewError(404, "OWNER_REVIEW_GOAL_SOURCE_NOT_FOUND")
            try:
                constraints = json.loads(row["constraints_json"])
                source = NormalizedCreativeSourceSet.model_validate_json(row["source_set_json"])
            except (TypeError, ValueError) as error:
                raise OwnerStructuredReviewError(
                    409, "OWNER_REVIEW_GOAL_SOURCE_INVALID"
                ) from error
            if (
                not isinstance(constraints, dict)
                or row["origin"] != "human"
                or row["intent_type"] != "video.creative"
                or row["creative_job_id"] != request.creative_job_id
                or row["project_key"] != f"goal-{goal_id}"
                or source.project_key != row["project_key"]
                or row["creative_profile"] != "creative.content_plan.v2"
                or constraints.get("local_video_preferred") is not True
                or not parse_goal_directives(row["objective"]).pet_only
                or row["creative_objective"] != row["objective"][:2000]
                or row["objective_digest"] != request.objective_digest
                or row["objective_digest"]
                != canonical_sha256({"objective": row["creative_objective"] or ""})
                or source.source_set_digest != request.source_set_digest
                or row["source_set_digest"] != request.source_set_digest
                or row["job_source_digest"] != request.source_set_digest
                or source.result_package_ids or source.result_digests
                or not source.findings or not source.evidence_ids
            ):
                raise OwnerStructuredReviewError(409, "OWNER_REVIEW_GOAL_SOURCE_INVALID")

            # 02. Validate the optional dynamic supplement using existing managed
            # asset and claim checks; never accept a caller-supplied trusted binding.
            if request.scoped_story is not None:
                directives = parse_goal_directives(row["objective"])
                if (
                    services is None or services.database is not self.database
                    or request.scoped_story.owner_subject_key != request.subject_key
                    or request.scoped_story.storypack.dynamic_motion is None
                    # Recovery has exactly one guidance slot, at the envelope root.
                    or request.scoped_story.research_guidance is not None
                    or directives.shot_count != 3 or directives.shot_seconds != 4
                    or directives.text_to_video_only
                ):
                    raise OwnerStructuredReviewError(409, "OWNER_SUBJECT_DYNAMIC_SCOPE_CONFLICT")
                try:
                    _, binding = prepare_scoped_story_goal(request.scoped_story, services)
                except ValueError as error:
                    raise OwnerStructuredReviewError(
                        409, "OWNER_SUBJECT_DYNAMIC_SCOPE_INVALID"
                    ) from error
                recovery["scoped_story_binding"] = binding
            recovery_digest = canonical_sha256(recovery)
            result = OwnerSubjectRecoveryResult(
                goal_id=goal_id, creative_job_id=request.creative_job_id,
                subject_key=request.subject_key, recovery_digest=recovery_digest,
            )
            recovery["recovery_digest"] = recovery_digest

            # 03. Validate source lineage on first recovery and exact replay.
            self._validate_source_evidence(row, source, request.subject_key, services=services)

            # 04. Never overwrite an existing or already scoped StoryPack binding.
            if "owner_subject_key" in constraints:
                try:
                    prior = verified_owner_recovery(
                        constraints, goal_id=goal_id, creative_job_id=request.creative_job_id,
                        source_set_digest=request.source_set_digest,
                        objective_digest=request.objective_digest,
                    )
                except ValueError as error:
                    raise OwnerStructuredReviewError(409, "OWNER_SUBJECT_RECOVERY_INVALID") from error
                if constraints["owner_subject_key"] == request.subject_key and prior == recovery:
                    return result
                raise OwnerStructuredReviewError(409, "OWNER_SUBJECT_ALREADY_BOUND")
            if (
                "storypack_binding" in constraints
                or "owner_subject_recovery" in constraints
                or canonical_sha256(constraints) != request.constraints_digest
            ):
                raise OwnerStructuredReviewError(409, "OWNER_SUBJECT_RECOVERY_STALE")

            # 03. Recovery is forbidden after any execution or review commitment.
            job_id = request.creative_job_id
            if (
                row["job_status"] != "Ready"
                or any(row[key] is not None for key in (
                    "current_stage", "creative_package_id", "deep_ai_handoff_id", "finished_at"
                ))
                or connection.execute(
                    "SELECT 1 FROM creative_stage_runs WHERE creative_job_id=?", (job_id,)
                ).fetchone()
                or connection.execute(
                    "SELECT 1 FROM creative_packages WHERE creative_job_id=?", (job_id,)
                ).fetchone()
                or connection.execute(
                    "SELECT 1 FROM creative_deep_ai_handoffs WHERE creative_job_id=?", (job_id,)
                ).fetchone()
                or connection.execute(
                    "SELECT 1 FROM tasks WHERE resource_tag=? OR idempotency_key=? "
                    "OR (task_type='creative.content_plan.v1' "
                    "AND json_extract(payload_json,'$.creative_job_id')=?)",
                    (f"creative:{job_id}", f"creative:{job_id}:content-plan:v1", job_id),
                ).fetchone()
                or connection.execute(
                    "SELECT 1 FROM canonical_evidence WHERE goal_id=? "
                    "AND source='owner_structured_review'", (goal_id,),
                ).fetchone()
            ):
                raise OwnerStructuredReviewError(409, "OWNER_SUBJECT_RECOVERY_ALREADY_STARTED")

            # 05. Record the authenticated operation, without writing facts or queueing work.
            constraints["owner_subject_key"] = request.subject_key
            constraints["owner_subject_recovery"] = recovery
            updated = connection.execute(
                "UPDATE autonomous_goals SET constraints_json=?,updated_at=? "
                "WHERE goal_id=? AND constraints_json=? AND updated_at=?",
                (
                    json.dumps(constraints, ensure_ascii=False, sort_keys=True, separators=(",", ":")),
                    datetime.now(UTC).isoformat(),
                    goal_id, row["constraints_json"], row["updated_at"],
                ),
            )
            if updated.rowcount != 1:
                raise OwnerStructuredReviewError(409, "OWNER_SUBJECT_RECOVERY_STALE")
        return result

    def resume_dynamic_projection(
        self, goal_id: str, request: OwnerDynamicProjectionResumeRequest,
        principal: OwnerPrincipal,
    ) -> OwnerDynamicProjectionResumeResult:
        """Authorize a continuation, with no new Owner facts or production rights."""
        from picotoopet_core.creative.execution import load_trusted_pet_creative_binding
        from picotoopet_core.creative.projection_resume import enqueue_projection_resume

        if self._services is None:
            raise OwnerStructuredReviewError(409, "CREATIVE_PROJECTION_RESUME_UNAVAILABLE")
        with self.database.transaction() as connection:
            snapshot = self._snapshot(goal_id)
            self._authorize_subject(principal, snapshot.subject_key)
            if (
                snapshot.creative_job_id != request.creative_job_id
                or snapshot.source_set_digest != request.source_set_digest
            ):
                raise OwnerStructuredReviewError(409, "CREATIVE_PROJECTION_RESUME_STALE")
            try:
                job = self._services.creative_repository.get_job(request.creative_job_id)
                binding = load_trusted_pet_creative_binding(self.database, job)
            except (KeyError, ValueError) as error:
                raise OwnerStructuredReviewError(409, "CREATIVE_PROJECTION_RESUME_STALE") from error
            self._authorize_actor(principal, binding.review_actor_id)
            if (
                binding.goal_id != goal_id or binding.commitment_id != request.commitment_id
                or binding.dynamic_pack is None
            ):
                raise OwnerStructuredReviewError(409, "CREATIVE_PROJECTION_RESUME_STALE")
            try:
                task, marker = enqueue_projection_resume(
                    self._services, connection, job, binding,
                )
            except (KeyError, ValueError, OSError) as error:
                raise OwnerStructuredReviewError(409, "CREATIVE_PROJECTION_RESUME_NOT_ELIGIBLE") from error
            return OwnerDynamicProjectionResumeResult(
                goal_id=goal_id, creative_job_id=job.creative_job_id,
                commitment_id=binding.commitment_id, task_id=task.task_id,
                parent_task_id=task.parent_task_id,
                failed_stage_run_id=marker.failed_stage.stage_run_id,
            )

    def proposal(
        self,
        goal_id: str,
        principal: OwnerPrincipal,
    ) -> OwnerStructuredReviewProposal:
        snapshot = self._snapshot(goal_id)
        self._authorize_subject(principal, snapshot.subject_key)
        fields = self._proposal_fields(snapshot.candidates)
        document = {
            "schema_version": "owner_structured_review.proposal.v1",
            "goal_id": snapshot.goal_id,
            "creative_job_id": snapshot.creative_job_id,
            "review_actor_id": principal.actor_id,
            "registry_revision": principal.registry_revision,
            "subject_key": snapshot.subject_key,
            "creative_profile": snapshot.creative_profile,
            "source_set_digest": snapshot.source_set_digest,
            "objective_digest": snapshot.objective_digest,
            "source_revision_digest": snapshot.source_revision_digest,
            "source_evidence": [item.model_dump(mode="json") for item in snapshot.evidence],
            "fields": {path: item.model_dump(mode="json") for path, item in fields.items()},
        }
        if snapshot.dynamic_motion_proposal is not None:
            document["dynamic_motion_proposal"] = snapshot.dynamic_motion_proposal
        if snapshot.research_guidance is not None:
            document["research_guidance"] = snapshot.research_guidance.model_dump(mode="json")
            document["research_guidance_digest"] = snapshot.research_guidance.digest
        document["proposal_digest"] = canonical_sha256(document)
        return OwnerStructuredReviewProposal.model_validate(document)

    def preview(
        self,
        request: OwnerStructuredReviewPreviewRequest,
        principal: OwnerPrincipal,
    ) -> OwnerStructuredReviewPreview:
        self._authorize_actor(principal, request.review_actor_id)
        proposal = self.proposal(request.goal_id, principal)
        if request.proposal_digest != proposal.proposal_digest:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_PROPOSAL_STALE")

        decisions = {item.field_path: item for item in request.decisions}
        review_document = {
            "goal_id": request.goal_id,
            "review_actor_id": principal.actor_id,
            "credential_id": principal.credential_id,
            "registry_revision": principal.registry_revision,
            "proposal_digest": proposal.proposal_digest,
            "source_revision_digest": proposal.source_revision_digest,
            "decisions": [decisions[path].model_dump(mode="json") for path in sorted(decisions)],
            # The owner must opt in explicitly; permission to blink alone is not opt-in.
            "story_policy_opt_in": request.story_policy_opt_in,
        }
        motion = proposal.dynamic_motion_proposal
        # Dynamic policy explicitly reviews the exact projected movement and spatial anchors.
        # A static or missing policy on a dynamic Goal never silently downgrades the story.
        if motion is not None:
            if (
                request.story_policy_opt_in != motion["policy"]
                or request.confirmed_motion_digest != motion["motion_digest"]
            ):
                raise OwnerStructuredReviewError(409, "OWNER_REVIEW_DYNAMIC_MOTION_CONFIRMATION_REQUIRED")
            review_document["confirmed_motion_digest"] = request.confirmed_motion_digest
        elif request.story_policy_opt_in in DYNAMIC_POLICIES or request.confirmed_motion_digest is not None:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_DYNAMIC_SCOPE_REQUIRED")
        # 01. Select the exact research content; never treat it as an Owner fact.
        expected_guidance = (
            proposal.research_guidance.digest if proposal.research_guidance is not None else None
        )
        if request.confirmed_guidance_digest != expected_guidance:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_GUIDANCE_CONFIRMATION_REQUIRED")
        if expected_guidance is not None:
            review_document["confirmed_guidance_digest"] = expected_guidance
        review_digest = canonical_sha256(review_document)
        values: dict[str, JsonValue] = {}
        bindings: dict[str, dict[str, object]] = {}
        reasons: list[str] = []

        for path in _REQUIRED_FIELD_PATHS:
            decision = decisions.get(path)
            if decision is None:
                reasons.append(f"OWNER_REVIEW_FIELD_MISSING:{path}")
                continue
            if decision.decision is ReviewDecision.UNKNOWN:
                reasons.append(f"OWNER_REVIEW_FIELD_UNKNOWN:{path}")
                continue
            if decision.decision is ReviewDecision.CONFIRM:
                proposed = proposal.fields[path]
                if (
                    proposed.status is not ProposalFieldStatus.EXPLICIT
                    or proposed.value is None
                    or proposed.evidence_id is None
                    or proposed.authority_kind is None
                ):
                    reasons.append(f"OWNER_REVIEW_CONFIRM_SOURCE_MISSING:{path}")
                    continue
                value = proposed.value
                evidence_id = proposed.evidence_id
                authority = proposed.authority_kind
            else:
                value = decision.corrected_value
                if value is None:
                    reasons.append(f"OWNER_REVIEW_CORRECTION_VALUE_REQUIRED:{path}")
                    continue
                authority = self._authority_for(path)
                evidence_id = self._predicted_evidence_id(
                    path=path,
                    value=value,
                    authority=authority,
                    review_digest=review_digest,
                    actor_id=principal.actor_id,
                )
            values[path] = value
            bindings[path] = self._binding(
                path=path,
                value=value,
                evidence_id=evidence_id,
                authority=authority,
                review_digest=review_digest,
            )

        if reasons:
            return self._preview_result(
                proposal=proposal,
                review_digest=review_digest,
                outcome="NEEDS_HUMAN",
                reasons=tuple(sorted(reasons)),
                state_facts=None,
                story_policy_opt_in=request.story_policy_opt_in,
            )

        state_facts = self._assemble_state_facts(
            proposal=proposal,
            values=values,
            bindings=bindings,
            review_digest=review_digest,
            actor_id=principal.actor_id,
            dynamic=motion is not None,
        )
        if state_facts is None:
            return self._preview_result(
                proposal=proposal,
                review_digest=review_digest,
                outcome="NEEDS_HUMAN",
                reasons=("OWNER_REVIEW_STATE_FACTS_INVALID",),
                state_facts=None,
                story_policy_opt_in=request.story_policy_opt_in,
            )
        # The special policy never follows automatically from the allowed event list.
        if request.story_policy_opt_in == "static-pet-story-v1.0.0":
            if (
                set(state_facts.allowed_events)
                != {AllowedEvent.BLINK_AND_REOPEN, AllowedEvent.SUBTLE_BREATHING}
                or len(state_facts.camera_lock.allowed_framings) < 2
            ):
                return self._preview_result(
                    proposal=proposal,
                    review_digest=review_digest,
                    outcome="NEEDS_HUMAN",
                    reasons=("OWNER_REVIEW_STATIC_POLICY_PREREQUISITES_INVALID",),
                    state_facts=None,
                    story_policy_opt_in=request.story_policy_opt_in,
                )
        if motion is not None:
            # Require the exact reviewed vocabulary and camera/support for this policy.
            waiting = motion["policy"] == DYNAMIC_WAITING_POLICY
            details = motion["motion"]
            if (
                state_facts.facts_version != 2
                or state_facts.pose_lock.fixed
                or state_facts.pose_lock.body_pose.strip().casefold() != "standing"
                or state_facts.pose_lock.head_direction.strip().casefold()
                != ("looking at the bowl" if waiting else "looking away from the bowl")
                or {item.value for item in state_facts.allowed_events} != {item["event"] for item in motion["shots"]}
                or state_facts.pose_lock.support_surface != details["support_surface"]
                or not {item["framing"] for item in motion["shots"]} <= set(
                    state_facts.camera_lock.allowed_framings
                )
            ):
                return self._preview_result(
                    proposal=proposal,
                    review_digest=review_digest,
                    outcome="NEEDS_HUMAN",
                    reasons=("OWNER_REVIEW_DYNAMIC_POLICY_PREREQUISITES_INVALID",),
                    state_facts=None,
                    story_policy_opt_in=request.story_policy_opt_in,
                )
            # Reject over-budget composed text before commitment, without truncating
            # or changing any Owner-confirmed scene or motion facts.
            try:
                compose_dynamic_environment(
                    state_facts.scene_lock.environment,
                    state_facts.scene_lock.temporary_accessories,
                    (DynamicWaitingV1 if waiting else DynamicFeedingV1).model_validate(details),
                )
            except ValueError:
                return self._preview_result(
                    proposal=proposal, review_digest=review_digest,
                    outcome="NEEDS_HUMAN",
                    reasons=("CREATIVE_DYNAMIC_SCENE_PROJECTION_TOO_LONG",),
                    state_facts=None, story_policy_opt_in=request.story_policy_opt_in,
                )
        return self._preview_result(
            proposal=proposal,
            review_digest=review_digest,
            outcome="READY",
            reasons=(),
            state_facts=state_facts,
            story_policy_opt_in=request.story_policy_opt_in,
        )

    def commit(
        self,
        request: OwnerStructuredReviewCommitRequest,
        principal: OwnerPrincipal,
        *,
        idempotency_key: str,
    ) -> OwnerStructuredReviewCommit:
        """Atomically persist the exact READY preview and every new field binding."""

        key = idempotency_key.strip()
        if not key or len(key) > 200:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_IDEMPOTENCY_KEY_INVALID")
        self._authorize_actor(principal, request.preview_request.review_actor_id)
        # Preserve legacy replay identity when the new field is not present.
        request_document = request.model_dump(mode="json")
        if request.preview_request.confirmed_motion_digest is None:
            request_document["preview_request"].pop("confirmed_motion_digest", None)
        if request.preview_request.confirmed_guidance_digest is None:
            request_document["preview_request"].pop("confirmed_guidance_digest", None)
        request_fingerprint = canonical_sha256(
            {
                "actor_id": principal.actor_id,
                "credential_id": principal.credential_id,
                "registry_revision": principal.registry_revision,
                "request": request_document,
            }
        )
        origin_ref = f"owner-structured-review:commit:{hashlib.sha256(key.encode()).hexdigest()}"
        ledger = CanonicalEvidenceLedger(self.database)
        existing = ledger.find_by_origin(EvidenceOrigin.MANUAL, origin_ref)
        if existing is not None:
            # Replays must recheck CURRENT authority; an old grant is not reusable.
            self._authorize_subject(principal, existing.subject_key)
            replayed = self._replay_commit(existing, request_fingerprint)
            self._schedule_creative(request.preview_request.goal_id)
            return replayed

        current = self.proposal(request.preview_request.goal_id, principal)
        if current.source_revision_digest != request.source_revision_digest:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_SOURCE_STALE")
        preview = self.preview(request.preview_request, principal)
        if (
            preview.outcome != "READY"
            or preview.state_facts is None
            or preview.review_digest != request.review_digest
            or preview.preview_digest != request.preview_digest
        ):
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_PREVIEW_MISMATCH")

        new_evidence = self._new_binding_evidence(preview, principal)
        final_request = self._commit_evidence_request(
            preview=preview,
            principal=principal,
            request_fingerprint=request_fingerprint,
            origin_ref=origin_ref,
        )
        raced_replay: OwnerStructuredReviewCommit | None = None
        try:
            with self.database.transaction() as connection:
                raced = connection.execute(
                    "SELECT * FROM canonical_evidence WHERE origin_kind=? AND origin_ref=?",
                    (EvidenceOrigin.MANUAL.value, origin_ref),
                ).fetchone()
                if raced is not None:
                    # Concurrent idempotent replay has the same scoped auth requirement.
                    record = ledger._row(raced)
                    self._authorize_subject(principal, record.subject_key)
                    # Scheduling must not run inside this open transaction; it runs right
                    # after release so a first request interrupted before enqueue is healed.
                    raced_replay = self._replay_commit(record, request_fingerprint)
                else:
                    locked_snapshot = self._snapshot(request.preview_request.goal_id)
                    if locked_snapshot.source_revision_digest != request.source_revision_digest:
                        raise OwnerStructuredReviewError(409, "OWNER_REVIEW_SOURCE_STALE")
                    self._verify_or_stage_bindings(
                        connection=connection,
                        preview=preview,
                        pending=new_evidence,
                    )
                    records = ledger.ingest_batch_in_transaction(
                        connection,
                        [*new_evidence.values(), final_request],
                    )
                    commitment = records[-1]
        except ValueError as error:
            raise OwnerStructuredReviewError(
                409, "OWNER_REVIEW_EVIDENCE_CONFLICT"
            ) from error
        if raced_replay is not None:
            self._schedule_creative(request.preview_request.goal_id)
            return raced_replay
        committed = self._commit_response(commitment)
        self._schedule_creative(request.preview_request.goal_id)
        return committed

    def _schedule_creative(self, goal_id: str) -> None:
        """After the commit is durable, enqueue the held Creative task iff it now verifies.

        The commit stays valid if scheduling does not happen; a replay retries it.
        """

        row = self.database.fetchone(
            "SELECT creative_job_id FROM creative_goal_source_sets WHERE goal_id=?",
            (goal_id,),
        )
        if row is not None:
            schedule_after_owner_commit(self.database, row["creative_job_id"])

    def _new_binding_evidence(
        self,
        preview: OwnerStructuredReviewPreview,
        principal: OwnerPrincipal,
    ) -> dict[str, CanonicalEvidenceCreate]:
        facts = preview.state_facts
        if facts is None:  # guarded by commit, retained as a local invariant
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_PREVIEW_MISMATCH")
        document = facts.model_dump(mode="json")
        requests: dict[str, CanonicalEvidenceCreate] = {}
        binding_groups = (
            facts.subject_lock.evidence_bindings,
            facts.pose_lock.evidence_bindings,
            facts.scene_lock.evidence_bindings,
            facts.camera_lock.evidence_bindings,
        )
        for binding in (item for group in binding_groups for item in group):
            if (
                self.database.fetchone(
                    "SELECT evidence_id FROM canonical_evidence WHERE evidence_id=?",
                    (binding.evidence_id,),
                )
                is not None
            ):
                continue
            value = self._value_at_path(document, binding.field_path)
            request = self._field_evidence_request(
                preview=preview,
                principal=principal,
                path=binding.field_path,
                value=value,
                authority=binding.authority_kind,
            )
            predicted = self._predicted_evidence_id(
                path=binding.field_path,
                value=value,
                authority=binding.authority_kind,
                review_digest=preview.review_digest,
                actor_id=principal.actor_id,
            )
            if predicted != binding.evidence_id:
                raise OwnerStructuredReviewError(409, "OWNER_REVIEW_EVIDENCE_BINDING_INVALID")
            requests[predicted] = request

        events_request = self._field_evidence_request(
            preview=preview,
            principal=principal,
            path="allowed_events",
            value=document["allowed_events"],
            authority=AuthorityKind.OWNER_CREATIVE_INTENT,
        )
        events_id = self._predicted_evidence_id(
            path="allowed_events",
            value=document["allowed_events"],
            authority=AuthorityKind.OWNER_CREATIVE_INTENT,
            review_digest=preview.review_digest,
            actor_id=principal.actor_id,
        )
        if (
            self.database.fetchone(
                "SELECT evidence_id FROM canonical_evidence WHERE evidence_id=?", (events_id,)
            )
            is None
        ):
            requests[events_id] = events_request
        return requests

    @classmethod
    def _field_evidence_request(
        cls,
        *,
        preview: OwnerStructuredReviewPreview,
        principal: OwnerPrincipal,
        path: str,
        value: JsonValue,
        authority: AuthorityKind,
    ) -> CanonicalEvidenceCreate:
        trust = EvidenceTrust.D if authority is AuthorityKind.OWNER_ATTESTATION else EvidenceTrust.E
        return CanonicalEvidenceCreate(
            goal_id=preview.goal_id,
            subject_key=preview.subject_key,
            evidence_type="pet.owner.state_field.v1",
            source="owner_structured_review",
            platform="private_mac_core",
            value=cls._correction_value(
                path=path,
                value=value,
                authority=authority,
                review_digest=preview.review_digest,
                actor_id=principal.actor_id,
            ),
            trust_level=trust,
            confidence=1.0,
            captured_at=datetime.now(UTC),
            provenance={
                "actor_id": principal.actor_id,
                "credential_id": principal.credential_id,
                "owner_reviewed": True,
                "photo_bytes_verified": False,
                "proposal_digest": preview.proposal_digest,
                "preview_digest": preview.preview_digest,
                "review_digest": preview.review_digest,
                "registry_revision": principal.registry_revision,
            },
            origin_kind=EvidenceOrigin.MANUAL,
            origin_ref=(f"owner-structured-review:{preview.review_digest}:field:{path}"),
        )

    @staticmethod
    def _commit_evidence_request(
        *,
        preview: OwnerStructuredReviewPreview,
        principal: OwnerPrincipal,
        request_fingerprint: str,
        origin_ref: str,
    ) -> CanonicalEvidenceCreate:
        facts = preview.state_facts
        if facts is None:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_PREVIEW_MISMATCH")
        return CanonicalEvidenceCreate(
            goal_id=preview.goal_id,
            subject_key=preview.subject_key,
            evidence_type="pet.owner.state_facts.v1",
            source="owner_structured_review",
            platform="private_mac_core",
            value={
                "record_kind": "owner_structured_review_commit.v1",
                "request_fingerprint": request_fingerprint,
                "review_actor_id": principal.actor_id,
                "source_revision_digest": preview.source_revision_digest,
                "proposal_digest": preview.proposal_digest,
                "review_digest": preview.review_digest,
                "preview_digest": preview.preview_digest,
                "story_policy_opt_in": preview.story_policy_opt_in,
                "state_facts": facts.model_dump(mode="json"),
                **(
                    {"confirmed_guidance_digest": preview.confirmed_guidance_digest}
                    if preview.confirmed_guidance_digest is not None else {}
                ),
                **(
                    {"confirmed_motion_digest": preview.confirmed_motion_digest}
                    if preview.confirmed_motion_digest is not None else {}
                ),
            },
            trust_level=EvidenceTrust.D,
            confidence=1.0,
            captured_at=datetime.now(UTC),
            provenance={
                "actor_id": principal.actor_id,
                "credential_id": principal.credential_id,
                "owner_reviewed": True,
                "photo_bytes_verified": False,
                "proposal_digest": preview.proposal_digest,
                "preview_digest": preview.preview_digest,
                "review_digest": preview.review_digest,
                "registry_revision": principal.registry_revision,
            },
            origin_kind=EvidenceOrigin.MANUAL,
            origin_ref=origin_ref,
        )

    def _verify_or_stage_bindings(
        self,
        *,
        connection: Any,
        preview: OwnerStructuredReviewPreview,
        pending: dict[str, CanonicalEvidenceCreate],
    ) -> None:
        facts = preview.state_facts
        if facts is None:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_PREVIEW_MISMATCH")
        document = facts.model_dump(mode="json")
        binding_groups = (
            facts.subject_lock.evidence_bindings,
            facts.pose_lock.evidence_bindings,
            facts.scene_lock.evidence_bindings,
            facts.camera_lock.evidence_bindings,
        )
        for binding in (item for group in binding_groups for item in group):
            if binding.review_digest != preview.review_digest:
                raise OwnerStructuredReviewError(409, "OWNER_REVIEW_EVIDENCE_BINDING_INVALID")
            expected_value = self._value_at_path(document, binding.field_path)
            row = connection.execute(
                "SELECT * FROM canonical_evidence WHERE evidence_id=?",
                (binding.evidence_id,),
            ).fetchone()
            if row is None:
                request = pending.get(binding.evidence_id)
                if (
                    request is None
                    or request.subject_key != preview.subject_key
                    or request.value.get("field_path") != binding.field_path
                    or canonical_sha256(request.value.get("field_value")) != binding.value_digest
                    or request.value.get("authority_kind") != binding.authority_kind.value
                ):
                    raise OwnerStructuredReviewError(409, "OWNER_REVIEW_EVIDENCE_BINDING_INVALID")
                continue
            try:
                value = json.loads(row["value_json"])
                persisted_value = value["field_value"]
                persisted_path = value["field_path"]
                persisted_authority = AuthorityKind(value["authority_kind"])
            except (KeyError, TypeError, ValueError, json.JSONDecodeError) as error:
                raise OwnerStructuredReviewError(
                    409, "OWNER_REVIEW_EVIDENCE_BINDING_INVALID"
                ) from error
            expected_trust = (
                "D" if binding.authority_kind is AuthorityKind.OWNER_ATTESTATION else "E"
            )
            if (
                row["subject_key"] != preview.subject_key
                or persisted_path != binding.field_path
                or persisted_authority is not binding.authority_kind
                or row["trust_level"] != expected_trust
                or canonical_sha256(persisted_value) != canonical_sha256(expected_value)
                or canonical_sha256(persisted_value) != binding.value_digest
            ):
                raise OwnerStructuredReviewError(409, "OWNER_REVIEW_EVIDENCE_BINDING_INVALID")

    @staticmethod
    def _value_at_path(document: dict[str, Any], field_path: str) -> JsonValue:
        current: Any = document
        for part in field_path.split("."):
            if not isinstance(current, dict) or part not in current:
                raise OwnerStructuredReviewError(409, "OWNER_REVIEW_EVIDENCE_BINDING_INVALID")
            current = current[part]
        return current

    @staticmethod
    def _replay_commit(
        record: CanonicalEvidenceRecord,
        request_fingerprint: str,
    ) -> OwnerStructuredReviewCommit:
        if (
            record.evidence_type != "pet.owner.state_facts.v1"
            or record.source != "owner_structured_review"
            or record.value.get("request_fingerprint") != request_fingerprint
        ):
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_IDEMPOTENCY_CONFLICT")
        return OwnerStructuredReviewService._commit_response(record)

    @staticmethod
    def _commit_response(record: CanonicalEvidenceRecord) -> OwnerStructuredReviewCommit:
        try:
            value = record.value
            facts = StateFactsV1.model_validate(value["state_facts"])
            return OwnerStructuredReviewCommit(
                commitment_id=record.evidence_id,
                goal_id=record.goal_id or "",
                subject_key=record.subject_key,
                review_actor_id=value["review_actor_id"],
                source_revision_digest=value["source_revision_digest"],
                proposal_digest=value["proposal_digest"],
                review_digest=value["review_digest"],
                preview_digest=value["preview_digest"],
                facts_id=facts.facts_id,
                facts_digest=facts.facts_digest,
                story_policy_opt_in=value.get("story_policy_opt_in"),
                confirmed_guidance_digest=value.get("confirmed_guidance_digest"),
            )
        except (KeyError, TypeError, ValidationError, ValueError) as error:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_COMMIT_RECORD_INVALID") from error

    def _snapshot(self, goal_id: str) -> _Snapshot:
        row = self.database.fetchone(
            "SELECT g.*,s.creative_job_id,s.discovery_result_hash,s.synthesis_result_hash,"
            "s.source_set_digest,s.source_set_json,s.created_at AS source_created_at,"
            "j.creative_profile,j.creative_objective,j.objective_digest,"
            "j.source_set_digest AS job_source_set_digest "
            "FROM autonomous_goals g "
            "JOIN creative_goal_source_sets s ON s.goal_id=g.goal_id "
            "JOIN creative_jobs j ON j.creative_job_id=s.creative_job_id "
            "WHERE g.goal_id=?",
            (goal_id,),
        )
        if row is None:
            raise OwnerStructuredReviewError(404, "OWNER_REVIEW_GOAL_SOURCE_NOT_FOUND")
        try:
            constraints = json.loads(row["constraints_json"])
            subject_key = constraints["owner_subject_key"]
            source_set = NormalizedCreativeSourceSet.model_validate_json(row["source_set_json"])
        except (KeyError, TypeError, ValueError, json.JSONDecodeError) as error:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_GOAL_SOURCE_INVALID") from error
        if (
            not isinstance(subject_key, str)
            or row["creative_profile"] != "creative.content_plan.v2"
            or not constraints.get("local_video_preferred")
            or not parse_goal_directives(row["objective"]).pet_only
            or row["creative_objective"] != row["objective"][:2000]
            or row["objective_digest"]
            != canonical_sha256({"objective": row["creative_objective"] or ""})
            or source_set.source_set_digest != row["source_set_digest"]
            or source_set.source_set_digest != row["job_source_set_digest"]
        ):
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_GOAL_SOURCE_INVALID")

        try:
            verified_owner_recovery(
                constraints, goal_id=row["goal_id"], creative_job_id=row["creative_job_id"],
                source_set_digest=row["source_set_digest"], objective_digest=row["objective_digest"],
            )
            research_guidance = recovered_research_guidance(constraints)
        except ValueError as error:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_GUIDANCE_INVALID") from error

        dynamic_motion_proposal = None
        try:
            scope = effective_storypack_binding(constraints)
            if scope is not None:
                bound_pack = load_bound_dynamic_storypack(scope)
                if bound_pack is not None:
                    dynamic_motion_proposal = build_dynamic_motion_proposal(bound_pack)
        except ValueError as error:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_DYNAMIC_SCOPE_INVALID") from error

        subject_rows = self.database.fetchall(
            "SELECT * FROM canonical_evidence WHERE subject_key=? ORDER BY evidence_id LIMIT 5001",
            (subject_key,),
        )
        if len(subject_rows) > 5000:
            raise OwnerStructuredReviewError(409, "OWNER_REVIEW_SOURCE_LIMIT_EXCEEDED")
        self._validate_source_evidence(row, source_set, subject_key)

        summaries = tuple(self._evidence_summary(item) for item in subject_rows)
        raw_candidates = tuple(
            candidate
            for item in subject_rows
            if (candidate := self._typed_candidate(item)) is not None
        )
        approved = self._approved_candidate_keys(
            subject_rows,
            goal_id=row["goal_id"],
            subject_key=subject_key,
        )
        candidates = tuple(
            candidate
            for candidate in raw_candidates
            if (
                candidate.review_digest,
                candidate.evidence_id,
                candidate.field_path,
                canonical_sha256(candidate.value),
                candidate.authority_kind.value,
            )
            in approved
        )
        revision = canonical_sha256(
            {
                "goal": {
                    "goal_id": row["goal_id"],
                    "updated_at": row["updated_at"],
                    "objective": row["objective"],
                    "constraints_json": row["constraints_json"],
                },
                "creative": {
                    "creative_job_id": row["creative_job_id"],
                    "creative_profile": row["creative_profile"],
                    "objective_digest": row["objective_digest"],
                    "source_set_digest": row["source_set_digest"],
                    "source_set_json": row["source_set_json"],
                    "source_created_at": row["source_created_at"],
                },
                "evidence": [
                    {
                        "evidence_id": item["evidence_id"],
                        "raw_hash": item["raw_hash"],
                        "trust_level": item["trust_level"],
                        "source": item["source"],
                        "provenance_json": item["provenance_json"],
                        "value_json": item["value_json"],
                    }
                    for item in subject_rows
                ],
            }
        )
        return _Snapshot(
            goal_id=row["goal_id"],
            creative_job_id=row["creative_job_id"],
            subject_key=subject_key,
            creative_profile=row["creative_profile"],
            objective_digest=row["objective_digest"],
            source_set_digest=row["source_set_digest"],
            source_revision_digest=revision,
            evidence=summaries,
            candidates=candidates,
            dynamic_motion_proposal=dynamic_motion_proposal,
            research_guidance=research_guidance,
        )

    @staticmethod
    def _authorize_subject(principal: OwnerPrincipal, subject_key: str) -> None:
        try:
            require_owner_scope(principal, subject_key)
        except OwnerAuthFailure as error:
            raise OwnerStructuredReviewError(error.status_code, error.code) from error

    @staticmethod
    def _authorize_actor(principal: OwnerPrincipal, actor_id: str) -> None:
        try:
            require_owner_actor(principal, actor_id)
        except OwnerAuthFailure as error:
            raise OwnerStructuredReviewError(error.status_code, error.code) from error

    @staticmethod
    def _evidence_summary(row: Any) -> OwnerEvidenceSummary:
        try:
            provenance = json.loads(row["provenance_json"])
            value = json.loads(row["value_json"])
        except (TypeError, json.JSONDecodeError):
            provenance, value = {}, {}
        authority_raw = value.get("authority_kind") if isinstance(value, dict) else None
        try:
            authority = AuthorityKind(authority_raw) if authority_raw else None
        except ValueError:
            authority = None
        return OwnerEvidenceSummary(
            evidence_id=row["evidence_id"],
            evidence_type=row["evidence_type"],
            source=row["source"],
            trust_level=row["trust_level"],
            raw_hash=row["raw_hash"],
            authority_kind=authority,
            photo_bytes_verified=provenance.get("photo_bytes_verified") is True,
        )

    @staticmethod
    def _typed_candidate(row: Any) -> _EvidenceCandidate | None:
        try:
            value = json.loads(row["value_json"])
            provenance = json.loads(row["provenance_json"])
            path = value["field_path"]
            field_value = value["field_value"]
            authority = AuthorityKind(value["authority_kind"])
            review_digest = provenance["review_digest"]
        except (KeyError, TypeError, ValueError, json.JSONDecodeError):
            return None
        expected_trust = "D" if authority is AuthorityKind.OWNER_ATTESTATION else "E"
        if (
            row["source"] != "owner_structured_review"
            or path not in _REQUIRED_FIELD_PATHS
            or row["trust_level"] != expected_trust
            or not isinstance(review_digest, str)
            or len(review_digest) != 64
            or any(character not in "0123456789abcdef" for character in review_digest)
        ):
            return None
        if path.startswith("subject_lock.") and authority is AuthorityKind.OWNER_CREATIVE_INTENT:
            return None
        return _EvidenceCandidate(
            evidence_id=row["evidence_id"],
            field_path=path,
            value=field_value,
            authority_kind=authority,
            trust_level=row["trust_level"],
            review_digest=review_digest,
        )

    @classmethod
    def _approved_candidate_keys(
        cls,
        rows: list[Any],
        *,
        goal_id: str,
        subject_key: str,
    ) -> set[tuple[str, str, str, str, str]]:
        approved: set[tuple[str, str, str, str, str]] = set()
        for row in rows:
            if (
                row["goal_id"] != goal_id
                or row["subject_key"] != subject_key
                or row["evidence_type"] != "pet.owner.state_facts.v1"
                or row["source"] != "owner_structured_review"
            ):
                continue
            try:
                value = json.loads(row["value_json"])
                if value["record_kind"] != "owner_structured_review_commit.v1":
                    continue
                review_digest = value["review_digest"]
                actor_id = value["review_actor_id"]
                facts = StateFactsV1.model_validate(value["state_facts"])
            except (KeyError, TypeError, ValueError, ValidationError, json.JSONDecodeError):
                continue
            groups = (
                facts.subject_lock.evidence_bindings,
                facts.pose_lock.evidence_bindings,
                facts.scene_lock.evidence_bindings,
                facts.camera_lock.evidence_bindings,
            )
            for binding in (item for group in groups for item in group):
                if binding.review_digest == review_digest:
                    approved.add(
                        (
                            review_digest,
                            binding.evidence_id,
                            binding.field_path,
                            binding.value_digest,
                            binding.authority_kind.value,
                        )
                    )
            events = facts.model_dump(mode="json")["allowed_events"]
            events_id = cls._predicted_evidence_id(
                path="allowed_events",
                value=events,
                authority=AuthorityKind.OWNER_CREATIVE_INTENT,
                review_digest=review_digest,
                actor_id=actor_id,
            )
            approved.add(
                (
                    review_digest,
                    events_id,
                    "allowed_events",
                    canonical_sha256(events),
                    AuthorityKind.OWNER_CREATIVE_INTENT.value,
                )
            )
        return approved

    @staticmethod
    def _proposal_fields(
        candidates: tuple[_EvidenceCandidate, ...],
    ) -> dict[str, OwnerStructuredFieldProposal]:
        result: dict[str, OwnerStructuredFieldProposal] = {}
        for path in _REQUIRED_FIELD_PATHS:
            matches = [item for item in candidates if item.field_path == path]
            values = {canonical_sha256(item.value) for item in matches}
            if not matches:
                result[path] = OwnerStructuredFieldProposal(
                    field_path=path,
                    status=ProposalFieldStatus.UNKNOWN,
                )
            elif len(values) != 1:
                result[path] = OwnerStructuredFieldProposal(
                    field_path=path,
                    status=ProposalFieldStatus.CONFLICT,
                )
            else:
                selected = sorted(matches, key=lambda item: item.evidence_id)[-1]
                result[path] = OwnerStructuredFieldProposal(
                    field_path=path,
                    status=ProposalFieldStatus.EXPLICIT,
                    value=selected.value,
                    evidence_id=selected.evidence_id,
                    authority_kind=selected.authority_kind,
                    value_digest=canonical_sha256(selected.value),
                )
        return result

    @staticmethod
    def _authority_for(path: str) -> AuthorityKind:
        return (
            AuthorityKind.OWNER_ATTESTATION
            if path.startswith("subject_lock.")
            else AuthorityKind.OWNER_CREATIVE_INTENT
        )

    @classmethod
    def _predicted_evidence_id(
        cls,
        *,
        path: str,
        value: JsonValue,
        authority: AuthorityKind,
        review_digest: str,
        actor_id: str,
    ) -> str:
        evidence_value = cls._correction_value(
            path=path,
            value=value,
            authority=authority,
            review_digest=review_digest,
            actor_id=actor_id,
        )
        raw_hash = canonical_sha256({"numeric_value": None, "value": evidence_value})
        origin_ref = f"owner-structured-review:{review_digest}:field:{path}"
        stable = hashlib.sha256(f"manual\0{origin_ref}\0{raw_hash}".encode()).hexdigest()[:24]
        return f"evidence-{stable}"

    @staticmethod
    def _correction_value(
        *,
        path: str,
        value: JsonValue,
        authority: AuthorityKind,
        review_digest: str,
        actor_id: str,
    ) -> dict[str, JsonValue]:
        return {
            "actor_id": actor_id,
            "authority_kind": authority.value,
            "field_path": path,
            "field_value": value,
            "review_digest": review_digest,
        }

    @staticmethod
    def _binding(
        *,
        path: str,
        value: JsonValue,
        evidence_id: str,
        authority: AuthorityKind,
        review_digest: str,
    ) -> dict[str, object]:
        return {
            "field_path": path,
            "evidence_id": evidence_id,
            "authority_kind": authority.value,
            "owner_confirmed": True,
            "review_digest": review_digest,
            "value_digest": canonical_sha256(value),
        }

    def _assemble_state_facts(
        self,
        *,
        proposal: OwnerStructuredReviewProposal,
        values: dict[str, JsonValue],
        bindings: dict[str, dict[str, object]],
        review_digest: str,
        actor_id: str,
        dynamic: bool = False,
    ) -> StateFactsV1 | None:
        lock_ids = {
            "subject_lock.subject_id": values["subject_lock.subject_id"],
            "pose_lock.pose_lock_id": f"pose-{review_digest[:16]}",
            "scene_lock.scene_lock_id": f"scene-{review_digest[:16]}",
            "camera_lock.camera_lock_id": f"camera-{review_digest[:16]}",
        }
        # v2 binds an authored starting pose, not a fixed body pose in every shot.
        derived = {**_DERIVED_VALUES, "pose_lock.fixed": not dynamic}
        all_values = {**values, **derived, **lock_ids}
        derived_paths = (
            *_DERIVED_VALUES,
            "pose_lock.pose_lock_id",
            "scene_lock.scene_lock_id",
            "camera_lock.camera_lock_id",
        )
        for path in derived_paths:
            value = all_values[path]
            authority = self._authority_for(path)
            bindings[path] = self._binding(
                path=path,
                value=value,
                evidence_id=self._predicted_evidence_id(
                    path=path,
                    value=value,
                    authority=authority,
                    review_digest=review_digest,
                    actor_id=actor_id,
                ),
                authority=authority,
                review_digest=review_digest,
            )

        def lock(prefix: str, names: tuple[str, ...]) -> dict[str, object]:
            return {
                **{name: all_values[f"{prefix}.{name}"] for name in names},
                "evidence_bindings": [bindings[f"{prefix}.{name}"] for name in names],
            }

        try:
            return seal_state_facts(
                {
                    "schema_version": "state_facts.v1",
                    "facts_id": f"facts-{review_digest[:24]}",
                    "facts_version": 2 if dynamic else 1,
                    "creative_profile": "creative.content_plan.v2",
                    "pet_only": True,
                    "new_job_only": True,
                    "subject_key": proposal.subject_key,
                    "source_set_digest": proposal.source_set_digest,
                    "objective_digest": proposal.objective_digest,
                    "subject_lock": lock(
                        "subject_lock",
                        (
                            "subject_id",
                            "species",
                            "breed_or_type",
                            "coat_or_appearance",
                            "distinguishing_marks",
                        ),
                    ),
                    "pose_lock": lock(
                        "pose_lock",
                        ("pose_lock_id", "body_pose", "head_direction", "support_surface", "fixed"),
                    ),
                    "scene_lock": lock(
                        "scene_lock",
                        ("scene_lock_id", "environment", "lighting", "temporary_accessories"),
                    ),
                    "camera_lock": lock(
                        "camera_lock",
                        ("camera_lock_id", "movement", "allowed_framings"),
                    ),
                    "allowed_events": all_values["allowed_events"],
                }
            )
        except (ValidationError, ValueError, TypeError):
            return None

    @staticmethod
    def _preview_result(
        *,
        proposal: OwnerStructuredReviewProposal,
        review_digest: str,
        outcome: Literal["READY", "NEEDS_HUMAN"],
        reasons: tuple[str, ...],
        state_facts: StateFactsV1 | None,
        story_policy_opt_in: Literal["static-pet-story-v1.0.0", "dynamic-pet-feeding-v1.0.0", "dynamic-pet-waiting-v1.0.0"] | None,
    ) -> OwnerStructuredReviewPreview:
        document: dict[str, object] = {
            "schema_version": "owner_structured_review.preview.v1",
            "goal_id": proposal.goal_id,
            "subject_key": proposal.subject_key,
            "review_actor_id": proposal.review_actor_id,
            "proposal_digest": proposal.proposal_digest,
            "source_revision_digest": proposal.source_revision_digest,
            "review_digest": review_digest,
            "outcome": outcome,
            "reason_codes": reasons,
            "state_facts": (None if state_facts is None else state_facts.model_dump(mode="json")),
            "model_calls": 0,
            "story_policy_opt_in": story_policy_opt_in,
        }
        if proposal.dynamic_motion_proposal is not None:
            document["confirmed_motion_digest"] = proposal.dynamic_motion_proposal["motion_digest"]
        if proposal.research_guidance is not None:
            document["confirmed_guidance_digest"] = proposal.research_guidance.digest
        document["preview_digest"] = canonical_sha256(document)
        return OwnerStructuredReviewPreview.model_validate(document)
