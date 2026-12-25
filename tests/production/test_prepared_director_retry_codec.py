"""Synthetic closed attempt2 reservation/terminal proofs; no actual retry authority."""

from __future__ import annotations

import pytest
from test_prepared_director_availability import PUBLIC_KEY
from test_prepared_director_claim_codec import sha
from test_prepared_director_continuation_codec import (
    RECOVERY_NOW,
    continuation_receipt_sha,
    signed_continuation,
    unsigned_continuation,
)
from test_prepared_director_reservation import receipt_digest
from test_prepared_director_reservation_codec import (
    RUN_ID,
    signed_reservation,
    unsigned_reservation,
)
from test_prepared_director_terminal import terminal_receipt_sha
from test_prepared_director_terminal_codec import TERMINAL_NOW, signed_terminal, unsigned_terminal
from test_prepared_project_models import raw

from picotoopet_core.production import (
    prepared_director_reservation_codec as reservation_codec,
)
from picotoopet_core.production import (
    prepared_director_terminal_codec as terminal_codec,
)

PRIOR_FAILED_TERMINAL_SHA = "05edad879f75eb41ccb4869f1e89a8dd959050c213630dac4a6b3902cc99b7a8"
RECOVERY_RECEIPT_SHA = "40b4ef94c30e9b99a62506241cf185ccd8b80d8c34dba7f82a796eaeec755da7"
RETRY_RUN = "30000000-0000-4000-8000-000000000009"
RETRY_RESERVATION_ID = "30000000-0000-4000-8000-00000000000a"
RETRY_NOW = RECOVERY_NOW + 1000
RETRY_TERMINAL_NOW = RECOVERY_NOW + 121_000
RETRY_PAYLOAD_SHA = "e03ab578a3b54d4b862b485f4d69cd52e73f24dcac0f7906ccac664a5a3428dd"
RETRY_SIGNATURE = (
    "974c557df672d85e513afd3b93db75c2818c8c054d720c0c69a65eaea0a071ce6"
    "aba637a9eac785ec0e664524b239990475c331d532ffb2a0edcff95a812fc06"
)
RETRY_SIGNED_SHA = "4067038035c70b93dea4e69820a626442cce22d6ded9885db2ec2a06e29b3c7f"
RETRY_RECEIPT_SHA = "5cc1e91800b89ba846aca041ee0ad9bf075c03f1cda2c376f8494294fdb7ecf4"
TERMINAL_PAYLOAD_SHA = "940bf4486fceb9d8f78629da2de4ea9796e2e595565de06e8736e134cccbd0b7"
TERMINAL_SIGNATURE = (
    "bc964db36141550036df892cb20a68c6d531b14c8d2aed484dcf4bce46f2d9c7c"
    "482c5a484160ccc4e5f0f32bdbf9bb9c5dff522c20b965210de4519c242740d"
)
TERMINAL_SIGNED_SHA = "08bc37b26e47a486be077771e0b443bd27724f71dae0d742a49920a8f0b5763a"
PREVIOUS_FIELDS = (
    "previous_terminal_receipt_sha256", "previous_reservation_receipt_sha256",
    "previous_run_id", "previous_prompt_id",
)


def unsigned_retry_reservation():
    failed = unsigned_terminal("known_failure")
    failed_receipt = {
        **{name: val for name, val in failed.items()
           if name not in ("schema", "nonce", "expires_unix_ms")},
        "terminal_id": "30000000-0000-4000-8000-000000000006",
        "terminal_witness_sha256": sha(raw(signed_terminal(failed))),
        "settled_at_unix_ms": TERMINAL_NOW,
    }
    failure_sha = terminal_receipt_sha(failed_receipt)
    recovered = dict(unsigned_continuation("recover_after_terminal"),
                     settled_terminal_receipt_sha256=failure_sha)
    new_hash = sha(b"9" * 64)  # invented public fixture, no actual bearer
    lease_receipt = {
        **{name: val for name, val in recovered.items()
           if name not in ("schema", "nonce", "expires_unix_ms")},
        "continuation_id": "30000000-0000-4000-8000-000000000008",
        "continuation_witness_sha256": sha(raw(signed_continuation(recovered))),
        "accepted_at_unix_ms": RECOVERY_NOW, "effective_lease_token_sha256": new_hash,
    }
    return {
        **unsigned_reservation(), "nonce": "c" * 64, "expires_unix_ms": RECOVERY_NOW + 31_000,
        "lease_id": recovered["next_lease_id"], "lease_token_sha256": new_hash,
        "lease_receipt_sha256": continuation_receipt_sha(lease_receipt),
        "run_id": RETRY_RUN, "shot_attempt": 2,
        "previous_terminal_receipt_sha256": failure_sha,
        "previous_reservation_receipt_sha256": failed["reservation_receipt_sha256"],
        "previous_run_id": RUN_ID, "previous_prompt_id": RUN_ID,
    }


def unsigned_retry_terminal():
    retry = unsigned_retry_reservation()
    scope = {name: val for name, val in retry.items()
             if name not in ("schema", "nonce", "expires_unix_ms")}
    receipt = {
        **scope, "reservation_id": RETRY_RESERVATION_ID,
        "reservation_witness_sha256": sha(raw(signed_reservation(retry))),
        "reserved_at_unix_ms": RETRY_NOW, "reservation_expires_unix_ms": RECOVERY_NOW + 120_000,
    }
    return {
        **scope, "schema": terminal_codec.TERMINAL_SCHEMA, "nonce": "d" * 64,
        "expires_unix_ms": RETRY_TERMINAL_NOW + 10_000,
        "reservation_id": RETRY_RESERVATION_ID,
        "reservation_witness_sha256": receipt["reservation_witness_sha256"],
        "reservation_receipt_sha256": receipt_digest(receipt),
        "prompt_id": RETRY_RUN, "submitted_journal_sha256": "5" * 64,
        "history_sha256": "6" * 64, "outcome": "succeeded", "output_sha256": "7" * 64,
        "output_bytes": 123457, "output_width": 576, "output_height": 1024, "output_frames": 49,
        "output_fps": 24, "output_mime_type": "video/mp4", "media_probe_sha256": "8" * 64,
    }


def verify_retry_reservation(value=None, expected=None):
    return reservation_codec.verify_reservation_witness(
        raw(value if value is not None else signed_reservation(unsigned_retry_reservation())),
        raw(expected if expected is not None else unsigned_retry_reservation()),
        PUBLIC_KEY, RETRY_NOW,
    )


def verify_retry_terminal(value=None, expected=None):
    return terminal_codec.verify_terminal_witness(
        raw(value if value is not None else signed_terminal(unsigned_retry_terminal())),
        raw(expected if expected is not None else unsigned_retry_terminal()),
        PUBLIC_KEY, RETRY_TERMINAL_NOW,
    )


def test_actual_closed_attempt2_shared_reservation_and_terminal_goldens():
    expected = unsigned_retry_reservation()
    assert expected["previous_terminal_receipt_sha256"] == PRIOR_FAILED_TERMINAL_SHA
    assert expected["lease_receipt_sha256"] == RECOVERY_RECEIPT_SHA
    try:
        payload = reservation_codec.encode_unsigned_reservation_payload(raw(expected))
    except ValueError:
        pytest.fail("PREPARED_DIRECTOR_RETRY_CODEC_RED: exact closed attempt2 branch absent")
    assert len(payload) == 2326 and sha(payload) == RETRY_PAYLOAD_SHA
    signed = signed_reservation(expected)
    assert signed["signature"] == RETRY_SIGNATURE and sha(raw(signed)) == RETRY_SIGNED_SHA
    assert reservation_codec.encode_signed_reservation_payload(raw(signed)) == payload
    observed = verify_retry_reservation(signed, expected)
    assert observed.run_id == RETRY_RUN and observed.previous_run_id == RUN_ID
    assert observed.previous_prompt_id == RUN_ID and observed.shot_attempt == 2
    base = unsigned_reservation()
    for name in (
        "shot_task_id", "recipe_sha256", "dispatcher_fingerprint", "graph_sha256", "frames",
    ):
        assert expected[name] == base[name]
    terminal = unsigned_retry_terminal()
    assert terminal["reservation_receipt_sha256"] == RETRY_RECEIPT_SHA
    payload = terminal_codec.encode_unsigned_terminal_payload(raw(terminal))
    assert len(payload) == 3118 and sha(payload) == TERMINAL_PAYLOAD_SHA
    signed = signed_terminal(terminal)
    assert signed["signature"] == TERMINAL_SIGNATURE and sha(raw(signed)) == TERMINAL_SIGNED_SHA
    assert terminal_codec.encode_signed_terminal_payload(raw(signed)) == payload
    result = verify_retry_terminal(signed, terminal)
    assert result.shot_attempt == 2 and result.outcome == "succeeded"
    assert result.prompt_id == result.run_id == RETRY_RUN
    for name in PREVIOUS_FIELDS:
        assert getattr(result, name) == expected[name]


@pytest.mark.parametrize("field", PREVIOUS_FIELDS)
def test_attempt2_requires_every_prior_identity_attempt1_rejects_even_null(field):
    retry = unsigned_retry_reservation()
    del retry[field]
    with pytest.raises(ValueError):
        reservation_codec.encode_unsigned_reservation_payload(raw(retry))
    terminal = unsigned_retry_terminal()
    del terminal[field]
    with pytest.raises(ValueError):
        terminal_codec.encode_unsigned_terminal_payload(raw(terminal))
    first = dict(unsigned_reservation(), **{field: None})
    with pytest.raises(ValueError):
        reservation_codec.encode_unsigned_reservation_payload(raw(first))
    first_t = dict(unsigned_terminal(), **{field: None})
    with pytest.raises(ValueError):
        terminal_codec.encode_unsigned_terminal_payload(raw(first_t))


@pytest.mark.parametrize("changes", [
    {"shot_attempt": 1}, {"shot_attempt": 3}, {"shot_attempt": True},
    {"shot_attempt": 2.0}, {"shot_attempt": "2"}, {"previous_prompt_id": RETRY_RUN},
    {"previous_run_id": RETRY_RUN, "previous_prompt_id": RETRY_RUN},
    {"previous_terminal_receipt_sha256": "0" * 64},
    {"previous_reservation_receipt_sha256": PRIOR_FAILED_TERMINAL_SHA},
    {"previous_failure_code": "COMFY_EXECUTION_FAILED"}, {"history": {}},
    {"error_message": "private raw error"}, {"lease_token": "9" * 64},
])
def test_closed_retry_branch_rejects_third_conflicting_and_unproved_fields(changes):
    retry = dict(unsigned_retry_reservation(), **changes)
    with pytest.raises(ValueError):
        reservation_codec.encode_unsigned_reservation_payload(raw(retry))
    terminal = dict(unsigned_retry_terminal(), **changes)
    with pytest.raises(ValueError):
        terminal_codec.encode_unsigned_terminal_payload(raw(terminal))


@pytest.mark.parametrize("field", [
    "project_task_id", "shot_task_id", "lease_id", "project_attempt_id",
])
def test_prior_run_cannot_alias_current_operational_id(field):
    retry = unsigned_retry_reservation()
    retry.update(previous_run_id=retry[field], previous_prompt_id=retry[field])
    with pytest.raises(ValueError):
        reservation_codec.parse_reservation_witness(raw(signed_reservation(retry)))
    terminal = unsigned_retry_terminal()
    terminal.update(previous_run_id=terminal[field], previous_prompt_id=terminal[field])
    with pytest.raises(ValueError):
        terminal_codec.parse_terminal_witness(raw(signed_terminal(terminal)))


def test_terminal_retry_cannot_alias_new_reservation_or_previous_receipt():
    terminal = unsigned_retry_terminal()
    for changes in (
        {"previous_run_id": RETRY_RESERVATION_ID, "previous_prompt_id": RETRY_RESERVATION_ID},
        {"reservation_receipt_sha256": terminal["previous_terminal_receipt_sha256"]},
        {"reservation_receipt_sha256": terminal["previous_reservation_receipt_sha256"]},
    ):
        with pytest.raises(ValueError):
            terminal_codec.parse_terminal_witness(raw(signed_terminal(dict(terminal, **changes))))


def test_valid_resigned_changed_retry_prior_proof_or_graph_not_independent_expected():
    original = unsigned_retry_reservation()
    later = unsigned_retry_terminal()
    for field in ("previous_terminal_receipt_sha256", "previous_reservation_receipt_sha256",
                  "recipe_sha256", "graph_sha256"):
        changed = dict(original, **{field: "f" * 64})
        with pytest.raises(ValueError):
            verify_retry_reservation(signed_reservation(changed), original)
        changed_terminal = dict(later, **{field: "f" * 64})
        with pytest.raises(ValueError):
            verify_retry_terminal(signed_terminal(changed_terminal), later)


def test_second_terminal_known_failure_has_no_output_or_retry_three_fields():
    success = unsigned_retry_terminal()
    failure = {name: val for name, val in success.items() if name not in (
        "output_sha256", "output_bytes", "output_width", "output_height", "output_frames",
        "output_fps", "output_mime_type", "media_probe_sha256",
    )}
    failure.update(outcome="known_failure", failure_code="COMFY_EXECUTION_FAILED")
    signed = signed_terminal(failure)
    assert verify_retry_terminal(signed, failure).shot_attempt == 2
    assert verify_retry_terminal(signed, failure).outcome == "known_failure"
    for changes in ({"shot_attempt": 3}, {"output_sha256": "f"*64}, {"outcome": "unknown"}):
        with pytest.raises(ValueError):
            terminal_codec.parse_terminal_witness(raw(signed_terminal(dict(failure, **changes))))
