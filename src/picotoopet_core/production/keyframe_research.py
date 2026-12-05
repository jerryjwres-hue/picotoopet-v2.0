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
from picotoopet_core.production.operator_trusted_host import require_b_key_locked
from picotoopet_core.production.versioned_plan import WorkerWitnessV11
from picotoopet_core.security.worker_pairing import PairedWorkerTrust, _verify_ed25519

PROFILE = "research.keyframe.v1"
PLAN_SCHEMA = "research.keyframe.plan.v1"
APPROVAL_TYPE = "production.keyframe_research.v1"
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
    # This pilot intentionally has one approved C8B identity reference, no scene/prop.
    assets: tuple[FrozenResearchAsset, ...] = Field(min_length=1, max_length=1)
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

    @model_validator(mode="after")
    def unique_tasks(self):
        if len({t.task_id for t in self.tasks}) != len(self.tasks):
            raise ValueError("KEYFRAME_DUPLICATE_TASK")
        return self


class KeyframeResearchWitness(WorkerWitnessV11):
    schema_version: Literal["research.keyframe.worker_witness.v1"] = (
        "research.keyframe.worker_witness.v1"
    )
    task_id: Name
    task_digest: Sha
    package_sha256: Sha

    def signed_payload(self) -> bytes:
        return (b"picotoopet.research.keyframe.worker_witness.v1\n"
                + _json(self.model_dump(mode="json", exclude={"signature"})).encode())


class KeyframeResearchService:
    def __init__(self, database, approvals):
        self.database, self.approvals = database, approvals

    @staticmethod
    def _scope(request):
        return {"action": "gen.keyframe", "package_digest": request.package_sha256,
                "experiment_id": request.experiment_id, "artifact_count": len(request.tasks),
                "task_ids": ",".join(t.task_id for t in request.tasks),
                "byte_provenance": "PAIRED_PRIVATE_HOST_MEASUREMENTS_REQUIRED",
                "request": request.model_dump(mode="json")}

    def register(self, request: KeyframeResearchRequest) -> dict:
        now = datetime.now(UTC)
        with self.database.transaction() as db:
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
                or json.loads(approval["scope_json"]) != self._scope(request)
                or ApprovalService._request_digest(approval) != plan["approval_request_digest"]
                or row["creative_package_id"] != "research-experiment:" + request.experiment_id
                or row["creative_package_digest"] != request.package_sha256
                or row["project_key"] != "research:" + request.experiment_id):
            raise ValueError("KEYFRAME_APPROVAL_SCOPE_CHANGED")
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
        return {"job_id": job_id, "approval_id": approval["approval_id"],
                "request_digest": ApprovalService._request_digest(approval),
                "plan_digest": row["plan_digest"], "package_sha256": request.package_sha256,
                "status": row["status"], "approval_status": approval["status"],
                "approval_expires_at": approval["expires_at"],
                "approval_expired": datetime.fromisoformat(approval["expires_at"]) <= now,
                "reauthorization_eligible": self._reauthorization_eligible(db, row, approval, tasks, now),
                "tasks": [{"task_id": t["shot_id"], "status": t["status"],
                           "attempt_count": t["attempt_count"]} for t in tasks]}

    def get(self, job_id):
        with self.database.transaction() as db:
            return self._receipt(db, job_id)

    def _next(self, db, job_id):
        if db.execute("SELECT 1 FROM production_jobs WHERE production_job_id<>? "
                      "AND (status='Rendering' OR lease_token_digest IS NOT NULL) LIMIT 1",
                      (job_id,)).fetchone():
            raise ValueError("KEYFRAME_OTHER_GPU_TASK_UNFINISHED")
        facts = self._load(db, job_id)
        row, _, request, _, tasks = facts
        if row["lease_token_digest"] is not None or any(t["status"] not in {"Pending", "Succeeded"} for t in tasks):
            raise ValueError("KEYFRAME_PRIOR_ATTEMPT_UNCERTAIN")
        for task, spec in zip(tasks, request.tasks, strict=True):
            if task["status"] == "Pending":
                if task["attempt_count"] != 0:
                    raise ValueError("KEYFRAME_ATTEMPT_ALREADY_CONSUMED")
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
            if pair is None or pair[0]["status"] not in {"Pending", "Running"}:
                raise ValueError("KEYFRAME_TASK_NOT_EXECUTABLE")
            task, spec = pair
            return {"job_id": job_id, "task_id": task_id, "plan_digest": plan_digest,
                    "package_sha256": request.package_sha256,
                    "production_task_id": task["production_task_id"],
                    "approval_id": approval["approval_id"],
                    "approval_request_digest": plan["approval_request_digest"],
                    "task": spec.model_dump(mode="json"),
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
            _, _, _, task = self._lease(db, job_id, task_id, executor_id, lease_token)
            if success and (not isinstance(output_sha256, str) or len(output_sha256) != 64
                            or any(c not in "0123456789abcdef" for c in output_sha256)):
                raise ValueError("KEYFRAME_OUTPUT_HASH_REQUIRED")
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
