"""Inactive bounded, dedicated proof-pair I/O contract.

No runtime opener, actual named pipes/handles or native code in this layer.
The supervisor transfers two direction-specific handles to its held strict-job
child only after WAIT and releases G; actual native validation is separate.
"""

from __future__ import annotations

import asyncio
import hashlib
import socket
import math
import struct
import threading
import time
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Protocol

from picotoopet_core.production.private_terminal_app import _deny
from picotoopet_core.production.private_terminal_parent_proof import (
    _CLIENT_HASHES,
    _LAUNCH_HASHES,
    _decode,
    _exact_keys,
    _pin,
    _principal,
    _sha,
)
from picotoopet_core.production.terminal_disposition_release import (
    TerminalReleaseInvocation,
    TerminalReleaseScope,
)
from picotoopet_core.security.owner_principal import OwnerPrincipal

_MAX_FRAME = 4096 + 4
_PERMIT_SIZE = 21


def _parse_permit(frame: bytes, std_handles: tuple[int, ...], parent_pid: int):
    """Exact G/read-u64/write-u64/parent-u32, private stdin only."""
    if (
        type(frame) is not bytes
        or len(frame) != _PERMIT_SIZE
        or frame[:1] != b"G"
        or type(std_handles) is not tuple
        or type(parent_pid) is not int
        or not 0 < parent_pid <= 0xFFFFFFFF
    ):
        _deny()
    read, write, claimed = struct.unpack("<QQI", frame[1:])
    if (
        claimed != parent_pid
        or read == write
        or read in std_handles
        or write in std_handles
        or not 0 < read < 0xFFFFFFFFFFFFFFFF
        or not 0 < write < 0xFFFFFFFFFFFFFFFF
    ):
        _deny()
    return read, write, claimed


# Fixed synthetic exclusions ONLY for the future dedicated hosted fixture;
# no actual device/worker token or production authority is involved.
_FIXTURE_DEVICE = "d" * 64
_FIXTURE_WORKER = "e" * 64


@dataclass(frozen=True, slots=True)
class _FixturePlan:
    instance_id: str
    launch: dict
    client: dict
    scope: TerminalReleaseScope
    principal: OwnerPrincipal
    token_sha256: str = field(repr=False)


def _parse_fixture_plan(frame: bytes, parent_pid: int, child_pid: int) -> _FixturePlan:
    """Exact fingerprint-only synthetic fixture plan from private stdin."""
    try:
        if (
            type(frame) is not bytes
            or not 5 <= len(frame) <= _MAX_FRAME
            or struct.unpack("<I", frame[:4])[0] != len(frame) - 4
            or type(parent_pid) is not int
            or type(child_pid) is not int
            or parent_pid == child_pid
        ):
            _deny()
        doc = _decode(frame[4:])
        _exact_keys(
            doc,
            {"version", "instance_id", "launch", "client", "scope", "principal", "token_sha256"},
        )
        if doc["version"] != "terminal-proof-fixture.v1":
            _deny()
        instance = TerminalReleaseInvocation(
            instance_id=doc["instance_id"], nonce="1" * 64
        ).instance_id
        launch = _pin(doc["launch"], _LAUNCH_HASHES, {"server_pid", "creation_filetime", "port"})
        client = _pin(doc["client"], _CLIENT_HASHES, {"pid", "creation_filetime"})
        if (
            launch["server_pid"] != child_pid
            or client["pid"] != parent_pid
            or launch["owner_sid"] != client["owner_sid"]
            or launch["instance_sha256"] != hashlib.sha256(instance.encode("ascii")).hexdigest()
        ):
            _deny()
        scope = TerminalReleaseScope.model_validate(doc["scope"])
        if scope.new_build_sha256 != client["image_sha256"]:
            _deny()
        principal = _principal(doc["principal"], scope)
        fingerprint = doc["token_sha256"]
        if not _sha(fingerprint) or fingerprint in {_FIXTURE_DEVICE, _FIXTURE_WORKER}:
            _deny()
        return _FixturePlan(instance, launch, client, scope, principal, fingerprint)
    except Exception:
        _deny()


# Host-only observation of CPython 3.12.13's genuine Windows Proactor
# self-pipe. These aliases allow pure *shape* tests without creating any
# socket or loop. The runtime path always sees the real pinned classes.
_FIXTURE_SOCKET_TYPE = socket.socket
_FIXTURE_PROACTOR_TYPE = getattr(asyncio, "ProactorEventLoop", None)
_fixture_running_loop = asyncio.get_running_loop
_fixture_monotonic = time.monotonic


class _FixtureLoopPairHold:
    """Retain and remeasure the one actual running loop's two self-pipe sockets.

    This fixture-only prelude conveys measured topology, not authority. The
    parent must independently verify both reciprocal rows in its full TCP
    census. No socket is created/opened/changed here.
    """

    def __init__(self, instance_id: str, fixed_port: int):
        self._state = "unknown"
        try:
            invocation = TerminalReleaseInvocation(instance_id=instance_id, nonce="1" * 64)
            if (
                type(instance_id) is not str
                or invocation.instance_id != instance_id
                or len(instance_id.encode("ascii")) != 36
                or type(fixed_port) is not int
                or not 0 < fixed_port <= 65535
            ):
                _deny()
            self._instance_id = instance_id
            self._fixed_port = fixed_port
            self._loop = _fixture_running_loop()
            if type(self._loop) is not _FIXTURE_PROACTOR_TYPE:
                _deny()
            self._a, self._b = self._loop._ssock, self._loop._csock
            if self._a is self._b:
                _deny()
            self._fds, self._ports = self._measure()
            self._state = "new"
        except BaseException:
            _deny()

    def _socket_measure(self, sock):
        if type(sock) is not _FIXTURE_SOCKET_TYPE:
            _deny()
        fd = sock.fileno()
        if (
            type(fd) is not int
            or fd < 0
            or sock.family != socket.AF_INET
            or sock.type != socket.SOCK_STREAM
            # CPython's Windows fallback socketpair explicitly uses proto=0
            # (Winsock selects TCP), so verify the actual TCP-level option.
            or sock.proto not in (0, socket.IPPROTO_TCP)
            or sock.get_inheritable() is not False
            or sock.getblocking() is not False
        ):
            _deny()
        listening = sock.getsockopt(socket.SOL_SOCKET, socket.SO_ACCEPTCONN)
        nodelay = sock.getsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY)
        if (
            type(listening) is not int
            or listening != 0
            or type(nodelay) is not int
            or nodelay not in (0, 1)
        ):
            _deny()
        local, peer = sock.getsockname(), sock.getpeername()
        for endpoint in (local, peer):
            if (
                type(endpoint) is not tuple
                or len(endpoint) != 2
                or endpoint[0] != "127.0.0.1"
                or type(endpoint[1]) is not int
                or not 0 < endpoint[1] <= 65535
                or endpoint[1] == self._fixed_port
            ):
                _deny()
        if local == peer:
            _deny()
        return fd, local[1], peer[1]

    def _measure(self):
        if (
            _fixture_running_loop() is not self._loop
            or self._loop.is_closed() is not False
            or self._loop.is_running() is not True
            or self._loop._ssock is not self._a
            or self._loop._csock is not self._b
        ):
            _deny()
        a, x, y = self._socket_measure(self._a)
        b, u, v = self._socket_measure(self._b)
        if a == b or x != v or y != u:
            _deny()
        return (a, b), (x, y)

    def _require_unchanged(self):
        if self._measure() != (self._fds, self._ports):
            _deny()

    def announce(self, pair, deadline):
        """Single fixed 48-byte record, before READY and RPC sequence 1."""
        try:
            if self._state != "new":
                _deny()
            self._state = "unknown"  # no replay after any failed/partial write
            before = _fixture_monotonic()
            if (
                type(before) not in (int, float)
                or not math.isfinite(before)
                or type(deadline) not in (int, float)
                or not math.isfinite(deadline)
                or before >= deadline
            ):
                _deny()
            self._require_unchanged()
            frame = b"TPLOOP01" + self._instance_id.encode("ascii") + struct.pack(
                "<HH", *self._ports
            )
            if pair.require_empty(deadline) is not None:
                _deny()
            self._require_unchanged()
            if pair.send_all(frame, deadline) is not None:
                _deny()
            self._require_unchanged()
            after = _fixture_monotonic()
            if (
                type(after) not in (int, float)
                or not math.isfinite(after)
                or after < before
                or after >= deadline
            ):
                _deny()
            self._state = "live"
        except BaseException:
            self._state = "unknown"
            _deny()

    def require_current(self):
        try:
            if self._state != "live":
                _deny()
            self._require_unchanged()
        except BaseException:
            self._state = "unknown"
            _deny()

    def require_closed(self):
        """After the same Server.run's loop shutdown, both retained fds closed."""
        try:
            if (
                self._state != "live"
                or self._loop.is_closed() is not True
                or self._loop.is_running() is not False
                or self._loop._ssock is not None
                or self._loop._csock is not None
                or self._a.fileno() != -1
                or self._b.fileno() != -1
            ):
                _deny()
            self._state = "closed"
        except BaseException:
            self._state = "unknown"
            _deny()


class _DeadlinePipeOps(Protocol):
    """Exclusive directional, already-validated overlapped pipe handles.

    A native implementation must enforce each deadline, never report partial
    write success, and quarantine pending I/O storage on unknown cancellation.
    An EOF, broken handle, deadline or failed disposal is permanent denial.
    """

    def read(self, count: int, deadline: float) -> bytes: ...
    def write(self, data: bytes, deadline: float) -> int: ...
    def peek(self, deadline: float) -> int: ...
    def abort(self) -> None: ...


class _BoundedInheritedPair:
    """Implements the pure parent-proof channel without opening a resource."""

    def __init__(self, ops: _DeadlinePipeOps, *, clock: Callable[[], float] = time.monotonic):
        self._ops = ops
        self._clock = clock
        self._busy = threading.Lock()
        self._guard = threading.Lock()
        self._closed = False
        self._closure_unknown = False
        self._last = clock()
        if type(self._last) not in (int, float) or not math.isfinite(self._last):
            self.abort()
            _deny()

    def abort(self):
        with self._guard:
            if self._closed:
                if self._closure_unknown:
                    _deny()
                return
            self._closed = True
            self._closure_unknown = True
        try:
            self._ops.abort()
        except BaseException:
            _deny()
        with self._guard:
            self._closure_unknown = False

    def _check(self, deadline):
        now = self._clock()
        if (
            self._closed
            or type(now) not in (int, float)
            or not math.isfinite(now)
            or now < self._last
            or type(deadline) not in (int, float)
            or not math.isfinite(deadline)
            or now >= deadline
        ):
            _deny()
        self._last = now

    def _operate(self, deadline, operation):
        if not self._busy.acquire(blocking=False):
            self.abort()
            _deny()
        try:
            self._check(deadline)
            return operation()
        except BaseException:
            self.abort()
            _deny()
        finally:
            self._busy.release()

    def require_empty(self, deadline):
        def operation():
            count = self._ops.peek(deadline)
            self._check(deadline)
            if type(count) is not int or count != 0:
                _deny()

        return self._operate(deadline, operation)

    def send_all(self, data, deadline):
        def operation():
            if type(data) is not bytes or not 0 < len(data) <= _MAX_FRAME:
                _deny()
            count = self._ops.write(data, deadline)
            self._check(deadline)
            if type(count) is not int or count != len(data):
                _deny()

        return self._operate(deadline, operation)

    def receive_exact(self, count, deadline):
        def operation():
            if type(count) is not int or not 0 < count <= _MAX_FRAME:
                _deny()
            buffer = bytearray()
            while len(buffer) < count:
                self._check(deadline)
                chunk = self._ops.read(count - len(buffer), deadline)
                self._check(deadline)
                if type(chunk) is not bytes or not 0 < len(chunk) <= count - len(buffer):
                    _deny()
                buffer.extend(chunk)
            return bytes(buffer)

        return self._operate(deadline, operation)
