"""Standing authority for verified B output -> one Wan reference batch; no GPU calls."""
from __future__ import annotations

import os
from datetime import UTC, datetime

from picotoopet_core.approvals.service import ApprovalService
from picotoopet_core.config.owner_registry import load_owner_review_registry
from picotoopet_core.creative.execution import load_trusted_pet_creative_binding
from picotoopet_core.production.reference_registration import (
    DelegatedReferenceBatchRequestV1, ReferenceRegistrationService, _digest,
)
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


def require_delegated_plan_key(source_by_shot, request) -> None:
    """One full Wan plan per delegated batch; reuse the existing idempotent store."""
    import json

    delegated = {row["approval_id"]: row for _, row in source_by_shot.values()
                 if "delegated_production" in json.loads(row["scope_json"])}
    if not delegated:
        return
    if len(delegated) != 1 or len(request.approved_reference_ids) != 1 or request.pilot_first_shot:
        raise ValueError("DELEGATED_REFERENCE_FULL_PLAN_REQUIRED")
    approval = next(iter(delegated.values()))
    expected_key = "delegated-wan-v11-" + approval["approval_id"] + "-" + ApprovalService._request_digest(approval)
    if request.idempotency_key != expected_key:
        raise ValueError("DELEGATED_REFERENCE_PLAN_KEY_REQUIRED")
