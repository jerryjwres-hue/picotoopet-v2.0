"""Pure synthetic shared one-shot reservation proof; no runtime or bearer."""

from __future__ import annotations

import importlib
import json
from copy import deepcopy

import pytest
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from pydantic import ValidationError
from test_prepared_director_availability import EXPIRY, KEY_ID, NOW, PUBLIC_KEY, PUBLIC_SEED
from test_prepared_director_claim import lease_receipt_sha
from test_prepared_director_claim_codec import SCHEMA as CLAIM_SCHEMA
from test_prepared_director_claim_codec import sha, signed_claim, unsigned_claim
from test_prepared_project_models import raw

SCHEMA = "picotoopet.prepared-director-reservation-witness/1"
CLAIM_SHA = "c7b3f6cb23535ae5218e39b62a831dbcfa76128fc2f1c0f6119eccc66e923431"
LEASE_SHA = "e8d3888d051acfe7b24a5db38dc28dd60d057d00148162e56a9f8073578b74ba"
TOKEN_SHA = "b6014ac4130be89cbfa3f14daba903aadb0910531ecf3f783ca92e377f2b3287"
PAYLOAD_SHA = "588b5ed8b7c351f1d05418f99692c8101fb6a6361c4ffff7297dc792e6c43daf"
SIGNATURE = (
    "d9f95611bf7c48398958ef2fe88a9d257b815a1d20f52b38d96de71625e6d81537"
    "214919199172f0abc2132b1c618725d766817c66fb83f7d72c6a7351b57006"
)
SIGNED_SHA = "61367748c2c4ef22558480853a75db3f761d4e082a75a40676bafdbfc09f0559"
LEASE_ID = "30000000-0000-4000-8000-000000000001"
PROJECT_ATTEMPT_ID = "30000000-0000-4000-8000-000000000002"
RUN_ID = "30000000-0000-4000-8000-000000000003"
RESERVATION_NOW = NOW + 1000


def codec():
    name = "picotoopet_core.production.prepared_director_reservation_codec"
    try:
        return importlib.import_module(name)
    except ModuleNotFoundError as error:
        if error.name != name:
            raise
        pytest.fail("PREPARED_DIRECTOR_RESERVATION_CODEC_RED: distinct reservation codec absent")


def unsigned_reservation():
    claim = unsigned_claim()
    claim_sha = sha(raw(signed_claim(claim)))
    identity = {name: claim[name] for name in (
        "project_task_id", "revision_digest", "approval_id", "approval_scope_sha256",
        "capability_id", "worker_key_id", "executor_id", "accepted_witness_sha256",
        "shot_mapping_sha256",
    )}
    lease = {
        **identity, "claim_witness_sha256": claim_sha, "lease_id": LEASE_ID,
        "attempt_id": PROJECT_ATTEMPT_ID,
        # Public invented fixture only; no actual bearer in the witness.
        "lease_token_sha256": sha(b"8" * 64),
        "claimed_at_unix_ms": NOW, "lease_expires_unix_ms": NOW + 120_000,
    }
    return {
        **{name: value for name, value in claim.items()
           if name not in ("schema", "nonce", "expires_unix_ms", "shots")},
        "schema": SCHEMA, "nonce": "6" * 64, "expires_unix_ms": EXPIRY + 1000,
        "claim_witness_sha256": claim_sha, "lease_receipt_sha256": lease_receipt_sha(lease),
        "lease_id": LEASE_ID, "project_attempt_id": PROJECT_ATTEMPT_ID,
        "lease_token_sha256": lease["lease_token_sha256"], **claim["shots"][0],
        "frames": 49, "shot_attempt": 1, "run_id": RUN_ID,
    }


def signed_reservation(value=None, *, domain=SCHEMA):
    item = deepcopy(value if value is not None else unsigned_reservation())
    payload = (domain + "\n").encode("ascii") + raw(item)
    item["signature"] = Ed25519PrivateKey.from_private_bytes(PUBLIC_SEED).sign(payload).hex()
    return item


def verify(value=None, expected=None, *, public=PUBLIC_KEY, now=RESERVATION_NOW):
    return codec().verify_reservation_witness(
        raw(value if value is not None else signed_reservation()),
        raw(expected if expected is not None else unsigned_reservation()), public, now,
    )


def test_exact_shared_reservation_golden_distinct_domain_and_immutable_identity():
    module = codec()
    expected = unsigned_reservation()
    assert expected["claim_witness_sha256"] == CLAIM_SHA
    assert expected["lease_receipt_sha256"] == LEASE_SHA
    assert expected["lease_token_sha256"] == TOKEN_SHA
    payload = module.encode_unsigned_reservation_payload(raw(expected))
    assert payload.startswith((SCHEMA + "\n").encode("ascii"))
    assert len(payload) == 2002 and sha(payload) == PAYLOAD_SHA
    signed = signed_reservation(expected)
    assert signed["signature"] == SIGNATURE and sha(raw(signed)) == SIGNED_SHA
    assert module.encode_signed_reservation_payload(raw(signed)) == payload
    witness = verify(signed, expected)
    assert witness.worker_key_id == KEY_ID and witness.run_id == RUN_ID
    assert witness.shot_attempt == 1 and witness.frames == 49 and witness.ordinal == 1
    assert witness.lease_id == LEASE_ID and witness.project_attempt_id == PROJECT_ATTEMPT_ID
    assert witness.claim_witness_sha256 == CLAIM_SHA and witness.lease_receipt_sha256 == LEASE_SHA
    assert witness.signature == SIGNATURE
    with pytest.raises(ValidationError):
        witness.run_id = LEASE_ID
    with pytest.raises(ValueError):
        verify(signed_reservation(domain=CLAIM_SCHEMA))
    with pytest.raises(ValueError):
        module.encode_signed_reservation_payload(raw(signed_claim()))
    assert module.verify_reservation_witness(
        json.dumps(dict(reversed(list(signed.items()))), indent=2).encode(),
        json.dumps(dict(reversed(list(expected.items()))), indent=1).encode(),
        PUBLIC_KEY, RESERVATION_NOW,
    ).signature == SIGNATURE


@pytest.mark.parametrize("field,new", [
    ("nonce", "f" * 64), ("approval_scope_sha256", "f" * 64),
    ("accepted_witness_sha256", "f" * 64), ("shot_mapping_sha256", "f" * 64),
    ("claim_witness_sha256", "f" * 64), ("lease_receipt_sha256", "f" * 64),
    ("lease_token_sha256", "f" * 64), ("recipe_sha256", "f" * 64),
    ("dispatcher_fingerprint", "f" * 64), ("graph_sha256", "f" * 64),
    ("build_sha256", "f" * 64), ("renderer_contract_sha256", "f" * 64),
    ("runtime_manifest_sha256", "f" * 64), ("frames", 97), ("ordinal", 2),
    ("shot_id", "Q99"), ("request_id", "synthetic-other-r1"),
    ("executor_id", "other-synthetic-worker"), ("expires_unix_ms", EXPIRY + 1001),
    ("approval_id", "30000000-0000-4000-8000-000000000010"),
    ("capability_id", "30000000-0000-4000-8000-000000000011"),
    ("project_task_id", "30000000-0000-4000-8000-000000000012"),
    ("shot_task_id", "30000000-0000-4000-8000-000000000013"),
    ("lease_id", "30000000-0000-4000-8000-000000000014"),
    ("project_attempt_id", "30000000-0000-4000-8000-000000000015"),
    ("run_id", "30000000-0000-4000-8000-000000000016"),
])
def test_valid_signature_cannot_override_independent_expected_exact_scope(field, new):
    original = unsigned_reservation()
    changed = dict(original, **{field: new})
    alternate = signed_reservation(changed)
    with pytest.raises(ValueError):
        verify(alternate, original)
    # Pure cryptographic codec is not a registry; callers bind actual durable facts.
    assert verify(alternate, changed).signature == alternate["signature"]


@pytest.mark.parametrize("changes", [
    {"schema": CLAIM_SCHEMA}, {"lease_token": "8" * 64},
    {"path": "synthetic/path"}, {"graph": {}}, {"can_post": True},
    {"previous_failure_sha256": "f" * 64}, {"shot_attempt": 2}, {"shot_attempt": True},
    {"shot_attempt": 1.0}, {"shot_attempt": "1"}, {"frames": 50}, {"frames": True},
    {"frames": "49"}, {"frames": 49.0}, {"ordinal": True}, {"ordinal": 37},
    {"expires_unix_ms": True}, {"expires_unix_ms": "1798156856000"},
    {"expires_unix_ms": 1798156856000.0}, {"expires_unix_ms": 0},
    {"shot_id": "Q01\n"}, {"shot_id": "../Q01"}, {"request_id": "SYNTHETIC"},
    {"executor_id": "abc\n"}, {"nonce": "0" * 64}, {"recipe_sha256": "0" * 64},
    {"graph_sha256": "F" * 64}, {"lease_receipt_sha256": "f" * 64 + "\n"},
    {"project_task_id": "00000000-0000-0000-0000-000000000000"},
    {"shot_task_id": LEASE_ID}, {"lease_id": PROJECT_ATTEMPT_ID},
    {"run_id": PROJECT_ATTEMPT_ID}, {"run_id": RUN_ID.upper() + "\n"},
    {"run_id": "30000000-0000-4000-8000-00000000000A"}, {"producer_profile": "wan"},
])
def test_exact_schema_numeric_and_identity_boundaries(changes):
    item = dict(unsigned_reservation(), **changes)
    with pytest.raises(ValueError):
        codec().encode_unsigned_reservation_payload(raw(item))
    with pytest.raises(ValueError):
        codec().parse_reservation_witness(raw(signed_reservation(item)))


def test_raw_duplicate_noninteger_and_size_bounds():
    original = unsigned_reservation()
    payload = raw(original)
    for bad in (
        payload.replace(b'"nonce":', b'"nonce":"other","nonce":', 1),
        payload.replace(b'"frames":49', b'"frames":49e0'),
        payload.replace(b'"frames":49', b'"frames":NaN'),
        payload + b" " * (64 << 10), payload + b" {}", b"[]", b"\xff",
    ):
        assert bad != payload
        with pytest.raises(ValueError):
            codec().encode_unsigned_reservation_payload(bad)


def test_current_key_and_strict_challenge_time():
    valid = unsigned_reservation()
    signed = signed_reservation(valid)
    assert verify(signed, valid, now=valid["expires_unix_ms"] - 30_000).signature == SIGNATURE
    for now in (valid["expires_unix_ms"] - 30_001, valid["expires_unix_ms"], True, 0):
        with pytest.raises(ValueError):
            verify(signed, valid, now=now)
    for key in (b"\x01" * 32, PUBLIC_KEY[:31]):
        with pytest.raises(ValueError):
            verify(signed, valid, public=key)
    for signature in ("0" * 128, "f" * 128, SIGNATURE.upper(), SIGNATURE + "\n"):
        with pytest.raises(ValueError):
            verify(dict(signed, signature=signature), valid)


@pytest.mark.parametrize("frames", [49, 65, 97, 121])
def test_every_closed_legal_frame_budget_and_signed_raw_duplicate(frames):
    expected = dict(unsigned_reservation(), frames=frames)
    signed = signed_reservation(expected)
    assert verify(signed, expected).frames == frames
    encoded = raw(signed)
    corrupted = encoded.replace(b'"signature":', b'"signature":"bad","signature":', 1)
    assert corrupted != encoded
    with pytest.raises(ValueError):
        codec().parse_reservation_witness(corrupted)
