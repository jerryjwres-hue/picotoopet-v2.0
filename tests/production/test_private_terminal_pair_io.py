"""Pure dedicated pair adapter tests; no pipe, socket, process, owner or DB."""

import struct
from types import SimpleNamespace

import pytest


def test_module_exists():
    import importlib.util

    assert importlib.util.find_spec("picotoopet_core.production.private_terminal_pair_io")


@pytest.fixture
def rig():
    from picotoopet_core.production import private_terminal_pair_io as m

    r = SimpleNamespace(
        m=m, now=100.0, pending=b"", writes=[], closed=0, write_count=None, fail=None, read_size=2
    )

    class Ops:
        def write(self, data, deadline):
            r.writes.append(data)
            if r.fail == "write":
                raise OSError
            if r.fail == "late-write":
                r.now = deadline
            return len(data) if r.write_count is None else r.write_count

        def read(self, count, deadline):
            if r.fail == "read":
                raise OSError
            if r.fail == "late-read":
                r.now = deadline
            n = min(count, r.read_size)
            out, r.pending = r.pending[:n], r.pending[n:]
            return out

        def peek(self, deadline):
            if r.fail == "peek":
                raise OSError
            return len(r.pending)

        def abort(self):
            r.closed += 1
            if r.fail == "abort":
                raise KeyboardInterrupt

    r.ops = Ops()
    r.io = m._BoundedInheritedPair(r.ops, clock=lambda: r.now)
    return r


@pytest.mark.parametrize(
    "read,write", [(0, 5), (5, 0), (5, 5), ((1 << 64) - 1, 5), (5, (1 << 64) - 1), (10, 5), (5, 11)]
)
def test_invalid_permit_pair(rig, read, write):
    with pytest.raises(PermissionError):
        rig.m._parse_permit(b"G" + struct.pack("<QQI", read, write, 321), (10, 11, 12), 321)


@pytest.mark.parametrize(
    "frame", [b"", b"G", b"X" + bytes(20), b"G" + bytes(21), bytearray(b"G" + bytes(20))]
)
def test_bad_frame_shape(rig, frame):
    with pytest.raises(PermissionError):
        rig.m._parse_permit(frame, (10, 11, 12), 321)


def test_exact_private_permit(rig):
    assert rig.m._parse_permit(b"G" + struct.pack("<QQI", 104, 108, 321), (10, 11, 12), 321) == (
        104,
        108,
        321,
    )
    with pytest.raises(PermissionError):
        rig.m._parse_permit(b"G" + struct.pack("<QQI", 104, 108, 322), (10, 11, 12), 321)


def _plan():
    import json

    sid = "S-1-5-21-1-2-3-1001"
    launch = dict(
        server_pid=400,
        creation_filetime=1234,
        port=15421,
        owner_sid=sid,
        **dict(
            zip(
                (
                    "instance_sha256",
                    "profile_sha256",
                    "core_package_sha256",
                    "executable_sha256",
                    "launch_command_sha256",
                    "executable_identity_sha256",
                ),
                [c * 64 for c in "abcdef"],
            )
        ),
    )
    client = dict(
        pid=321,
        creation_filetime=5678,
        owner_sid=sid,
        image_sha256="1" * 64,
        image_identity_sha256="2" * 64,
    )
    scope = dict(
        subject_key="pet:fixture",
        action="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY",
        terminal_run_id="11111111-2222-3333-4444-555555555555",
        **dict(
            zip(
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
                [c * 64 for c in "34516789"],
            )
        ),
    )
    principal = dict(
        actor_id="actor",
        credential_id="credential",
        subject_keys=["pet:fixture"],
        permissions=["diagnostic.terminal_disposition"],
        registry_revision=1,
    )
    import hashlib

    instance = "22222222-3333-4444-5555-666666666666"
    launch["instance_sha256"] = hashlib.sha256(instance.encode("ascii")).hexdigest()
    return dict(
        version="terminal-proof-fixture.v1",
        instance_id=instance,
        launch=launch,
        client=client,
        scope=scope,
        principal=principal,
        token_sha256="c" * 64,
    )


def _plan_frame(plan):
    import json

    body = json.dumps(plan, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode(
        "ascii"
    )
    return struct.pack("<I", len(body)) + body


def test_exact_fixture_plan_and_pid_bindings(rig):
    p = rig.m._parse_fixture_plan(_plan_frame(_plan()), 321, 400)
    assert p.launch["server_pid"] == 400 and p.client["pid"] == 321
    assert p.scope.subject_key == p.principal.subject_keys[0] and p.token_sha256 == "c" * 64


@pytest.mark.parametrize(
    "case",
    [
        "wrong-child",
        "wrong-parent",
        "version",
        "extra",
        "wrong-image",
        "wrong-principal",
        "wrong-instance",
        "wrong-instance-digest",
        "bad-token",
        "device",
        "worker",
        "oversize",
        "trailing",
        "noncanonical",
    ],
)
def test_bad_fixture_plan_never_admitted(rig, case):
    p = _plan()
    if case == "wrong-child":
        p["launch"]["server_pid"] = 401
    if case == "wrong-parent":
        p["client"]["pid"] = 322
    if case == "version":
        p["version"] = "wrong"
    if case == "extra":
        p["token"] = "raw-forbidden"
    if case == "wrong-image":
        p["client"]["image_sha256"] = "f" * 64
    if case == "wrong-principal":
        p["principal"]["subject_keys"] = ["pet:other"]
    if case == "wrong-instance-digest":
        p["launch"]["instance_sha256"] = "1" * 64
    if case == "wrong-instance":
        p["instance_id"] = "bad"
    if case == "bad-token":
        p["token_sha256"] = "raw-forbidden"
    if case == "device":
        p["token_sha256"] = "d" * 64
    if case == "worker":
        p["token_sha256"] = "e" * 64
    frame = _plan_frame(p)
    if case == "oversize":
        frame = struct.pack("<I", 4097) + bytes(4097)
    if case == "trailing":
        frame += b"x"
    if case == "noncanonical":
        import json

        body = json.dumps(p).encode("ascii")
        frame = struct.pack("<I", len(body)) + body
    with pytest.raises(PermissionError):
        rig.m._parse_fixture_plan(frame, 321, 400)


def test_read_split_frame_and_write_exact(rig):
    r = rig
    r.io.require_empty(r.now + 1)
    r.io.send_all(b"test", r.now + 1)
    r.pending = b"abcdefgh"
    assert r.io.receive_exact(8, r.now + 1) == b"abcdefgh"
    r.io.require_empty(r.now + 1)
    assert r.writes == [b"test"] and r.closed == 0
    r.io.abort()
    r.io.abort()
    assert r.closed == 1


@pytest.mark.parametrize(
    "case",
    [
        "partial-write",
        "eof",
        "partial-eof",
        "unexpected-input",
        "bad-count",
        "oversize",
        "late-read",
        "late-write",
        "expired",
        "clock-regression",
    ],
)
def test_broken_or_partial_frame_poison_permanently(rig, case):
    r = rig
    with pytest.raises(PermissionError):
        if case == "partial-write":
            r.write_count = 2
            r.io.send_all(b"four", r.now + 1)
        elif case == "eof":
            r.io.receive_exact(4, r.now + 1)
        elif case == "partial-eof":
            r.pending = b"abc"
            r.io.receive_exact(4, r.now + 1)
        elif case == "unexpected-input":
            r.pending = b"x"
            r.io.require_empty(r.now + 1)
        elif case == "bad-count":
            r.io.receive_exact(True, r.now + 1)
        elif case == "oversize":
            r.io.send_all(b"x" * 4101, r.now + 1)
        elif case == "late-read":
            r.pending = b"four"
            r.fail = case
            r.io.receive_exact(4, r.now + 1)
        elif case == "late-write":
            r.fail = case
            r.io.send_all(b"four", r.now + 1)
        elif case == "expired":
            r.io.send_all(b"four", r.now)
        else:
            r.io.require_empty(r.now + 1)
            r.now -= 1
            r.io.require_empty(r.now + 2)
    count = len(r.writes)
    with pytest.raises(PermissionError):
        r.io.send_all(b"retry", r.now + 1)
    assert len(r.writes) == count and r.closed == 1


def test_unknown_abort_is_latched(rig):
    r = rig
    r.fail = "abort"
    with pytest.raises(PermissionError):
        r.io.abort()
    with pytest.raises(PermissionError):
        r.io.abort()
    assert r.closed == 1 and r.io._closure_unknown
