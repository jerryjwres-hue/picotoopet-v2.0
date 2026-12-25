"""Synthetic full two-shot continuation/known-failure retry through existing queue."""

from __future__ import annotations

import pytest
from test_prepared_director_continuation import accept as continue_accept
from test_prepared_director_continuation import challenge as continue_challenge
from test_prepared_director_continuation import clock, facts
from test_prepared_director_continuation import issue as continue_issue
from test_prepared_director_continuation_codec import signed_continuation
from test_prepared_director_reservation import (
    OTHER_RUN,
    reservation_issue,
    reserve,
    setup_claim,
)
from test_prepared_director_reservation import challenge as reserve_challenge
from test_prepared_director_reservation_codec import RUN_ID, signed_reservation
from test_prepared_director_submission import core as core
from test_prepared_director_submission import history, rows
from test_prepared_director_terminal import CHALLENGES as TERMINAL_CHALLENGES
from test_prepared_director_terminal import TERMINALS, settle
from test_prepared_director_terminal import issue as terminal_issue
from test_prepared_director_terminal_codec import signed_terminal
from test_prepared_project_authority import DEVICE, PREFIX, headers

from picotoopet_core.domain.enums import TaskStatus

THIRD_RUN = "30000000-0000-4000-8000-000000000010"


def reserve_exact(client, digest, effective, shot_task_id, run, *, attempt=1):
    # Core independently derives prior proof in retry branch; caller identifies
    # exact next ordered shot, current effective lease and native run only.
    return reserve_challenge(
        client, digest, effective, run_id=run,
        changes={"shot_task_id": shot_task_id, "shot_attempt": attempt},
    )


def next_reservation(client, digest, effective, shot, run, *, attempt=1):
    response = reserve_exact(client, digest, effective, shot["shot_task_id"], run, attempt=attempt)
    assert response.status_code == 200, response.text
    expected = response.json()
    for name, val in shot.items():
        assert expected[name] == val
    assert expected["lease_id"] == effective["lease_id"]
    assert expected["lease_receipt_sha256"] == effective["lease_receipt_sha256"]
    assert expected["lease_token_sha256"] == effective["lease_token_sha256"]
    assert expected["shot_attempt"] == attempt and expected["run_id"] == run
    signed = signed_reservation(expected)
    accepted = reserve(client, digest, effective, signed)
    assert accepted.status_code == 200, accepted.text
    return expected, signed, accepted.json()


def effective_view(initial, continuation, raw_token):
    return {
        **initial, "lease_id": continuation["next_lease_id"],
        "lease_receipt_sha256": continuation["continuation_receipt_sha256"],
        "lease_expires_unix_ms": continuation["next_lease_expires_unix_ms"],
        "lease_token_sha256": continuation["effective_lease_token_sha256"],
        "lease_token": raw_token,
    }


def finish(client, digest, reservation, outcome="succeeded"):
    expected = terminal_issue(client, digest, reservation, outcome=outcome)
    signed = signed_terminal(expected)
    response = settle(client, digest, signed)
    assert response.status_code == 200, response.text
    return signed, response.json()


def first_reservation(client, db, monkeypatch):
    cap, digest, approval, prepared, _, _, lease = setup_claim(client, db, monkeypatch, count=2)
    expected = reservation_issue(client, digest, lease)
    first = reserve(client, digest, lease, signed_reservation(expected))
    assert first.status_code == 200, first.text
    return cap, digest, approval, prepared, lease, first.json()


def assert_running(db, lease):
    row = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (lease["project_task_id"],))
    assert row["status"] == TaskStatus.RUNNING.value and row["finished_at"] is None
    assert row["attempt_count"] == 1
    assert len(rows(db, "task_attempts")) == 1


def assert_complete(db, lease, prior_events, prior_outbox):
    task = db.fetchone("SELECT * FROM tasks WHERE task_id=?", (lease["project_task_id"],))
    assert task["status"] == TaskStatus.COMPLETED.value
    assert task["attempt_count"] == 1 and task["finished_at"] is not None
    assert task["lease_owner"] is None and task["lease_expires_at"] is None
    attempts = rows(db, "task_attempts")
    assert len(attempts) == 1 and attempts[0]["attempt_id"] == lease["attempt_id"]
    assert attempts[0]["status"] == TaskStatus.COMPLETED.value
    assert attempts[0]["finished_at"] == task["finished_at"]
    events = rows(db, "task_events")
    assert len(events) == len(prior_events) + 1
    assert events[-1]["from_status"] == TaskStatus.RUNNING.value
    assert events[-1]["to_status"] == TaskStatus.COMPLETED.value
    assert len(rows(db, "event_outbox")) == len(prior_outbox) + 1
    assert rows(db, "production_jobs") == () and rows(db, "production_attempts") == ()


def assert_no_continuation(client, digest, lease, terminal, db, monkeypatch):
    # The project is already completed/exhausted. Prove the otherwise live
    # heartbeat and subsequent expired positive-terminal recovery both deny.
    before = facts(db)
    assert continue_challenge(client, digest, lease, bearer=lease["lease_token"]
                              ).status_code == 409
    clock(monkeypatch, lease["lease_expires_unix_ms"] + 1)
    assert continue_challenge(client, digest, lease, terminal=terminal).status_code == 409
    assert facts(db) == before


def test_actual_two_ordered_shot_success_existing_queue_complete_only_after_both(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, prepared, lease, first = first_reservation(client, db, monkeypatch)
    prior_events = rows(db, "task_events")
    prior_outbox = rows(db, "event_outbox")
    before = facts(db)
    # Unknown run: second ordinal cannot reserve before positive terminal.
    assert reserve_exact(client, digest, lease, lease["shots"][1]["shot_task_id"], OTHER_RUN
                         ).status_code == 409
    assert facts(db) == before and first["can_post"] is False
    # Automatic active heartbeat, then first terminal observed AFTER original
    # one-shot POST cutoff but while the effective project lease is current.
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 60_000)
    heartbeat = continue_issue(client, digest, lease, bearer=lease["lease_token"])
    renewed = continue_accept(client, digest, signed_continuation(heartbeat),
                              bearer=lease["lease_token"])
    assert renewed.status_code == 200
    effective = effective_view(lease, renewed.json(), lease["lease_token"])
    clock(monkeypatch, lease["claimed_at_unix_ms"] + 130_000)
    _, first_terminal = finish(client, digest, first)
    assert first_terminal["state"] == "TERMINAL_SUCCEEDED"
    assert first_terminal["can_post"] is False
    assert_running(db, lease)
    updated = history(client, digest).json()
    assert updated["shots"][0]["state"] == "SUCCEEDED"
    assert updated["shots"][1]["state"] == "PENDING"
    assert updated["shot_mapping_sha256"] == lease["shot_mapping_sha256"]
    snapshot = facts(db)
    # Old successful first shot cannot be rerun; next uses CURRENT effective
    # receipt, not original lease identity/cutoff.
    assert reserve_exact(client, digest, effective, lease["shots"][0]["shot_task_id"],
                         OTHER_RUN).status_code == 409
    assert reserve_exact(client, digest, lease, lease["shots"][1]["shot_task_id"],
                         OTHER_RUN).status_code == 409
    assert facts(db) == snapshot
    response = reserve_exact(
        client, digest, effective, lease["shots"][1]["shot_task_id"], OTHER_RUN,
    )
    if response.status_code == 409:
        pytest.fail("PREPARED_DIRECTOR_NEXT_SHOT_RED: verified success cannot advance next shot")
    assert response.status_code == 200, response.text
    expected = response.json()
    for key, val in lease["shots"][1].items():
        assert expected[key] == val
    assert expected["frames"] == prepared["shots"][1]["recipe"]["frames"]
    assert expected["lease_receipt_sha256"] == effective["lease_receipt_sha256"]
    second_signed = signed_reservation(expected)
    second_response = reserve(client, digest, effective, second_signed)
    assert second_response.status_code == 200
    second = second_response.json()
    assert second["reservation_expires_unix_ms"] == effective["lease_expires_unix_ms"]
    assert_running(db, lease)
    # Last historical terminal may reconcile after lease expiry; no new send.
    clock(monkeypatch, effective["lease_expires_unix_ms"] + 1)
    second_terminal_signed, second_terminal = finish(client, digest, second)
    assert second_terminal["state"] == "TERMINAL_SUCCEEDED"
    assert_complete(db, lease, prior_events, prior_outbox)
    project = client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json()
    assert project["state"] == "SHOTS_SUCCEEDED_AWAITING_EDITORIAL_QA"
    assert project["can_publish"] is False
    submission = history(client, digest).json()
    assert [shot["state"] for shot in submission["shots"]] == ["SUCCEEDED", "SUCCEEDED"]
    assert submission["shot_mapping_sha256"] == lease["shot_mapping_sha256"]
    finished = facts(db)
    assert settle(client, digest, second_terminal_signed).json()["terminal_receipt_sha256"] == (
        second_terminal["terminal_receipt_sha256"]
    )
    assert facts(db) == finished
    assert reserve_exact(client, digest, effective, lease["shots"][1]["shot_task_id"],
                         THIRD_RUN).status_code == 409


@pytest.mark.parametrize("retry_outcome", ["succeeded", "known_failure"])
def test_actual_known_failure_only_exact_retry2_then_success_or_exhausted_hold(
    core, monkeypatch, retry_outcome,
):
    _, _, client, db = core
    _, digest, _, _, lease, first = first_reservation(client, db, monkeypatch)
    events = rows(db, "task_events")
    outbox = rows(db, "event_outbox")
    _, failed = finish(client, digest, first, outcome="known_failure")
    assert failed["state"] == "TERMINAL_KNOWN_FAILURE"
    assert_running(db, lease)
    before = facts(db)
    # Positive known failure permits only exact bounded retry of this shot,
    # never skip to the second ordinal or recreate attempt1.
    assert reserve_exact(client, digest, lease, lease["shots"][1]["shot_task_id"],
                         OTHER_RUN).status_code == 409
    assert reserve_exact(client, digest, lease, lease["shots"][0]["shot_task_id"],
                         OTHER_RUN).status_code == 409
    assert facts(db) == before
    expected, _, retry = next_reservation(
        client, digest, lease, lease["shots"][0], OTHER_RUN, attempt=2,
    )
    assert expected["previous_terminal_receipt_sha256"] == failed["terminal_receipt_sha256"]
    assert expected["previous_reservation_receipt_sha256"] == first["reservation_receipt_sha256"]
    assert expected["previous_run_id"] == expected["previous_prompt_id"] == RUN_ID
    assert expected["frames"] == first["frames"]
    assert expected["graph_sha256"] == first["graph_sha256"]
    retry_signed, retry_terminal = finish(client, digest, retry, outcome=retry_outcome)
    assert retry_terminal["shot_attempt"] == 2
    before = facts(db)
    assert reserve_exact(client, digest, lease, lease["shots"][0]["shot_task_id"],
                         THIRD_RUN, attempt=3).status_code in (403,409,422)
    assert facts(db) == before
    if retry_outcome == "known_failure":
        assert reserve_exact(client, digest, lease, lease["shots"][1]["shot_task_id"],
                             THIRD_RUN).status_code == 409
        assert facts(db) == before
        assert_running(db, lease)
        observed = history(client, digest).json()
        assert observed["state"] == "CLAIMED_HELD"
        assert observed["hold_reason"] == "SHOT_RETRY_EXHAUSTED"
        assert observed["shots"][0]["state"] == "KNOWN_FAILURE"
        assert observed["shots"][1]["state"] == "PENDING"
        assert rows(db, "task_events") == events and rows(db, "event_outbox") == outbox
        assert_no_continuation(client, digest, lease, retry_terminal, db, monkeypatch)
        return
    _, _, second = next_reservation(client, digest, lease, lease["shots"][1], THIRD_RUN)
    signed, terminal = finish(client, digest, second)
    assert terminal["state"] == "TERMINAL_SUCCEEDED"
    assert_complete(db, lease, events, outbox)
    assert history(client, digest).json()["state"] == "SHOTS_SUCCEEDED_AWAITING_EDITORIAL_QA"
    before = facts(db)
    assert settle(client, digest, signed).json()["terminal_receipt_sha256"] == (
        terminal["terminal_receipt_sha256"]
    )
    # Prior attempt2 terminal remains the same accepted historic receipt.
    assert settle(client, digest, retry_signed).json()["terminal_receipt_sha256"] == (
        retry_terminal["terminal_receipt_sha256"]
    )
    assert facts(db) == before
    assert_no_continuation(client, digest, lease, terminal, db, monkeypatch)


def test_recovery_after_first_success_new_bearer_next_shot_under_same_approval(core, monkeypatch):
    _, _, client, db = core
    _, digest, approval, _, lease, first = first_reservation(client, db, monkeypatch)
    first_signed, first_terminal = finish(client, digest, first)
    clock(monkeypatch, lease["lease_expires_unix_ms"])
    expected = continue_issue(client, digest, lease, terminal=first_terminal)
    assert expected["mode"] == "recover_after_terminal"
    recovered = continue_accept(client, digest, signed_continuation(expected))
    assert recovered.status_code == 200
    new = recovered.json()
    effective = effective_view(lease, new, new["lease_token"])
    assert effective["lease_id"] != lease["lease_id"]
    assert effective["approval_id"] == approval
    before = facts(db)
    # Correct effective digest/id but obsolete bearer cannot create a new intent.
    bad = dict(effective, lease_token=lease["lease_token"])
    assert reserve_exact(client, digest, bad, lease["shots"][1]["shot_task_id"],
                         OTHER_RUN).status_code in (403,409)
    assert facts(db) == before
    _, _, second = next_reservation(client, digest, effective, lease["shots"][1], OTHER_RUN)
    assert second["lease_id"] == new["next_lease_id"]
    assert second["lease_receipt_sha256"] == new["continuation_receipt_sha256"]
    assert second["approval_id"] == approval
    # A newer reservation doesn't erase prior accepted terminal proof for restart.
    endpoint = PREFIX + "/" + digest + "/terminal-proof"
    response = client.get(endpoint, params={"reservation_id": first["reservation_id"]},
                          headers=headers(DEVICE))
    assert response.status_code == 200
    assert response.json()["witness"] == first_signed
    assert response.json()["receipt"]["terminal_receipt_sha256"] == (
        first_terminal["terminal_receipt_sha256"]
    )



@pytest.mark.parametrize("mutation", ["deleted", "moved", "extra_consumed"])
def test_verified_prior_terminal_must_exist_before_global_release_or_next_shot(
    core, monkeypatch, mutation,
):
    _, _, client, db = core
    cap, digest, _, _, lease, first = first_reservation(client, db, monkeypatch)
    _, other_digest, _, _, _, _, other_lease = setup_claim(
        client, db, monkeypatch, count=28, cap=cap,
    )
    before = facts(db)
    assert reserve_exact(client, other_digest, other_lease,
                         other_lease["shots"][0]["shot_task_id"], THIRD_RUN).status_code == 409
    assert facts(db) == before
    first_witness, terminal = finish(client, digest, first)
    intact = facts(db)
    row, = rows(db, TERMINALS)
    proof, = rows(db, TERMINAL_CHALLENGES)
    if mutation == "deleted":
        db.execute(f"DELETE FROM {TERMINALS} WHERE terminal_id=?", (row["terminal_id"],))
    elif mutation == "moved":
        db.execute(f"UPDATE {TERMINALS} SET project_task_id=? WHERE terminal_id=?",
                   (other_lease["project_task_id"], row["terminal_id"]))
        db.execute(f"UPDATE {TERMINAL_CHALLENGES} SET project_task_id=? WHERE nonce_digest=?",
                   (other_lease["project_task_id"], proof["nonce_digest"]))
    else:
        extra = dict(proof, nonce_digest="f"*64, accepted_witness_sha256="e"*64)
        db.execute(f"INSERT INTO {TERMINAL_CHALLENGES} ({','.join(extra)}) "
                   f"VALUES ({','.join('?' for _ in extra)})", tuple(extra.values()))
    corrupted = facts(db)
    endpoint = PREFIX + "/" + digest + "/terminal-proof"
    assert history(client, digest).status_code == 409
    assert client.get(endpoint, params={"reservation_id": first["reservation_id"]},
                      headers=headers(DEVICE)).status_code == 409
    assert reserve_exact(client, digest, lease, lease["shots"][1]["shot_task_id"],
                         OTHER_RUN).status_code == 409
    assert reserve_exact(client, other_digest, other_lease,
                         other_lease["shots"][0]["shot_task_id"], THIRD_RUN).status_code == 409
    assert facts(db) == corrupted
    if mutation == "deleted":
        db.execute(f"INSERT INTO {TERMINALS} ({','.join(row)}) "
                   f"VALUES ({','.join('?' for _ in row)})", tuple(row.values()))
    elif mutation == "moved":
        db.execute(f"UPDATE {TERMINALS} SET project_task_id=? WHERE terminal_id=?",
                   (lease["project_task_id"], row["terminal_id"]))
        db.execute(f"UPDATE {TERMINAL_CHALLENGES} SET project_task_id=? WHERE nonce_digest=?",
                   (lease["project_task_id"], proof["nonce_digest"]))
    else:
        db.execute(f"DELETE FROM {TERMINAL_CHALLENGES} WHERE nonce_digest=?", ("f"*64,))
    assert facts(db) == intact
    accepted = client.get(endpoint, params={"reservation_id": first["reservation_id"]},
                          headers=headers(DEVICE))
    assert accepted.status_code == 200
    assert accepted.json()["witness"] == first_witness
    assert accepted.json()["receipt"] == terminal
    assert client.get(endpoint, params={"reservation_id": THIRD_RUN},
                      headers=headers(DEVICE)).status_code in (404, 409)
    assert client.get(PREFIX + "/" + other_digest + "/terminal-proof",
                      params={"reservation_id": first["reservation_id"]},
                      headers=headers(DEVICE)).status_code in (404, 409)
    assert facts(db) == intact
    # Restoring the exact sealed proof permits a fresh separate signed intent,
    # not automatic POST or any reuse of the old run/nonce/authority.
    _, _, other = next_reservation(
        client, other_digest, other_lease, other_lease["shots"][0], THIRD_RUN,
    )
    assert other["can_post"] is False
    assert other["project_task_id"] == other_lease["project_task_id"]


def test_final_terminal_and_existing_queue_completion_outbox_are_atomic(core, monkeypatch):
    _, _, client, db = core
    _, digest, _, _, lease, first = first_reservation(client, db, monkeypatch)
    events = rows(db, "task_events")
    outbox = rows(db, "event_outbox")
    finish(client, digest, first)
    _, _, second = next_reservation(client, digest, lease, lease["shots"][1], OTHER_RUN)
    signed = signed_terminal(terminal_issue(client, digest, second))
    before = facts(db)
    db.execute("CREATE TRIGGER synthetic_project_complete_abort BEFORE INSERT ON event_outbox "
               "BEGIN SELECT RAISE(ABORT, 'synthetic project completion failure'); END")
    try:
        assert settle(client, digest, signed).status_code == 409
        assert facts(db) == before
        assert_running(db, lease)
        assert rows(db, "task_events") == events and rows(db, "event_outbox") == outbox
    finally:
        db.execute("DROP TRIGGER synthetic_project_complete_abort")
    accepted = settle(client, digest, signed)
    assert accepted.status_code == 200, accepted.text
    assert accepted.json()["state"] == "TERMINAL_SUCCEEDED"
    assert_complete(db, lease, events, outbox)
    final = facts(db)
    assert settle(client, digest, signed).json() == accepted.json()
    assert facts(db) == final
