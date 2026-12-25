"""Pure shared availability codec tests using public RFC8032 synthetic key only."""

from __future__ import annotations

import hashlib
import importlib
import json
from copy import deepcopy

import pytest
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from pydantic import ValidationError
from test_prepared_project_models import raw, revision

from picotoopet_core.production.prepared_project_models import (
    canonical_project_digest,
    parse_prepared_project_revision,
)

SCHEMA = "picotoopet.prepared-director-availability-witness/1"
PROFILE = "production.prepared-director-comfyui.v1"
EXPIRY = 1798156855000
NOW = EXPIRY - 10_000
MAX_UNIX_MS = 253402300799999
PUBLIC_SEED = bytes.fromhex("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60")
PUBLIC_KEY = bytes.fromhex("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a")
KEY_ID = "wk-21fe31dfa154a261626bf854046fd2271b7bed4b"
REVISION_SHA = "148fddacdf5a232a32124cff02726c4ff03773b8963edca48408c86782e57d01"
PAYLOAD_SHA = "3a2ff8cb097173816cc0bb3bf430d76d60d4979743836074abc2c7fa0ce7b2d2"
SIGNATURE = (
    "f2ba41f2d45aaa07c3a70cbf48c92a34b0faa4c8841fa7575752face902388383b"
    "d38aed1e3cc775054b552aac5fe91438c91de531f355357e8442d145a93900"
)


def codec():
    name = "picotoopet_core.production.prepared_director_availability"
    try:
        return importlib.import_module(name)
    except ModuleNotFoundError as error:
        if error.name != name:
            raise
        pytest.fail("PREPARED_DIRECTOR_AVAILABILITY_RED: shared codec absent")


def unsigned():
    return {
        "schema": SCHEMA, "nonce": "1" * 64, "expires_unix_ms": EXPIRY,
        "capability_id": "10000000-0000-4000-8000-000000000001",
        "approval_id": "10000000-0000-4000-8000-000000000002",
        "approval_scope_sha256": "2" * 64, "worker_key_id": KEY_ID,
        "executor_id": "windows-synthetic-r9", "producer_profile": PROFILE,
        "build_sha256": "3" * 64, "renderer_contract_sha256": "4" * 64,
        "runtime_manifest_sha256": "5" * 64, "revision_digest": REVISION_SHA,
        "revision": revision(19),
    }


def signed(value=None, *, domain=True):
    # Reference encoding deliberately independent of production codec.
    item = deepcopy(value if value is not None else unsigned())
    payload = ((SCHEMA + "\n").encode("ascii") if domain else b"") + raw(item)
    item["signature"] = Ed25519PrivateKey.from_private_bytes(PUBLIC_SEED).sign(payload).hex()
    return item


def verify(value=None, expected=None, *, public_key=PUBLIC_KEY, now=NOW):
    return codec().verify_availability_witness(
        raw(value if value is not None else signed()),
        raw(expected if expected is not None else unsigned()),
        public_key, now,
    )


def test_actual_shared_availability_bytes_signature_and_immutable_revision():
    module = codec()
    original = unsigned()
    assert "wk-" + hashlib.sha256(PUBLIC_KEY).hexdigest()[:40] == KEY_ID
    assert canonical_project_digest(parse_prepared_project_revision(
        raw(original["revision"])
    )) == REVISION_SHA
    payload = module.encode_unsigned_availability_payload(raw(original))
    assert len(payload) == 13356 and hashlib.sha256(payload).hexdigest() == PAYLOAD_SHA
    envelope = signed(original)
    assert envelope["signature"] == SIGNATURE
    assert module.encode_signed_availability_payload(raw(envelope)) == payload
    observed = verify(envelope, original)
    assert observed.revision_digest == REVISION_SHA and observed.worker_key_id == KEY_ID
    assert observed.signature == SIGNATURE and len(observed.revision.shots) == 19
    assert any(shot.recipe.seed == (1 << 64) - 1 for shot in observed.revision.shots)
    with pytest.raises(ValidationError):
        observed.revision_digest = "a" * 64
    with pytest.raises(ValidationError):
        observed.revision.shots[0].recipe.seed = 0


def test_reordered_raw_keys_and_whitespace_canonicalize_to_same_signature():
    original = unsigned()
    envelope = signed(original)
    observed = codec().verify_availability_witness(
        json.dumps(dict(reversed(list(envelope.items()))), indent=2).encode(),
        json.dumps(dict(reversed(list(original.items()))), indent=1).encode(),
        PUBLIC_KEY, NOW,
    )
    assert observed.signature == SIGNATURE


@pytest.mark.parametrize("field,new", [
    ("nonce", "6" * 64), ("expires_unix_ms", EXPIRY + 1),
    ("capability_id", "10000000-0000-4000-8000-000000000003"),
    ("approval_id", "10000000-0000-4000-8000-000000000003"),
    ("approval_scope_sha256", "6" * 64), ("executor_id", "windows-other-synthetic"),
    ("build_sha256", "6" * 64), ("renderer_contract_sha256", "6" * 64),
    ("runtime_manifest_sha256", "6" * 64),
])
def test_even_valid_signature_cannot_change_independent_expected_field(field, new):
    mismatch = unsigned()
    mismatch[field] = new
    altered = signed(mismatch)
    with pytest.raises(ValueError):
        verify(altered, unsigned())
    # Pure codec does not manufacture provenance of the independent expectation.
    assert verify(altered, mismatch).signature == altered["signature"]


def test_signature_cannot_substitute_changed_recipe_or_revision():
    changed = unsigned()
    changed["revision"]["shots"][0]["recipe"]["seed"] -= 1
    with pytest.raises(ValueError):
        codec().encode_signed_availability_payload(raw(signed(changed)))
    changed["revision_digest"] = canonical_project_digest(parse_prepared_project_revision(
        raw(changed["revision"])
    ))
    with pytest.raises(ValueError):
        verify(signed(changed), unsigned())
    assert verify(signed(changed), changed).revision_digest == changed["revision_digest"]


def test_wrong_signature_domain_and_registered_key_never_verify():
    with pytest.raises(ValueError):
        verify(signed(domain=False))
    envelope = signed()
    envelope["signature"] = "0" + SIGNATURE[1:]
    with pytest.raises(ValueError):
        verify(envelope)
    for bad in (bytes(32), bytes([7]) * 32, PUBLIC_KEY[:-1]):
        with pytest.raises(ValueError):
            verify(public_key=bad)
    changed = unsigned()
    changed["worker_key_id"] = "wk-" + "9" * 40
    with pytest.raises(ValueError):
        verify(signed(changed), changed)


@pytest.mark.parametrize("now", [
    EXPIRY, EXPIRY + 1, EXPIRY - 30_001, True, "1798156845000",
    1798156845000.0, 0, -1, MAX_UNIX_MS + 1,
])
def test_expiry_is_strict_and_bounded_to_thirty_seconds(now):
    with pytest.raises(ValueError):
        verify(now=now)


@pytest.mark.parametrize("now", [EXPIRY - 30_000, EXPIRY - 1])
def test_valid_freshness_edges(now):
    assert verify(now=now).signature == SIGNATURE


@pytest.mark.parametrize("field,bad", [
    ("schema", "production.worker-witness.v1"),
    ("producer_profile", "production.ltx.desktop.local.v1"),
    ("expires_unix_ms", 0), ("expires_unix_ms", -1), ("expires_unix_ms", True),
    ("expires_unix_ms", "1798156855000"), ("expires_unix_ms", 1798156855000.0),
    ("expires_unix_ms", MAX_UNIX_MS + 1),
    ("nonce", "0" * 64), ("nonce", "A" * 64), ("nonce", "1" * 64 + "\n"),
    ("approval_scope_sha256", "0" * 64), ("build_sha256", "0" * 64),
    ("renderer_contract_sha256", "0" * 64), ("runtime_manifest_sha256", "0" * 64),
    ("revision_digest", "0" * 64), ("worker_key_id", "wk-" + "A" * 40),
    ("capability_id", "10000000-0000-4000-8000-00000000000A"),
    ("approval_id", "00000000-0000-0000-0000-000000000000"),
    ("executor_id", "windows/other"), ("executor_id", "windows-相"),
])
def test_invalid_fields_are_not_canonicalized_into_valid_witnesses(field, bad):
    item = unsigned()
    item[field] = bad
    with pytest.raises(ValueError):
        codec().encode_unsigned_availability_payload(raw(item))
    with pytest.raises(ValueError):
        codec().encode_signed_availability_payload(raw(signed(item)))


def test_missing_or_unexpected_authority_fields_and_bad_signature_rejected():
    module = codec()
    item = unsigned()
    item["owner_approved"] = True
    with pytest.raises(ValueError):
        module.encode_unsigned_availability_payload(raw(item))
    item = unsigned()
    del item["runtime_manifest_sha256"]
    with pytest.raises(ValueError):
        module.encode_unsigned_availability_payload(raw(item))
    with pytest.raises(ValueError):
        module.encode_unsigned_availability_payload(raw(signed()))
    with pytest.raises(ValueError):
        module.encode_signed_availability_payload(raw(unsigned()))
    for bad in ("0" * 128, "A" * 128, SIGNATURE[:-1], True):
        item = signed()
        item["signature"] = bad
        with pytest.raises(ValueError):
            module.encode_signed_availability_payload(raw(item))


def test_raw_duplicate_json_and_bounds_never_last_win_or_trim():
    module = codec()
    raw_unsigned = raw(unsigned())
    raw_signed = raw(signed())
    dup = raw_signed.replace(
        b'"expires_unix_ms":1798156855000',
        b'"expires_unix_ms":1798156855000,"expires_unix_ms":1798156855000',
    )
    dup_nested = raw_signed.replace(b'"fps":24', b'"fps":24,"fps":24')
    assert dup != raw_signed and dup_nested != raw_signed
    for item in (
        dup, dup_nested, raw_signed + b"{}", b"\xff" + raw_signed,
        raw_signed + b" " * (160 << 10),
        raw_signed.replace(b'"fps":24', b'"fps":NaN'),
        raw_signed.replace(b'"fps":24', b'"fps":24.0'),
    ):
        with pytest.raises(ValueError):
            module.encode_signed_availability_payload(item)
    nested = raw(unsigned()["revision"])
    for document, encode in (
        (raw_signed, module.encode_signed_availability_payload),
        (raw_unsigned, module.encode_unsigned_availability_payload),
    ):
        expanded = document.replace(nested, b"{" + b" " * (128 << 10) + nested[1:], 1)
        assert expanded != document and len(expanded) < (160 << 10)
        with pytest.raises(ValueError):
            encode(expanded)


def test_nested_lexical_negative_zero_retains_exact_task1_canonical_identity():
    raw_unsigned = raw(unsigned())
    raw_signed = raw(signed())
    negative_unsigned = raw_unsigned.replace(b'"start_frame":0', b'"start_frame":-0', 1)
    negative_signed = raw_signed.replace(b'"start_frame":0', b'"start_frame":-0', 1)
    assert negative_unsigned != raw_unsigned and negative_signed != raw_signed
    assert codec().encode_unsigned_availability_payload(negative_unsigned) == (
        codec().encode_signed_availability_payload(negative_signed)
    )
    assert codec().verify_availability_witness(
        negative_signed, raw_unsigned, PUBLIC_KEY, NOW,
    ).signature == SIGNATURE


def test_valid_signature_for_different_material_digest_cannot_match_original_expected():
    changed = unsigned()
    material = changed["revision"]["shots"][0]["recipe"]["materials"][0]
    material["sha256"] = "6" * 64
    changed["revision_digest"] = canonical_project_digest(parse_prepared_project_revision(
        raw(changed["revision"])
    ))
    altered = signed(changed)
    with pytest.raises(ValueError):
        verify(altered, unsigned())
    assert verify(altered, changed).revision_digest == changed["revision_digest"]
