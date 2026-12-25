"""Synthetic shared active-heartbeat/expired-lease recovery proof; no live renewal."""

from __future__ import annotations

import importlib
from copy import deepcopy

import pytest
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from pydantic import ValidationError
from test_prepared_director_availability import NOW, PUBLIC_KEY, PUBLIC_SEED
from test_prepared_director_claim_codec import sha, signed_claim, unsigned_claim
from test_prepared_director_reservation_codec import (
    LEASE_ID,
    LEASE_SHA,
    PROJECT_ATTEMPT_ID,
    TOKEN_SHA,
)
from test_prepared_director_terminal import terminal_receipt_sha
from test_prepared_director_terminal_codec import TERMINAL_NOW, signed_terminal, unsigned_terminal
from test_prepared_project_models import raw

SCHEMA = "picotoopet.prepared-director-project-lease-continuation/1"
HEARTBEAT_NOW = NOW + 60_000
RECOVERY_NOW = NOW + 190_000
HEARTBEAT_PAYLOAD_SHA = "c809cca31af46226ccb06ffad12db912d650bdc69f06830ed70be2559d429486"
HEARTBEAT_SIGNATURE = (
    "88911a0f3cec482b414bac0031896e108bc71f6aeb4593213e77bc5ea2308cea"
    "f7d90660edaafe1196b6d1249c21020c34ad2fc41ee518a0e4a88d97c9a16601"
)
HEARTBEAT_SIGNED_SHA = "75aaa531c736214f16dc2f06b19277d35edf4d7a225b77c8764c87b9a6a65624"
HEARTBEAT_RECEIPT_SHA = "1887b8c11b2a77c50f426c51249acb31f12855a3393daea7b6beb9f4ead3ef61"
TERMINAL_RECEIPT_SHA = "cc3eeb3a6e74180c1a95eb423493e6e21ec788cf2ef7a604ac55dbd6f7c3549b"
RECOVERY_PAYLOAD_SHA = "3dd3f28cb33ef2a44e97fc03282217eee6aeb952c742bf6c919324cecaa189f4"
RECOVERY_SIGNATURE = (
    "48e546b2f8f25b3925ec347e55b0376a523c5b709d8d944dfbfd4b9c0534c4b4"
    "fc8ea399e6e16bf7e06d5558ff03d0b23e3785d931aca33ba49bd7e5fd1d2400"
)
RECOVERY_SIGNED_SHA = "405a7dfe0ae902cb1ae5fc2ec9fc82216047d86d5e8f914600fc9d592de2b841"
NEXT_LEASE_ID = "30000000-0000-4000-8000-000000000005"


def codec():
    name = "picotoopet_core.production.prepared_director_continuation_codec"
    try:
        return importlib.import_module(name)
    except ModuleNotFoundError as error:
        if error.name != name:
            raise
        pytest.fail("PREPARED_DIRECTOR_CONTINUATION_CODEC_RED: distinct continuation codec absent")


def continuation_receipt_sha(value):
    return sha(raw({
        "schema": "picotoopet.prepared-director-project-lease-continuation-receipt/1",
        **{key: val for key, val in value.items() if key not in (
            "continuation_receipt_sha256", "state", "hold_reason", "can_post", "can_publish",
            "lease_token",
        )},
    }))


def unsigned_continuation(mode="heartbeat"):
    claim = unsigned_claim()
    common = {name: val for name, val in claim.items()
              if name not in ("schema", "nonce", "expires_unix_ms", "shots")}
    common.update(
        schema=SCHEMA, claim_witness_sha256=sha(raw(signed_claim(claim))),
        project_attempt_id=PROJECT_ATTEMPT_ID, initial_lease_receipt_sha256=LEASE_SHA,
        prior_lease_id=LEASE_ID, prior_lease_token_sha256=TOKEN_SHA,
    )
    heartbeat = {
        **common, "mode": "heartbeat", "nonce": "a" * 64, "expires_unix_ms": NOW + 90_000,
        "prior_effective_lease_receipt_sha256": LEASE_SHA,
        "prior_effective_lease_expires_unix_ms": NOW + 120_000, "continuation_index": 1,
        "next_lease_id": LEASE_ID, "next_lease_expires_unix_ms": NOW + 180_000,
    }
    if mode == "heartbeat":
        return heartbeat
    assert mode == "recover_after_terminal"
    h_receipt = {
        **{name: val for name, val in heartbeat.items()
           if name not in ("schema", "nonce", "expires_unix_ms")},
        "continuation_id": "30000000-0000-4000-8000-000000000007",
        "continuation_witness_sha256": sha(raw(signed_continuation(heartbeat))),
        "accepted_at_unix_ms": HEARTBEAT_NOW, "effective_lease_token_sha256": TOKEN_SHA,
    }
    terminal = unsigned_terminal()
    t_receipt = {
        **{name: val for name, val in terminal.items()
           if name not in ("schema", "nonce", "expires_unix_ms")},
        "terminal_id": "30000000-0000-4000-8000-000000000006",
        "terminal_witness_sha256": sha(raw(signed_terminal(terminal))),
        "settled_at_unix_ms": TERMINAL_NOW,
    }
    return {
        **common, "mode": mode, "nonce": "b" * 64, "expires_unix_ms": NOW + 220_000,
        "prior_effective_lease_receipt_sha256": continuation_receipt_sha(h_receipt),
        "prior_effective_lease_expires_unix_ms": NOW + 180_000, "continuation_index": 2,
        "next_lease_id": NEXT_LEASE_ID, "next_lease_expires_unix_ms": NOW + 310_000,
        "settled_terminal_receipt_sha256": terminal_receipt_sha(t_receipt),
    }


def signed_continuation(value=None, *, domain=SCHEMA):
    item = deepcopy(value if value is not None else unsigned_continuation())
    payload = (domain + "\n").encode("ascii") + raw(item)
    item["signature"] = Ed25519PrivateKey.from_private_bytes(PUBLIC_SEED).sign(payload).hex()
    return item


def verify(value=None, expected=None, *, public=PUBLIC_KEY, now=HEARTBEAT_NOW):
    return codec().verify_continuation_witness(
        raw(value if value is not None else signed_continuation()),
        raw(expected if expected is not None else unsigned_continuation()), public, now,
    )


def test_actual_shared_heartbeat_and_terminal_recovery_golden():
    module = codec()
    vectors = (
        ("heartbeat", HEARTBEAT_NOW, 1885, HEARTBEAT_PAYLOAD_SHA,
         HEARTBEAT_SIGNATURE, HEARTBEAT_SIGNED_SHA),
        ("recover_after_terminal", RECOVERY_NOW, 1999, RECOVERY_PAYLOAD_SHA,
         RECOVERY_SIGNATURE, RECOVERY_SIGNED_SHA),
    )
    for mode, now, length, digest, signature, signed_sha in vectors:
        expected = unsigned_continuation(mode)
        payload = module.encode_unsigned_continuation_payload(raw(expected))
        assert payload.startswith((SCHEMA + "\n").encode("ascii"))
        assert len(payload) == length and sha(payload) == digest
        signed = signed_continuation(expected)
        assert signed["signature"] == signature and sha(raw(signed)) == signed_sha
        assert module.encode_signed_continuation_payload(raw(signed)) == payload
        observed = verify(signed, expected, now=now)
        assert observed.mode == mode and observed.signature == signature
        if mode == "heartbeat":
            assert observed.next_lease_id == observed.prior_lease_id
            assert now < observed.prior_effective_lease_expires_unix_ms
        else:
            assert observed.next_lease_id != observed.prior_lease_id
            assert observed.settled_terminal_receipt_sha256 == TERMINAL_RECEIPT_SHA
            assert observed.prior_effective_lease_receipt_sha256 == HEARTBEAT_RECEIPT_SHA
            assert now >= observed.prior_effective_lease_expires_unix_ms
        with pytest.raises(ValidationError):
            observed.next_lease_id = PROJECT_ATTEMPT_ID
    with pytest.raises(ValueError):
        verify(signed_continuation(domain="picotoopet.prepared-director-claim-witness/1"))
    with pytest.raises(ValueError):
        module.parse_continuation_witness(raw(signed_claim()))


@pytest.mark.parametrize("field,new", [
    ("nonce", "f" * 64), ("approval_scope_sha256", "f" * 64),
    ("claim_witness_sha256", "f" * 64), ("prior_lease_token_sha256", "f" * 64),
    ("runtime_manifest_sha256", "f" * 64), ("next_lease_expires_unix_ms", NOW + 170_000),
    ("prior_effective_lease_expires_unix_ms", NOW + 110_000),
    ("project_task_id", "40000000-0000-4000-8000-000000000001"),
])
def test_valid_resigned_heartbeat_cannot_replace_independent_prior_receipt_scope(field, new):
    original = unsigned_continuation()
    changed = dict(original, **{field: new})
    alternate = signed_continuation(changed)
    with pytest.raises(ValueError):
        verify(alternate, original)
    assert verify(alternate, changed).signature == alternate["signature"]


@pytest.mark.parametrize("changes", [
    {"mode": "unknown"}, {"lease_token": "8" * 64}, {"new_token": "8" * 64},
    {"settled_terminal_receipt_sha256": "f" * 64}, {"continuation_index": 0},
    {"continuation_index": True}, {"continuation_index": 1.0},
    {"continuation_index": "1"}, {"continuation_index": 2049},
    {"prior_effective_lease_receipt_sha256": "f" * 64},
    {"continuation_index": 2},  # later epoch cannot claim initial receipt as predecessor
    {"next_lease_id": NEXT_LEASE_ID}, {"next_lease_id": PROJECT_ATTEMPT_ID},
    {"project_task_id": LEASE_ID}, {"next_lease_expires_unix_ms": NOW + 120_000},
    {"next_lease_expires_unix_ms": NOW + 240_001},
    {"expires_unix_ms": NOW + 120_001}, {"prior_effective_lease_expires_unix_ms": 0},
])
def test_heartbeat_closed_shape_and_no_raw_bearer_or_recovery_fields(changes):
    value = dict(unsigned_continuation(), **changes)
    with pytest.raises(ValueError):
        codec().encode_unsigned_continuation_payload(raw(value))
    with pytest.raises(ValueError):
        codec().parse_continuation_witness(raw(signed_continuation(value)))


@pytest.mark.parametrize("changes", [
    {"mode": "heartbeat"}, {"next_lease_id": LEASE_ID},
    {"next_lease_id": PROJECT_ATTEMPT_ID}, {"settled_terminal_receipt_sha256": "0" * 64},
    {"prior_effective_lease_receipt_sha256": LEASE_SHA}, {"continuation_index": 1},
    {"expires_unix_ms": NOW + 180_000}, {"lease_token": "8" * 64},
])
def test_recovery_requires_exact_positive_terminal_scope_and_new_identity(changes):
    value = dict(unsigned_continuation("recover_after_terminal"), **changes)
    with pytest.raises(ValueError):
        codec().encode_unsigned_continuation_payload(raw(value))
    with pytest.raises(ValueError):
        codec().parse_continuation_witness(raw(signed_continuation(value)))


def test_current_time_distinguishes_active_heartbeat_from_expired_recovery():
    heartbeat = unsigned_continuation()
    with pytest.raises(ValueError):
        verify(signed_continuation(heartbeat), heartbeat,
               now=heartbeat["prior_effective_lease_expires_unix_ms"])
    with pytest.raises(ValueError):
        verify(signed_continuation(heartbeat), heartbeat, now=HEARTBEAT_NOW-1)
    recovery = unsigned_continuation("recover_after_terminal")
    early = recovery["prior_effective_lease_expires_unix_ms"] - 1
    changed = dict(recovery, expires_unix_ms=early + 20_000,
                   next_lease_expires_unix_ms=early + 120_000)
    with pytest.raises(ValueError):
        verify(signed_continuation(changed), changed, now=early)
    too_long = dict(recovery, next_lease_expires_unix_ms=RECOVERY_NOW + 120_001)
    with pytest.raises(ValueError):
        verify(signed_continuation(too_long), too_long, now=RECOVERY_NOW)
    assert verify(signed_continuation(recovery), recovery, now=RECOVERY_NOW).mode == (
        "recover_after_terminal"
    )


def test_raw_duplicate_size_wrong_key_and_required_terminal_receipt():
    module = codec()
    heartbeat = unsigned_continuation()
    encoded = raw(heartbeat)
    for bad in (
        encoded.replace(b'"mode":', b'"mode":"heartbeat","mode":', 1),
        encoded.replace(b'"continuation_index":1', b'"continuation_index":1e0'),
        encoded + b" " * (64 << 10), b"[]", b"\xff",
    ):
        assert bad != encoded
        with pytest.raises(ValueError):
            module.encode_unsigned_continuation_payload(bad)
    recovery = unsigned_continuation("recover_after_terminal")
    del recovery["settled_terminal_receipt_sha256"]
    with pytest.raises(ValueError):
        module.encode_unsigned_continuation_payload(raw(recovery))
    with pytest.raises(ValueError):
        verify(public=b"\x01" * 32)
    with pytest.raises(ValueError):
        verify(now=True)


def test_first_continuation_can_recover_exactly_at_prior_expiry_after_positive_terminal():
    # A different public synthetic timeline: terminal acceptance before initial
    # lease expiry and no heartbeat ever occurred. Core independently binds
    # the actual positive terminal receipt in service, not from these fixtures.
    earlier_terminal = dict(unsigned_terminal(), expires_unix_ms=NOW + 110_000)
    earlier_signed = signed_terminal(earlier_terminal)
    terminal_receipt = {
        **{name: val for name, val in earlier_terminal.items()
           if name not in ("schema", "nonce", "expires_unix_ms")},
        "terminal_id": "30000000-0000-4000-8000-000000000006",
        "terminal_witness_sha256": sha(raw(earlier_signed)), "settled_at_unix_ms": NOW + 100_000,
    }
    boundary = NOW + 120_000
    expected = dict(
        unsigned_continuation("recover_after_terminal"),
        nonce="c" * 64, continuation_index=1, prior_effective_lease_receipt_sha256=LEASE_SHA,
        prior_effective_lease_expires_unix_ms=boundary, expires_unix_ms=boundary + 30_000,
        next_lease_expires_unix_ms=boundary + 120_000,
        settled_terminal_receipt_sha256=terminal_receipt_sha(terminal_receipt),
    )
    assert verify(signed_continuation(expected), expected, now=boundary).continuation_index == 1
    # Owner cutoff may cap the challenge and effective next lease at the same instant.
    capped = dict(expected, expires_unix_ms=boundary + 20_000,
                  next_lease_expires_unix_ms=boundary + 20_000)
    assert verify(signed_continuation(capped), capped, now=boundary).next_lease_expires_unix_ms == (
        capped["expires_unix_ms"]
    )
    for changes in (
        {"next_lease_expires_unix_ms": boundary},
        {"expires_unix_ms": boundary + 20_001, "next_lease_expires_unix_ms": boundary + 20_000},
    ):
        invalid = dict(capped, **changes)
        with pytest.raises(ValueError):
            verify(signed_continuation(invalid), invalid, now=boundary)
