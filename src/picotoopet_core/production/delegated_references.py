"""Standing authority for verified B output -> one Wan reference batch; no GPU calls."""
from __future__ import annotations

import json
import os
from datetime import UTC, datetime
from typing import Literal

from pydantic import AwareDatetime, BaseModel, ConfigDict, Field, ValidationError

from picotoopet_core.approvals.service import ApprovalService
from picotoopet_core.config.owner_registry import load_owner_review_registry
from picotoopet_core.creative.execution import load_trusted_pet_creative_binding
from picotoopet_core.production.models import ProductionJobRecord
from picotoopet_core.production.reference_registration import (
    DelegatedReferenceBatchRequestV1,
    ReferenceBatchReceiptV1,
    ReferenceCandidateV1,
    ReferenceRegistrationService,
    _digest,
)
from picotoopet_core.production.versioned_plan import ProductionJobCreateV11Request
from picotoopet_core.security.owner_principal import (
    OneTimeSourceContext,
    OwnerPrincipal,
    OwnerReviewRegistry,
    ReusableSourceContext,
)

_PERMISSION = "production.reference.batch"
_WAN = "wan22.i2v.production.v1"


def _reference_sources(registry: OwnerReviewRegistry, actor: str, subject: str,
                       context: ReusableSourceContext | None) -> set[tuple[str, str, str]]:
    for grant in registry.credentials:
        identity = f"production-delegate:{grant.credential_id}:{grant.registry_revision}:{grant.actor_id}"
        if (identity != actor or not grant.enabled or subject not in grant.subject_keys
                or _PERMISSION not in grant.permissions
                or (grant.expires_at is not None and grant.expires_at <= datetime.now(UTC))):
            continue
        return {(x.source_reference, x.source_digest, x.rights_scope)
                for x in grant.reference_source_grants
                if x.one_time_source_context is None and x.reusable_source_context == context}
    return set()


def require_reference_grant(registry: OwnerReviewRegistry, actor: str, subject: str,
                            purpose: str, references: list[dict], *,
                            context: ReusableSourceContext | None = None) -> None:
    """Exact evidence (and reusable scope, when present), never inference from a PNG."""
    allowed = _reference_sources(registry, actor, subject, context)
    if context is not None and len(allowed) != 1:
        raise ValueError("DELEGATED_REFERENCE_GRANT_INACTIVE")
    if (purpose == _WAN and references and all(isinstance(x, dict) and
            (x.get("source_reference"), x.get("source_digest"),
             x.get("rights_scope", purpose)) in allowed for x in references)):
        return
    raise ValueError("DELEGATED_REFERENCE_GRANT_INACTIVE")


def _actor(principal: OwnerPrincipal) -> str:
    return f"production-delegate:{principal.credential_id}:{principal.registry_revision}:{principal.actor_id}"


def _reusable_context(frozen_source, project_id: str) -> ReusableSourceContext:
    if set(frozen_source.assets) != {"character", "scene", "style"}:
        raise ValueError("DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE")
    # The trusted round verifier pins actual assets and roles. A Goal-specific
    # manifest digest would make even an explicit reusable grant single-Goal.
    return ReusableSourceContext(project_id=project_id, waiting_assets_digest=_digest({
        role: asset.sha256 for role, asset in frozen_source.assets.items()
    }))


def _bound_context(services, package, frozen_source) -> ReusableSourceContext:
    scope = services.production._dynamic_scope(package)
    project_id = scope.get("project_id") if isinstance(scope, dict) else None
    if not isinstance(project_id, str) or not project_id:
        raise ValueError("DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE")
    try:
        return _reusable_context(frozen_source, project_id)
    except ValidationError as error:
        raise ValueError("DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE") from error


def _registry():
    # 01. Live protected file + Keychain; missing/revoked authority never falls back.
    return load_owner_review_registry(os.getenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE"))


def _single_source(registry, actor: str, context: OneTimeSourceContext):
    now = datetime.now(UTC)
    matches = []
    for credential in registry.credentials:
        identity = (f"production-delegate:{credential.credential_id}:"
                    f"{credential.registry_revision}:{credential.actor_id}")
        if (identity != actor or not credential.enabled
                or context.subject_key not in credential.subject_keys
                or _PERMISSION not in credential.permissions
                or (credential.expires_at is not None and credential.expires_at <= now)):
            continue
        for source in credential.reference_source_grants:
            expires = source.one_time_expires_at
            if (source.one_time_source_context == context and expires is not None
                    and expires > now):
                matches.append((source, min(expires, credential.expires_at or expires)))
    if len(matches) != 1:
        raise ValueError("DELEGATED_WAN_SINGLE_SOURCE_UNAVAILABLE")
    return matches[0]


def _single_context(context: ReusableSourceContext, owner, row, frozen, snapshots: dict):
    binding = frozen.waiting_draft
    return OneTimeSourceContext(
        **context.model_dump(), subject_key=owner.subject_key, goal_id=owner.goal_id,
        research_job_id=row["production_job_id"], research_plan_digest=row["plan_digest"],
        research_scope_digest=binding.scope_digest, bundle_sha256=frozen.package_sha256,
        creative_package_id=binding.source.creative_package_id,
        creative_package_digest=binding.source.creative_package_sha256,
        snapshot_sha256_by_shot=snapshots,
    )


def _verify_single_research(database, context: OneTimeSourceContext) -> None:
    """Recheck the protected exact signed round and its three settled attempts."""
    from .keyframe_research import KeyframeResearchService

    research = KeyframeResearchService(database, None)
    with database._lock:
        conn = database.connection
        row, _, frozen, approval, tasks = research._load(
            conn, context.research_job_id, approved=False,
        )
        binding = frozen.waiting_draft
        if (binding is None or binding.source.selection is not None
                or approval["status"] != "Approved" or row["status"] != "NeedsHuman"
                or row["failure_code"] != "KEYFRAME_RESEARCH_REVIEW_REQUIRED"
                or any(row[k] is not None for k in
                       ("lease_executor_id", "lease_token_digest", "lease_expires_at"))
                or row["plan_digest"] != context.research_plan_digest
                or frozen.package_sha256 != context.bundle_sha256
                or binding.scope_digest != context.research_scope_digest
                or binding.source.goal_id != context.goal_id
                or binding.source.creative_package_id != context.creative_package_id
                or binding.source.creative_package_sha256 != context.creative_package_digest
                or _reusable_context(binding.source, context.project_id).waiting_assets_digest
                   != context.waiting_assets_digest
                or len(tasks) != 3
                or {t["shot_id"]: t["output_sha256"] for t in tasks}
                   != context.snapshot_sha256_by_shot):
            raise ValueError("DELEGATED_WAN_SINGLE_RESEARCH_SCOPE_CHANGED")
        for task in tasks:
            attempt = research._attempt(conn, context.research_job_id, task)
            if (task["status"] != "Succeeded" or task["attempt_count"] != 1
                    or not task["comfy_prompt_id"] or attempt["status"] != "Succeeded"
                    or attempt["comfy_prompt_id"] != task["comfy_prompt_id"]):
                raise ValueError("DELEGATED_WAN_SINGLE_RESEARCH_SCOPE_CHANGED")


def verify_delegated_reference_scope(row, scope: dict, database=None) -> datetime | None:
    """Live source scope; an exact grant never satisfies either standing route."""
    meta = scope.get("delegated_production")
    fields = {"actor", "subject", "research_job_id"}
    single = {"one_time_source_context", "one_time_expires_at"}
    if (not isinstance(meta, dict)
            or set(meta) not in (fields, fields | {"reusable_source_context"}, fields | single)
            or row["requested_by"] != meta["actor"] or row["resolved_by"] != meta["actor"]):
        raise ValueError("DELEGATED_REFERENCE_DECISION_INVALID")
    if single <= meta.keys():
        try:
            context = OneTimeSourceContext.model_validate(meta["one_time_source_context"])
            source, expires = _single_source(_registry(), meta["actor"], context)
        except ValueError as error:
            raise ValueError("DELEGATED_REFERENCE_GRANT_INACTIVE") from error
        refs = scope["references"]
        if (scope["rights_scope"] != _WAN or len(refs) != 3
                or any((ref.get("source_reference"), ref.get("source_digest"))
                       != (source.source_reference, source.source_digest) for ref in refs)
                or {ref.get("shot_id"): ref.get("sha256") for ref in refs}
                   != context.snapshot_sha256_by_shot
                or scope.get("goal_id") != context.goal_id
                or scope.get("creative_package_id") != context.creative_package_id
                or scope.get("creative_package_digest") != context.creative_package_digest
                or meta["subject"] != context.subject_key
                or meta["research_job_id"] != context.research_job_id
                or meta["one_time_expires_at"] != source.one_time_expires_at.isoformat()
                or database is None):
            raise ValueError("DELEGATED_REFERENCE_GRANT_INACTIVE")
        _verify_single_research(database, context)
        return expires
    context = (ReusableSourceContext.model_validate(meta["reusable_source_context"])
               if "reusable_source_context" in meta else None)
    require_reference_grant(_registry(), meta["actor"], meta["subject"],
                            scope["rights_scope"], scope["references"], context=context)
    return None


def register_delegated_references(services, request: DelegatedReferenceBatchRequestV1,
                                  principal: OwnerPrincipal, *,
                                  context: ReusableSourceContext | None = None,
                                  one_time: OneTimeSourceContext | None = None):
    """Reuse the reference registration transaction and finished signed research facts."""
    from .keyframe_research import KeyframeResearchService
    from .waiting_keyframe_draft import verify_waiting_draft_round

    if context is not None and one_time is not None:
        raise ValueError("DELEGATED_REFERENCE_DECISION_INVALID")
    actor = _actor(principal)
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
        if context is not None and _bound_context(services, package, binding.source) != context:
            raise ValueError("DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE")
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
            if context is not None or one_time is not None:
                # Ordinary signed finish records the exact SHA, while recovered
                # records may also contain canonical PNG metadata. Check every
                # available fact; Windows re-verifies the actual input before
                # claim and POST even when the normal finish left fields null.
                metadata = {
                    "output_bytes": selected[task["shot_id"]].bytes,
                    "output_mime_type": "image/png",
                    "output_width": 864,
                    "output_height": 1536,
                }
                if any(task[key] is not None and task[key] != expected
                       for key, expected in metadata.items()):
                    raise ValueError("DELEGATED_WAN_STAGED_OUTPUT_MISMATCH")
        scope = {"actor": actor, "subject": owner.subject_key, "research_job_id": request.research_job_id}
        if one_time is not None:
            exact = _single_context(_bound_context(services, package, binding.source),
                                    owner, row, frozen,
                                    {shot: ref.sha256 for shot, ref in selected.items()})
            if exact != one_time:
                raise ValueError("DELEGATED_WAN_SINGLE_RESEARCH_SCOPE_CHANGED")
            source, _ = _single_source(_registry(), actor, exact)
            if any((ref.source_reference, ref.source_digest, ref.rights_scope)
                   != (source.source_reference, source.source_digest, source.rights_scope)
                   for ref in selected.values()):
                raise ValueError("DELEGATED_REFERENCE_GRANT_INACTIVE")
            scope["one_time_source_context"] = exact.model_dump(mode="json")
            scope["one_time_expires_at"] = source.one_time_expires_at.isoformat()
        else:
            require_reference_grant(_registry(), actor, owner.subject_key, _WAN,
                                    [ref.model_dump(mode="json") for ref in selected.values()],
                                    context=context)
            if context is not None:
                scope["reusable_source_context"] = context.model_dump(mode="json")
        return scope

    # 03. Stable key for the exact set: reordering or restarting cannot mint another batch.
    payload = request.model_dump(mode="json", exclude={"selected_references"})
    payload["selected_references"] = [x.model_dump(mode="json") for x in
                                      sorted(request.selected_references, key=lambda ref: ref.shot_id)]
    key = ("delegated-reference-once-" + _digest(one_time.model_dump(mode="json"))
           if one_time is not None else "delegated-reference-" + _digest(payload))
    return registration.register(request, idempotency_key=key, authorize_delegate=authorize)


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
                          principal: OwnerPrincipal, *,
                          context: ReusableSourceContext | None = None,
                          one_time: OneTimeSourceContext | None = None) -> DelegatedWanPreparationV1:
    """One local agent action from settled candidates to a durable Wan plan."""
    # 01. Serialize the existing CPU operations under the existing Core RLock.
    #     Each durable stage keeps its original transaction; no nested BEGIN.
    #     A restart after registration reuses that batch instead of granting again.
    with services.database._lock:
        receipt = register_delegated_references(
            services, request, principal, context=context, one_time=one_time,
        )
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


class StagedWanSnapshotV1(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    shot_id: str = Field(pattern=r"^[A-Za-z0-9_.-]{1,80}$")
    input_relative_path: str = Field(min_length=1, max_length=300)
    sha256: str = Field(pattern=r"^[0-9a-f]{64}$")
    bytes: int = Field(gt=0, le=32 * 1024 * 1024)


class StagedWanRoundV1(BaseModel):
    """Byte observations only. No caller-supplied rights, authority or renderer action."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    schema_version: Literal["delegated_wan_staged.v1"]
    research_job_id: str = Field(min_length=1, max_length=128)
    creative_package_id: str = Field(min_length=1, max_length=128)
    creative_package_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    bundle_sha256: str = Field(pattern=r"^[0-9a-f]{64}$")
    snapshots: list[StagedWanSnapshotV1] = Field(min_length=3, max_length=3)


def prepare_staged_wan(services, staged: StagedWanRoundV1,
                       principal: OwnerPrincipal) -> DelegatedWanPreparationV1:
    """Derive authority solely from verified Core facts and one explicit reusable grant."""
    return _prepare_staged_wan(services, staged, principal, single=False)


def prepare_single_wan(services, staged: StagedWanRoundV1,
                       principal: OwnerPrincipal) -> DelegatedWanPreparationV1:
    """One exact round; the staged bytes cannot issue or expand an Owner grant."""
    return _prepare_staged_wan(services, staged, principal, single=True)


def _prepare_staged_wan(services, staged, principal, *, single: bool) -> DelegatedWanPreparationV1:
    from .keyframe_research import KeyframeResearchService

    research = KeyframeResearchService(services.database, services.approvals, services)
    with services.database._lock:
        with services.database.transaction() as connection:
            row, _, frozen, _, _ = research._load(connection, staged.research_job_id, approved=False)
            binding = frozen.waiting_draft
            if (binding is None or binding.source.selection is not None
                    or binding.source.creative_package_id != staged.creative_package_id
                    or binding.source.creative_package_sha256 != staged.creative_package_digest
                    or frozen.package_sha256 != staged.bundle_sha256):
                raise ValueError("DELEGATED_WAN_STAGED_ROUND_MISMATCH")
            package = services.creative_repository.get_package(staged.creative_package_id)
            job = services.creative_repository.get_job(package.creative_job_id)
            owner = load_trusted_pet_creative_binding(services.database, job)
            if (owner.goal_id != binding.source.goal_id
                    or owner.commitment_id != binding.source.commitment_id
                    or owner.subject_key not in principal.subject_keys or _PERMISSION not in principal.permissions):
                raise ValueError("DELEGATED_REFERENCE_SUBJECT_FORBIDDEN")
            context = _bound_context(services, package, binding.source)
            if single:
                exact = _single_context(context, owner, row, frozen,
                                        {ref.shot_id: ref.sha256 for ref in staged.snapshots})
                source, _ = _single_source(_registry(), _actor(principal), exact)
                kind, digest, scope = source.source_reference, source.source_digest, source.rights_scope
            else:
                exact = None
                evidence = _reference_sources(_registry(), _actor(principal), owner.subject_key, context)
                if len(evidence) != 1:
                    raise ValueError("DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE")
                (kind, digest, scope), = evidence
        # The original transaction revalidates settled attempts, exact bytes,
        # context and live authority before it can write a reference approval.
        try:
            selected = [ReferenceCandidateV1(
                **snap.model_dump(), source_reference=kind, source_digest=digest, rights_scope=scope,
            ) for snap in staged.snapshots]
            request = DelegatedReferenceBatchRequestV1(
                goal_id=binding.source.goal_id, creative_package_id=staged.creative_package_id,
                creative_package_digest=staged.creative_package_digest,
                research_job_id=staged.research_job_id, selected_references=selected,
            )
        except ValidationError as error:
            raise ValueError("DELEGATED_WAN_STAGED_OUTPUT_MISMATCH") from error
        return prepare_delegated_wan(services, request, principal,
                                     context=None if single else context, one_time=exact)


class DelegatedWanAdmissionV1(BaseModel):
    """Read-only proof of current standing authority, not a lease or GPU permit."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    schema_version: Literal["delegated_wan_admission.v1"] = "delegated_wan_admission.v1"
    production_job_id: str
    plan_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    approval_id: str
    approval_request_digest: str = Field(pattern=r"^[0-9a-f]{64}$")


class ScopedWanAdmissionV1(DelegatedWanAdmissionV1):
    scope_kind: Literal["single_production"] = "single_production"
    expires_at: AwareDatetime


def read_delegated_wan_admission(production, job_id: str) -> DelegatedWanAdmissionV1:
    """Legacy standing GET: a scoped permit must never be usable by old clients."""
    return _read_wan_admission(production, job_id, single=False)


def read_single_wan_admission(production, job_id: str) -> ScopedWanAdmissionV1:
    """Read current exact authority and expiry, not a lease or GPU permit."""
    proof = _read_wan_admission(production, job_id, single=True)
    assert isinstance(proof, ScopedWanAdmissionV1)
    return proof


def _read_wan_admission(production, job_id: str, *, single: bool) -> DelegatedWanAdmissionV1:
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
        expiry = verify_delegated_reference_scope(approval, scope, repository.database)
        if (expiry is not None) != single:
            raise ValueError("DELEGATED_WAN_ADMISSION_SCOPE_MISMATCH")
        if not production._verify_dynamic_reference_scope(
                production._creative_package_by_id(job.creative_package_id)):
            raise ValueError("DELEGATED_WAN_CREATIVE_SCOPE_INVALID")
        # 03. No claim, nonce, attempt, local permit or approval is created here.
        payload = dict(production_job_id=job_id, plan_digest=job.plan_digest,
                       approval_id=approval_id, approval_request_digest=digest)
        if expiry is not None:
            return ScopedWanAdmissionV1(**payload, expires_at=expiry.astimezone(UTC))
        return DelegatedWanAdmissionV1(**payload)
