"""Existing authenticated production API; registration never approves or renders."""
from fastapi import APIRouter, Depends, Request
from pydantic import BaseModel, ConfigDict, Field

from picotoopet_core.api.routes.production import execute_production
from picotoopet_core.production.keyframe_research import (
    KeyframeResearchRequest, KeyframeResearchService, KeyframeResearchWitness, KeyframeRecoveryEvidence,
)
from picotoopet_core.production.waiting_keyframe_draft import (
    WaitingDraftScopeRequest, preview_waiting_draft_scope, waiting_draft_task_contract,
)
from picotoopet_core.security.auth import require_auth
from picotoopet_core.security.owner_auth import require_production_principal
from picotoopet_core.security.owner_principal import OwnerPrincipal

router = APIRouter(dependencies=[Depends(require_auth)])
# 01. Separate existing protected credential; never promote the device token.
delegated_router = APIRouter()


def _service(request: Request):
    services = request.app.state.services
    return KeyframeResearchService(services.database, services.approvals, services)


# Read-only B StoryPack scope; deliberately not the old C8B ZIP admission.
@router.post("/production/keyframe-research/waiting-draft-preview")
def preview_waiting_draft(payload: WaitingDraftScopeRequest, request: Request):
    return execute_production(lambda: preview_waiting_draft_scope(request.app.state.services, payload))


@router.post("/production/keyframe-research/waiting-draft-round-preview")
def preview_waiting_round(payload: WaitingDraftScopeRequest, request: Request):
    def prepare():
        scope = preview_waiting_draft_scope(request.app.state.services, payload)
        return {"scope": scope, "tasks": waiting_draft_task_contract(scope),
                "execution_supported": True, "gpu_post_authorized": False}
    return execute_production(prepare)


@router.post("/production/keyframe-research", status_code=201)
def register(payload: KeyframeResearchRequest, request: Request):
    return execute_production(lambda: _service(request).register(payload))


@router.get("/production/keyframe-research/{job_id}")
def get(job_id: str, request: Request):
    return execute_production(lambda: _service(request).get(job_id))


# 01. Separate explicit request; GET and ordinary re-import never renew.
class Reauthorization(BaseModel):
    model_config = ConfigDict(extra="forbid")
    request_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    plan_digest: str = Field(pattern=r"^[0-9a-f]{64}$")


@delegated_router.post("/production/keyframe-research/{job_id}/delegated-approve")
def delegated_approve(job_id: str, payload: Reauthorization, request: Request,
                      principal: OwnerPrincipal = Depends(require_production_principal)):
    return execute_production(lambda: _service(request).approve_delegated_round(
        job_id, payload.request_digest, payload.plan_digest, principal))


@router.post("/production/keyframe-research/{job_id}/reauthorize", status_code=201)
def reauthorize(job_id: str, payload: Reauthorization, request: Request):
    return execute_production(lambda: _service(request).request_reauthorization(
        job_id, payload.request_digest, payload.plan_digest))


class Challenge(BaseModel):
    model_config = ConfigDict(extra="forbid")
    key_id: str = Field(min_length=16, max_length=128)
    executor_id: str = Field(min_length=1, max_length=120)
    plan_digest: str = Field(pattern=r"^[0-9a-f]{64}$")


@router.post("/production/keyframe-research/{job_id}/worker-challenge")
def challenge(job_id: str, payload: Challenge, request: Request):
    return execute_production(lambda: _service(request).challenge(
        job_id, payload.key_id, payload.executor_id, payload.plan_digest))


@router.post("/production/keyframe-research/{job_id}/claim")
def claim(job_id: str, payload: KeyframeResearchWitness, request: Request):
    return execute_production(lambda: _service(request).claim(job_id, payload))


class Lease(BaseModel):
    model_config = ConfigDict(extra="forbid")
    task_id: str = Field(min_length=1, max_length=120)
    executor_id: str = Field(min_length=1, max_length=120)
    lease_token: str = Field(min_length=1, max_length=200)


class ReferenceCheck(BaseModel):
    model_config = ConfigDict(extra="forbid")
    task_id: str = Field(min_length=1, max_length=120)
    plan_digest: str = Field(pattern=r"^[0-9a-f]{64}$")


@router.post("/production/keyframe-research/{job_id}/reference-check")
def reference_check(job_id: str, payload: ReferenceCheck, request: Request):
    return execute_production(lambda: _service(request).reference_check(
        job_id, payload.task_id, payload.plan_digest))


@router.post("/production/keyframe-research/{job_id}/prepost")
def prepost(job_id: str, payload: Lease, request: Request):
    return execute_production(lambda: _service(request).recheck(
        job_id, payload.task_id, payload.executor_id, payload.lease_token))


class Finish(Lease):
    success: bool = Field(strict=True)
    output_sha256: str | None = Field(default=None, pattern=r"^[0-9a-f]{64}$")


@router.post("/production/keyframe-research/{job_id}/finish")
def finish(job_id: str, payload: Finish, request: Request):
    return execute_production(lambda: _service(request).finish(
        job_id, payload.task_id, payload.executor_id, payload.lease_token,
        success=payload.success, output_sha256=payload.output_sha256))


# 02. Dedicated collection-only recovery; none of these routes can claim or render.
class Submitted(Lease):
    prompt_id: str = Field(pattern=r"^[A-Za-z0-9_.-]{1,120}$")


@router.post("/production/keyframe-research/{job_id}/submitted")
def submitted(job_id: str, payload: Submitted, request: Request):
    return execute_production(lambda: _service(request).record_submission(
        job_id, payload.task_id, payload.executor_id, payload.lease_token, payload.prompt_id))


@router.get("/production/keyframe-research/{job_id}/recovery-scope")
def recovery_scope(job_id: str, request: Request):
    return execute_production(lambda: _service(request).recovery_scope(job_id))


@router.post("/production/keyframe-research/{job_id}/recovery-request", status_code=201)
def recovery_request(job_id: str, payload: KeyframeRecoveryEvidence, request: Request):
    return execute_production(lambda: _service(request).request_recovery(job_id, payload))


class RecoveryCompletion(BaseModel):
    model_config = ConfigDict(extra="forbid")
    evidence: KeyframeRecoveryEvidence
    approval_id: str = Field(min_length=1, max_length=120)
    request_digest: str = Field(pattern=r"^[0-9a-f]{64}$")


@router.post("/production/keyframe-research/{job_id}/recovery-complete")
def recovery_complete(job_id: str, payload: RecoveryCompletion, request: Request):
    return execute_production(lambda: _service(request).complete_recovery(
        job_id, payload.evidence, payload.approval_id, payload.request_digest))


@router.post("/production/keyframe-research/{job_id}/continue", status_code=201)
def continue_remaining(job_id: str, payload: Reauthorization, request: Request):
    return execute_production(lambda: _service(request).request_continuation(
        job_id, payload.request_digest, payload.plan_digest))


class Revoke(BaseModel):
    model_config = ConfigDict(extra="forbid")
    request_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    reason: str = Field(min_length=1, max_length=500)


@router.post("/production/keyframe-research/{job_id}/revoke")
def revoke(job_id: str, payload: Revoke, request: Request):
    return execute_production(lambda: _service(request).revoke(
        job_id, payload.request_digest, payload.reason))
