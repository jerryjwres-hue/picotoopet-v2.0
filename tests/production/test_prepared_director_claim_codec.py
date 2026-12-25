"""Pure synthetic cross-language claim witness tests; never a real graph or lease."""

from __future__ import annotations

import hashlib
import importlib
import json
from copy import deepcopy

import pytest
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from pydantic import ValidationError
from test_prepared_director_availability import (
    EXPIRY,
    KEY_ID,
    MAX_UNIX_MS,
    NOW,
    PUBLIC_KEY,
    PUBLIC_SEED,
)
from test_prepared_director_availability import SCHEMA as AVAIL_SCHEMA
from test_prepared_director_availability import signed as signed_availability
from test_prepared_director_availability import unsigned as availability
from test_prepared_project_models import raw

SCHEMA = "picotoopet.prepared-director-claim-witness/1"
MAPPING_SCHEMA = "picotoopet.prepared-director-shot-mapping/1"
PROJECT_TASK_ID = "20000000-0000-4000-8000-000000000001"
ACCEPTED_SHA = "d9140dbd9e2bb5f48e7db3c69dd4da31b18e9c77a847b9c0f31d190e32134a70"
MAPPING_SHA = "481004ea3b85dbaf7bdefc63ad31290e93c4efba8320a8b9ac53f69ba757f887"
PAYLOAD_SHA = "1b4bc6df69a55d0953a4daf2883d19dacf03bea2565b01a1c7ed445197caa7a9"
SIGNATURE = (
    "6c27f536c50ec92f55aebaea3d7935b7ffefbd9abf05dd8f8ed8c0fba93d3a758a"
    "374d405ced1420d31f518fa1a40e17b07bda1552f7ef140eeb7849a3297a01"
)


def codec():
    name = "picotoopet_core.production.prepared_director_claim_codec"
    try:
        return importlib.import_module(name)
    except ModuleNotFoundError as error:
        if error.name != name:
            raise
        pytest.fail("PREPARED_DIRECTOR_CLAIM_CODEC_RED: distinct claim codec absent")


def sha(data):
    return hashlib.sha256(data).hexdigest()


def mapping_digest(value):
    return sha(raw({
        "schema": MAPPING_SCHEMA, "revision_digest": value["revision_digest"],
        "approval_id": value["approval_id"], "capability_id": value["capability_id"],
        "project_task_id": value["project_task_id"],
        "shots": [{k: v for k, v in shot.items() if k != "graph_sha256"}
                  for shot in value["shots"]],
    }))


def unsigned_claim():
    prior = availability()
    shots = []
    for source in prior["revision"]["shots"]:
        ordinal = source["ordinal"]
        shot_task_id = f"20000000-0000-4000-8000-{ordinal + 10:012x}"
        recipe = source["recipe"]
        shots.append({
            "shot_task_id": shot_task_id, "shot_id": source["shot_id"], "ordinal": ordinal,
            "request_id": recipe["request_id"], "recipe_sha256": recipe["recipe_sha256"],
            "dispatcher_fingerprint": recipe["dispatcher_fingerprint"],
            # Deliberately synthetic digest, not a graph from a renderer.
            "graph_sha256": sha(("synthetic-graph/" + shot_task_id).encode("ascii")),
        })
    fields = {k: v for k, v in prior.items() if k not in ("revision", "schema", "nonce")}
    fields.update(
        schema=SCHEMA, nonce="7" * 64, project_task_id=PROJECT_TASK_ID,
        accepted_witness_sha256=sha(raw(signed_availability(prior))), shots=shots,
    )
    fields["shot_mapping_sha256"] = mapping_digest(fields)
    return fields


def signed_claim(value=None, *, domain=SCHEMA):
    item = deepcopy(value if value is not None else unsigned_claim())
    payload = (domain + "\n").encode("ascii") + raw(item)
    item["signature"] = Ed25519PrivateKey.from_private_bytes(PUBLIC_SEED).sign(payload).hex()
    return item


def verify(value=None, expected=None, *, public=PUBLIC_KEY, now=NOW):
    return codec().verify_claim_witness(
        raw(value if value is not None else signed_claim()),
        raw(expected if expected is not None else unsigned_claim()),
        public, now,
    )


def test_actual_shared_claim_golden_distinct_domain_and_immutable_shot_map():
    module = codec()
    value = unsigned_claim()
    assert value["accepted_witness_sha256"] == ACCEPTED_SHA
    assert value["shot_mapping_sha256"] == MAPPING_SHA
    payload = module.encode_unsigned_claim_payload(raw(value))
    assert payload.startswith((SCHEMA + "\n").encode("ascii"))
    assert len(payload) == 8325 and sha(payload) == PAYLOAD_SHA
    envelope = signed_claim(value)
    assert envelope["signature"] == SIGNATURE
    assert module.encode_signed_claim_payload(raw(envelope)) == payload
    observed = verify(envelope, value)
    assert observed.project_task_id == PROJECT_TASK_ID and observed.worker_key_id == KEY_ID
    assert observed.shot_mapping_sha256 == MAPPING_SHA and observed.signature == SIGNATURE
    assert len(observed.shots) == 19
    with pytest.raises(ValidationError):
        observed.shots[0].shot_task_id = PROJECT_TASK_ID
    with pytest.raises(ValidationError):
        observed.accepted_witness_sha256 = "f" * 64
    with pytest.raises(ValueError):
        verify(signed_claim(domain=AVAIL_SCHEMA))
    with pytest.raises(ValueError):
        module.encode_signed_claim_payload(raw(signed_availability()))


def test_raw_reordered_whitespace_does_not_alter_claim_domain():
    value = unsigned_claim()
    envelope = signed_claim(value)
    observed = codec().verify_claim_witness(
        json.dumps(dict(reversed(list(envelope.items()))), indent=2).encode(),
        json.dumps(dict(reversed(list(value.items()))), indent=1).encode(),
        PUBLIC_KEY, NOW,
    )
    assert observed.signature == SIGNATURE


@pytest.mark.parametrize("field", [
    "nonce", "approval_scope_sha256", "accepted_witness_sha256", "build_sha256",
    "renderer_contract_sha256", "runtime_manifest_sha256", "executor_id", "expires_unix_ms",
])
def test_valid_claim_signature_never_overrides_exact_independent_expected_scope(field):
    changed = unsigned_claim()
    changed[field] = ("other-synthetic-worker" if field == "executor_id"
                      else EXPIRY + 1 if field == "expires_unix_ms" else "f" * 64)
    altered = signed_claim(changed)
    with pytest.raises(ValueError):
        verify(altered, unsigned_claim())
    assert verify(altered, changed).signature == altered["signature"]


def test_even_valid_changed_graph_or_issued_uuid_cannot_match_original_expected():
    original = unsigned_claim()
    changed_graph = deepcopy(original)
    changed_graph["shots"][0]["graph_sha256"] = "f" * 64
    # Graph excluded from persisted mapping, but still signed and exact expected.
    assert mapping_digest(changed_graph) == MAPPING_SHA
    with pytest.raises(ValueError):
        verify(signed_claim(changed_graph), original)
    assert verify(signed_claim(changed_graph), changed_graph).shot_mapping_sha256 == MAPPING_SHA
    changed_id = deepcopy(original)
    changed_id["shots"][0]["shot_task_id"] = "20000000-0000-4000-8000-000000000099"
    with pytest.raises(ValueError):
        codec().encode_unsigned_claim_payload(raw(changed_id))
    changed_id["shot_mapping_sha256"] = mapping_digest(changed_id)
    with pytest.raises(ValueError):
        verify(signed_claim(changed_id), original)
    assert verify(signed_claim(changed_id), changed_id).shot_mapping_sha256 != MAPPING_SHA


@pytest.mark.parametrize("field,new", [
    ("revision_digest", "f" * 64),
    ("approval_id", "10000000-0000-4000-8000-000000000009"),
    ("capability_id", "10000000-0000-4000-8000-000000000009"),
    ("project_task_id", "20000000-0000-4000-8000-000000000009"),
])
def test_recomputed_different_mapping_and_valid_signature_still_not_expected(field, new):
    altered = unsigned_claim()
    altered[field] = new
    altered["shot_mapping_sha256"] = mapping_digest(altered)
    with pytest.raises(ValueError):
        verify(signed_claim(altered), unsigned_claim())
    assert verify(signed_claim(altered), altered).shot_mapping_sha256 != MAPPING_SHA


@pytest.mark.parametrize("mutation", [
    "duplicate-uuid", "duplicate-shot-case", "duplicate-request", "duplicate-recipe",
    "duplicate-fingerprint", "duplicate-graph", "project-uuid", "ordinal", "order",
    "empty", "too-many",
])
def test_even_recomputed_mapping_rejects_invalid_ordered_shot_identity(mutation):
    value = unsigned_claim()
    shots = value["shots"]
    if mutation == "duplicate-shot-case":
        shots[1]["shot_id"] = shots[0]["shot_id"].swapcase()
    elif mutation == "project-uuid":
        shots[0]["shot_task_id"] = value["project_task_id"]
    elif mutation == "ordinal":
        shots[0]["ordinal"] = 2
    elif mutation == "order":
        shots[0], shots[1] = shots[1], shots[0]
    elif mutation == "empty":
        shots.clear()
    elif mutation == "too-many":
        shots.extend(deepcopy(shots[:18]))
    else:
        field = {
            "duplicate-uuid": "shot_task_id", "duplicate-request": "request_id",
            "duplicate-recipe": "recipe_sha256",
            "duplicate-fingerprint": "dispatcher_fingerprint",
            "duplicate-graph": "graph_sha256",
        }[mutation]
        shots[1][field] = shots[0][field]
    value["shot_mapping_sha256"] = mapping_digest(value)
    with pytest.raises(ValueError):
        codec().encode_unsigned_claim_payload(raw(value))


@pytest.mark.parametrize("field,bad", [
    ("shot_task_id", "20000000-0000-4000-8000-00000000000A"),
    ("shot_task_id", "00000000-0000-0000-0000-000000000000"),
    ("shot_id", "S01\n"), ("request_id", "SYNTHETIC"), ("ordinal", True),
    ("ordinal", 1.0), ("ordinal", "1"), ("graph_sha256", "0" * 64),
    ("graph_sha256", "A" * 64), ("recipe_sha256", "0" * 64),
    ("dispatcher_fingerprint", "0" * 64),
])
def test_strict_shot_types_and_nonzero_hashes(field, bad):
    value = unsigned_claim()
    value["shots"][0][field] = bad
    value["shot_mapping_sha256"] = mapping_digest(value)
    with pytest.raises(ValueError):
        codec().encode_unsigned_claim_payload(raw(value))


@pytest.mark.parametrize("now", [EXPIRY, EXPIRY + 1, EXPIRY - 30_001, True, 0, -1,
                                 MAX_UNIX_MS + 1, float(NOW), str(NOW)])
def test_claim_freshness_same_thirty_second_strict_clock(now):
    with pytest.raises(ValueError):
        verify(now=now)


@pytest.mark.parametrize("now", [EXPIRY - 30_000, EXPIRY - 1])
def test_claim_valid_freshness_edges(now):
    assert verify(now=now).signature == SIGNATURE


def test_wrong_key_invalid_signature_and_worker_identity_never_claim():
    for public in (bytes(32), b"x" * 32, PUBLIC_KEY[:-1]):
        with pytest.raises(ValueError):
            verify(public=public)
    altered = unsigned_claim()
    altered["worker_key_id"] = "wk-" + "f" * 40
    with pytest.raises(ValueError):
        verify(signed_claim(altered), altered)
    for signature in ("0" * 128, "A" * 128, "0" + SIGNATURE[1:], SIGNATURE[:-1]):
        value = dict(signed_claim(), signature=signature)
        with pytest.raises(ValueError):
            verify(value)


@pytest.mark.parametrize("field", [
    "nonce", "accepted_witness_sha256", "shot_mapping_sha256", "approval_scope_sha256",
    "revision_digest", "build_sha256", "renderer_contract_sha256", "runtime_manifest_sha256",
])
def test_top_level_zero_placeholder_hashes_never_claim(field):
    value = dict(unsigned_claim(), **{field: "0" * 64})
    with pytest.raises(ValueError):
        codec().encode_unsigned_claim_payload(raw(value))


def test_no_raw_token_nested_revision_extra_or_false_approval():
    module = codec()
    for field, value in (
        ("lease_token", "synthetic-not-an-actual-secret"), ("owner_approved", True),
        ("revision", availability()["revision"]), ("runtime_ready", True),
    ):
        altered = dict(unsigned_claim(), **{field: value})
        with pytest.raises(ValueError):
            module.encode_unsigned_claim_payload(raw(altered))
    with pytest.raises(ValueError):
        module.encode_unsigned_claim_payload(raw(signed_claim()))
    with pytest.raises(ValueError):
        module.encode_signed_claim_payload(raw(unsigned_claim()))


def test_raw_claim_duplicates_bad_json_float_and_exact_byte_bound():
    module = codec()
    envelope = raw(signed_claim())
    duplicate = envelope.replace(b'"nonce":', b'"nonce":"bad","nonce":', 1)
    nested_duplicate = envelope.replace(b'"graph_sha256":', b'"graph_sha256":"bad","graph_sha256":',
                                        1)
    assert duplicate != envelope and nested_duplicate != envelope
    for altered in (
        duplicate, nested_duplicate, envelope + b"{}",
        b"\xff" + envelope, envelope + b" " * (64 << 10),
        envelope.replace(b'"ordinal":1', b'"ordinal":1.0', 1),
        envelope.replace(b'"ordinal":1', b'"ordinal":NaN', 1),
    ):
        with pytest.raises(ValueError):
            module.encode_signed_claim_payload(altered)
