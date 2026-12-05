"""Existing authenticated production API; registration never approves or renders."""
from fastapi import APIRouter, Depends, Request
from pydantic import BaseModel, ConfigDict, Field

from picotoopet_core.api.routes.production import execute_production
from picotoopet_core.production.keyframe_research import (
    KeyframeResearchRequest, KeyframeResearchService, KeyframeResearchWitness,
)
from picotoopet_core.security.auth import require_auth

router = APIRouter(dependencies=[Depends(require_auth)])


def _service(request: Request):
    services = request.app.state.services
    return KeyframeResearchService(services.database, services.approvals)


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


class Revoke(BaseModel):
    model_config = ConfigDict(extra="forbid")
    request_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    reason: str = Field(min_length=1, max_length=500)


@router.post("/production/keyframe-research/{job_id}/revoke")
def revoke(job_id: str, payload: Revoke, request: Request):
    return execute_production(lambda: _service(request).revoke(
        job_id, payload.request_digest, payload.reason))
