"""Authenticated, durable reference-asset batch *requests* over existing approvals.

One explicit user confirmation requests one pending resource approval containing
separate exact per-shot scopes. This does not inspect the Windows bytes or authorize
I2V GPU work; Windows must verify its immutable managed snapshot later.
"""

from __future__ import annotations

import hashlib
import hmac
import json
import zipfile
from collections.abc import Callable
from datetime import UTC, datetime, timedelta
from pathlib import PurePosixPath
from sqlite3 import Connection
from typing import Literal
from uuid import UUID, uuid4

from pydantic import BaseModel, ConfigDict, Field, model_validator

from picotoopet_core.approvals.service import ApprovalError, ApprovalService
from picotoopet_core.db.database import Database
from picotoopet_core.creative.store import CreativeArtifactStore
from picotoopet_core.handoffs.approvals import HandoffApprovalService

_TYPE = "production.reference_asset.v1"
# 01. Engine-specific reference consent. Never translate a Wan grant into LTX.
_USE = "wan22.i2v.production.v1"
_LTX_USE = "ltx.desktop.local.i2v.production.v1"


def _digest(value: object) -> str:
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":"),
                                     ensure_ascii=False).encode("utf-8")).hexdigest()


class ReferenceCandidateV1(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)

    shot_id: str = Field(min_length=1, max_length=80, pattern=r"^[A-Za-z0-9_.-]+$")
    input_relative_path: str = Field(min_length=1, max_length=300)
    sha256: str = Field(pattern=r"^[0-9a-f]{64}$")
    bytes: int = Field(gt=0, le=32 * 1024 * 1024)
    source_reference: Literal["USER_SUPPLIED", "LICENSED"]
    source_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    rights_scope: Literal["wan22.i2v.production.v1", "ltx.desktop.local.i2v.production.v1"]

    @model_validator(mode="after")
    def _managed_path(self) -> ReferenceCandidateV1:
        path = self.input_relative_path
        parts = path.split("/")
        # The Windows ReferencePreviewSnapshotStager writes a content-addressed
        # four-part path: PicotooPet/references/<actual-sha256>/<shot-id>.<type>.
        # Accepting the old three-part path here creates a frozen v1.1 Plan
        # that the Windows P0 worker will always reject before GPU submission.
        stem, dot, extension = parts[-1].rpartition(".")
        if (len(parts) != 4
            or parts[:2] != ["PicotooPet", "references"]
            or parts[2] != self.sha256
            or stem != self.shot_id or not dot
            or extension not in ("png", "jpg", "webp")
            or path != "/".join(parts)
            or "\\" in path or ":" in path
            or any(part in ("", ".", "..") or part.endswith((" ", ".")) for part in parts)
            or PurePosixPath(path).is_absolute()):
            raise ValueError("REFERENCE_MANAGED_PATH_INVALID")
        return self


class ReferenceBatchContentV1(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)

    schema_version: Literal["reference_batch.v1"] = "reference_batch.v1"
    goal_id: str = Field(min_length=1, max_length=128)
    creative_package_id: str = Field(min_length=1, max_length=128)
    creative_package_digest: str = Field(pattern=r"^[0-9a-f]{64}$")
    selected_references: list[ReferenceCandidateV1] = Field(min_length=1, max_length=12)
    expires_seconds: int = Field(default=1800, ge=60, le=3600)

    @model_validator(mode="after")
    def _no_ambiguous_shot_or_path(self) -> ReferenceBatchContentV1:
        shots = [x.shot_id for x in self.selected_references]
        paths = [x.input_relative_path.lower() for x in self.selected_references]
        # 02. One explicit consent decision never mixes rendering engines.
        if len({item.rights_scope for item in self.selected_references}) != 1:
            raise ValueError("REFERENCE_BATCH_MIXED_RENDERER_SCOPE")
        if len(set(shots)) != len(shots) or len(set(paths)) != len(paths):
            raise ValueError("REFERENCE_BATCH_DUPLICATE_SHOT_OR_PATH")
        return self


class ReferenceBatchRequestV1(ReferenceBatchContentV1):
    user_confirms_preview_and_rights: Literal[True]


class DelegatedReferenceBatchRequestV1(ReferenceBatchContentV1):
    research_job_id: str = Field(min_length=1, max_length=128)


class RegisteredReferenceV1(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    asset_id: str
    shot_id: str
    input_relative_path: str
    sha256: str
    bytes: int
    source_reference: str
    source_digest: str


class ReferenceBatchReceiptV1(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    schema_version: Literal["reference_batch.v1"]
    batch_id: str
    approval_id: str
    approval_request_digest: str
    status: str
    expires_at: datetime
    creative_package_id: str
    creative_package_digest: str
    goal_id: str
    references: list[RegisteredReferenceV1]
    # 04. New LTX receipts identify their scope; old Wan HTTP receipts omit it.
    rights_scope: Literal["ltx.desktop.local.i2v.production.v1"] | None = None


class ReferenceRegistrationService:
    """No new tables. One SQLite IMMEDIATE transaction -> one atomic batch grant request."""

    def __init__(
        self, database: Database, approvals: HandoffApprovalService, artifacts: CreativeArtifactStore
    ):
        self.database = database
        self.approvals = approvals
        self.artifacts = artifacts

    def _verify_package_artifact(self, row: object) -> dict[str, object]:
        """Repository manifest must agree with the real frozen ZIP, not only SQL."""
        try:
            file = self.artifacts.resolve_managed_relative(row["package_relpath"])
            if (not file.is_file() or file.stat().st_size > 16 * 1024 * 1024
                or self.artifacts.sha256_file(file) != row["package_digest"]):
                raise ApprovalError("REFERENCE_CREATIVE_ARTIFACT_MISMATCH")
            with zipfile.ZipFile(file, "r") as archive:
                name = f'{row["creative_package_id"]}/creative-package.json'
                entry = archive.getinfo(name)
                if entry.file_size > 2 * 1024 * 1024:
                    raise ApprovalError("REFERENCE_CREATIVE_ARTIFACT_MISMATCH")
                manifest = json.loads(archive.read(name))
            if manifest != json.loads(row["manifest_json"]):
                raise ApprovalError("REFERENCE_CREATIVE_ARTIFACT_MISMATCH")
            return manifest
        except (OSError, ValueError, KeyError, zipfile.BadZipFile) as error:
            raise ApprovalError("REFERENCE_CREATIVE_ARTIFACT_MISMATCH") from error

    @staticmethod
    def _receipt(row: object) -> ReferenceBatchReceiptV1:
        if row is None or row["approval_type"] != _TYPE or row["task_id"] is not None:
            raise ApprovalError("REFERENCE_BATCH_NOT_FOUND")
        scope = json.loads(row["scope_json"])
        if (scope.get("schema_version") != "reference_consent_batch.v1"
            or scope.get("rights_scope") not in (_USE, _LTX_USE)):
            raise ApprovalError("REFERENCE_BATCH_NOT_FOUND")
        return ReferenceBatchReceiptV1(
            schema_version="reference_batch.v1",
            batch_id=scope["batch_id"], approval_id=row["approval_id"],
            approval_request_digest=ApprovalService._request_digest(row),
            status=row["status"], expires_at=datetime.fromisoformat(row["expires_at"]),
            creative_package_id=scope["creative_package_id"],
            creative_package_digest=scope["creative_package_digest"],
            goal_id=scope["goal_id"],
            references=[RegisteredReferenceV1.model_validate(item) for item in scope["references"]],
            rights_scope=_LTX_USE if scope["rights_scope"] == _LTX_USE else None,
        )

    def get(self, approval_id: str) -> ReferenceBatchReceiptV1:
        return self._receipt(self.database.fetchone(
            "SELECT * FROM approvals WHERE approval_id=?", (approval_id,)
        ))

    def register(self, request: ReferenceBatchRequestV1 | DelegatedReferenceBatchRequestV1, *,
                 idempotency_key: str,
                 authorize_delegate: Callable[[Connection], dict[str, str]] | None = None
                 ) -> ReferenceBatchReceiptV1:
        # 01. The delegated wire contract never asserts a human checkbox.
        if isinstance(request, DelegatedReferenceBatchRequestV1) != (authorize_delegate is not None):
            raise ApprovalError("REFERENCE_DELEGATION_REQUIRED")
        if not 1 <= len(idempotency_key) <= 200 or not idempotency_key.strip():
            raise ApprovalError("REFERENCE_IDEMPOTENCY_KEY_REQUIRED")
        try:
            UUID(request.goal_id)
            UUID(request.creative_package_id)
        except ValueError as error:
            raise ApprovalError("REFERENCE_SOURCE_ID_INVALID") from error

        key_digest = _digest({"key": idempotency_key})
        fingerprint = _digest(request.model_dump(mode="json", exclude={"selected_references"})
                              | {"selected_references": [
                                  x.model_dump(mode="json") for x in sorted(
                                      request.selected_references, key=lambda i: i.shot_id
                                  )
                              ]})
        now = datetime.now(UTC)
        with self.database.transaction() as connection:
            delegation = authorize_delegate(connection) if authorize_delegate is not None else None
            if delegation is not None:
                now = datetime.now(UTC)
            # Lookup and insert are under ONE IMMEDIATE lock: no duplicate approvals
            # even when two API requests race or worker restarts between responses.
            existing = connection.execute(
                "SELECT * FROM approvals WHERE approval_type=? "
                "AND json_extract(scope_json, '$.batch_key_digest')=?",
                (_TYPE, key_digest),
            ).fetchone()
            if existing is not None:
                scope = json.loads(existing["scope_json"])
                if not hmac.compare_digest(scope.get("request_fingerprint", ""), fingerprint):
                    raise ApprovalError("REFERENCE_IDEMPOTENCY_CONFLICT")
                if scope.get("delegated_production") != delegation:
                    raise ApprovalError("REFERENCE_DELEGATION_CONFLICT")
                return self._receipt(existing)

            if delegation is not None and connection.execute(
                "SELECT 1 FROM approvals WHERE approval_type=? "
                "AND json_extract(scope_json,'$.goal_id')=? "
                "AND json_extract(scope_json,'$.delegated_production') IS NOT NULL LIMIT 1",
                (_TYPE, request.goal_id),
            ).fetchone():
                raise ApprovalError("REFERENCE_DELEGATED_BATCH_ALREADY_EXISTS")

            package = connection.execute(
                "SELECT * FROM creative_packages WHERE creative_package_id=?",
                (request.creative_package_id,),
            ).fetchone()
            if (package is None or package["quality_outcome"] != "PASS"
                or package["package_digest"] != request.creative_package_digest):
                raise ApprovalError("REFERENCE_CREATIVE_PACKAGE_NOT_FROZEN")
            manifest = self._verify_package_artifact(package)
            lineage = connection.execute(
                "SELECT s.goal_id,s.creative_job_id,j.project_key,j.status "
                "FROM creative_goal_source_sets s JOIN creative_jobs j "
                "ON j.creative_job_id=s.creative_job_id "
                "WHERE s.creative_job_id=?", (package["creative_job_id"],)
            ).fetchone()
            if (lineage is None or lineage["goal_id"] != request.goal_id
                or lineage["status"] != "creative_ready"
                or lineage["project_key"] != f"goal-{request.goal_id}"):
                raise ApprovalError("REFERENCE_GOAL_CREATIVE_LINEAGE_MISMATCH")
            if (manifest.get("creative_job_id") != lineage["creative_job_id"]
                or manifest.get("creative_package_id") != package["creative_package_id"]
                or manifest.get("quality_outcome") != "PASS"
                or manifest.get("source_set_digest") != package["source_set_digest"]):
                raise ApprovalError("REFERENCE_CREATIVE_MANIFEST_INVALID")
            plan = manifest.get("stage_results", {}).get("shot_plan.v1", {})
            shots = plan.get("shots", []) if isinstance(plan, dict) else []
            eligible = {item.get("shot_id") for item in shots
                        if isinstance(item, dict) and item.get("render_intent") == "IMAGE_TO_VIDEO"}
            if not eligible:
                # ── Sealed v2 consent: reuse the exact #204 new-plan bridge validator. ──
                # ── No image bytes are trusted and no production plan is created here. ──
                from picotoopet_core.creative.repository import CreativeRepository
                from picotoopet_core.production.service import ProductionService

                creative_job = CreativeRepository(self.database).get_job(lineage["creative_job_id"])
                selected_shots = {item.shot_id for item in request.selected_references}
                first_shot = shots[0].get("shot_id") if shots and isinstance(shots[0], dict) else None
                # A sealed v2 package can approve exactly its first image for
                # the bounded first-shot pilot. The shared bridge still checks
                # the entire Bible/Kit/Script/shot plan. Other partial selections
                # retain the full-coverage denial; a grant authorizes only the
                # selected image and never allocates a production lease.
                first_only = (
                    creative_job.creative_profile.value == "creative.content_plan.v2"
                    and first_shot is not None and selected_shots == {first_shot}
                )
                try:
                    bridged = ProductionService._bridge_sealed_v2_manifest(
                        manifest, creative_job,
                        selected_shots, pilot_first_shot=first_only,
                    )
                except ValueError as error:
                    # ── Preserve fail-closed validation as an authenticated API 409. ──
                    raise ApprovalError(str(error)) from error
                bridged_plan = bridged.get("stage_results", {}).get("shot_plan.v1", {})
                bridged_shots = (
                    bridged_plan.get("shots", []) if isinstance(bridged_plan, dict) else []
                )
                eligible = {item.get("shot_id") for item in bridged_shots
                            if isinstance(item, dict)
                            and item.get("render_intent") == "IMAGE_TO_VIDEO"}
                # 01. For the SEALED V2 full three-shot contract only,
                #     different filenames cannot re-label identical image
                #     bytes as distinct compositions. Existing single-shot
                #     pilot and legacy v1 registration stay unchanged.
                if len(request.selected_references) == len(eligible) == 3 and len({
                    item.sha256 for item in request.selected_references
                }) != 3:
                    raise ApprovalError("REFERENCE_V2_DUPLICATE_IMAGE_BYTES")
            if any(item.shot_id not in eligible for item in request.selected_references):
                raise ApprovalError("REFERENCE_SHOT_NOT_I2V_OR_NOT_IN_PACKAGE")

            references = [
                RegisteredReferenceV1(
                    asset_id=str(uuid4()), **item.model_dump(exclude={"rights_scope"})
                ).model_dump(mode="json")
                for item in sorted(request.selected_references, key=lambda i: i.shot_id)
            ]
            scope = {
                "schema_version": "reference_consent_batch.v1",
                "batch_id": str(uuid4()),
                "batch_key_digest": key_digest,
                "request_fingerprint": fingerprint,
                "goal_id": request.goal_id,
                "creative_job_id": package["creative_job_id"],
                "creative_package_id": request.creative_package_id,
                "creative_package_digest": request.creative_package_digest,
                # 03. Store exact explicitly requested purpose in immutable approval.
                "rights_scope": request.selected_references[0].rights_scope,
                "explicit_rights_attestation": True,
                "byte_provenance": "WINDOWS_CLIENT_CLAIM_NOT_CORE_HASHED",
                "reference_count": len(references),
                "shot_ids": ",".join(item["shot_id"] for item in references),
                "references": references,
            }
            # 02. Rights were verified from the protected standing grant, not a user click.
            actor = "authenticated-reference-api"
            if delegation is not None:
                scope["delegated_production"] = delegation
                actor = delegation["actor"]
            grant = self.approvals.request_resource_in_transaction(
                connection, approval_type=_TYPE, scope=scope, requested_by=actor,
                expires_at=now + timedelta(seconds=request.expires_seconds), requested_at=now,
            )
            if delegation is not None:
                # 03. Resource registration and the delegated decision are atomic.
                connection.execute(
                    "UPDATE approvals SET status='Approved',resolved_by=?,resolved_at=?,decision_reason=? "
                    "WHERE approval_id=? AND status='Pending' AND task_id IS NULL",
                    (actor, now.isoformat(), "standing-local-production:reference-batch", grant.approval_id),
                )
            row = connection.execute(
                "SELECT * FROM approvals WHERE approval_id=?", (grant.approval_id,)
            ).fetchone()
            return self._receipt(row)

    def revoke(self, approval_id: str, *, request_digest: str, reason: str) -> ReferenceBatchReceiptV1:
        if not reason.strip() or len(reason) > 500:
            raise ApprovalError("REFERENCE_REVOCATION_REASON_REQUIRED")
        with self.database.transaction() as connection:
            row = connection.execute(
                "SELECT * FROM approvals WHERE approval_id=?", (approval_id,)
            ).fetchone()
            self._receipt(row)
            if not hmac.compare_digest(ApprovalService._request_digest(row), request_digest):
                raise ApprovalError("REFERENCE_APPROVAL_DIGEST_MISMATCH")
            if row["status"] not in ("Pending", "Approved", "Revoked"):
                raise ApprovalError("REFERENCE_APPROVAL_TERMINAL_CONFLICT")
            if row["status"] != "Revoked":
                connection.execute(
                    "UPDATE approvals SET status='Revoked',resolved_by=?,resolved_at=?,decision_reason=? "
                    "WHERE approval_id=?",
                    ("owner", datetime.now(UTC).isoformat(), reason.strip(), approval_id),
                )
            updated = connection.execute(
                "SELECT * FROM approvals WHERE approval_id=?", (approval_id,)
            ).fetchone()
            return self._receipt(updated)
