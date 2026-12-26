"""Pure fake-shape tests of the hosted loop observation; no sockets or event loop created."""
import hashlib
import struct
from types import SimpleNamespace

import pytest


INSTANCE = "22222222-3333-4444-5555-666666666666"


@pytest.fixture
def rig(monkeypatch):
    from picotoopet_core.production import private_terminal_pair_io as m
    import socket

    class Sock:
        family = socket.AF_INET
        type = socket.SOCK_STREAM
        proto = 0  # exact CPython Windows fallback socketpair default TCP

        def __init__(self, fd, local, peer):
            self.fd, self.local, self.peer = fd, ("127.0.0.1", local), ("127.0.0.1", peer)
            self.inheritable, self.blocking, self.listening, self.nodelay = False, False, 0, 0

        def fileno(self):
            return self.fd

        def getsockname(self):
            return self.local

        def getpeername(self):
            return self.peer

        def get_inheritable(self):
            return self.inheritable

        def getblocking(self):
            return self.blocking

        def getsockopt(self, level, option):
            if (level, option) == (socket.SOL_SOCKET, socket.SO_ACCEPTCONN):
                return self.listening
            if (level, option) == (socket.IPPROTO_TCP, socket.TCP_NODELAY):
                return self.nodelay
            raise AssertionError

    class Loop:
        def __init__(self):
            self._ssock, self._csock = Sock(101, 16002, 16003), Sock(102, 16003, 16002)
            self.closed, self.running = False, True

        def is_closed(self):
            return self.closed

        def is_running(self):
            return self.running

    loop = Loop()
    r = SimpleNamespace(m=m, loop=loop, Sock=Sock, Loop=Loop, running=loop, sends=[], now=100.0)
    monkeypatch.setattr(m, "_FIXTURE_SOCKET_TYPE", Sock)
    monkeypatch.setattr(m, "_FIXTURE_PROACTOR_TYPE", Loop)
    monkeypatch.setattr(m, "_fixture_running_loop", lambda: r.running)
    monkeypatch.setattr(m, "_fixture_monotonic", lambda: r.now, raising=False)

    class Pair:
        def require_empty(self, deadline):
            assert deadline == 123

        def send_all(self, frame, deadline):
            assert deadline == 123
            r.sends.append(frame)

    r.pair = Pair()
    return r


def test_exact_observation_48_bytes_one_send_and_known_close(rig):
    hold = rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    hold.announce(rig.pair, 123)
    assert rig.sends == [b"TPLOOP01" + INSTANCE.encode("ascii") + struct.pack("<HH", 16002, 16003)]
    assert len(rig.sends[0]) == 48
    assert hashlib.sha256(rig.sends[0]).hexdigest() == "8733b7ec9b2e82eee3afc077d1cc6f0c720a32dbf3bb8be396e69f9e5a68d583"
    assert hold.require_current() is None
    a, b = rig.loop._ssock, rig.loop._csock
    rig.loop._ssock = rig.loop._csock = None
    a.fd = b.fd = -1
    rig.loop.closed, rig.loop.running = True, False
    assert hold.require_closed() is None


@pytest.mark.parametrize("case", [
    "same", "samefd", "closedfd", "wrongfamily", "wrongtype", "wrongproto",
    "inheritable", "blocking", "listener", "non-tcp", "ip", "fixed", "nonreciprocal",
    "boolport", "byteport", "zero", "portoverflow", "wrongloop", "closedloop",
    "notrunning", "notexact",
])
def test_wrong_actual_pair_shape_denied_before_send(rig, case):
    a, b = rig.loop._ssock, rig.loop._csock
    if case == "same": rig.loop._csock = a
    if case == "samefd": b.fd = a.fd
    if case == "closedfd": a.fd = -1
    if case == "wrongfamily": a.family = 23
    if case == "wrongtype": a.type = 2
    if case == "wrongproto": a.proto = 17
    if case == "inheritable": a.inheritable = True
    if case == "blocking": a.blocking = True
    if case == "listener": a.listening = 1
    if case == "non-tcp": a.nodelay = 2
    if case == "ip": a.local = ("0.0.0.0", 16002)
    if case == "fixed": a.local = b.peer = ("127.0.0.1", 15421)
    if case == "nonreciprocal": b.peer = ("127.0.0.1", 16004)
    if case == "boolport": a.local = b.peer = ("127.0.0.1", True)
    if case == "byteport": a.local = b.peer = ("127.0.0.1", b"16002")
    if case == "zero": a.local = b.peer = ("127.0.0.1", 0)
    if case == "portoverflow": a.local = b.peer = ("127.0.0.1", 65536)
    if case == "wrongloop": rig.running = object()
    if case == "closedloop": rig.loop.closed = True
    if case == "notrunning": rig.loop.running = False
    if case == "notexact": rig.loop._ssock = type("Foreign", (rig.Sock,), {})(101, 16002, 16003)
    with pytest.raises(PermissionError):
        rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    assert not rig.sends


@pytest.mark.parametrize("case", ["replace", "fd", "tuple", "newloop", "inherit", "block", "listener", "non-tcp", "closed"])
def test_post_announcement_drift_denied_permanently(rig, case):
    hold = rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    hold.announce(rig.pair, 123)
    a,b = rig.loop._ssock, rig.loop._csock
    if case == "replace": rig.loop._ssock = rig.Sock(101, 16002, 16003)
    if case == "fd": a.fd = 103
    if case == "tuple": a.local = b.peer = ("127.0.0.1", 16004)
    if case == "newloop": rig.running = rig.Loop()
    if case == "inherit": a.inheritable = True
    if case == "block": a.blocking = True
    if case == "listener": a.listening = 1
    if case == "non-tcp": a.nodelay = 2
    if case == "closed": a.fd = -1
    with pytest.raises(PermissionError): hold.require_current()
    rig.running = rig.loop
    rig.loop._ssock = a
    a.fd, a.local, b.peer, a.inheritable, a.blocking, a.listening, a.nodelay = 101, ("127.0.0.1", 16002), ("127.0.0.1", 16002), False, False, 0, 0
    with pytest.raises(PermissionError): hold.require_current()
    assert len(rig.sends) == 1


def test_pre_announcement_or_partial_send_denies_without_reissue(rig):
    hold = rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    with pytest.raises(PermissionError): hold.require_current()
    hold = rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    def fail(frame, deadline): raise TimeoutError
    rig.pair.send_all = fail
    with pytest.raises(PermissionError): hold.announce(rig.pair, 123)
    with pytest.raises(PermissionError): hold.announce(rig.pair, 123)
    with pytest.raises(PermissionError): hold.require_current()
    with pytest.raises(PermissionError): hold.require_closed()


def test_unknown_or_reopened_loop_cleanup_denied(rig):
    hold = rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    hold.announce(rig.pair, 123)
    a,b = rig.loop._ssock, rig.loop._csock
    rig.loop._ssock = rig.loop._csock = None
    a.fd = -1
    rig.loop.closed, rig.loop.running = True, False
    with pytest.raises(PermissionError): hold.require_closed()
    b.fd = -1
    with pytest.raises(PermissionError): hold.require_closed()


@pytest.mark.parametrize("late", [123.0, 99.0, float("nan")])
def test_after_metadata_clock_drift_never_announces_live(rig, late):
    hold = rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    original = hold._require_unchanged
    checks = 0

    def after_metadata():
        nonlocal checks
        original()
        checks += 1
        if checks == 3:
            rig.now = late

    hold._require_unchanged = after_metadata
    with pytest.raises(PermissionError):
        hold.announce(rig.pair, 123)
    assert len(rig.sends) == 1
    with pytest.raises(PermissionError):
        hold.require_current()
    with pytest.raises(PermissionError):
        hold.announce(rig.pair, 123)


def test_duplicate_announcement_poison(rig):
    hold = rig.m._FixtureLoopPairHold(INSTANCE, 15421)
    hold.announce(rig.pair, 123)
    with pytest.raises(PermissionError):
        hold.announce(rig.pair, 123)
    with pytest.raises(PermissionError):
        hold.require_current()
    assert len(rig.sends) == 1


@pytest.mark.parametrize("instance,port", [
    ("not-uuid", 15421), ("ABCDEF00-3333-4444-5555-666666666666", 15421),
    (INSTANCE, True), (INSTANCE, 0), (INSTANCE, 65536),
])
def test_invalid_instance_or_port(rig, instance, port):
    with pytest.raises(PermissionError):
        rig.m._FixtureLoopPairHold(instance, port)
