"""Authenticated REST routes for the closed 2.3.20.1 production plane."""

from __future__ import annotations

from collections.abc import Callable
from datetime import datetime
from typing import Literal

from fastapi import APIRouter, Depends, Query, Request, Response
from pydantic import BaseModel, ConfigDict, Field
from fastapi.responses import FileResponse

from picotoopet_core.api.errors import ApiError
from picotoopet_core.production.delegated_references import (
    DelegatedWanAdmissionV1, ScopedWanAdmissionV1,
    read_delegated_wan_admission, read_single_wan_admission,
)
from picotoopet_core.production.models import (
    ProductionClaimRecord,
    ProductionClaimRequest,
    ProductionEligibleCreativeRecord,
    ProductionHeartbeatRequest,
    ProductionJobCreateRequest,
    ProductionJobRecord,
    ProductionPackageRecord,
    ProductionPlan,
    ProductionTaskAttemptRequest,
    ProductionTaskCommitRequest,
    ProductionTaskFailureRequest,
    ProductionTaskRecord,
)
from picotoopet_core.production.versioned_plan import (
    ApprovedReferenceAuthorizationV11, ProductionJobCreateV11Request, ProductionPlanV11,
    ProductionTaskRecordV11, WorkerWitnessV11,
)
from picotoopet_core.production.ltx_plan import (
    LtxPilotFreezeRequestV12, LtxPilotPlanV12, freeze_ltx_pilot_job,
    load_frozen_ltx_pilot_plan,
)
from picotoopet_core.production.ltx_admission import (
    LtxWorkerWitnessV12, LtxClaimReceiptV12, issue_ltx_challenge,
    claim_ltx_first_attempt, LtxLeaseRequestV12, LtxLeaseReceiptV12, check_ltx_lease,
    LtxReferenceCheckV12, LtxReferenceReceiptV12, check_ltx_reference,
    LtxVendorBindingRequestV12, LtxVendorBindingReceiptV12, bind_ltx_vendor_generation,
    LtxCandidateCommitV12, LtxCandidateReceiptV12, commit_ltx_candidate, read_ltx_candidate,
    LtxRecoveryWitnessV12, LtxRecoveryReceiptV12, issue_ltx_recovery_challenge, recover_ltx_lease,
)
from picotoopet_core.security.auth import require_auth

router = APIRouter(dependencies=[Depends(require_auth)])


@router.get("/production/eligible", response_model=list[ProductionEligibleCreativeRecord])
def list_eligible_production_sources(request: Request) -> list[ProductionEligibleCreativeRecord]:
    # ── Eligibility is derived only from Core-stored creative facts ─────────
    return request.app.state.services.production.list_eligible()


@router.post("/production/jobs", response_model=ProductionJobRecord)
def create_production_job(payload: ProductionJobCreateRequest, request: Request) -> ProductionJobRecord:
    return execute_production(lambda: request.app.state.services.production.create_job(payload))


@router.post("/production/jobs/v1.1", response_model=ProductionJobRecord)
def create_production_job_v11(
    payload: ProductionJobCreateV11Request, request: Request
) -> ProductionJobRecord:
    # Only explicitly selected, already Approved Core reference scopes are used.
    return execute_production(lambda: request.app.state.services.production.create_job_v11(payload))


@router.post("/production/jobs/v1.2/freeze", response_model=ProductionJobRecord)
def freeze_production_job_v12(
    payload: LtxPilotFreezeRequestV12, request: Request,
) -> ProductionJobRecord:
    # 01. Explicit renderer-specific reservation; not an executable claim.
    return execute_production(lambda: freeze_ltx_pilot_job(
        request.app.state.services.production, payload,
    ))


@router.get("/production/jobs/{production_job_id}/ltx-plan", response_model=LtxPilotPlanV12)
def get_frozen_ltx_plan_v12(
    production_job_id: str, request: Request,
) -> LtxPilotPlanV12:
    # 02. Historical plan readback retains its digest even after revocation.
    #     It is NOT the legacy executable plan endpoint or a worker grant.
    return execute_production(lambda: load_frozen_ltx_pilot_plan(
        request.app.state.services.production, production_job_id,
    ))


@router.get("/production/jobs", response_model=list[ProductionJobRecord])
def list_production_jobs(
    request: Request,
    limit: int = Query(default=100, ge=1, le=200),
) -> list[ProductionJobRecord]:
    return request.app.state.services.production.list_jobs(limit=limit)


@router.get("/production/jobs/{production_job_id}", response_model=ProductionJobRecord)
def get_production_job(production_job_id: str, request: Request) -> ProductionJobRecord:
    return execute_production(lambda: request.app.state.services.production.get_job(production_job_id))


@router.get("/production/jobs/{production_job_id}/plan", response_model=ProductionPlan | ProductionPlanV11)
def get_production_plan(production_job_id: str, request: Request) -> ProductionPlan | ProductionPlanV11:
    return execute_production(lambda: request.app.state.services.production.get_plan(production_job_id))


@router.get(
    "/production/jobs/{production_job_id}/tasks/{production_task_id}/reference-authorization",
    response_model=ApprovedReferenceAuthorizationV11,
)
def authorize_production_reference_v11(
    production_job_id: str,
    production_task_id: str,
    request: Request,
) -> ApprovedReferenceAuthorizationV11:
    return execute_production(lambda: request.app.state.services.production.authorize_reference_v11(
        production_job_id, production_task_id
    ))


@router.get("/production/jobs/{production_job_id}/delegated-wan-admission",
            response_model=DelegatedWanAdmissionV1)
def delegated_wan_admission(production_job_id: str, request: Request, response: Response) -> DelegatedWanAdmissionV1:
    # 01. Paired devices read a fresh Core decision; device credentials cannot create it.
    result = execute_production(lambda: read_delegated_wan_admission(
        request.app.state.services.production, production_job_id))
    response.headers["Cache-Control"] = "no-store, private"
    return result


@router.get("/production/jobs/{production_job_id}/scoped-wan-admission",
            response_model=ScopedWanAdmissionV1)
def scoped_wan_admission(
    production_job_id: str, request: Request, response: Response,
) -> ScopedWanAdmissionV1:
    result = execute_production(lambda: read_single_wan_admission(
        request.app.state.services.production, production_job_id))
    response.headers["Cache-Control"] = "no-store, private"
    return result


class WorkerChallengeRequestV11(BaseModel):
    """Scoped transport request. Bearer alone is NOT proof of a Worker identity."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    worker_key_id: str = Field(min_length=16, max_length=128, pattern=r"^[A-Za-z0-9_.-]+$")
    executor_id: str = Field(min_length=1, max_length=120, pattern=r"^[A-Za-z0-9_.-]+$")
    plan_digest: str = Field(pattern=r"^[0-9a-f]{64}$")


class WanWorkerChallengeRequestV11(WorkerChallengeRequestV11):
    # 01. Requests a recovery nonce, not a lease or GPU permission.
    prepared_recovery: bool = Field(default=False, strict=True)


class WorkerChallengeResponseV11(BaseModel):
    """One-time challenge, NOT approval, lease, executable attestation, or token."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    schema_version: Literal["production.worker_challenge.v1"] = "production.worker_challenge.v1"
    worker_key_id: str
    executor_id: str
    production_job_id: str
    plan_digest: str
    nonce: str = Field(pattern=r"^[0-9a-f]{64}$")
    issued_at: datetime
    expires_at: datetime


@router.post(
    "/production/jobs/{production_job_id}/worker-challenge",
    response_model=WorkerChallengeResponseV11,
)
def issue_worker_challenge_v11(
    production_job_id: str,
    payload: WanWorkerChallengeRequestV11,
    request: Request,
    response: Response,
) -> WorkerChallengeResponseV11:
    # ── Existing require_auth is transport-only; never key enrollment, trust
    # ── elevation, lease allocation, or permission to issue a GPU/Comfy POST.
    # ── No GET, URL nonce or cacheable challenge. Key lookup and approval are
    # ── Core DB facts checked atomically with the new random nonce insertion.
    nonce, issued_at, expires_at = execute_production(
        lambda: request.app.state.services.production.issue_worker_challenge_v11(
            production_job_id, payload.worker_key_id, payload.executor_id, payload.plan_digest,
            prepared_recovery=payload.prepared_recovery,
        )
    )
    response.headers["Cache-Control"] = "no-store, private"
    response.headers["Pragma"] = "no-cache"
    return WorkerChallengeResponseV11(
        worker_key_id=payload.worker_key_id,
        executor_id=payload.executor_id,
        production_job_id=production_job_id,
        plan_digest=payload.plan_digest,
        nonce=nonce,
        issued_at=issued_at,
        expires_at=expires_at,
    )


class LtxWorkerChallengeResponseV12(WorkerChallengeResponseV11):
    schema_version: Literal["production.ltx.worker_challenge.v1"] = "production.ltx.worker_challenge.v1"


@router.post("/production/jobs/{production_job_id}/ltx-reference/check",
             response_model=LtxReferenceReceiptV12)
def check_production_reference_v12(
    production_job_id: str, payload: LtxReferenceCheckV12,
    request: Request, response: Response,
) -> LtxReferenceReceiptV12:
    # 01. Live reference consent for the shared Windows snapshot store.
    #     No nonce, claim, attempt or renderer call is made.
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: check_ltx_reference(
        request.app.state.services.production, production_job_id, payload,
    ))


@router.post("/production/jobs/{production_job_id}/ltx-worker-challenge",
             response_model=LtxWorkerChallengeResponseV12)
def issue_worker_challenge_v12(
    production_job_id: str, payload: WorkerChallengeRequestV11,
    request: Request, response: Response,
) -> LtxWorkerChallengeResponseV12:
    # 01. The challenge is renderer-specific, not a lease or GPU permit.
    nonce, issued_at, expires_at = execute_production(lambda: issue_ltx_challenge(
        request.app.state.services.production, production_job_id,
        payload.worker_key_id, payload.executor_id, payload.plan_digest,
    ))
    response.headers["Cache-Control"] = "no-store, private"
    return LtxWorkerChallengeResponseV12(
        worker_key_id=payload.worker_key_id, executor_id=payload.executor_id,
        production_job_id=production_job_id, plan_digest=payload.plan_digest,
        nonce=nonce, issued_at=issued_at, expires_at=expires_at,
    )


@router.post("/production/jobs/{production_job_id}/ltx-claim",
             response_model=LtxClaimReceiptV12)
def claim_production_job_v12(
    production_job_id: str, payload: LtxWorkerWitnessV12,
    request: Request, response: Response,
) -> LtxClaimReceiptV12:
    # 02. One explicit signed claim reserves exactly one LTX attempt.
    #     This route cannot execute a renderer or call the Windows GPU.
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: claim_ltx_first_attempt(
        request.app.state.services.production, production_job_id, payload,
    ))


class LtxRecoveryChallengeResponseV12(WorkerChallengeResponseV11):
    schema_version: Literal["production.ltx.recovery_challenge.v1"] = "production.ltx.recovery_challenge.v1"


@router.post("/production/jobs/{production_job_id}/ltx-recovery-challenge",
             response_model=LtxRecoveryChallengeResponseV12)
def issue_recovery_challenge_v12(
    production_job_id: str, payload: WorkerChallengeRequestV11,
    request: Request, response: Response,
) -> LtxRecoveryChallengeResponseV12:
    # 01. Only an expired, signed, unsettled reservation; never a new claim.
    nonce, issued_at, expires_at = execute_production(lambda: issue_ltx_recovery_challenge(
        request.app.state.services.production, production_job_id,
        payload.worker_key_id, payload.executor_id, payload.plan_digest,
    ))
    response.headers["Cache-Control"] = "no-store, private"
    return LtxRecoveryChallengeResponseV12(
        worker_key_id=payload.worker_key_id, executor_id=payload.executor_id,
        production_job_id=production_job_id, plan_digest=payload.plan_digest,
        nonce=nonce, issued_at=issued_at, expires_at=expires_at,
    )


@router.post("/production/jobs/{production_job_id}/ltx-recover",
             response_model=LtxRecoveryReceiptV12)
def recover_production_ltx_lease_v12(
    production_job_id: str, payload: LtxRecoveryWitnessV12,
    request: Request, response: Response,
) -> LtxRecoveryReceiptV12:
    # 02. Rotates the lease of the SAME attempt after a Worker restart.
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: recover_ltx_lease(
        request.app.state.services.production, production_job_id, payload,
    ))


@router.post("/production/jobs/{production_job_id}/ltx-vendor/bind",
             response_model=LtxVendorBindingReceiptV12)
def bind_production_ltx_vendor_v12(
    production_job_id: str, payload: LtxVendorBindingRequestV12,
    request: Request, response: Response,
) -> LtxVendorBindingReceiptV12:
    # 01. Bind the exact acknowledged generation; no new attempt or render.
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: bind_ltx_vendor_generation(
        request.app.state.services.production, production_job_id, payload,
    ))


@router.post("/production/jobs/{production_job_id}/ltx-candidate/result",
             response_model=LtxCandidateReceiptV12)
def commit_production_ltx_candidate_v12(
    production_job_id: str, payload: LtxCandidateCommitV12,
    request: Request, response: Response,
) -> LtxCandidateReceiptV12:
    # 01. First-shot technical evidence only; never certify a whole film.
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: commit_ltx_candidate(
        request.app.state.services.production, production_job_id, payload,
    ))


@router.get("/production/jobs/{production_job_id}/ltx-candidate/result",
            response_model=LtxCandidateReceiptV12)
def read_production_ltx_candidate_v12(
    production_job_id: str, request: Request, response: Response,
) -> LtxCandidateReceiptV12:
    # 01. Authenticated historical evidence for local review/assembly only.
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: read_ltx_candidate(
        request.app.state.services.production, production_job_id,
    ))


@router.post("/production/jobs/{production_job_id}/ltx-lease/recheck",
             response_model=LtxLeaseReceiptV12)
def recheck_production_lease_v12(
    production_job_id: str, payload: LtxLeaseRequestV12,
    request: Request, response: Response,
) -> LtxLeaseReceiptV12:
    # 03. No new claim or GPU work; recheck the same signed reservation.
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: check_ltx_lease(
        request.app.state.services.production, production_job_id, payload,
    ))


@router.post("/production/jobs/{production_job_id}/ltx-lease/heartbeat",
             response_model=LtxLeaseReceiptV12)
def heartbeat_production_lease_v12(
    production_job_id: str, payload: LtxLeaseRequestV12,
    request: Request, response: Response,
) -> LtxLeaseReceiptV12:
    response.headers["Cache-Control"] = "no-store, private"
    return execute_production(lambda: check_ltx_lease(
        request.app.state.services.production, production_job_id, payload, renew=True,
    ))


@router.post("/production/jobs/{production_job_id}/witness/preflight", status_code=204)
def preflight_production_worker_witness_v11(
    production_job_id: str,
    payload: WorkerWitnessV11,
    request: Request,
) -> None:
    # ── Strict proposal intake only, NOT a Claim or a Worker trust enrollment.
    # ── An ordinary UI bearer is insufficient: until a separately pinned,
    # ── revocable same-EXE key + durable nonce/Windows snapshot proof exists,
    # ── every request must return 409, never a 204 production admission.
    return execute_production(
        lambda: request.app.state.services.production.inspect_worker_witness_v11(
            production_job_id, payload
        )
    )


@router.post("/production/jobs/{production_job_id}/claim", response_model=ProductionClaimRecord)
def claim_production_job(
    production_job_id: str,
    payload: ProductionClaimRequest,
    request: Request,
) -> ProductionClaimRecord:
    return execute_production(
        lambda: request.app.state.services.production.claim(
            production_job_id, payload.executor_id, worker_witness=payload.worker_witness
        )
    )


@router.post("/production/jobs/{production_job_id}/heartbeat", response_model=ProductionJobRecord)
def heartbeat_production_job(
    production_job_id: str,
    payload: ProductionHeartbeatRequest,
    request: Request,
) -> ProductionJobRecord:
    return execute_production(
        lambda: request.app.state.services.production.heartbeat(production_job_id, payload)
    )


@router.post(
    "/production/jobs/{production_job_id}/tasks/{production_task_id}/attempt",
    response_model=ProductionTaskRecordV11 | ProductionTaskRecord,
)
def mark_production_attempt(
    production_job_id: str,
    production_task_id: str,
    payload: ProductionTaskAttemptRequest,
    request: Request,
) -> ProductionTaskRecordV11 | ProductionTaskRecord:
    return execute_production(
        lambda: request.app.state.services.production.mark_attempt(
            production_job_id,
            production_task_id,
            payload,
        )
    )


@router.post(
    "/production/jobs/{production_job_id}/tasks/{production_task_id}/failure",
    response_model=ProductionTaskRecordV11 | ProductionTaskRecord,
)
def fail_production_task(
    production_job_id: str,
    production_task_id: str,
    payload: ProductionTaskFailureRequest,
    request: Request,
) -> ProductionTaskRecordV11 | ProductionTaskRecord:
    # ── Renderer failure is an explicit bounded write, never a cancel alias ─
    return execute_production(
        lambda: request.app.state.services.production.fail_task(
            production_job_id,
            production_task_id,
            payload,
        )
    )


@router.post(
    "/production/jobs/{production_job_id}/tasks/{production_task_id}/result",
    response_model=ProductionTaskRecordV11 | ProductionTaskRecord,
)
def commit_production_result(
    production_job_id: str,
    production_task_id: str,
    payload: ProductionTaskCommitRequest,
    request: Request,
) -> ProductionTaskRecordV11 | ProductionTaskRecord:
    return execute_production(
        lambda: request.app.state.services.production.commit_task(
            production_job_id,
            production_task_id,
            payload,
        )
    )


@router.post("/production/jobs/{production_job_id}/cancel", response_model=ProductionJobRecord)
async def cancel_production_job(production_job_id: str, request: Request) -> ProductionJobRecord:
    # ── Cancellation has no mutable execution payload ───────────────────────
    if await request.body():
        raise ApiError(
            status_code=422,
            code="VALIDATION_ERROR",
            message="Production cancel does not accept a request body.",
            retryable=False,
        )
    return execute_production(lambda: request.app.state.services.production.cancel(production_job_id))


@router.get(
    "/production/jobs/{production_job_id}/package",
    response_model=ProductionPackageRecord | None,
)
def get_production_package(
    production_job_id: str,
    request: Request,
) -> ProductionPackageRecord | None:
    return execute_production(lambda: request.app.state.services.production.get_package(production_job_id))


@router.get("/production/jobs/{production_job_id}/package/download")
def download_production_package(production_job_id: str, request: Request) -> FileResponse:
    path = execute_production(lambda: request.app.state.services.production.package_archive(production_job_id))
    return FileResponse(path, media_type="application/zip", filename=f"{production_job_id}-production-package.zip")


def execute_production[TResult](operation: Callable[[], TResult]) -> TResult:
    # ── Closed error translation keeps internal state details private ───────
    try:
        return operation()
    except KeyError as error:
        raise ApiError(
            status_code=404,
            code="PRODUCTION_RESOURCE_NOT_FOUND",
            message="Production resource not found.",
            retryable=False,
        ) from error
    except ValueError as error:
        raise ApiError(
            status_code=409,
            code=str(error) or "PRODUCTION_STATE_CONFLICT",
            message="Production state conflicts with the requested operation.",
            retryable=False,
        ) from error
