"""Bounded image-research admission in existing production/approval/trust facts.

This module never opens a user file, changes a Windows gate or invokes a renderer.
Windows byte measurements retain the existing operator-trusted-host threat model.
"""
from __future__ import annotations

import hashlib
import hmac
import json
import secrets
from datetime import UTC, datetime, timedelta
from typing import Annotated, Literal
from uuid import NAMESPACE_URL, uuid4, uuid5

from pydantic import BaseModel, ConfigDict, Field, model_validator

from picotoopet_core.approvals.service import ApprovalService
from picotoopet_core.creative.execution import load_trusted_pet_creative_binding
from picotoopet_core.security.owner_auth import current_production_registry
from picotoopet_core.security.owner_principal import OwnerPrincipal
from picotoopet_core.production.operator_trusted_host import require_b_key_locked
from picotoopet_core.production.versioned_plan import WorkerWitnessV11
from picotoopet_core.production.waiting_keyframe_draft import (
    WaitingDraftRoundBinding, verify_waiting_draft_round,
)
from picotoopet_core.security.worker_pairing import PairedWorkerTrust, _verify_ed25519

PROFILE = "research.keyframe.v1"
PLAN_SCHEMA = "research.keyframe.plan.v1"
APPROVAL_TYPE = "production.keyframe_research.v1"
RECOVERY_APPROVAL_TYPE = "production.keyframe_result_recovery.v1"
Sha = Annotated[str, Field(pattern=r"^[0-9a-f]{64}$")]
Name = Annotated[str, Field(pattern=r"^[A-Za-z0-9_.-]{1,120}$")]


def _json(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def _digest(value):
    return hashlib.sha256(_json(value).encode()).hexdigest()


class FrozenResearchAsset(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    name: Name
    sha256: Sha
    bytes: int = Field(gt=0, le=32 * 1024 * 1024, strict=True)


class KeyframeResearchTask(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    task_id: Name
    task_type: Literal["gen.keyframe"] = "gen.keyframe"
    seed: int = Field(ge=0, lt=2**63, strict=True)
    workflow_sha256: Sha
    positive_prompt_sha256: Sha
    negative_prompt_sha256: Sha
    # Legacy requests remain one-reference; B has two or three image references.
    assets: tuple[FrozenResearchAsset, ...] = Field(min_length=1, max_length=3)
    model_sha256: dict[Name, Sha] = Field(min_length=1, max_length=8)

    @model_validator(mode="after")
    def unique_assets(self):
        if len({a.name for a in self.assets}) != len(self.assets):
            raise ValueError("KEYFRAME_DUPLICATE_ASSET")
        return self


class KeyframeResearchRequest(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    experiment_id: Name
    package_sha256: Sha
    tasks: tuple[KeyframeResearchTask, ...] = Field(min_length=1, max_length=4)
    expires_seconds: int = Field(default=600, ge=30, le=3600, strict=True)
    waiting_draft: WaitingDraftRoundBinding | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )

    @model_validator(mode="after")
    def unique_tasks(self):
        if len({t.task_id for t in self.tasks}) != len(self.tasks):
            raise ValueError("KEYFRAME_DUPLICATE_TASK")
        if self.waiting_draft is None:
            if any(len(task.assets) != 1 for task in self.tasks) or self.experiment_id.startswith("waiting-"):
                raise ValueError("KEYFRAME_LEGACY_SCOPE_INVALID")
        else:
            # 01. Only an explicitly selected candidate may narrow the task set.
            #     The original three-shot contract remains exactly three.
            selected = self.waiting_draft.source.selection
            if (len(self.tasks) != (1 if selected is not None else 3)
                or (selected is not None and self.tasks[0].task_id != selected.shot_id)
                or any(len(task.assets) not in (2, 3) for task in self.tasks)):
                raise ValueError("WAITING_DRAFT_ROUND_SCOPE_MISMATCH")
        return self


class KeyframeResearchWitness(WorkerWitnessV11):
    schema_version: Literal["research.keyframe.worker_witness.v1"] = (
        "research.keyframe.worker_witness.v1"
    )
    task_id: Name
    task_digest: Sha
    package_sha256: Sha

    @model_validator(mode="after")
    def _strict_witness_shape(self):
        # The legacy video witness still requires unique tasks/shots. The
        # research domain may bind two or three distinct images to ONE shot.
        if len(self.references) == 1:
            return super()._strict_witness_shape()
        if (len(self.references) not in (2, 3)
                or len({ref.production_task_id for ref in self.references}) != 1
                or {ref.shot_id for ref in self.references} != {self.task_id}
                or len({ref.asset_id for ref in self.references}) != len(self.references)
                or len({ref.snapshot_relative_path for ref in self.references}) != len(self.references)):
            raise ValueError("KEYFRAME_WAITING_WITNESS_SCOPE_MISMATCH")
        WorkerWitnessV11._strict_witness_shape(self.model_copy(update={"references": self.references[:1]}))
        return self

    def signed_payload(self) -> bytes:
        return (b"picotoopet.research.keyframe.worker_witness.v1\n"
                + _json(self.model_dump(mode="json", exclude={"signature"})).encode())


class KeyframeRecoveryEvidence(BaseModel):
    """Signed measurements from the paired private host, not renderer attestation."""

    model_config = ConfigDict(extra="forbid", frozen=True)
    schema_version: Literal["research.keyframe.recovery_evidence.v1"] = "research.keyframe.recovery_evidence.v1"
    production_job_id: Name
    task_id: Name
    production_attempt_id: Name
    plan_digest: Sha
    task_digest: Sha
    package_sha256: Sha
    worker_key_id: Name
    executor_id: Name
    admitted_witness_sha256: Sha
    worker_executable_sha256: Sha
    prompt_id: Name
    journal_sha256: Sha
    workflow_sha256: Sha
    png_sha256: Sha
    png_bytes: int = Field(ge=57, le=64 * 1024 * 1024, strict=True)
    width: int = Field(ge=1, le=8192, strict=True)
    height: int = Field(ge=1, le=8192, strict=True)
    embedded_prompt_digest: Sha
    history_kind: Literal["complete_history", "legacy_status_outputs"]
    history_sha256: Sha
    signature: str = Field(pattern=r"^[0-9a-f]{128}$")

    def signed_payload(self) -> bytes:
        # 01. Separate collection-only signature domain. Cannot authorize rendering.
        return (b"picotoopet.research.keyframe.recovery_evidence.v1\n"
                + _json(self.model_dump(mode="json", exclude={"signature"})).encode())


class KeyframeResearchService:
    def __init__(self, database, approvals, services=None):
        self.database, self.approvals = database, approvals
        self.services = services

    @staticmethod
    def _scope(request, execution_task_ids=None):
        ids = [t.task_id for t in request.tasks] if execution_task_ids is None else execution_task_ids
        return {"action": "gen.keyframe", "package_digest": request.package_sha256,
                "experiment_id": request.experiment_id, "artifact_count": len(ids),
                "task_ids": ",".join(ids),
                "byte_provenance": "PAIRED_PRIVATE_HOST_MEASUREMENTS_REQUIRED",
                "request": request.model_dump(mode="json")}

    def register(self, request: KeyframeResearchRequest) -> dict:
        now = datetime.now(UTC)
        with self.database.transaction() as db:
            if request.waiting_draft is not None:
                verify_waiting_draft_round(self.services, request)
            existing = db.execute("SELECT production_job_id,plan_json FROM production_jobs "
                                  "WHERE idempotency_key=? OR (production_profile=? AND creative_package_id=?)",
                                  ("keyframe-research:" + request.package_sha256, PROFILE,
                                   "research-experiment:" + request.experiment_id)).fetchone()
            if existing:
                if json.loads(existing["plan_json"])["request"] != request.model_dump(mode="json"):
                    raise ValueError("KEYFRAME_PACKAGE_SCOPE_ALREADY_FROZEN")
                return self._receipt(db, existing["production_job_id"])
            job_id = str(uuid4())
            grant = self.approvals.request_resource_in_transaction(
                db, approval_type=APPROVAL_TYPE, scope=self._scope(request),
                requested_by="keyframe-research-api", requested_at=now,
                expires_at=now + timedelta(seconds=request.expires_seconds),
            )
            approval = db.execute("SELECT * FROM approvals WHERE approval_id=?",
                                  (grant.approval_id,)).fetchone()
            plan = {"schema_version": PLAN_SCHEMA, "production_profile": PROFILE,
                    "job_id": job_id, "approval_id": grant.approval_id,
                    "approval_request_digest": ApprovalService._request_digest(approval),
                    "request": request.model_dump(mode="json")}
            # Source identity explicitly names an external research experiment, never
            # creates/impersonates a PASS Creative Package. Profile separates consumers.
            db.execute("INSERT INTO production_jobs(production_job_id,creative_package_id,"
                       "creative_package_digest,project_key,production_profile,plan_digest,"
                       "plan_json,status,failure_code,idempotency_key,created_at,updated_at) "
                       "VALUES(?,?,?,?,?,?,?,'NeedsHuman',?,?,?,?)",
                       (job_id, "research-experiment:" + request.experiment_id,
                        request.package_sha256, "research:" + request.experiment_id, PROFILE,
                        _digest(plan), _json(plan), "KEYFRAME_EXECUTION_APPROVAL_REQUIRED",
                        "keyframe-research:" + request.package_sha256, now.isoformat(), now.isoformat()))
            for i, task in enumerate(request.tasks):
                db.execute("INSERT INTO production_tasks(production_task_id,production_job_id,"
                           "shot_id,order_index,render_intent,execution_disposition,workflow_id,"
                           "task_plan_json,status,created_at,updated_at) "
                           "VALUES(?,?,?,?,?,'Executable',?,?,'Pending',?,?)",
                           (self._task_uuid(job_id, task.task_id), job_id, task.task_id, i + 1,
                            "gen.keyframe", PROFILE, _json(task.model_dump(mode="json")),
                            now.isoformat(), now.isoformat()))
            return self._receipt(db, job_id)

    @staticmethod
    def _task_uuid(job_id, task_id):
        return str(uuid5(NAMESPACE_URL, job_id + ":" + task_id))

    # 01. Standing production grants reuse the protected credential registry.
    #     A full B round has exactly three signed attempts, never a reroll budget.
    _DELEGATE_PREFIX = "production-delegate:"
    _DELEGATE_PERMISSION = "production.keyframe.full_round"

    def _delegated_subject(self, request):
        source = request.waiting_draft.source
        package = self.services.creative_repository.get_package(source.creative_package_id)
        job = self.services.creative_repository.get_job(package.creative_job_id)
        binding = load_trusted_pet_creative_binding(self.database, job)
        if binding.goal_id != source.goal_id or binding.commitment_id != source.commitment_id:
            raise ValueError("DELEGATED_PRODUCTION_SCOPE_FORBIDDEN")
        return binding.subject_key

    @classmethod
    def _delegate_actor(cls, principal):
        return (f"{cls._DELEGATE_PREFIX}{principal.credential_id}:"
                f"{principal.registry_revision}:{principal.actor_id}")

    def _require_live_delegate(self, actor, subject):
        registry = current_production_registry(self.services.settings)
        instant = datetime.now(UTC)
        for entry in registry.credentials:
            identity = (f"{self._DELEGATE_PREFIX}{entry.credential_id}:"
                        f"{entry.registry_revision}:{entry.actor_id}")
            if (actor == identity and entry.enabled and subject in entry.subject_keys
                    and self._DELEGATE_PERMISSION in entry.permissions
                    and (entry.expires_at is None or entry.expires_at > instant)):
                return
        raise ValueError("DELEGATED_PRODUCTION_GRANT_INACTIVE")

    def approve_delegated_round(self, job_id, request_digest, plan_digest, principal: OwnerPrincipal):
        """Approve one verified full B round via the existing atomic approval decision."""
        receipt = self.get(job_id)
        actor = self._delegate_actor(principal)

        def authorize(db, approval):
            row, plan, request, bound, tasks = self._load(db, job_id, approved=False)
            if (row["plan_digest"] != plan_digest or bound["approval_id"] != approval["approval_id"]):
                raise ValueError("DELEGATED_PRODUCTION_STALE_SCOPE")
            if (request.waiting_draft is None or request.waiting_draft.source.selection is not None
                    or len(tasks) != 3 or plan.get("execution_task_ids") is not None):
                raise ValueError("DELEGATED_PRODUCTION_FULL_ROUND_REQUIRED")
            verify_waiting_draft_round(self.services, request)
            subject = self._delegated_subject(request)
            if (subject not in principal.subject_keys
                    or self._DELEGATE_PERMISSION not in principal.permissions):
                raise ValueError("DELEGATED_PRODUCTION_SCOPE_FORBIDDEN")
            self._require_live_delegate(actor, subject)
            if datetime.fromisoformat(approval["expires_at"]) <= datetime.now(UTC):
                raise ValueError("DELEGATED_PRODUCTION_APPROVAL_EXPIRED")
            if approval["status"] == "Approved":
                # 02. Same-actor network replay is read-only, including after execution.
                if approval["resolved_by"] != actor:
                    raise ValueError("DELEGATED_PRODUCTION_DECISION_CONFLICT")
                return
            if (row["status"] != "NeedsHuman"
                    or any(row[k] is not None for k in
                           ("lease_executor_id", "lease_token_digest", "lease_expires_at"))
                    or any(t["status"] != "Pending" or t["attempt_count"] != 0 for t in tasks)
                    or db.execute("SELECT 1 FROM production_attempts WHERE production_job_id=? LIMIT 1",
                                  (job_id,)).fetchone()):
                raise ValueError("DELEGATED_PRODUCTION_PRIOR_ATTEMPT")
            # 03. A separate round under the same Goal cannot acquire this standing budget.
            #     Expired unused reauthorization of the IDENTICAL frozen request remains safe.
            if db.execute(
                "SELECT 1 FROM approvals WHERE approval_type=? AND status IN ('Approved','Revoked') "
                "AND json_extract(scope_json,'$.request.waiting_draft.source.goal_id')=? "
                "AND json_extract(scope_json,'$.request.package_sha256')<>? LIMIT 1",
                (APPROVAL_TYPE, request.waiting_draft.source.goal_id, request.package_sha256),
            ).fetchone():
                raise ValueError("DELEGATED_PRODUCTION_BUDGET_EXHAUSTED")

        self.approvals.decide_for_control_center(
            approval_id=receipt["approval_id"], decision="approve", request_digest=request_digest,
            idempotency_key="delegated-round-" + job_id + "-" + request_digest,
            resolved_by=actor, reason="standing-local-production:one-full-keyframe-round",
            authorize=authorize,
        )
        return self.get(job_id)

    def _load(self, db, job_id, *, approved=True):
        row = db.execute("SELECT * FROM production_jobs WHERE production_job_id=?", (job_id,)).fetchone()
        if row is None or row["production_profile"] != PROFILE:
            raise ValueError("KEYFRAME_RESEARCH_JOB_REQUIRED")
        plan = json.loads(row["plan_json"])
        if (plan.get("schema_version") != PLAN_SCHEMA or plan.get("job_id") != job_id
                or plan.get("production_profile") != PROFILE or _digest(plan) != row["plan_digest"]):
            raise ValueError("KEYFRAME_FROZEN_PLAN_CHANGED")
        request = KeyframeResearchRequest.model_validate(plan["request"])
        approval = db.execute("SELECT * FROM approvals WHERE approval_id=?",
                              (plan["approval_id"],)).fetchone()
        if (approval is None or approval["approval_type"] != APPROVAL_TYPE
                or json.loads(approval["scope_json"]) != self._scope(request, plan.get("execution_task_ids"))
                or ApprovalService._request_digest(approval) != plan["approval_request_digest"]
                or row["creative_package_id"] != "research-experiment:" + request.experiment_id
                or row["creative_package_digest"] != request.package_sha256
                or row["project_key"] != "research:" + request.experiment_id):
            raise ValueError("KEYFRAME_APPROVAL_SCOPE_CHANGED")
        if approved and request.waiting_draft is not None:
            verify_waiting_draft_round(self.services, request)
            if plan.get("execution_task_ids") is not None:
                raise ValueError("WAITING_DRAFT_CONTINUATION_FORBIDDEN")
        if approved and (approval["resolved_by"] or "").startswith(self._DELEGATE_PREFIX):
            # 04. Recheck before signed admission and pre-POST; no new GPU right
            #     survives disabling the credential or advancing its grant revision.
            if request.waiting_draft is None:
                raise ValueError("DELEGATED_PRODUCTION_FULL_ROUND_REQUIRED")
            self._require_live_delegate(approval["resolved_by"], self._delegated_subject(request))
        if approved and (approval["status"] != "Approved"
                         or datetime.fromisoformat(approval["expires_at"]) <= datetime.now(UTC)
                         or row["status"] in {"Failed", "Cancelled"}):
            raise ValueError("KEYFRAME_EXECUTION_APPROVAL_REQUIRED")
        tasks = db.execute("SELECT * FROM production_tasks WHERE production_job_id=? "
                           "ORDER BY order_index", (job_id,)).fetchall()
        if len(tasks) != len(request.tasks):
            raise ValueError("KEYFRAME_TASK_SCOPE_CHANGED")
        for i, (task, spec) in enumerate(zip(tasks, request.tasks, strict=True)):
            if (task["production_task_id"] != self._task_uuid(job_id, spec.task_id)
                    or task["shot_id"] != spec.task_id or task["order_index"] != i + 1
                    or task["render_intent"] != "gen.keyframe" or task["workflow_id"] != PROFILE
                    or task["execution_disposition"] != "Executable"
                    or json.loads(task["task_plan_json"]) != spec.model_dump(mode="json")):
                raise ValueError("KEYFRAME_TASK_SCOPE_CHANGED")
        allowed = plan.get("execution_task_ids")
        if allowed is not None:
            # 01. A continuation grants a strict ordered subset. A task outside
            #     that subset must already be settled and never be admitted again.
            if (not isinstance(allowed, list) or not allowed
                    or allowed != [t["shot_id"] for t in tasks if t["shot_id"] in allowed]
                    or any(t["status"] != "Succeeded" or t["attempt_count"] != 1
                           or not t["output_sha256"] for t in tasks if t["shot_id"] not in allowed)):
                raise ValueError("KEYFRAME_CONTINUATION_SCOPE_CHANGED")
        return row, plan, request, approval, tasks

    @staticmethod
    def _reauthorization_eligible(db, row, approval, tasks, now):
        # 01. Only an expired and wholly unused grant can be replaced.
        #     A prior attempt or uncertain admission is never reset.
        if (approval["status"] not in {"Pending", "Approved", "Expired"}
                or datetime.fromisoformat(approval["expires_at"]) > now
                or row["status"] != "NeedsHuman"
                or row["failure_code"] != "KEYFRAME_EXECUTION_APPROVAL_REQUIRED"
                or any(row[key] is not None for key in
                       ("lease_executor_id", "lease_token_digest", "lease_expires_at"))
                or any(t["status"] != "Pending" or t["attempt_count"] != 0
                       or t["output_sha256"] is not None for t in tasks)):
            return False
        job_id = row["production_job_id"]
        if db.execute("SELECT 1 FROM production_attempts WHERE production_job_id=? LIMIT 1",
                      (job_id,)).fetchone():
            return False
        challenges = db.execute(
            "SELECT consumed_at,expires_at,admitted_lease_token_digest,"
            "admitted_witness_sha256,admitted_witness_json FROM production_worker_challenges "
            "WHERE production_job_id=?", (job_id,)).fetchall()
        return not any(
            ch["consumed_at"] is not None
            or ch["admitted_lease_token_digest"] is not None
            or ch["admitted_witness_sha256"] is not None
            or ch["admitted_witness_json"] is not None
            or datetime.fromisoformat(ch["expires_at"]) > now
            for ch in challenges
        )

    def request_reauthorization(self, job_id, request_digest, plan_digest):
        # 02. Explicit compare-and-swap request, under the existing Core transaction.
        #     This never approves, leases, resets a task, or renews the old record.
        with self.database.transaction() as db:
            row, plan, request, approval, tasks = self._load(db, job_id, approved=False)
            now = datetime.now(UTC)
            if (not hmac.compare_digest(row["plan_digest"], plan_digest)
                    or not hmac.compare_digest(ApprovalService._request_digest(approval),
                                               request_digest)):
                raise ValueError("KEYFRAME_REAUTHORIZATION_STALE_SCOPE")
            if not self._reauthorization_eligible(db, row, approval, tasks, now):
                raise ValueError("KEYFRAME_REAUTHORIZATION_NOT_ELIGIBLE")
            # 02a. An unused B grant may expire before the Owner acts. Verify
            #      the current exact sealed scope again before issuing a new
            #      Pending grant; never change any task, seed, prompt or asset.
            if request.waiting_draft is not None:
                verify_waiting_draft_round(self.services, request)
            grant = self.approvals.request_resource_in_transaction(
                db, approval_type=APPROVAL_TYPE, scope=self._scope(request),
                requested_by="keyframe-research-api", requested_at=now,
                expires_at=now + timedelta(seconds=request.expires_seconds),
            )
            fresh = db.execute("SELECT * FROM approvals WHERE approval_id=?",
                               (grant.approval_id,)).fetchone()
            # 03. Keep the same job, frozen request and task identities. The new
            #     approval binding requires a new digest; retain the old binding
            #     and digest in append-only lineage, plus the untouched approval row.
            history = [*plan.get("reauthorization_history", []),
                       {"approval_id": plan["approval_id"],
                        "approval_request_digest": plan["approval_request_digest"],
                        "plan_digest": row["plan_digest"]}]
            new_plan = {**plan, "approval_id": grant.approval_id,
                        "approval_request_digest": ApprovalService._request_digest(fresh),
                        "reauthorization_history": history}
            changed = db.execute(
                "UPDATE production_jobs SET plan_json=?,plan_digest=?,updated_at=? "
                "WHERE production_job_id=? AND plan_digest=?",
                (_json(new_plan), _digest(new_plan), now.isoformat(), job_id, plan_digest))
            if changed.rowcount != 1:
                raise ValueError("KEYFRAME_REAUTHORIZATION_STALE_SCOPE")
            return self._receipt(db, job_id)

    def _receipt(self, db, job_id):
        row, plan, request, approval, tasks = self._load(db, job_id, approved=False)
        now = datetime.now(UTC)
        # 10. Read-only operator hints; actual commands recheck signed facts.
        expired = datetime.fromisoformat(approval["expires_at"]) <= now
        proposals = []
        for grant in db.execute("SELECT * FROM approvals WHERE approval_type=? "
                                "AND json_extract(scope_json, '$.production_job_id')=? LIMIT 5",
                                (RECOVERY_APPROVAL_TYPE, job_id)).fetchall():
            scope = json.loads(grant["scope_json"])
            evidence = KeyframeRecoveryEvidence.model_validate(scope["evidence"])
            if scope != self._recovery_scope(evidence):
                raise ValueError("KEYFRAME_RECOVERY_PROPOSAL_CONFLICT")
            proposals.append({**self._recovery_proposal(grant),
                              "task_id": evidence.task_id, "prompt_id": evidence.prompt_id,
                              "history_kind": evidence.history_kind, "png_sha256": evidence.png_sha256,
                              "evidence_sha256": scope["evidence_sha256"],
                              "expired": datetime.fromisoformat(grant["expires_at"]) <= now})
        if len(proposals) > len(tasks):
            raise ValueError("KEYFRAME_RECOVERY_PROPOSAL_CONFLICT")
        running = [t for t in tasks if t["status"] == "Running" and t["attempt_count"] == 1]
        recovery_task = (running[0]["shot_id"] if request.waiting_draft is None and len(running) == 1 and expired
                         and approval["status"] == "Approved" and row["status"] == "Rendering"
                         and row["lease_token_digest"] and row["lease_expires_at"]
                         and datetime.fromisoformat(row["lease_expires_at"]) <= now else None)
        continuation_candidate = bool(request.waiting_draft is None and expired and approval["status"] == "Approved"
            and row["status"] == "NeedsHuman" and row["failure_code"] == "KEYFRAME_RESEARCH_REVIEW_REQUIRED"
            and plan.get("recovery_receipts") and all(row[k] is None for k in
                ("lease_executor_id", "lease_token_digest", "lease_expires_at"))
            and any(t["status"] == "Pending" for t in tasks)
            and all((t["status"] == "Succeeded" and t["attempt_count"] == 1 and t["output_sha256"])
                    or (t["status"] == "Pending" and t["attempt_count"] == 0 and t["output_sha256"] is None)
                    for t in tasks))
        return {"job_id": job_id, "approval_id": approval["approval_id"],
                **({"waiting_draft": True, "execution_supported": True,
                    "scope_digest": request.waiting_draft.scope_digest,
                    "candidate_status": "PENDING_HUMAN_REVIEW", "auto_retry": False}
                   if request.waiting_draft is not None else {}),
                "recovery_request_task_id": recovery_task,
                "recovery_proposals": proposals, "continuation_candidate": continuation_candidate,
                "request_digest": ApprovalService._request_digest(approval),
                "plan_digest": row["plan_digest"], "package_sha256": request.package_sha256,
                "status": row["status"], "approval_status": approval["status"],
                "approval_expires_at": approval["expires_at"],
                "approval_expired": datetime.fromisoformat(approval["expires_at"]) <= now,
                "reauthorization_eligible": self._reauthorization_eligible(db, row, approval, tasks, now),
                "tasks": [self._task_receipt(t, plan) for t in tasks]}

    @staticmethod
    def _task_receipt(task, plan):
        item = {"task_id": task["shot_id"], "status": task["status"],
                "attempt_count": task["attempt_count"]}
        if plan["request"].get("waiting_draft") is not None:
            item.update(output_sha256=task["output_sha256"], prompt_id=task["comfy_prompt_id"])
        for record in plan.get("recovery_receipts", []):
            if record["task_id"] == task["shot_id"]:
                item.update(recovery_provenance=record["provenance"],
                            recovery_evidence_sha256=record["evidence_sha256"],
                            output_sha256=task["output_sha256"], prompt_id=task["comfy_prompt_id"])
        return item

    def get(self, job_id):
        with self.database.transaction() as db:
            return self._receipt(db, job_id)

    def _next(self, db, job_id):
        if db.execute("SELECT 1 FROM production_jobs WHERE production_job_id<>? "
                      "AND (status='Rendering' OR lease_token_digest IS NOT NULL) LIMIT 1",
                      (job_id,)).fetchone():
            raise ValueError("KEYFRAME_OTHER_GPU_TASK_UNFINISHED")
        facts = self._load(db, job_id)
        row, plan, request, _, tasks = facts
        if row["lease_token_digest"] is not None or any(t["status"] not in {"Pending", "Succeeded"} for t in tasks):
            raise ValueError("KEYFRAME_PRIOR_ATTEMPT_UNCERTAIN")
        for task, spec in zip(tasks, request.tasks, strict=True):
            if task["status"] == "Pending":
                if task["attempt_count"] != 0:
                    raise ValueError("KEYFRAME_ATTEMPT_ALREADY_CONSUMED")
                if spec.task_id not in plan.get("execution_task_ids", [t.task_id for t in request.tasks]):
                    raise ValueError("KEYFRAME_CONTINUATION_SCOPE_CHANGED")
                return facts, task, spec
        raise ValueError("KEYFRAME_BUDGET_EXHAUSTED")

    def challenge(self, job_id, key_id, executor_id, plan_digest):
        with self.database.transaction() as db:
            facts, task, spec = self._next(db, job_id)
            require_b_key_locked(db, key_id, executor_id)
            if facts[0]["plan_digest"] != plan_digest:
                raise ValueError("KEYFRAME_PLAN_DIGEST_MISMATCH")
            nonce = PairedWorkerTrust(self.database).issue_challenge(
                key_id, job_id, executor_id, plan_digest, connection=db,
                plan_schema_version=PLAN_SCHEMA,
            )
            times = db.execute("SELECT issued_at,expires_at FROM production_worker_challenges "
                               "WHERE nonce_digest=?", (hashlib.sha256(nonce.encode()).hexdigest(),)).fetchone()
            return {"nonce": nonce, **dict(times), "task": spec.model_dump(mode="json"),
                    "task_digest": _digest(spec.model_dump(mode="json")),
                    "production_task_id": task["production_task_id"]}

    def claim(self, job_id, witness: KeyframeResearchWitness):
        # Scope, live authority, nonce consumption and attempt reservation are atomic.
        with self.database.transaction() as db:
            facts, task, spec = self._next(db, job_id)
            row, plan, request, approval, _ = facts
            if (witness.production_job_id != job_id or witness.task_id != spec.task_id
                    or witness.plan_digest != row["plan_digest"]
                    or witness.package_sha256 != request.package_sha256
                    or witness.task_digest != _digest(spec.model_dump(mode="json"))
                    or witness.journal_state != "NO_PRIOR_POST" or witness.journal_digest == "0" * 64
                    or len(witness.references) != len(spec.assets)):
                raise ValueError("KEYFRAME_WITNESS_SCOPE_MISMATCH")
            for observed, asset in zip(witness.references, spec.assets, strict=True):
                if (observed.production_task_id != task["production_task_id"]
                        or observed.shot_id != spec.task_id or observed.asset_id != asset.name
                        or observed.approval_id != approval["approval_id"]
                        or observed.approval_request_digest != plan["approval_request_digest"]
                        or observed.source_sha256 != asset.sha256 or observed.snapshot_sha256 != asset.sha256
                        or observed.source_bytes != asset.bytes or observed.snapshot_bytes != asset.bytes
                        or observed.graph_digest != spec.workflow_sha256
                        or observed.snapshot_receipt_sha256 == "0" * 64
                        or observed.source_relative_path != "assets/" + asset.name
                        or not observed.snapshot_relative_path.startswith("PicotooPet/research/")
                        or any(p in {"", ".", ".."} for p in observed.snapshot_relative_path.split("/"))
                        or "\\" in observed.snapshot_relative_path or ":" in observed.snapshot_relative_path):
                    raise ValueError("KEYFRAME_REFERENCE_MISMATCH")
            require_b_key_locked(db, witness.worker_key_id, witness.executor_id)
            if db.execute("SELECT 1 FROM production_jobs WHERE production_job_id<>? "
                          "AND lease_executor_id=? AND (lease_expires_at>? OR status='Rendering') LIMIT 1",
                          (job_id, witness.executor_id, datetime.now(UTC).isoformat())).fetchone():
                raise ValueError("KEYFRAME_EXECUTOR_BUSY")
            PairedWorkerTrust(self.database).verify_locked(db, witness, redeem=True)
            now = datetime.now(UTC)
            # Keep the entire explicit approval window; never renew its authority.
            expires = datetime.fromisoformat(approval["expires_at"])
            token = secrets.token_urlsafe(32)
            db.execute("UPDATE production_jobs SET status='Rendering',lease_executor_id=?,"
                       "lease_token_digest=?,lease_expires_at=?,updated_at=? WHERE production_job_id=?",
                       (witness.executor_id, hashlib.sha256(token.encode()).hexdigest(),
                        expires.isoformat(), now.isoformat(), job_id))
            db.execute("UPDATE production_tasks SET status='Running',attempt_count=1,updated_at=? "
                       "WHERE production_task_id=?", (now.isoformat(), task["production_task_id"]))
            db.execute("INSERT INTO production_attempts(production_attempt_id,production_job_id,"
                       "production_task_id,attempt_number,executor_id,status,started_at) "
                       "VALUES(?,?,?,1,?,'Running',?)", (str(uuid4()), job_id,
                       task["production_task_id"], witness.executor_id, now.isoformat()))
            db.execute("UPDATE production_worker_challenges SET admitted_lease_token_digest=?,"
                       "admitted_witness_sha256=?,admitted_witness_json=? WHERE nonce_digest=?",
                       (hashlib.sha256(token.encode()).hexdigest(), _digest(witness.model_dump(mode="json")),
                        _json(witness.model_dump(mode="json")), hashlib.sha256(witness.nonce.encode()).hexdigest()))
            return {"job_id": job_id, "task_id": spec.task_id, "task_digest": witness.task_digest,
                    "plan_digest": row["plan_digest"], "lease_token": token,
                    "lease_expires_at": expires.isoformat(), "output_relative_path":
                    f"research/keyframes/{request.package_sha256}/{spec.task_id}.png"}

    def reference_check(self, job_id, task_id, plan_digest):
        """Live scope for the same-EXE authenticated snapshot approval adapter."""
        with self.database.transaction() as db:
            row, plan, request, approval, tasks = self._load(db, job_id)
            if row["plan_digest"] != plan_digest:
                raise ValueError("KEYFRAME_PLAN_DIGEST_MISMATCH")
            pair = next(((t, s) for t, s in zip(tasks, request.tasks, strict=True)
                         if s.task_id == task_id), None)
            if (pair is None or pair[0]["status"] not in {"Pending", "Running"}
                    or task_id not in plan.get("execution_task_ids", [t.task_id for t in request.tasks])):
                raise ValueError("KEYFRAME_TASK_NOT_EXECUTABLE")
            task, spec = pair
            return {"job_id": job_id, "task_id": task_id, "plan_digest": plan_digest,
                    "package_sha256": request.package_sha256,
                    "production_task_id": task["production_task_id"],
                    "approval_id": approval["approval_id"],
                    "approval_request_digest": plan["approval_request_digest"],
                    "task": spec.model_dump(mode="json"),
                    **({"waiting_scope_digest": request.waiting_draft.scope_digest}
                       if request.waiting_draft is not None else {}),
                    # 01. _load already verified the current independent delegate grant.
                    **({"delegated_execution": True}
                       if (approval["resolved_by"] or "").startswith(self._DELEGATE_PREFIX) else {}),
                    "task_digest": _digest(spec.model_dump(mode="json"))}

    def _lease(self, db, job_id, task_id, executor_id, token):
        row, plan, request, _, tasks = self._load(db, job_id)
        task = next((t for t in tasks if t["shot_id"] == task_id), None)
        hashed = hashlib.sha256(token.encode()).hexdigest()
        if (row["status"] != "Rendering" or row["lease_executor_id"] != executor_id
                or not hmac.compare_digest(row["lease_token_digest"] or "", hashed)
                or row["lease_expires_at"] is None
                or datetime.fromisoformat(row["lease_expires_at"]) <= datetime.now(UTC)
                or task is None or task["status"] != "Running" or task["attempt_count"] != 1):
            raise ValueError("KEYFRAME_LEASE_INVALID")
        proof = db.execute("SELECT * FROM production_worker_challenges WHERE production_job_id=? "
                           "AND admitted_lease_token_digest=? AND consumed_at IS NOT NULL",
                           (job_id, hashed)).fetchone()
        if proof is None:
            raise ValueError("KEYFRAME_SIGNED_CLAIM_REQUIRED")
        witness = KeyframeResearchWitness.model_validate_json(proof["admitted_witness_json"])
        key = require_b_key_locked(db, witness.worker_key_id, executor_id)
        if (_digest(witness.model_dump(mode="json")) != proof["admitted_witness_sha256"]
                or witness.task_id != task_id or witness.plan_digest != row["plan_digest"]):
            raise ValueError("KEYFRAME_SIGNED_CLAIM_CHANGED")
        _verify_ed25519(key["public_key_hex"], witness.signature, witness.signed_payload())
        return row, plan, request, task

    def recheck(self, job_id, task_id, executor_id, lease_token):
        with self.database.transaction() as db:
            row, _, request, task = self._lease(db, job_id, task_id, executor_id, lease_token)
            return {"job_id": job_id, "task_id": task_id, "task_digest": _digest(json.loads(task["task_plan_json"])),
                    "plan_digest": row["plan_digest"], "lease_expires_at": row["lease_expires_at"],
                    "output_relative_path": f"research/keyframes/{request.package_sha256}/{task_id}.png"}

    def finish(self, job_id, task_id, executor_id, lease_token, *, success, output_sha256=None):
        with self.database.transaction() as db:
            _, _, request, task = self._lease(db, job_id, task_id, executor_id, lease_token)
            if success and (not isinstance(output_sha256, str) or len(output_sha256) != 64
                            or any(c not in "0123456789abcdef" for c in output_sha256)):
                raise ValueError("KEYFRAME_OUTPUT_HASH_REQUIRED")
            # B completion must bind the actual submitted renderer ID first.
            # Preserve the historical single-reference protocol for old jobs.
            if success and request.waiting_draft is not None:
                attempt = self._attempt(db, job_id, task)
                if (not task["comfy_prompt_id"] or attempt["comfy_prompt_id"] != task["comfy_prompt_id"]
                        or attempt["status"] != "Running" or attempt["executor_id"] != executor_id
                        or output_sha256 == "0" * 64):
                    raise ValueError("WAITING_DRAFT_SUBMISSION_EVIDENCE_REQUIRED")
            now = datetime.now(UTC).isoformat()
            status = "Succeeded" if success else "Failed"
            db.execute("UPDATE production_tasks SET status=?,output_sha256=?,updated_at=?,finished_at=? "
                       "WHERE production_task_id=?", (status, output_sha256, now, now, task["production_task_id"]))
            db.execute("UPDATE production_attempts SET status=?,finished_at=? WHERE production_task_id=?",
                       (status, now, task["production_task_id"]))
            if not success:
                db.execute("UPDATE production_tasks SET status='Cancelled',updated_at=? "
                           "WHERE production_job_id=? AND status='Pending'", (now, job_id))
            db.execute("UPDATE production_jobs SET status=?,failure_code=?,lease_executor_id=NULL,"
                       "lease_token_digest=NULL,lease_expires_at=NULL,updated_at=? WHERE production_job_id=?",
                       ("NeedsHuman" if success else "Failed", "KEYFRAME_RESEARCH_REVIEW_REQUIRED"
                        if success else "KEYFRAME_RESEARCH_FAILED_STOP", now, job_id))
            return self._receipt(db, job_id)


    @staticmethod
    def _attempt(db, job_id, task):
        rows = db.execute("SELECT * FROM production_attempts WHERE production_job_id=? "
                          "AND production_task_id=?", (job_id, task["production_task_id"])).fetchall()
        if len(rows) != 1 or rows[0]["attempt_number"] != 1:
            raise ValueError("KEYFRAME_RECOVERY_ATTEMPT_SCOPE_INVALID")
        return rows[0]

    @staticmethod
    def _check_prompt_binding(db, task, attempt, prompt_id):
        # 01. A renderer ID belongs to exactly one attempt; never overwrite it.
        if (task["comfy_prompt_id"] not in (None, prompt_id)
                or attempt["comfy_prompt_id"] not in (None, prompt_id)
                or db.execute("SELECT 1 FROM production_attempts WHERE comfy_prompt_id=? "
                              "AND production_attempt_id<>?", (prompt_id, attempt["production_attempt_id"])).fetchone()
                or db.execute("SELECT 1 FROM production_tasks WHERE comfy_prompt_id=? "
                              "AND production_task_id<>?", (prompt_id, task["production_task_id"])).fetchone()):
            raise ValueError("KEYFRAME_RECOVERY_PROMPT_CONFLICT")

    def record_submission(self, job_id, task_id, executor_id, lease_token, prompt_id):
        # 02. Called only AFTER the local Submitted marker is durable. An expired
        #     lease cannot bind a new prompt. No task or attempt is created here.
        import re
        if not isinstance(prompt_id, str) or re.fullmatch(r"[A-Za-z0-9_.-]{1,120}", prompt_id) is None:
            raise ValueError("KEYFRAME_PROMPT_ID_INVALID")
        with self.database.transaction() as db:
            _, _, _, task = self._lease(db, job_id, task_id, executor_id, lease_token)
            attempt = self._attempt(db, job_id, task)
            if attempt["status"] != "Running" or attempt["executor_id"] != executor_id:
                raise ValueError("KEYFRAME_RECOVERY_ATTEMPT_SCOPE_INVALID")
            self._check_prompt_binding(db, task, attempt, prompt_id)
            db.execute("UPDATE production_tasks SET comfy_prompt_id=? WHERE production_task_id=?",
                       (prompt_id, task["production_task_id"]))
            db.execute("UPDATE production_attempts SET comfy_prompt_id=? WHERE production_attempt_id=?",
                       (prompt_id, attempt["production_attempt_id"]))
            return {"job_id": job_id, "task_id": task_id, "prompt_id": prompt_id}

    def _recovery_facts(self, db, job_id):
        row, plan, request, approval, tasks = self._load(db, job_id, approved=False)
        now = datetime.now(UTC)
        if request.waiting_draft is not None:
            raise ValueError("WAITING_DRAFT_RECOVERY_NOT_SUPPORTED")
        # 03. Recovery is collection only. It cannot take over a live lease or
        #     undo an Owner revocation, failed task, or unrelated GPU operation.
        if (row["status"] != "Rendering" or approval["status"] != "Approved"
                or not row["lease_token_digest"] or not row["lease_executor_id"]
                or not row["lease_expires_at"]
                or datetime.fromisoformat(row["lease_expires_at"]) > now
                or datetime.fromisoformat(approval["expires_at"]) > now):
            raise ValueError("KEYFRAME_RECOVERY_EXPIRED_ADMISSION_REQUIRED")
        running = [t for t in tasks if t["status"] == "Running"]
        if len(running) != 1 or running[0]["attempt_count"] != 1:
            raise ValueError("KEYFRAME_RECOVERY_ATTEMPT_SCOPE_INVALID")
        task = running[0]
        attempt = self._attempt(db, job_id, task)
        if (attempt["status"] != "Running" or attempt["executor_id"] != row["lease_executor_id"]
                or task["output_sha256"] is not None or task["finished_at"] is not None
                or attempt["finished_at"] is not None
                or any(t["status"] not in {"Pending", "Succeeded", "Running"} for t in tasks)
                or any(t["attempt_count"] != 0 or t["output_sha256"] is not None
                       for t in tasks if t["status"] == "Pending")):
            raise ValueError("KEYFRAME_RECOVERY_ATTEMPT_SCOPE_INVALID")
        proofs = db.execute("SELECT * FROM production_worker_challenges WHERE production_job_id=? "
                            "AND admitted_lease_token_digest=? AND consumed_at IS NOT NULL",
                            (job_id, row["lease_token_digest"])).fetchall()
        if len(proofs) != 1:
            raise ValueError("KEYFRAME_RECOVERY_SIGNED_ADMISSION_REQUIRED")
        proof = proofs[0]
        original = KeyframeResearchWitness.model_validate_json(proof["admitted_witness_json"])
        spec = request.tasks[task["order_index"] - 1]
        key = require_b_key_locked(db, original.worker_key_id, original.executor_id)
        if (proof["plan_digest"] != row["plan_digest"]
                or proof["executor_id"] != attempt["executor_id"]
                or proof["key_id"] != original.worker_key_id
                or original.production_job_id != job_id or original.task_id != task["shot_id"]
                or original.plan_digest != row["plan_digest"]
                or original.executor_id != attempt["executor_id"]
                or original.package_sha256 != request.package_sha256
                or original.task_digest != _digest(spec.model_dump(mode="json"))
                or _digest(original.model_dump(mode="json")) != proof["admitted_witness_sha256"]
                or len(original.references) != 1
                or original.references[0].production_task_id != task["production_task_id"]
                or original.references[0].approval_id != approval["approval_id"]
                or original.references[0].approval_request_digest != plan["approval_request_digest"]):
            raise ValueError("KEYFRAME_RECOVERY_SIGNED_ADMISSION_CHANGED")
        _verify_ed25519(key["public_key_hex"], original.signature, original.signed_payload())
        return row, plan, request, task, attempt, proof, original, spec, key

    def recovery_scope(self, job_id):
        # 04. Read-only public facts for the paired collection signer. No nonce,
        #     lease token, private key, original witness body or render authority.
        with self.database.transaction() as db:
            row, _, request, task, attempt, proof, original, spec, _ = self._recovery_facts(db, job_id)
            return {"job_id": job_id, "task_id": task["shot_id"],
                    "production_attempt_id": attempt["production_attempt_id"],
                    "plan_digest": row["plan_digest"], "package_sha256": request.package_sha256,
                    "task_digest": original.task_digest, "worker_key_id": original.worker_key_id,
                    "executor_id": original.executor_id, "admitted_witness_sha256": proof["admitted_witness_sha256"],
                    "task": spec.model_dump(mode="json"), "prompt_id": task["comfy_prompt_id"]}

    def _verify_recovery(self, db, job_id, evidence):
        facts = self._recovery_facts(db, job_id)
        row, _, request, task, attempt, proof, original, spec, key = facts
        if (evidence.production_job_id != job_id or evidence.task_id != task["shot_id"]
                or evidence.production_attempt_id != attempt["production_attempt_id"]
                or evidence.plan_digest != row["plan_digest"]
                or evidence.package_sha256 != request.package_sha256
                or evidence.task_digest != original.task_digest
                or evidence.workflow_sha256 != spec.workflow_sha256
                or evidence.worker_key_id != original.worker_key_id
                or evidence.executor_id != original.executor_id
                or evidence.admitted_witness_sha256 != proof["admitted_witness_sha256"]
                or any(getattr(evidence, name) == "0" * 64 for name in
                       ("worker_executable_sha256", "journal_sha256", "png_sha256",
                        "embedded_prompt_digest", "history_sha256"))):
            raise ValueError("KEYFRAME_RECOVERY_EVIDENCE_SCOPE_MISMATCH")
        self._check_prompt_binding(db, task, attempt, evidence.prompt_id)
        # 05. Legacy evidence is explicit, not a way to bypass a newly bound
        #     submission's required complete history after this upgrade.
        if evidence.history_kind == "legacy_status_outputs" and (
                task["comfy_prompt_id"] is not None or attempt["comfy_prompt_id"] is not None):
            raise ValueError("KEYFRAME_RECOVERY_COMPLETE_HISTORY_REQUIRED")
        _verify_ed25519(key["public_key_hex"], evidence.signature, evidence.signed_payload())
        return facts

    @staticmethod
    def _recovery_scope(evidence):
        body = evidence.model_dump(mode="json")
        return {"action": "recover_existing_png_no_gpu", "artifact_count": 1,
                "target": evidence.task_id + ":" + evidence.history_kind,
                "task_ids": evidence.task_id, "package_digest": evidence.package_sha256,
                "production_job_id": evidence.production_job_id,
                "production_attempt_id": evidence.production_attempt_id,
                "byte_provenance": ("OWNER_REVIEW_LEGACY_HISTORY_INCOMPLETE"
                                    if evidence.history_kind == "legacy_status_outputs"
                                    else "OWNER_REVIEW_COMPLETE_HISTORY"),
                "evidence_sha256": _digest(body), "evidence": body}

    @staticmethod
    def _recovery_proposal(approval):
        return {"recovery_approval_id": approval["approval_id"],
                "recovery_request_digest": ApprovalService._request_digest(approval),
                "approval_status": approval["status"], "approval_expires_at": approval["expires_at"]}

    def request_recovery(self, job_id, evidence: KeyframeRecoveryEvidence):
        with self.database.transaction() as db:
            self._verify_recovery(db, job_id, evidence)
            scope = self._recovery_scope(evidence)
            # 06. Existing resource approvals are the immutable proposal ledger.
            #     Exact replays are safe; conflicting evidence never mints a grant.
            existing = db.execute("SELECT * FROM approvals WHERE approval_type=? "
                                  "AND json_extract(scope_json, '$.production_attempt_id')=?",
                                  (RECOVERY_APPROVAL_TYPE, evidence.production_attempt_id)).fetchall()
            if existing:
                if len(existing) != 1 or json.loads(existing[0]["scope_json"]) != scope:
                    raise ValueError("KEYFRAME_RECOVERY_PROPOSAL_CONFLICT")
                return self._recovery_proposal(existing[0])
            now = datetime.now(UTC)
            grant = self.approvals.request_resource_in_transaction(
                db, approval_type=RECOVERY_APPROVAL_TYPE, scope=scope,
                requested_by="keyframe-result-recovery", requested_at=now,
                expires_at=now + timedelta(hours=1))
            approval = db.execute("SELECT * FROM approvals WHERE approval_id=?", (grant.approval_id,)).fetchone()
            return self._recovery_proposal(approval)

    def complete_recovery(self, job_id, evidence: KeyframeRecoveryEvidence, approval_id, request_digest):
        with self.database.transaction() as db:
            row, plan, _, _, tasks = self._load(db, job_id, approved=False)
            scope = self._recovery_scope(evidence)
            approval = db.execute("SELECT * FROM approvals WHERE approval_id=?", (approval_id,)).fetchone()
            if (evidence.production_job_id != job_id or approval is None
                    or approval["approval_type"] != RECOVERY_APPROVAL_TYPE
                    or approval["status"] != "Approved" or approval["resolved_by"] != "owner"
                    or json.loads(approval["scope_json"]) != scope
                    or not hmac.compare_digest(ApprovalService._request_digest(approval), request_digest)):
                raise ValueError("KEYFRAME_RECOVERY_OWNER_APPROVAL_REQUIRED")
            # 07. A lost completion response may be replayed after expiry only
            #     against the exact already committed evidence and attempt.
            previous = next((r for r in plan.get("recovery_receipts", [])
                             if r["task_id"] == evidence.task_id), None)
            if previous is not None:
                task = next(t for t in tasks if t["shot_id"] == evidence.task_id)
                attempt = self._attempt(db, job_id, task)
                if (previous["approval_id"] != approval_id
                        or previous["evidence_sha256"] != scope["evidence_sha256"]
                        or previous["approval_request_digest"] != request_digest
                        or task["status"] != "Succeeded" or task["output_sha256"] != evidence.png_sha256
                        or task["comfy_prompt_id"] != evidence.prompt_id
                        or attempt["production_attempt_id"] != evidence.production_attempt_id
                        or attempt["status"] != "Succeeded" or attempt["comfy_prompt_id"] != evidence.prompt_id):
                    raise ValueError("KEYFRAME_RECOVERY_RESULT_CONFLICT")
                return self._receipt(db, job_id)
            now = datetime.now(UTC)
            if datetime.fromisoformat(approval["expires_at"]) <= now:
                raise ValueError("KEYFRAME_RECOVERY_OWNER_APPROVAL_REQUIRED")
            row, plan, request, task, attempt, _, _, _, _ = self._verify_recovery(db, job_id, evidence)
            stamp = now.isoformat()
            provenance = ("OWNER_ACCEPTED_LEGACY_EVIDENCE" if evidence.history_kind == "legacy_status_outputs"
                          else "OWNER_ACCEPTED_COMPLETE_HISTORY")
            record = {"task_id": evidence.task_id, "production_attempt_id": evidence.production_attempt_id,
                      "approval_id": approval_id, "approval_request_digest": request_digest,
                      "evidence_sha256": scope["evidence_sha256"], "provenance": provenance,
                      "prior_plan_digest": row["plan_digest"], "settled_at": stamp}
            new_plan = {**plan, "recovery_receipts": [*plan.get("recovery_receipts", []), record]}
            # 08. Core commits evidence lineage, same attempt and output together.
            #     No lease rotation, new attempt, GPU request or production asset.
            db.execute("UPDATE production_tasks SET status='Succeeded',comfy_prompt_id=?,"
                       "output_sha256=?,output_bytes=?,output_mime_type='image/png',output_width=?,"
                       "output_height=?,output_relpath=?,updated_at=?,finished_at=? WHERE production_task_id=?",
                       (evidence.prompt_id, evidence.png_sha256, evidence.png_bytes, evidence.width, evidence.height,
                        f"research/keyframes/{request.package_sha256}/{evidence.task_id}.png",
                        stamp, stamp, task["production_task_id"]))
            db.execute("UPDATE production_attempts SET status='Succeeded',comfy_prompt_id=?,finished_at=? "
                       "WHERE production_attempt_id=?", (evidence.prompt_id, stamp, attempt["production_attempt_id"]))
            db.execute("UPDATE production_jobs SET status='NeedsHuman',failure_code='KEYFRAME_RESEARCH_REVIEW_REQUIRED',"
                       "plan_json=?,plan_digest=?,lease_executor_id=NULL,lease_token_digest=NULL,lease_expires_at=NULL,"
                       "updated_at=? WHERE production_job_id=?", (_json(new_plan), _digest(new_plan), stamp, job_id))
            return self._receipt(db, job_id)

    def request_continuation(self, job_id, request_digest, plan_digest):
        # 09. This is not unused-grant renewal. A distinct explicit request is
        #     permitted only after a verified recovery, with completed prefix and
        #     exactly the remaining never-admitted tasks. It creates Pending only.
        with self.database.transaction() as db:
            row, plan, request, approval, tasks = self._load(db, job_id, approved=False)
            now = datetime.now(UTC)
            if (request.waiting_draft is not None or row["plan_digest"] != plan_digest
                    or ApprovalService._request_digest(approval) != request_digest
                    or approval["status"] != "Approved"
                    or datetime.fromisoformat(approval["expires_at"]) > now
                    or row["status"] != "NeedsHuman"
                    or row["failure_code"] != "KEYFRAME_RESEARCH_REVIEW_REQUIRED"
                    or not plan.get("recovery_receipts")
                    or any(row[k] is not None for k in ("lease_executor_id", "lease_token_digest", "lease_expires_at"))):
                raise ValueError("KEYFRAME_CONTINUATION_NOT_ELIGIBLE")
            done = [t for t in tasks if t["status"] == "Succeeded"]
            remaining = [t for t in tasks if t["status"] == "Pending"]
            if (not done or not remaining or list(tasks) != done + remaining
                    or any(t["attempt_count"] != 1 or not t["output_sha256"] for t in done)
                    or any(t["attempt_count"] != 0 or t["output_sha256"] is not None
                           or t["comfy_prompt_id"] is not None for t in remaining)
                    or db.execute("SELECT count(*) FROM production_attempts WHERE production_job_id=?",
                                  (job_id,)).fetchone()[0] != len(done)):
                raise ValueError("KEYFRAME_CONTINUATION_ATTEMPT_SCOPE_INVALID")
            proofs = db.execute("SELECT * FROM production_worker_challenges WHERE production_job_id=?",
                                (job_id,)).fetchall()
            admitted = {}
            for proof in proofs:
                if proof["consumed_at"] is None:
                    if (datetime.fromisoformat(proof["expires_at"]) > now
                            or any(proof[k] is not None for k in ("admitted_lease_token_digest",
                                                                 "admitted_witness_sha256", "admitted_witness_json"))):
                        raise ValueError("KEYFRAME_CONTINUATION_ADMISSION_UNCERTAIN")
                    continue
                original = KeyframeResearchWitness.model_validate_json(proof["admitted_witness_json"])
                key = require_b_key_locked(db, original.worker_key_id, original.executor_id)
                if (not proof["admitted_lease_token_digest"] or original.task_id in admitted
                        or original.production_job_id != job_id or original.package_sha256 != request.package_sha256
                        or original.plan_digest != proof["plan_digest"] or original.executor_id != proof["executor_id"]
                        or original.worker_key_id != proof["key_id"]
                        or _digest(original.model_dump(mode="json")) != proof["admitted_witness_sha256"]):
                    raise ValueError("KEYFRAME_CONTINUATION_ADMISSION_UNCERTAIN")
                _verify_ed25519(key["public_key_hex"], original.signature, original.signed_payload())
                admitted[original.task_id] = original
            if set(admitted) != {t["shot_id"] for t in done}:
                raise ValueError("KEYFRAME_CONTINUATION_ADMISSION_UNCERTAIN")
            for task in done:
                attempt = self._attempt(db, job_id, task)
                original = admitted[task["shot_id"]]
                if (attempt["status"] != "Succeeded" or attempt["executor_id"] != original.executor_id
                        or original.task_digest != _digest(json.loads(task["task_plan_json"]))):
                    raise ValueError("KEYFRAME_CONTINUATION_ATTEMPT_SCOPE_INVALID")
            ids = [t["shot_id"] for t in remaining]
            grant = self.approvals.request_resource_in_transaction(
                db, approval_type=APPROVAL_TYPE, scope=self._scope(request, ids),
                requested_by="keyframe-research-continuation", requested_at=now,
                expires_at=now + timedelta(seconds=request.expires_seconds))
            fresh = db.execute("SELECT * FROM approvals WHERE approval_id=?", (grant.approval_id,)).fetchone()
            lineage = [*plan.get("reauthorization_history", []),
                       {"approval_id": plan["approval_id"], "approval_request_digest": plan["approval_request_digest"],
                        "plan_digest": row["plan_digest"], "execution_task_ids": plan.get("execution_task_ids"),
                        "recovery_receipt_count": len(plan["recovery_receipts"])}]
            new_plan = {**plan, "approval_id": grant.approval_id,
                        "approval_request_digest": ApprovalService._request_digest(fresh),
                        "execution_task_ids": ids, "reauthorization_history": lineage}
            db.execute("UPDATE production_jobs SET plan_json=?,plan_digest=?,updated_at=? WHERE production_job_id=?",
                       (_json(new_plan), _digest(new_plan), now.isoformat(), job_id))
            return self._receipt(db, job_id)

    def revoke(self, job_id, request_digest, reason):
        if not reason.strip() or len(reason) > 500:
            raise ValueError("KEYFRAME_REVOCATION_REASON_REQUIRED")
        with self.database.transaction() as db:
            _, _, _, approval, _ = self._load(db, job_id, approved=False)
            if not hmac.compare_digest(ApprovalService._request_digest(approval), request_digest):
                raise ValueError("KEYFRAME_APPROVAL_DIGEST_MISMATCH")
            now = datetime.now(UTC).isoformat()
            db.execute("UPDATE approvals SET status='Revoked',resolved_by='owner',resolved_at=?,"
                       "decision_reason=? WHERE approval_id=?", (now, reason, approval["approval_id"]))
            db.execute("UPDATE production_jobs SET status='Cancelled',failure_code='KEYFRAME_REVOKED',"
                       "updated_at=? WHERE production_job_id=?", (now, job_id))
            return self._receipt(db, job_id)
