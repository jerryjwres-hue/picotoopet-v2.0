"""Pure inherited-stream protocol tests, no real pipes/socket/native proof."""

from __future__ import annotations

import json
import struct
import time
from copy import deepcopy
from types import SimpleNamespace

import pytest

from picotoopet_core.production.terminal_disposition_release import (
    TerminalReleaseScope,
    TerminalReleaseInvocation,
)
from picotoopet_core.security.owner_principal import OwnerPrincipal

INSTANCE = "99000000-0000-4000-8000-000000000002"
SUB = "pet:test-dog"
SID = "S-1-5-21-1000"
PORT = 38001
REMOTE = 38002


def test_private_pair_module_exists():
    import importlib.util

    assert importlib.util.find_spec("picotoopet_core.production.private_terminal_parent_proof")


def frame(value):
    b = json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("ascii")
    return struct.pack("<I", len(b)) + b


@pytest.fixture
def rig():
    from picotoopet_core.production import private_terminal_parent_proof as api

    launch = dict(
        server_pid=123,
        creation_filetime=99999,
        port=PORT,
        owner_sid=SID,
        instance_sha256="1" * 64,
        profile_sha256="2" * 64,
        core_package_sha256="3" * 64,
        executable_sha256="4" * 64,
        launch_command_sha256="5" * 64,
        executable_identity_sha256="6" * 64,
    )
    client = dict(
        pid=456,
        creation_filetime=88888,
        owner_sid=SID,
        image_sha256="7" * 64,
        image_identity_sha256="8" * 64,
    )
    scope = TerminalReleaseScope(
        subject_key=SUB,
        action="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY",
        terminal_run_id="99000000-0000-4000-8000-000000000003",
        **{
            k: format(i, "064x")
            for i, k in enumerate(
                (
                    "scope_sha256",
                    "owner_decision_sha256",
                    "pin_sha256",
                    "new_build_sha256",
                    "marker_sha256",
                    "original_consumed_use_sha256",
                    "continuation_use_sha256",
                    "settled_baseline_sha256",
                ),
                1,
            )
        },
    )
    client["image_sha256"] = scope.new_build_sha256
    inv = TerminalReleaseInvocation(instance_id=INSTANCE, nonce="9" * 64)
    principal = OwnerPrincipal(
        actor_id="actor",
        credential_id="owner",
        subject_keys=(SUB,),
        permissions=("diagnostic.terminal_disposition",),
        registry_revision=1,
    )
    r = SimpleNamespace(
        api=api,
        launch=launch,
        client=client,
        scope=scope,
        inv=inv,
        principal=principal,
        now=100.0,
        reply_override=None,
        phase="connecting",
        gesture=None,
        sent=[],
        aborted=0,
        pending=b"",
        port=REMOTE,
    )

    class Socket:
        def fileno(self):
            return 123

        def getsockname(self):
            return ("127.0.0.1", PORT)

        def getpeername(self):
            return ("127.0.0.1", r.port)

    class Pair:
        def require_empty(self, deadline):
            if r.pending:
                raise PermissionError

        def send_all(self, data, deadline):
            req = json.loads(data[4:].decode("ascii"))
            assert struct.unpack("<I", data[:4])[0] == len(data) - 4
            r.sent.append(req)
            stage = req["stage"]
            if stage == "foreground":
                r.gesture = "a" * 64
            reply = dict(req)
            reply.update(
                kind={
                    "accept": "accepted",
                    "require_scope": "scope_proof",
                    "foreground": "foreground_proof",
                }[req["kind"]],
                launch=deepcopy(r.launch),
                client=deepcopy(r.client),
                scope=r.scope.model_dump(mode="json"),
                client_phase=r.phase,
                gesture_nonce=r.gesture,
                principal=r.principal.model_dump(mode="json") if r.gesture else None,
            )
            if r.reply_override:
                reply = r.reply_override(reply, req)
            r.pending = reply if isinstance(reply, bytes) else frame(reply)

        def receive_exact(self, count, deadline):
            result, r.pending = r.pending[:count], r.pending[count:]
            return result

        def abort(self):
            r.aborted += 1
            r.pending = b""

    r.sock = Socket()
    r.pair = Pair()
    r.factory = api._ParentProofFactory(
        INSTANCE, launch, client, scope, r.pair, clock=lambda: r.now
    )
    r.open = lambda: r.factory.accept(r.sock, r.now + 20)
    return r


def test_fixture_current_rechecked_each_actual_proof_exchange(rig):
    r = rig
    calls = []
    r.factory = r.api._ParentProofFactory(
        INSTANCE, r.launch, r.client, r.scope, r.pair, clock=lambda: r.now,
        fixture_loop_current=lambda: calls.append(True),
    )
    peer = r.open()
    previous = len(calls)
    assert previous >= 6
    peer.require_scope(r.sock, r.inv, r.now + 20)
    assert len(calls) > previous
    r.phase = "auth"
    peer.require_scope(r.sock, r.inv, r.now + 20)
    r.phase = "approve"
    peer.require_scope(r.sock, r.inv, r.now + 20)
    previous = len(calls)
    peer.foreground(r.sock, object(), r.inv, r.principal, r.scope, r.now + 20)
    assert len(calls) > previous
    r.phase = "claim"
    previous = len(calls)
    peer.require_scope(r.sock, r.inv, r.now + 20)
    assert len(calls) > previous
    peer.close()


@pytest.mark.parametrize("late", [False, True])
def test_fixture_loop_drift_aborts_current_proof_without_new_request(rig, late):
    r = rig
    active = True

    def current():
        if not active:
            if late:
                raise PermissionError("untrusted")
            return False

    r.factory = r.api._ParentProofFactory(
        INSTANCE, r.launch, r.client, r.scope, r.pair, clock=lambda: r.now,
        fixture_loop_current=current,
    )
    peer = r.open()
    active = False
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert r.aborted == 1 and len(r.sent) == 1
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)


@pytest.mark.parametrize("late", [120.0, 99.0, float("nan")])
def test_fixture_metadata_cannot_outlive_original_proof_deadline(rig, late):
    r = rig
    count = 0

    def current():
        nonlocal count
        count += 1
        # The final metadata callback, after receiving and validating the wire frame.
        if count == 7:
            r.now = late

    r.factory = r.api._ParentProofFactory(
        INSTANCE, r.launch, r.client, r.scope, r.pair, clock=lambda: r.now,
        fixture_loop_current=current,
    )
    # Verify final _check must fail, not a subsequent phase boundary.
    with pytest.raises(PermissionError):
        r.open()
    assert count == 7 and len(r.sent) == 1 and r.aborted == 1


def test_fixture_loop_late_drift_after_request_discards_response(rig):
    r = rig

    def current():
        if len(r.sent) >= 2:
            raise PermissionError

    r.factory = r.api._ParentProofFactory(
        INSTANCE, r.launch, r.client, r.scope, r.pair, clock=lambda: r.now,
        fixture_loop_current=current,
    )
    peer = r.open()
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert r.aborted == 1 and len(r.sent) == 2 and not r.pending
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)


def test_preflight_gesture_singleton_then_scope_revalidates(rig):
    r = rig
    peer = r.open()
    assert r.sent[-1]["kind"] == "accept" and r.sent[-1]["invocation_nonce"] is None
    assert peer.require_scope(r.sock, r.inv, r.now + 20) == r.scope
    r.phase = "auth"
    assert peer.require_scope(r.sock, r.inv, r.now + 20) == r.scope
    r.phase = "approve"
    peer.require_scope(r.sock, r.inv, r.now + 20)
    ws = object()
    g = peer.foreground(r.sock, ws, r.inv, r.principal, r.scope, r.now + 20)
    assert (g.socket, g.invocation, g.principal, g.scope) == (ws, r.inv, r.principal, r.scope)
    for p in (
        "claim",
        "consume",
        "current-preflight",
        "current-before-current-evidence",
        "current-first-cas",
        "current-final-cas",
    ):
        r.phase = p
        assert peer.require_scope(r.sock, r.inv, r.now + 20) == r.scope
    assert len({v["connection_nonce"] for v in r.sent}) == 1
    assert [v["sequence"] for v in r.sent] == list(range(1, len(r.sent) + 1))
    peer.close()
    peer.close()
    assert r.aborted == 1
    with pytest.raises(PermissionError):
        r.open()


@pytest.mark.parametrize(
    "field,value",
    [
        ("connection_nonce", "b" * 64),
        ("sequence", 2),
        ("local_port", 9999),
        ("remote_port", 9999),
        ("stage", "scope"),
        ("instance_id", "wrong"),
        ("version", "wrong"),
        ("kind", "scope_proof"),
        ("client_phase", "approve"),
        ("gesture_nonce", "a" * 64),
        ("principal", {}),
        ("extra", "x"),
    ],
)
def test_bad_accept_never_retry(rig, field, value):
    r = rig
    r.reply_override = lambda rep, _: {**rep, field: value}
    with pytest.raises(PermissionError):
        r.open()
    assert r.aborted == 1 and len(r.sent) == 1
    with pytest.raises(PermissionError):
        r.open()
    assert len(r.sent) == 1


@pytest.mark.parametrize(
    "case",
    [
        "duplicate",
        "oversize",
        "truncated",
        "noncanonical",
        "invalidascii",
        "pending",
        "wrong_launch",
        "wrong_client",
        "wrong_scope",
    ],
)
def test_bad_wire_denied_permanently(rig, case):
    r = rig

    def mutate(rep, _):
        if case == "duplicate":
            b = b'{"kind":"accepted","kind":"accepted"}'
            return struct.pack("<I", len(b)) + b
        if case == "oversize":
            return struct.pack("<I", 4097)
        if case == "truncated":
            return struct.pack("<I", 100) + b"{}"
        if case == "noncanonical":
            b = json.dumps(rep).encode("ascii")
            return struct.pack("<I", len(b)) + b
        if case == "invalidascii":
            return struct.pack("<I", 1) + b"\xff"
        if case == "pending":
            return frame(rep) + b"x"
        if case == "wrong_launch":
            rep["launch"]["server_pid"] = 999
        if case == "wrong_client":
            rep["client"]["pid"] = 999
        if case == "wrong_scope":
            rep["scope"]["pin_sha256"] = "f" * 64
        return rep

    r.reply_override = mutate
    with pytest.raises(PermissionError):
        r.open()
    assert r.aborted == 1


@pytest.mark.parametrize(
    "case",
    [
        "changed_socket",
        "changed_tuple",
        "wrong_invocation",
        "late",
        "wrong_phase",
        "scope_drift",
        "unexpected_gesture",
    ],
)
def test_revalidation_failure_irrecoverable(rig, case):
    r = rig
    peer = r.open()
    peer.require_scope(r.sock, r.inv, r.now + 20)
    socket = r.sock
    inv = r.inv
    deadline = r.now + 20
    if case == "changed_socket":
        socket = object()
    if case == "changed_tuple":
        r.port = REMOTE + 1
    if case == "wrong_invocation":
        inv = inv.model_copy(update={"nonce": "c" * 64})
    if case == "late":
        deadline = r.now
    if case == "wrong_phase":
        r.phase = "current-final-cas"
    if case == "scope_drift":
        r.scope = r.scope.model_copy(update={"pin_sha256": "f" * 64})
    if case == "unexpected_gesture":
        r.gesture = "a" * 64
    with pytest.raises(PermissionError):
        peer.require_scope(socket, inv, deadline)
    before = len(r.sent)
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert len(r.sent) == before and r.aborted == 1


def test_boolean_sequence_not_integer(rig):
    rig.reply_override = lambda v, r: {**v, "sequence": True}
    with pytest.raises(PermissionError):
        rig.open()


def test_late_reply_and_cleanup_unknown(rig):
    r = rig

    def late(rep, _):
        r.now += 21
        return rep

    r.reply_override = late
    with pytest.raises(PermissionError):
        r.open()
    assert r.aborted == 1


@pytest.mark.parametrize("case", ["image", "pid"])
def test_expected_binding_alignment_rejected_before_pair(rig, case):
    r = rig
    client = r.client.copy()
    if case == "image":
        client["image_sha256"] = "f" * 64
    else:
        client["pid"] = 1 << 31
    with pytest.raises(PermissionError):
        r.api._ParentProofFactory(INSTANCE, r.launch, client, r.scope, r.pair, clock=lambda: r.now)


def test_same_value_invocation_object_cannot_be_reconstructed(rig):
    r = rig
    peer = r.open()
    peer.require_scope(r.sock, r.inv, r.now + 20)
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv.model_copy(), r.now + 20)
    assert len(r.sent) == 2 and r.aborted == 1


def test_sequence_cap_and_total_deadline(rig):
    r = rig
    peer = r.open()
    for _ in range(511):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert r.sent[-1]["sequence"] == 512
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert len(r.sent) == 512 and r.aborted == 1


@pytest.mark.parametrize(
    "sid",
    [
        "S-1-05-21-1000",
        "S-1-5-21-0001",
        "S-1-5-4294967296",
        "S-1-281474976710656-1",
    ],
)
def test_noncanonical_or_out_of_range_sid_rejected_at_pin(rig, sid):
    r = rig
    launch = {**r.launch, "owner_sid": sid}
    client = {**r.client, "owner_sid": sid}
    with pytest.raises(PermissionError):
        r.api._ParentProofFactory(INSTANCE, launch, client, r.scope, r.pair, clock=lambda: r.now)


@pytest.mark.parametrize("bad", [float("nan"), float("inf"), float("-inf")])
def test_invalid_initial_monotonic_sample_never_binds(rig, bad):
    r = rig
    samples = iter([bad])
    r.factory._clock = lambda: next(samples, r.now)
    with pytest.raises(PermissionError):
        r.open()
    assert r.aborted == 1 and not r.sent


def test_monotonic_regression_latches_closed(rig):
    r = rig
    peer = r.open()
    peer.require_scope(r.sock, r.inv, r.now + 20)
    r.now -= 1
    before = len(r.sent)
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    r.now += 2
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert r.aborted == 1 and len(r.sent) == before


def test_monotonic_total_budget_cannot_be_extended(rig):
    r = rig
    peer = r.open()
    r.now += 181
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert len(r.sent) == 1 and r.aborted == 1


def test_concurrent_request_closes_pair_without_second_send(rig):
    from concurrent.futures import ThreadPoolExecutor
    from threading import Event

    r = rig
    peer = r.open()
    entered = Event()
    release = Event()
    original = r.pair.send_all

    def blocked(data, deadline):
        entered.set()
        assert release.wait(2)
        return original(data, deadline)

    r.pair.send_all = blocked
    with ThreadPoolExecutor(max_workers=2) as pool:
        future = pool.submit(peer.require_scope, r.sock, r.inv, r.now + 20)
        assert entered.wait(2)
        try:
            with pytest.raises(PermissionError):
                peer.require_scope(r.sock, r.inv, r.now + 20)
        finally:
            release.set()
        with pytest.raises(PermissionError):
            future.result()
    assert len(r.sent) == 2 and r.aborted == 1


def test_interrupt_and_uncertain_abort_permanently_closed(rig):
    r = rig
    peer = r.open()

    def fail(*_):
        raise KeyboardInterrupt

    r.pair.receive_exact = fail
    r.pair.abort = fail
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    assert peer._closure_unknown and peer._closed
    with pytest.raises(PermissionError):
        peer.close()
    with pytest.raises(PermissionError):
        r.open()


def test_second_gesture_never_requests_parent_again(rig):
    r = rig
    peer = r.open()
    for phase in ("connecting", "auth", "approve"):
        r.phase = phase
        peer.require_scope(r.sock, r.inv, r.now + 20)
    peer.foreground(r.sock, object(), r.inv, r.principal, r.scope, r.now + 20)
    before = len(r.sent)
    with pytest.raises(PermissionError):
        peer.foreground(r.sock, object(), r.inv, r.principal, r.scope, r.now + 20)
    assert len(r.sent) == before and r.aborted == 1


def test_foreground_not_reusable_and_changed_gesture_denied(rig):
    r = rig
    peer = r.open()
    peer.require_scope(r.sock, r.inv, r.now + 20)
    r.phase = "auth"
    peer.require_scope(r.sock, r.inv, r.now + 20)
    r.phase = "approve"
    peer.require_scope(r.sock, r.inv, r.now + 20)
    peer.foreground(r.sock, object(), r.inv, r.principal, r.scope, r.now + 20)
    r.gesture = "b" * 64
    with pytest.raises(PermissionError):
        peer.require_scope(r.sock, r.inv, r.now + 20)
    with pytest.raises(PermissionError):
        peer.foreground(r.sock, object(), r.inv, r.principal, r.scope, r.now + 20)
    assert r.aborted == 1
