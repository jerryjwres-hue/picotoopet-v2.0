"""Mac-local agent adapter for existing scoped production APIs; no grant provisioning."""

from __future__ import annotations

import json
import os
import re
from pathlib import Path
from uuid import UUID

import httpx

from picotoopet_core.config.keychain import read_api_token_from_keychain
from picotoopet_core.config.owner_registry import load_owner_review_registry
from picotoopet_core.security.owner_principal import resolve_owner_principal

_MAX_REQUEST_BYTES = 64 * 1024
_STAGED_DENIALS = frozenset({
    "DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE",
    "DELEGATED_WAN_SINGLE_SOURCE_UNAVAILABLE",
    "DELEGATED_WAN_SINGLE_RESEARCH_SCOPE_CHANGED",
    "DELEGATED_WAN_STAGED_ROUND_MISMATCH",
    "DELEGATED_WAN_STAGED_OUTPUT_MISMATCH",
    "DELEGATED_REFERENCE_FINISHED_ROUND_REQUIRED",
    "DELEGATED_REFERENCE_OUTPUT_MISMATCH",
    "DELEGATED_REFERENCE_GRANT_INACTIVE",
    "DELEGATED_REFERENCE_SUBJECT_FORBIDDEN",
    "REFERENCE_DELEGATED_BATCH_ALREADY_EXISTS",
    "REFERENCE_IDEMPOTENCY_CONFLICT",
    "REFERENCE_DELEGATION_CONFLICT",
})


class StagedWanDenied(ValueError):
    """Fixed client guidance. Never forward a server message or request body."""

    def __init__(self, code: str):
        super().__init__(code)
        self.code = code


def _uuid(value: object) -> str:
    if not isinstance(value, str) or str(UUID(value)) != value or UUID(value).int == 0:
        raise ValueError("LOCAL_DELEGATE_ID_INVALID")
    return value


def _digest(value: object) -> str:
    if not isinstance(value, str) or not re.fullmatch(r"[0-9a-f]{64}", value):
        raise ValueError("LOCAL_DELEGATE_DIGEST_INVALID")
    return value


def _status(value: object, allowed: tuple[str, ...]) -> str:
    if not isinstance(value, str) or value not in allowed:
        raise ValueError("LOCAL_DELEGATE_STATUS_INVALID")
    return value


def invoke_local_delegate(settings, credential_id: str, action: str, payload: dict,
                          *, job_id: str | None = None) -> dict:
    """Use a pre-existing independent grant, never the generic device credential."""
    # 01. Closed operations and fixed local transport; caller cannot supply a URL.
    preparing = action in ("prepare-wan", "prepare-wan-staged", "prepare-wan-once")
    if preparing and job_id is None:
        permission = "production.reference.batch"
        path = "/api/v1/production/references/batches/delegated/" + action
    elif action == "approve-keyframes" and job_id is not None:
        permission = "production.keyframe.full_round"
        path = f"/api/v1/production/keyframe-research/{_uuid(job_id)}/delegated-approve"
    else:
        raise ValueError("LOCAL_DELEGATE_ACTION_INVALID")
    if not isinstance(payload, dict):
        raise ValueError("LOCAL_DELEGATE_REQUEST_INVALID")
    port = settings.api_port
    if type(port) is not int or not 1 <= port <= 65535:
        raise ValueError("LOCAL_DELEGATE_PORT_INVALID")

    # 02. Read only already provisioned grants and their Keychain secrets.
    registry_path = os.getenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE")
    if not registry_path:
        raise ValueError("LOCAL_DELEGATE_REGISTRY_UNCONFIGURED")
    registry = load_owner_review_registry(registry_path)
    grant = next((item for item in registry.credentials if item.credential_id == credential_id), None)
    if grant is None or not grant.enabled or permission not in grant.permissions:
        raise ValueError("LOCAL_DELEGATE_GRANT_INACTIVE")
    secret = read_api_token_from_keychain(service=f"PicotooPetV2.OwnerReview.{grant.credential_id}")
    principal = resolve_owner_principal(supplied_token=secret, device_token=settings.api_token,
                                        registry=registry)
    if principal.credential_id != credential_id or permission not in principal.permissions:
        raise ValueError("LOCAL_DELEGATE_GRANT_INACTIVE")

    # 03. No proxy, redirects, automatic retry or token-bearing output/errors.
    try:
        with httpx.Client(base_url=f"http://127.0.0.1:{port}", trust_env=False,
                          follow_redirects=False, timeout=60.0) as client:
            response = client.post(path, json=payload, headers={"Authorization": f"Bearer {secret}"})
            if response.status_code not in (200, 201):
                if action in ("prepare-wan-staged", "prepare-wan-once") and len(response.content) <= 4096:
                    try:
                        code = response.json()["error"]["code"]
                    except (TypeError, KeyError, ValueError):
                        code = None
                    if isinstance(code, str) and code in _STAGED_DENIALS:
                        raise StagedWanDenied(code)
                raise ValueError(f"LOCAL_DELEGATE_HTTP_{response.status_code}")
            body = response.json()
    except httpx.HTTPError:
        raise ValueError("LOCAL_DELEGATE_CONNECTION_FAILED") from None

    # 04. Return only exact typed receipt identities, not arbitrary server text.
    try:
        if preparing:
            batch, job = body["reference_batch"], body["production_job"]
            result = {"approval_id": _uuid(batch["approval_id"]),
                      "approval_status": _status(batch["status"], ("Approved",)),
                      "production_job_id": _uuid(job["production_job_id"]),
                      "production_status": _status(job["status"], (
                          "Ready", "Claimed", "Rendering", "NeedsHuman", "production_ready",
                          "Failed", "Cancelled", "Preflight", "Collecting", "QualityCheck",
                      )), "plan_digest": _digest(job["plan_digest"])}
        else:
            if body["job_id"] != job_id:
                raise ValueError("LOCAL_DELEGATE_JOB_MISMATCH")
            result = {"job_id": _uuid(body["job_id"]), "approval_id": _uuid(body["approval_id"]),
                      "approval_status": _status(body["approval_status"], ("Approved",)),
                      "plan_digest": _digest(body["plan_digest"])}
        if secret and any(secret in value for value in result.values()):
            raise ValueError("LOCAL_DELEGATE_RECEIPT_INVALID")
        return result
    except (KeyError, TypeError, ValueError):
        raise ValueError("LOCAL_DELEGATE_RECEIPT_INVALID") from None


def read_local_delegate_request(path: str) -> dict:
    """Read a bounded agent-staged request; never read a secret as a request option."""
    with Path(path).open("rb") as stream:
        raw = stream.read(_MAX_REQUEST_BYTES + 1)
    if len(raw) > _MAX_REQUEST_BYTES:
        raise ValueError("LOCAL_DELEGATE_REQUEST_TOO_LARGE")
    value = json.loads(raw)
    if not isinstance(value, dict):
        raise ValueError("LOCAL_DELEGATE_REQUEST_INVALID")
    return value
