"""Interpret a sealed pre-execution Goal recovery without rewriting source lineage."""

from __future__ import annotations

import hashlib
import json
from typing import Any


def _digest(value: object) -> str:
    return hashlib.sha256(json.dumps(
        value, ensure_ascii=False, sort_keys=True, separators=(",", ":")
    ).encode("utf-8")).hexdigest()


def verified_owner_recovery(
    constraints: dict[str, Any], *, goal_id: str | None = None,
    creative_job_id: str | None = None, source_set_digest: str | None = None,
    objective_digest: str | None = None,
) -> dict[str, Any] | None:
    """Verify the supplement against the original constraints and durable identities."""
    if "owner_subject_recovery" not in constraints:
        return None
    record = constraints["owner_subject_recovery"]
    if not isinstance(record, dict):
        raise ValueError("OWNER_SUBJECT_RECOVERY_INVALID")
    original = {key: value for key, value in constraints.items()
                if key not in {"owner_subject_key", "owner_subject_recovery"}}
    if (
        record.get("schema") != "owner_subject_recovery.v1"
        or record.get("subject_key") != constraints.get("owner_subject_key")
        or not isinstance(record.get("subject_key"), str)
        or not record["subject_key"].startswith("pet:")
        or "storypack_binding" in original
        or record.get("constraints_digest") != _digest(original)
        or record.get("recovery_digest") != _digest({
            key: value for key, value in record.items() if key != "recovery_digest"
        })
    ):
        raise ValueError("OWNER_SUBJECT_RECOVERY_INVALID")
    for key, expected in (
        ("goal_id", goal_id), ("creative_job_id", creative_job_id),
        ("source_set_digest", source_set_digest), ("objective_digest", objective_digest),
    ):
        if expected is not None and record.get(key) != expected:
            raise ValueError("OWNER_SUBJECT_RECOVERY_LINEAGE_MISMATCH")
    return record


def original_goal_constraints(constraints: dict[str, Any], *, goal_id: str) -> dict[str, Any]:
    """Use the original Goal request on source-stage or creation replay."""
    if verified_owner_recovery(constraints, goal_id=goal_id) is None:
        return constraints
    return {key: value for key, value in constraints.items()
            if key not in {"owner_subject_key", "owner_subject_recovery"}}
