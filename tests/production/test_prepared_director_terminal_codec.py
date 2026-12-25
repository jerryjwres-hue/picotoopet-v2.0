"""Synthetic terminal proof vectors only; no real journal/history, media or settlement."""

from __future__ import annotations

import importlib
import json
from copy import deepcopy

import pytest
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from pydantic import ValidationError
from test_prepared_director_availability import NOW, PUBLIC_KEY, PUBLIC_SEED
from test_prepared_director_claim_codec import sha
from test_prepared_director_reservation import receipt_digest
from test_prepared_director_reservation_codec import (
    RESERVATION_NOW,
    RUN_ID,
    signed_reservation,
    unsigned_reservation,
)
from test_prepared_director_reservation_codec import SCHEMA as RESERVATION_SCHEMA
from test_prepared_project_models import raw

SCHEMA = "picotoopet.prepared-director-terminal-witness/1"
TERMINAL_NOW = NOW + 130_000
RESERVATION_ID = "30000000-0000-4000-8000-000000000004"
RESERVATION_SHA = "0c0196f7f01b80c828b0286fa8efc3cfab60834aac07b5914a0824b475fb5e89"
SUCCESS_SHA = "f0b32b4eda9c09ccbb53e7ca2944a3e5657295324036cc37dae9b8007755814e"
SUCCESS_SIGNATURE = (
    "76cdb13c33e259b0f137af63ddb30aca5aa3838ca38c959ebe5c6b8719797e5a04"
    "ec46203e2cf7f9cf592580ac0194e9565a22297b9c84130a820687fdebbd08"
)
SUCCESS_SIGNED_SHA = "7c9ad709216d8380842845509e431964cafd910a0e379512cca3cfb3d0449147"
FAILURE_SHA = "212888ca2a0cf13c378dcbb371eb580e2d188e58f0e747133b65aba392ddece7"
FAILURE_SIGNATURE = (
    "9802e53e9f4a4b1da94ab1547f48b045aa526922b4582fdd64c3211e2a187b02b"
    "9a9594338daccbeeebb9b10ceb54096f8c3d0611ef0047fd67bb2c11ea5f402"
)
FAILURE_SIGNED_SHA = "019bcd997acb3c0486b183c65037327b4c6fef179c958e5def7bc8639b82d4d6"


def codec():
    name = "picotoopet_core.production.prepared_director_terminal_codec"
    try:
        return importlib.import_module(name)
    except ModuleNotFoundError as error:
        if error.name != name:
            raise
        pytest.fail("PREPARED_DIRECTOR_TERMINAL_CODEC_RED: distinct terminal codec absent")


def unsigned_terminal(outcome="succeeded"):
    r = unsigned_reservation()
    scope = {key: val for key, val in r.items()
             if key not in ("schema", "nonce", "expires_unix_ms")}
    reservation = {
        **scope, "reservation_id": RESERVATION_ID,
        "reservation_witness_sha256": sha(raw(signed_reservation(r))),
        "reserved_at_unix_ms": RESERVATION_NOW, "reservation_expires_unix_ms": NOW + 120_000,
    }
    terminal = {
        **scope, "schema": SCHEMA, "expires_unix_ms": TERMINAL_NOW + 10_000,
        "reservation_id": RESERVATION_ID,
        "reservation_witness_sha256": reservation["reservation_witness_sha256"],
        "reservation_receipt_sha256": receipt_digest(reservation),
        "prompt_id": r["run_id"], "submitted_journal_sha256": "a" * 64,
        "history_sha256": "b" * 64,
    }
    if outcome == "succeeded":
        return {
            **terminal, "nonce": "9" * 64, "outcome": outcome, "output_sha256": "c" * 64,
            "output_bytes": 123456, "output_width": 576, "output_height": 1024,
            "output_frames": 49, "output_fps": 24, "output_mime_type": "video/mp4",
            "media_probe_sha256": "d" * 64,
        }
    assert outcome == "known_failure"
    return {**terminal, "nonce": "e" * 64, "outcome": outcome,
            "failure_code": "COMFY_EXECUTION_FAILED"}


def signed_terminal(value=None, *, domain=SCHEMA):
    item = deepcopy(value if value is not None else unsigned_terminal())
    payload = (domain + "\n").encode("ascii") + raw(item)
    item["signature"] = Ed25519PrivateKey.from_private_bytes(PUBLIC_SEED).sign(payload).hex()
    return item


def verify(value=None, expected=None, *, public=PUBLIC_KEY, now=TERMINAL_NOW):
    return codec().verify_terminal_witness(
        raw(value if value is not None else signed_terminal()),
        raw(expected if expected is not None else unsigned_terminal()), public, now,
    )


def test_actual_shared_terminal_success_and_known_failure_distinct_history_only_proof():
    module = codec()
    expectations = (
        ("succeeded", 2794, SUCCESS_SHA, SUCCESS_SIGNATURE, SUCCESS_SIGNED_SHA),
        ("known_failure", 2539, FAILURE_SHA, FAILURE_SIGNATURE, FAILURE_SIGNED_SHA),
    )
    for outcome, length, digest, signature, signed_sha in expectations:
        expected = unsigned_terminal(outcome)
        assert expected["reservation_receipt_sha256"] == RESERVATION_SHA
        assert TERMINAL_NOW > NOW + 120_000  # historical, not a renewed lease
        payload = module.encode_unsigned_terminal_payload(raw(expected))
        assert payload.startswith((SCHEMA + "\n").encode("ascii"))
        assert len(payload) == length and sha(payload) == digest
        signed = signed_terminal(expected)
        assert signed["signature"] == signature and sha(raw(signed)) == signed_sha
        assert module.encode_signed_terminal_payload(raw(signed)) == payload
        actual = verify(signed, expected)
        assert actual.reservation_id == RESERVATION_ID
        assert actual.prompt_id == actual.run_id == RUN_ID
        assert actual.outcome == outcome and actual.signature == signature
        with pytest.raises(ValidationError):
            actual.prompt_id = RESERVATION_ID
        assert module.verify_terminal_witness(
            json.dumps(dict(reversed(list(signed.items()))), indent=2).encode(),
            json.dumps(dict(reversed(list(expected.items()))), indent=1).encode(),
            PUBLIC_KEY, TERMINAL_NOW,
        ).signature == signature
    with pytest.raises(ValueError):
        verify(signed_terminal(domain=RESERVATION_SCHEMA))
    with pytest.raises(ValueError):
        module.encode_signed_terminal_payload(raw(signed_reservation()))


@pytest.mark.parametrize("field,new", [
    ("nonce", "f" * 64), ("approval_scope_sha256", "f" * 64),
    ("capability_id", "40000000-0000-4000-8000-000000000001"),
    ("revision_digest", "f" * 64), ("claim_witness_sha256", "f" * 64),
    ("lease_receipt_sha256", "f" * 64), ("lease_token_sha256", "f" * 64),
    ("reservation_receipt_sha256", "f" * 64), ("reservation_witness_sha256", "f" * 64),
    ("reservation_id", "40000000-0000-4000-8000-000000000002"),
    ("submitted_journal_sha256", "f" * 64), ("history_sha256", "f" * 64),
    ("graph_sha256", "f" * 64), ("recipe_sha256", "f" * 64),
    ("output_sha256", "f" * 64), ("media_probe_sha256", "f" * 64), ("output_bytes", 99999),
])
def test_valid_resigned_terminal_cannot_replace_independently_expected_evidence(field, new):
    original = unsigned_terminal()
    changed = dict(original, **{field: new})
    alternate = signed_terminal(changed)
    with pytest.raises(ValueError):
        verify(alternate, original)
    assert verify(alternate, changed).signature == alternate["signature"]


def test_independently_expected_run_and_outcome_are_not_replaced_by_valid_signature():
    original = unsigned_terminal()
    run = "40000000-0000-4000-8000-000000000003"
    changed = dict(original, run_id=run, prompt_id=run)
    alternate = signed_terminal(changed)
    with pytest.raises(ValueError):
        verify(alternate, original)
    with pytest.raises(ValueError):
        verify(signed_terminal(unsigned_terminal("known_failure")), original)


@pytest.mark.parametrize("changes", [
    {"schema": RESERVATION_SCHEMA}, {"outcome": "unknown"}, {"outcome": "interrupted"},
    {"outcome": "pending"}, {"lease_token": "8" * 64}, {"history": {}}, {"path": "local.mp4"},
    {"can_post": True}, {"failure_code": "COMFY_EXECUTION_FAILED"},
    {"output_width": 1080}, {"output_height": 1920}, {"output_frames": 50},
    {"output_fps": 30}, {"output_mime_type": "video/webm"},
    {"output_bytes": 0}, {"output_bytes": 134217728}, {"output_bytes": True},
    {"output_bytes": 123456.0}, {"output_bytes": "123456"},
    {"output_width": 576.0}, {"output_height": "1024"}, {"output_fps": 24.0},
    {"output_frames": True}, {"frames": 97},
    {"shot_attempt": 2}, {"shot_attempt": True},
    {"prompt_id": "40000000-0000-4000-8000-000000000003"},
    {"reservation_id": RUN_ID}, {"reservation_id": "00000000-0000-0000-0000-000000000000"},
    {"submitted_journal_sha256": "0" * 64}, {"history_sha256": "F" * 64},
    {"media_probe_sha256": "0" * 64}, {"output_sha256": "f" * 64 + "\n"},
    {"expires_unix_ms": True}, {"expires_unix_ms": 0}, {"receipt_issued": True},
])
def test_success_closed_profile_required_fields_and_strict_types(changes):
    item = dict(unsigned_terminal(), **changes)
    with pytest.raises(ValueError):
        codec().encode_unsigned_terminal_payload(raw(item))
    with pytest.raises(ValueError):
        codec().parse_terminal_witness(raw(signed_terminal(item)))


@pytest.mark.parametrize("changes", [
    {"failure_code": "UNKNOWN"}, {"failure_code": "COMFY_EXECUTION_INTERRUPTED"},
    {"failure_code": "TIMEOUT"}, {"output_sha256": "f" * 64},
    {"media_probe_sha256": "f" * 64}, {"output_bytes": 1}, {"output_frames": 49},
    {"error_message": "private traceback must not be exported"}, {"outcome": "succeeded"},
])
def test_known_failure_excludes_output_probe_and_uncertain_history(changes):
    bad = dict(unsigned_terminal("known_failure"), **changes)
    with pytest.raises(ValueError):
        codec().encode_unsigned_terminal_payload(raw(bad))


def test_required_fields_raw_duplicate_bounds_and_key_freshness():
    value = unsigned_terminal()
    signed = signed_terminal(value)
    for removed in ("submitted_journal_sha256", "history_sha256", "media_probe_sha256",
                    "output_sha256", "output_frames", "prompt_id"):
        changed = dict(value)
        del changed[removed]
        with pytest.raises(ValueError):
            codec().encode_unsigned_terminal_payload(raw(changed))
    failure = unsigned_terminal("known_failure")
    del failure["failure_code"]
    with pytest.raises(ValueError):
        codec().encode_unsigned_terminal_payload(raw(failure))
    encoded = raw(value)
    for bad in (
        encoded.replace(b'"outcome":', b'"outcome":"known_failure","outcome":', 1),
        encoded.replace(b'"output_bytes":123456', b'"output_bytes":123456e0'),
        encoded + b" " * (64 << 10), b"[]", b"\xff",
    ):
        assert bad != encoded
        with pytest.raises(ValueError):
            codec().encode_unsigned_terminal_payload(bad)
    encoded = raw(signed)
    with pytest.raises(ValueError):
        codec().parse_terminal_witness(
            encoded.replace(b'"signature":', b'"signature":"bad","signature":', 1)
        )
    assert verify(signed, value, now=value["expires_unix_ms"]-30_000).signature == SUCCESS_SIGNATURE
    for now in (value["expires_unix_ms"]-30_001, value["expires_unix_ms"], True, 0):
        with pytest.raises(ValueError):
            verify(signed, value, now=now)
    for key in (b"\x01" * 32, PUBLIC_KEY[:31]):
        with pytest.raises(ValueError):
            verify(signed, value, public=key)


@pytest.mark.parametrize("frames", [49, 65, 97, 121])
@pytest.mark.parametrize("n_bytes", [1, 134217727])
def test_all_closed_matching_frame_and_byte_boundaries(frames, n_bytes):
    expected = dict(unsigned_terminal(), frames=frames, output_frames=frames, output_bytes=n_bytes)
    signed = signed_terminal(expected)
    result = verify(signed, expected)
    assert result.output_frames == result.frames == frames and result.output_bytes == n_bytes


@pytest.mark.parametrize("changes", [
    {"failure_code": "UNKNOWN"}, {"failure_code": "COMFY_EXECUTION_INTERRUPTED"},
    {"output_sha256": "f" * 64}, {"media_probe_sha256": "f" * 64},
    {"output_frames": 49}, {"outcome": "succeeded"},
])
def test_signed_failure_variant_also_rejects_ambiguous_or_success_fields(changes):
    bad = dict(unsigned_terminal("known_failure"), **changes)
    with pytest.raises(ValueError):
        codec().parse_terminal_witness(raw(signed_terminal(bad)))
