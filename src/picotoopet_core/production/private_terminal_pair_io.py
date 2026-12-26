"""Inactive bounded, dedicated proof-pair I/O contract.

No runtime opener, actual named pipes/handles or native code in this layer.
The supervisor transfers two direction-specific handles to its held strict-job
child only after WAIT and releases G; actual native validation is separate.
"""

from __future__ import annotations

import hashlib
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
