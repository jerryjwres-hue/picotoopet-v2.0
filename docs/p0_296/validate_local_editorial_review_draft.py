"""Design experiment only: not wired to Mac Core, WPF, Worker or release manifests.

Validate a sanitized projection against a separately measured witness. The witness
is local ephemeral integrity evidence, never a Mac Core authority declaration.
The future WPF reader must construct it under file leases (see contract note).
"""
from pathlib import Path
import json
from jsonschema import Draft202012Validator

SCHEMA=json.loads(Path(__file__).with_name("LOCAL_EDITORIAL_REVIEW_DRAFT.schema.json").read_text("utf8"))
Draft202012Validator.check_schema(SCHEMA)
validator=Draft202012Validator(SCHEMA)

def validate_projection(projection, witness):
    validator.validate(projection)
    media=projection["media"]
    if media != witness["media_facts"]:
        raise ValueError("SELECTED_MEDIA_IDENTITY_OR_FACTS_MISMATCH")
    timeline=projection["timeline"]
    if timeline is not None:
        shots=timeline["shots"]
        last=0
        ids=set()
        for row in shots:
            if (row["shot_id"].casefold() in ids or row["start_frame"]!=last
                    or row["end_frame"]<=row["start_frame"]):
                raise ValueError("EDITORIAL_TIMELINE_INVALID")
            ids.add(row["shot_id"].casefold())
            last=row["end_frame"]
        if last!=media["frame_count"]:
            raise ValueError("EDITORIAL_TIMELINE_LENGTH_MISMATCH")
        checks=[(s["shot_id"],s["start_frame"],s["end_frame"],s["source_sha256"],s["source_bytes"]) for s in shots]
        if checks!=witness["shot_evidence"]:
            raise ValueError("SOURCE_SELECTION_MISMATCH")
        for field in ("native_geometry","assembly_receipt_sha256","preview_receipt_sha256","subtitle_sha256","source_audio_sha256","declared_pcm_sha256"):
            if timeline[field]!=witness[field]:
                raise ValueError("TIMELINE_RECEIPT_MISMATCH")
    compat=projection["compatibility"]
    if compat is not None:
        if compat["source_sha256"]!=media["sha256"] or compat["report_sha256"]!=witness.get("compatibility_report_sha256"):
            raise ValueError("COMPATIBILITY_REPORT_SOURCE_MISMATCH")
        if compat != witness.get("compatibility"):
            raise ValueError("COMPATIBILITY_REPORT_FIELDS_MISMATCH")
    if projection["user_feedback"]!="NOT_VERIFIED" and projection["user_feedback"]!=witness.get("user_feedback"):
        raise ValueError("LOCAL_FEEDBACK_SOURCE_MISMATCH")
    return projection
