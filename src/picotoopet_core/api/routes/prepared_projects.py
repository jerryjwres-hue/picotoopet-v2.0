"""Bounded prepared-project metadata and independent local owner authority; HOLD only."""

from __future__ import annotations

import hashlib
import json
import re
from collections.abc import Callable
from typing import Annotated

from fastapi import APIRouter, Depends, Request
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer
from pydantic import BaseModel
from starlette.concurrency import run_in_threadpool

from picotoopet_core.api.errors import ApiError
from picotoopet_core.production.prepared_director_availability import (
    MAX_AVAILABILITY_BYTES,
    ExactUuid,
    PreparedDirectorAvailabilityUnsigned,
)
from picotoopet_core.production.prepared_director_claim import (
    FreshPreparedDirectorClaimReceipt,
    PreparedDirectorClaimReceipt,
    PreparedDirectorClaimService,
)
from picotoopet_core.production.prepared_director_claim_codec import (
    MAX_CLAIM_BYTES,
    PreparedDirectorClaimUnsigned,
)
from picotoopet_core.production.prepared_director_continuation import (
    FreshPreparedDirectorContinuationReceipt,
    PreparedDirectorContinuationReceipt,
    PreparedDirectorContinuationService,
)
from picotoopet_core.production.prepared_director_continuation_codec import (
    MAX_CONTINUATION_BYTES,
    PreparedDirectorContinuationUnsigned,
)
from picotoopet_core.production.prepared_director_reservation import (
    FreshPreparedDirectorPostReceipt,
    PreparedDirectorReservationReceipt,
    PreparedDirectorReservationService,
)
from picotoopet_core.production.prepared_director_reservation_codec import (
    MAX_RESERVATION_BYTES,
    PreparedDirectorReservationUnsigned,
)
from picotoopet_core.production.prepared_director_submission import (
    PreparedDirectorChallengeRequest,
    PreparedDirectorSubmissionReceipt,
    PreparedDirectorSubmissionService,
)
from picotoopet_core.production.prepared_director_terminal import (
    PreparedDirectorTerminalProof,
    PreparedDirectorTerminalReceipt,
    PreparedDirectorTerminalService,
)
from picotoopet_core.production.prepared_director_terminal_codec import (
    MAX_TERMINAL_BYTES,
    PreparedDirectorTerminalUnsigned,
)
from picotoopet_core.production.prepared_project_authority import (
    ApprovePreparedProject,
    ExactPreparedApproval,
    PreparedProjectAuthority,
    PreparedProjectError,
    PreparedProjectReceipt,
)
from picotoopet_core.production.prepared_project_models import MAX_REVISION_BYTES
from picotoopet_core.security.auth import require_auth
from picotoopet_core.security.owner_auth import (
    current_production_registry,
    require_production_principal,
)
from picotoopet_core.security.owner_principal import OwnerPrincipal, owner_token_fingerprint

router = APIRouter(prefix="/production/prepared-projects")
_prepared_owner_bearer = HTTPBearer(auto_error=False)


def _authenticated_owner(
    principal: Annotated[OwnerPrincipal, Depends(require_production_principal)],
    credentials: Annotated[
        HTTPAuthorizationCredentials | None, Depends(_prepared_owner_bearer)
    ],
) -> tuple[OwnerPrincipal, str]:
    """Reuse direct local owner auth and bind the actual bearer to the later fresh read."""
    if credentials is None or credentials.scheme.casefold() != "bearer":
        raise ApiError(
            status_code=401, code="OWNER_REVIEW_AUTHENTICATION_REQUIRED",
            message="Local owner authentication required.", retryable=False,
        )
    return principal, owner_token_fingerprint(credentials.credentials)


def _service(request: Request) -> PreparedProjectAuthority:
    services = request.app.state.services
    return PreparedProjectAuthority(
        services.database, lambda: current_production_registry(services.settings),
    )


def _submission_service(request: Request) -> PreparedDirectorSubmissionService:
    services = request.app.state.services
    return PreparedDirectorSubmissionService(
        services.database, services.queue,
        lambda: current_production_registry(services.settings),
    )


def _with_submission(
    request: Request, base: PreparedProjectReceipt,
) -> PreparedProjectReceipt:
    observed = _submission_service(request).history_optional(base.revision_digest)
    if observed is None:
        return base
    # Truthful history projection, not a claim or fresh proof.
    return PreparedProjectReceipt.model_validate({
        **base.model_dump(), "task_id": observed.task_id, "state": observed.state,
        "hold_reason": observed.hold_reason,
        "producer_registered": observed.state in (
            "SUBMITTED_AWAITING_CLAIM", "CLAIMED_AWAITING_RESERVATION", "CLAIMED_SHOT_RESERVED",
            "CLAIMED_SHOT_TERMINAL",
        ),
    })


def _call[Receipt](operation: Callable[[], Receipt]) -> Receipt:
    try:
        return operation()
    except PreparedProjectError as error:
        raise ApiError(
            status_code=error.status, code=error.code,
            message="Prepared project request cannot proceed.", retryable=False,
        ) from error


async def _body(request: Request, limit: int) -> bytes:
    content_type = request.headers.get("content-type", "").split(";", 1)[0].strip().lower()
    if content_type != "application/json":
        raise ApiError(
            status_code=415, code="PREPARED_PROJECT_CONTENT_TYPE_INVALID",
            message="Expected application/json.", retryable=False,
        )
    body = bytearray()
    async for chunk in request.stream():
        if len(body) + len(chunk) > limit:
            raise ApiError(
                status_code=413, code="PREPARED_PROJECT_BODY_TOO_LARGE",
                message="Prepared project request exceeds its byte limit.", retryable=False,
            )
        body.extend(chunk)
    return bytes(body)


def _unique_pairs(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def _reject_number(_value: str) -> object:
    raise ValueError("noninteger number")


async def _action[ActionModel: BaseModel](
    request: Request, model: type[ActionModel],
) -> ActionModel:
    raw = await _body(request, 2048)
    try:
        parsed = json.loads(
            raw.decode("utf-8"), object_pairs_hook=_unique_pairs,
            parse_float=_reject_number, parse_constant=_reject_number,
        )
        return model.model_validate(parsed)
    except (ValueError, RecursionError) as error:
        raise ApiError(
            status_code=422, code="PREPARED_PROJECT_ACTION_INVALID",
            message="Prepared project action body is invalid.", retryable=False,
        ) from error


@router.post(
    "/preview", response_model=PreparedProjectReceipt, dependencies=[Depends(require_auth)],
)
async def preview(request: Request) -> PreparedProjectReceipt:
    raw = await _body(request, MAX_REVISION_BYTES)
    return await run_in_threadpool(
        _call, lambda: _with_submission(request, _service(request).preview(raw)),
    )


@router.get("/{revision_digest}", response_model=PreparedProjectReceipt,
            dependencies=[Depends(require_auth)])
def read_revision(revision_digest: str, request: Request) -> PreparedProjectReceipt:
    return _call(lambda: _with_submission(request, _service(request).get(revision_digest)))


@router.post("/{revision_digest}/owner-approve", response_model=PreparedProjectReceipt)
async def approve(
    revision_digest: str, request: Request,
    owner: Annotated[tuple[OwnerPrincipal, str], Depends(_authenticated_owner)],
) -> PreparedProjectReceipt:
    action = await _action(request, ApprovePreparedProject)
    return await run_in_threadpool(
        _call, lambda: _with_submission(
            request, _service(request).approve(revision_digest, action, *owner),
        ),
    )


@router.post("/{revision_digest}/owner-revoke", response_model=PreparedProjectReceipt)
async def revoke(
    revision_digest: str, request: Request,
    owner: Annotated[tuple[OwnerPrincipal, str], Depends(_authenticated_owner)],
) -> PreparedProjectReceipt:
    action = await _action(request, ExactPreparedApproval)
    return await run_in_threadpool(
        _call, lambda: _with_submission(
            request, _service(request).revoke(revision_digest, action, *owner),
        ),
    )


@router.post("/{revision_digest}/submit", response_model=PreparedProjectReceipt,
             dependencies=[Depends(require_auth)])
async def submit(revision_digest: str, request: Request) -> PreparedProjectReceipt:
    action = await _action(request, ExactPreparedApproval)
    return await run_in_threadpool(
        _call, lambda: _service(request).submit(revision_digest, action),
    )



@router.post(
    "/{revision_digest}/availability-challenge",
    response_model=PreparedDirectorAvailabilityUnsigned, dependencies=[Depends(require_auth)],
)
async def availability_challenge(
    revision_digest: str, request: Request,
) -> PreparedDirectorAvailabilityUnsigned:
    action = await _action(request, PreparedDirectorChallengeRequest)
    return await run_in_threadpool(
        _call, lambda: _submission_service(request).issue_challenge(revision_digest, action),
    )


@router.post(
    "/{revision_digest}/submit-witness",
    response_model=PreparedDirectorSubmissionReceipt, dependencies=[Depends(require_auth)],
)
async def submit_witness(
    revision_digest: str, request: Request,
) -> PreparedDirectorSubmissionReceipt:
    raw = await _body(request, MAX_AVAILABILITY_BYTES)
    return await run_in_threadpool(
        _call, lambda: _submission_service(request).submit_witness(revision_digest, raw),
    )


@router.get(
    "/{revision_digest}/submission",
    response_model=PreparedDirectorSubmissionReceipt, dependencies=[Depends(require_auth)],
)
def read_submission(revision_digest: str, request: Request) -> PreparedDirectorSubmissionReceipt:
    return _call(lambda: _submission_service(request).history(revision_digest))


@router.post(
    "/{revision_digest}/claim-challenge", response_model=PreparedDirectorClaimUnsigned,
    dependencies=[Depends(require_auth)],
)
async def claim_challenge(revision_digest: str, request: Request) -> PreparedDirectorClaimUnsigned:
    raw = await _body(request, MAX_CLAIM_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorClaimService(_submission_service(request)).issue(
            revision_digest, raw,
        ),
    )


@router.post(
    "/{revision_digest}/claim-witness",
    response_model=FreshPreparedDirectorClaimReceipt | PreparedDirectorClaimReceipt,
    dependencies=[Depends(require_auth)],
)
async def claim_witness(
    revision_digest: str, request: Request,
) -> FreshPreparedDirectorClaimReceipt | PreparedDirectorClaimReceipt:
    raw = await _body(request, MAX_CLAIM_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorClaimService(_submission_service(request)).accept(
            revision_digest, raw,
        ),
    )


@router.get(
    "/{revision_digest}/claim", response_model=PreparedDirectorClaimReceipt,
    dependencies=[Depends(require_auth)],
)
def read_claim(revision_digest: str, request: Request) -> PreparedDirectorClaimReceipt:
    return _call(lambda: PreparedDirectorClaimService(_submission_service(request)).history(
        revision_digest,
    ))


def _reservation_bearer_digest(request: Request) -> str:
    # Never pass the raw bearer into domain models, database, errors or event payloads.
    values = request.headers.getlist("x-prepared-director-lease")
    if len(values) != 1 or re.fullmatch("[0-9a-f]{64}", values[0]) is None:
        raise ApiError(
            status_code=401, code="PREPARED_DIRECTOR_RESERVATION_BEARER_REQUIRED",
            message="One valid lease bearer is required.", retryable=False,
        )
    return hashlib.sha256(values[0].encode("ascii")).hexdigest()


@router.post(
    "/{revision_digest}/reservation-challenge", response_model=PreparedDirectorReservationUnsigned,
    dependencies=[Depends(require_auth)],
)
async def reservation_challenge(
    revision_digest: str, request: Request,
) -> PreparedDirectorReservationUnsigned:
    token_digest = _reservation_bearer_digest(request)
    raw = await _body(request, MAX_RESERVATION_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorReservationService(_submission_service(request)).issue(
            revision_digest, raw, token_digest,
        ),
    )


@router.post(
    "/{revision_digest}/reservation-witness",
    response_model=FreshPreparedDirectorPostReceipt | PreparedDirectorReservationReceipt,
    dependencies=[Depends(require_auth)],
)
async def reservation_witness(
    revision_digest: str, request: Request,
) -> FreshPreparedDirectorPostReceipt | PreparedDirectorReservationReceipt:
    token_digest = _reservation_bearer_digest(request)
    raw = await _body(request, MAX_RESERVATION_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorReservationService(_submission_service(request)).accept(
            revision_digest, raw, token_digest,
        ),
    )


@router.get(
    "/{revision_digest}/reservation", response_model=PreparedDirectorReservationReceipt,
    dependencies=[Depends(require_auth)],
)
def read_reservation(
    revision_digest: str, request: Request, reservation_id: ExactUuid | None = None,
) -> PreparedDirectorReservationReceipt:
    return _call(lambda: PreparedDirectorReservationService(_submission_service(request)).history(
        revision_digest, reservation_id,
    ))


@router.post(
    "/{revision_digest}/terminal-challenge", response_model=PreparedDirectorTerminalUnsigned,
    dependencies=[Depends(require_auth)],
)
async def terminal_challenge(
    revision_digest: str, request: Request,
) -> PreparedDirectorTerminalUnsigned:
    raw = await _body(request, MAX_TERMINAL_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorTerminalService(_submission_service(request)).issue(
            revision_digest, raw,
        ),
    )


@router.post(
    "/{revision_digest}/terminal-witness", response_model=PreparedDirectorTerminalReceipt,
    dependencies=[Depends(require_auth)],
)
async def terminal_witness(
    revision_digest: str, request: Request,
) -> PreparedDirectorTerminalReceipt:
    raw = await _body(request, MAX_TERMINAL_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorTerminalService(_submission_service(request)).accept(
            revision_digest, raw,
        ),
    )


@router.get(
    "/{revision_digest}/terminal", response_model=PreparedDirectorTerminalReceipt,
    dependencies=[Depends(require_auth)],
)
def read_terminal(
    revision_digest: str, request: Request, reservation_id: ExactUuid | None = None,
) -> PreparedDirectorTerminalReceipt:
    return _call(lambda: PreparedDirectorTerminalService(_submission_service(request)).history(
        revision_digest, reservation_id,
    ))


@router.get(
    "/{revision_digest}/terminal-proof", response_model=PreparedDirectorTerminalProof,
    dependencies=[Depends(require_auth)],
)
def read_terminal_proof(
    revision_digest: str, request: Request, reservation_id: ExactUuid | None = None,
) -> PreparedDirectorTerminalProof:
    service = PreparedDirectorTerminalService(_submission_service(request))
    return _call(lambda: service.history_proof(revision_digest, reservation_id))


def _optional_continuation_bearer(request: Request) -> str | None:
    if not request.headers.getlist("x-prepared-director-lease"):
        return None
    return _reservation_bearer_digest(request)


@router.post(
    "/{revision_digest}/lease-continuation-challenge",
    response_model=PreparedDirectorContinuationUnsigned, dependencies=[Depends(require_auth)],
)
async def continuation_challenge(
    revision_digest: str, request: Request,
) -> PreparedDirectorContinuationUnsigned:
    token_digest = _optional_continuation_bearer(request)
    raw = await _body(request, MAX_CONTINUATION_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorContinuationService(_submission_service(request)).issue(
            revision_digest, raw, token_digest,
        ),
    )


@router.post(
    "/{revision_digest}/lease-continuation-witness",
    response_model=FreshPreparedDirectorContinuationReceipt | PreparedDirectorContinuationReceipt,
    dependencies=[Depends(require_auth)],
)
async def continuation_witness(
    revision_digest: str, request: Request,
) -> FreshPreparedDirectorContinuationReceipt | PreparedDirectorContinuationReceipt:
    token_digest = _optional_continuation_bearer(request)
    raw = await _body(request, MAX_CONTINUATION_BYTES)
    return await run_in_threadpool(
        _call, lambda: PreparedDirectorContinuationService(_submission_service(request)).accept(
            revision_digest, raw, token_digest,
        ),
    )


@router.get(
    "/{revision_digest}/lease-continuation", response_model=PreparedDirectorContinuationReceipt,
    dependencies=[Depends(require_auth)],
)
def read_continuation(
    revision_digest: str, request: Request,
) -> PreparedDirectorContinuationReceipt:
    service = PreparedDirectorContinuationService(_submission_service(request))
    return _call(lambda: service.history(revision_digest))
