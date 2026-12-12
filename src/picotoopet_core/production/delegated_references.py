"""Standing authority for verified B output -> one Wan reference batch; no GPU calls."""
from __future__ import annotations

import json
import os
from datetime import UTC, datetime
from typing import Literal

from pydantic import BaseModel, ConfigDict, Field

from picotoopet_core.approvals.service import ApprovalService
from picotoopet_core.config.owner_registry import load_owner_review_registry
from picotoopet_core.creative.execution import load_trusted_pet_creative_binding
from picotoopet_core.production.models import ProductionJobRecord
from picotoopet_core.production.reference_registration import (
    DelegatedReferenceBatchRequestV1, ReferenceBatchReceiptV1, ReferenceRegistrationService, _digest,
)
from picotoopet_core.production.versioned_plan import ProductionJobCreateV11Request
from picotoopet_core.security.owner_principal import OwnerPrincipal, OwnerReviewRegistry

_PERMISSION = "production.reference.batch"
_WAN = "wan22.i2v.production.v1"


def require_reference_grant(registry: OwnerReviewRegistry, actor: str, subject: str,
                            purpose: str, references: list[dict]) -> None:
    """Exact rights evidence and engine scope, not inference from a local PNG."""
    if purpose == _WAN and references and all(isinstance(x, dict) for x in references):
        for grant in registry.credentials:
            identity = f"production-delegate:{grant.credential_id}:{grant.registry_revision}:{grant.actor_id}"
            if (identity != actor or not grant.enabled or subject not in grant.subject_keys
                    or _PERMISSION not in grant.permissions
                    or (grant.expires_at is not None and grant.expires_at <= datetime.now(UTC))):
                continue
            allowed = {(x.source_reference, x.source_digest, x.rights_scope)
                       for x in grant.reference_source_grants}
            if all((x.get("source_reference"), x.get("source_digest"),
                    x.get("rights_scope", purpose)) in allowed for x in references):
                return
    raise ValueError("DELEGATED_REFERENCE_GRANT_INACTIVE")


def _registry():
    # 01. Live protected file + Keychain; missing/revoked authority never falls back.
    return load_owner_review_registry(os.getenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE"))


def verify_delegated_reference_scope(row, scope: dict) -> None:
    """Keep every existing plan/claim/pre-POST reference verification revocable."""
    meta = scope.get("delegated_production")
    if (not isinstance(meta, dict) or set(meta) != {"actor", "subject", "research_job_id"}
            or row["requested_by"] != meta["actor"] or row["resolved_by"] != meta["actor"]):
        raise ValueError("DELEGATED_REFERENCE_DECISION_INVALID")
    require_reference_grant(_registry(), meta["actor"], meta["subject"],
                            scope["rights_scope"], scope["references"])


def register_delegated_references(services, request: DelegatedReferenceBatchRequestV1,
                                  principal: OwnerPrincipal):
    """Reuse the reference registration transaction and finished signed research facts."""
    from .keyframe_research import KeyframeResearchService
    from .waiting_keyframe_draft import verify_waiting_draft_round

    actor = f"production-delegate:{principal.credential_id}:{principal.registry_revision}:{principal.actor_id}"
    service = KeyframeResearchService(services.database, services.approvals, services)
    registration = ReferenceRegistrationService(services.database, services.approvals, services.creative_store)

    def authorize(connection):
        # 02. Read the exact existing frozen research plan and each settled attempt.
        row, _, frozen, approval, tasks = service._load(connection, request.research_job_id, approved=False)
        binding = frozen.waiting_draft
        if (binding is None or binding.source.selection is not None
                or binding.source.goal_id != request.goal_id
                or binding.source.creative_package_id != request.creative_package_id
                or binding.source.creative_package_sha256 != request.creative_package_digest
                or approval["status"] != "Approved" or row["status"] != "NeedsHuman"
                or row["failure_code"] != "KEYFRAME_RESEARCH_REVIEW_REQUIRED"
                or any(row[k] is not None for k in ("lease_executor_id", "lease_token_digest", "lease_expires_at"))
                or len(tasks) != 3 or len(request.selected_references) != 3):
            raise ValueError("DELEGATED_REFERENCE_FINISHED_ROUND_REQUIRED")
        verify_waiting_draft_round(services, frozen)
        package = services.creative_repository.get_package(request.creative_package_id)
        job = services.creative_repository.get_job(package.creative_job_id)
        owner = load_trusted_pet_creative_binding(services.database, job)
        if (owner.goal_id != request.goal_id or owner.commitment_id != binding.source.commitment_id
                or owner.subject_key not in principal.subject_keys or _PERMISSION not in principal.permissions):
            raise ValueError("DELEGATED_REFERENCE_SUBJECT_FORBIDDEN")
        selected = {ref.shot_id: ref for ref in request.selected_references}
        if (set(selected) != {task["shot_id"] for task in tasks}
                or len({ref.sha256 for ref in selected.values()}) != 3):
            raise ValueError("DELEGATED_REFERENCE_OUTPUT_MISMATCH")
        for task in tasks:
            attempt = service._attempt(connection, request.research_job_id, task)
            if (task["status"] != "Succeeded" or task["attempt_count"] != 1
                    or task["output_sha256"] != selected[task["shot_id"]].sha256
                    or not selected[task["shot_id"]].input_relative_path.endswith(".png")
                    or not task["comfy_prompt_id"] or attempt["status"] != "Succeeded"
                    or attempt["comfy_prompt_id"] != task["comfy_prompt_id"]):
                raise ValueError("DELEGATED_REFERENCE_OUTPUT_MISMATCH")
        require_reference_grant(_registry(), actor, owner.subject_key, _WAN,
                                [ref.model_dump(mode="json") for ref in selected.values()])
        return {"actor": actor, "subject": owner.subject_key, "research_job_id": request.research_job_id}

    # 03. Stable key for the exact set: reordering or restarting cannot mint another batch.
    payload = request.model_dump(mode="json", exclude={"selected_references"})
    payload["selected_references"] = [x.model_dump(mode="json") for x in
                                      sorted(request.selected_references, key=lambda ref: ref.shot_id)]
    return registration.register(request, idempotency_key="delegated-reference-" + _digest(payload),
                                 authorize_delegate=authorize)


def require_delegated_plan_key(source_by_shot, request) -> bool:
    """One full Wan plan per delegated batch; reuse the existing idempotent store."""
    delegated = {row["approval_id"]: row for _, row in source_by_shot.values()
                 if "delegated_production" in json.loads(row["scope_json"])}
    if not delegated:
        return False
    if (len(delegated) != 1 or len(source_by_shot) != 3
            or len(request.approved_reference_ids) != 1 or request.pilot_first_shot):
        raise ValueError("DELEGATED_REFERENCE_FULL_PLAN_REQUIRED")
    approval = next(iter(delegated.values()))
    expected_key = "delegated-wan-v11-" + approval["approval_id"] + "-" + ApprovalService._request_digest(approval)
    if request.idempotency_key != expected_key:
        raise ValueError("DELEGATED_REFERENCE_PLAN_KEY_REQUIRED")
    return True


class DelegatedWanPreparationV1(BaseModel):
    """Exact registered references and frozen plan; never a renderer lease."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    schema_version: Literal["delegated_wan_preparation.v1"] = "delegated_wan_preparation.v1"
    reference_batch: ReferenceBatchReceiptV1
    production_job: ProductionJobRecord


def prepare_delegated_wan(services, request: DelegatedReferenceBatchRequestV1,
                          principal: OwnerPrincipal) -> DelegatedWanPreparationV1:
    """One local agent action from settled candidates to a durable Wan plan."""
    # 01. Serialize the existing CPU operations under the existing Core RLock.
    #     Each durable stage keeps its original transaction; no nested BEGIN.
    #     A restart after registration reuses that batch instead of granting again.
    with services.database._lock:
        receipt = register_delegated_references(services, request, principal)
        if receipt.status != "Approved":
            raise ValueError("DELEGATED_REFERENCE_NOT_APPROVED")
        # 02. Derive the only permitted plan key server-side. No caller-supplied
        #     engine, job id, GPU permit, human checkbox or extra shot budget.
        key = f"delegated-wan-v11-{receipt.approval_id}-{receipt.approval_request_digest}"
        job = services.production.create_job_v11(ProductionJobCreateV11Request(
            creative_package_id=receipt.creative_package_id,
            approved_reference_ids=[receipt.approval_id],
            idempotency_key=key,
        ))
        if job.plan_digest is None:
            raise ValueError("DELEGATED_WAN_PLAN_NOT_FROZEN")
        return DelegatedWanPreparationV1(reference_batch=receipt, production_job=job)


class DelegatedWanAdmissionV1(BaseModel):
    """Read-only proof of current standing authority, not a lease or GPU permit."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    schema_version: Literal["delegated_wan_admission.v1"] = "delegated_wan_admission.v1"
    production_job_id: str
    plan_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    approval_id: str
    approval_request_digest: str = Field(pattern=r"^[0-9a-f]{64}$")


def read_delegated_wan_admission(production, job_id: str) -> DelegatedWanAdmissionV1:
    """Reuse the frozen-plan audit and live reference authority; make no writes."""
    from .operator_trusted_host import audit_plan_locked
    from .profile import I2V_WORKFLOW_ID

    repository = production.repository
    with repository.database.transaction() as connection:
        job, plan, tasks = audit_plan_locked(repository, job_id)
        # 01. A standing mode may select only one complete executable Wan round.
        if (job.status.value not in {"Ready", "Claimed", "Rendering"}
                or len(plan.tasks) != 3 or any(
                    task.render_intent != "IMAGE_TO_VIDEO"
                    or task.workflow_id != I2V_WORKFLOW_ID
                    or task.execution_disposition.value != "Executable"
                    or task.reference_asset is None for task in plan.tasks)
                or any(task.status.value not in {"Pending", "Running", "Succeeded"}
                       or task.attempt_count > 1 for task in tasks.values())):
            raise ValueError("DELEGATED_WAN_FULL_PLAN_REQUIRED")
        refs = [task.reference_asset for task in plan.tasks]
        approval_ids = {ref.approval_id for ref in refs}
        if len(approval_ids) != 1 or len({ref.sha256 for ref in refs}) != 3:
            raise ValueError("DELEGATED_WAN_REFERENCE_SCOPE_INVALID")
        approval_id = next(iter(approval_ids))
        approval = connection.execute("SELECT * FROM approvals WHERE approval_id=?", (approval_id,)).fetchone()
        if approval is None:
            raise ValueError("DELEGATED_WAN_REFERENCE_SCOPE_INVALID")
        scope = json.loads(approval["scope_json"])
        digest = ApprovalService._request_digest(approval)
        # 02. A legacy Owner approval or caller-chosen key prefix is not delegation.
        if ("delegated_production" not in scope or scope.get("reference_count") != 3
                or job.idempotency_key != f"delegated-wan-v11-{approval_id}-{digest}"):
            raise ValueError("DELEGATED_WAN_REFERENCE_SCOPE_INVALID")
        verify_delegated_reference_scope(approval, scope)
        if not production._verify_dynamic_reference_scope(
                production._creative_package_by_id(job.creative_package_id)):
            raise ValueError("DELEGATED_WAN_CREATIVE_SCOPE_INVALID")
        # 03. No claim, nonce, attempt, local permit or approval is created here.
        return DelegatedWanAdmissionV1(production_job_id=job_id, plan_digest=job.plan_digest,
                                      approval_id=approval_id, approval_request_digest=digest)
