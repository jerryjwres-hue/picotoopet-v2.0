"""Authenticated reference-image batch registration; never approves silently."""
from __future__ import annotations

from collections.abc import Callable
from typing import Annotated

from fastapi import APIRouter, Depends, Header, Request
from pydantic import BaseModel, ConfigDict, Field

from picotoopet_core.api.errors import ApiError
from picotoopet_core.api.routes.production import execute_production
from picotoopet_core.approvals.service import ApprovalError
from picotoopet_core.production.delegated_references import (
    DelegatedWanPreparationV1,
    StagedWanRoundV1,
    prepare_delegated_wan,
    prepare_staged_wan,
    prepare_single_wan,
    register_delegated_references,
)
from picotoopet_core.production.reference_registration import (
    DelegatedReferenceBatchRequestV1,
    ReferenceBatchReceiptV1,
    ReferenceBatchRequestV1,
    ReferenceRegistrationService,
)
from picotoopet_core.security.auth import require_auth
from picotoopet_core.security.owner_auth import require_production_principal
from picotoopet_core.security.owner_principal import OwnerPrincipal

router = APIRouter(dependencies=[Depends(require_auth)])
delegated_router = APIRouter()


@delegated_router.post("/production/references/batches/delegated", response_model=ReferenceBatchReceiptV1,
                       response_model_exclude_none=True, status_code=201)
def register_delegated_reference_batch(
    payload: DelegatedReferenceBatchRequestV1, request: Request,
    principal: OwnerPrincipal = Depends(require_production_principal),
) -> ReferenceBatchReceiptV1:
    """One exact settled candidate batch, no synthetic Owner checkbox or GPU action."""
    return execute_production(lambda: _run(lambda: register_delegated_references(
        request.app.state.services, payload, principal)))


@delegated_router.post(
    "/production/references/batches/delegated/prepare-wan",
    response_model=DelegatedWanPreparationV1, response_model_exclude_none=True, status_code=201,
)
def prepare_delegated_wan_plan(
    payload: DelegatedReferenceBatchRequestV1, request: Request,
    principal: OwnerPrincipal = Depends(require_production_principal),
) -> DelegatedWanPreparationV1:
    """Reuse one verified batch and freeze its single plan without a human confirmation."""
    return execute_production(lambda: _run(lambda: prepare_delegated_wan(
        request.app.state.services, payload, principal)))


@delegated_router.post(
    "/production/references/batches/delegated/prepare-wan-staged",
    response_model=DelegatedWanPreparationV1, response_model_exclude_none=True, status_code=201,
)
def prepare_staged_wan_plan(
    payload: StagedWanRoundV1, request: Request,
    principal: OwnerPrincipal = Depends(require_production_principal),
) -> DelegatedWanPreparationV1:
    """An enrolled delegate uses existing explicit reusable rights; never grants itself rights."""
    return execute_production(lambda: _run(lambda: prepare_staged_wan(
        request.app.state.services, payload, principal)))



@delegated_router.post(
    "/production/references/batches/delegated/prepare-wan-once",
    response_model=DelegatedWanPreparationV1, response_model_exclude_none=True, status_code=201,
)
def prepare_single_wan_plan(
    payload: StagedWanRoundV1, request: Request,
    principal: Annotated[OwnerPrincipal, Depends(require_production_principal)],
) -> DelegatedWanPreparationV1:
    """Apply independently managed, expiring consent to one immutable production."""
    return execute_production(lambda: _run(lambda: prepare_single_wan(
        request.app.state.services, payload, principal)))

def _run[T](action: Callable[[], T]) -> T:
    try:
        return action()
    except ApprovalError as error:
        raise ApiError(
            status_code=409, code=str(error), message="Reference authorization rejected.",
            retryable=False,
        ) from error


def _service(request: Request) -> ReferenceRegistrationService:
    services = request.app.state.services
    return ReferenceRegistrationService(services.database, services.approvals, services.creative_store)


@router.post("/production/references/batches", response_model=ReferenceBatchReceiptV1, response_model_exclude_none=True, status_code=201)
def register_reference_batch(
    payload: ReferenceBatchRequestV1,
    request: Request,
    idempotency_key: str = Header(min_length=1, max_length=200, alias="Idempotency-Key"),
) -> ReferenceBatchReceiptV1:
    """Submit exact previewed shot/image scopes for a single PENDING approval.

    The Windows client supplied hash is not falsely asserted to be Mac-observed.
    This does not send to Comfy or enable a Production v1.0 I2V task.
    """
    return _run(lambda: _service(request).register(payload, idempotency_key=idempotency_key))


@router.get("/production/references/batches/{approval_id}", response_model=ReferenceBatchReceiptV1, response_model_exclude_none=True)
def get_reference_batch(approval_id: str, request: Request) -> ReferenceBatchReceiptV1:
    return _run(lambda: _service(request).get(approval_id))


class ReferenceRevokeRequest(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    request_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    reason: str = Field(min_length=1, max_length=500)


@router.post("/production/references/batches/{approval_id}/revoke", response_model=ReferenceBatchReceiptV1, response_model_exclude_none=True)
def revoke_reference_batch(
    approval_id: str, payload: ReferenceRevokeRequest, request: Request
) -> ReferenceBatchReceiptV1:
    """Explicit authenticated revoke for all shot grants in one previously approved batch."""
    return _run(lambda: _service(request).revoke(
        approval_id, request_digest=payload.request_digest, reason=payload.reason
    ))
