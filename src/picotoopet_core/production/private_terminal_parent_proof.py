"""Inactive inherited duplex proof protocol for one terminal WebSocket.

Only a future measured supervisor may furnish the already-authenticated private
inherited stream and independently pinned launch/client/scope. No actual pipe,
native process verification, foreground UI, credential, socket or runner here.
"""

from __future__ import annotations

import json
import math
import re
import secrets
import struct
import threading
import time
from collections.abc import Callable
from typing import Protocol

from picotoopet_core.production.private_terminal_app import _Foreground, _deny
from picotoopet_core.production.terminal_disposition_release import (
    TerminalReleaseInvocation,
    TerminalReleaseScope,
)
from picotoopet_core.security.owner_principal import OwnerPrincipal
from picotoopet_core.security.windows_local_console import _sid

_VERSION = "terminal-peer-proof.v1"
_MAX_BYTES = 4096
_MAX_SEQUENCE = 512
_TOTAL_SECONDS = 180.0
_PHASES = (
    "connecting",
    "auth",
    "approve",
    "claim",
    "consume",
    "current-preflight",
    "current-before-current-evidence",
    "current-first-cas",
    "current-final-cas",
)
_PERMISSION = "diagnostic.terminal_disposition"
_SHA = re.compile(r"[0-9a-f]{64}")
_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,79}")
_LAUNCH_HASHES = (
    "instance_sha256",
    "profile_sha256",
    "core_package_sha256",
    "executable_sha256",
    "launch_command_sha256",
    "executable_identity_sha256",
)
_CLIENT_HASHES = ("image_sha256", "image_identity_sha256")
_RESPONSE_FIELDS = {"launch", "client", "scope", "client_phase", "gesture_nonce"}


class _InheritedPair(Protocol):
    """Trusted, exclusive inherited parent channel. Not a connection factory.

    Each native operation must return or fail within the absolute monotonic
    deadline. require_empty rejects available unsolicited bytes, EOF or
    broken channel. abort permanently closes both inherited ends held here;
    no reconnection, retry, public endpoint or alternate stream.
    """

    def require_empty(self, deadline: float) -> None: ...
    def send_all(self, data: bytes, deadline: float) -> None: ...
    def receive_exact(self, count: int, deadline: float) -> bytes: ...
    def abort(self) -> None: ...


def _sha(value):
    return type(value) is str and _SHA.fullmatch(value) and value != "0" * 64


def _int(value, maximum=(1 << 63) - 1):
    return type(value) is int and 0 < value <= maximum


def _exact_keys(value, keys):
    if type(value) is not dict or set(value) != set(keys):
        _deny()


def _pin(value, hashes, integer_fields):
    _exact_keys(value, {"owner_sid", *hashes, *integer_fields})
    if not _sid(value["owner_sid"]) or not all(_sha(value[k]) for k in hashes):
        _deny()
    if not all(
        _int(
            value[k],
            (
                65535
                if k == "port"
                else ((1 << 31) - 1 if k in {"pid", "server_pid"} else (1 << 63) - 1)
            ),
        )
        for k in integer_fields
    ):
        _deny()
    return value.copy()


def _principal(value, scope):
    _exact_keys(
        value, {"actor_id", "credential_id", "subject_keys", "permissions", "registry_revision"}
    )
    if (
        not all(
            type(value[k]) is str and _ID.fullmatch(value[k]) for k in ("actor_id", "credential_id")
        )
        or type(value["subject_keys"]) is not list
        or value["subject_keys"] != [scope.subject_key]
        or type(value["permissions"]) is not list
        or value["permissions"] != [_PERMISSION]
        or type(value["registry_revision"]) is not int
        or value["registry_revision"] != 1
    ):
        _deny()
    return OwnerPrincipal.model_validate(value)


def _canonical(value):
    return json.dumps(
        value, sort_keys=True, separators=(",", ":"), ensure_ascii=True, allow_nan=False
    ).encode("ascii")


def _pairs(items):
    result = {}
    for k, v in items:
        if k in result:
            _deny()
        result[k] = v
    return result


def _bad_number(_):
    _deny()


def _decode(data):
    parsed = json.loads(
        data.decode("ascii"),
        object_pairs_hook=_pairs,
        parse_float=_bad_number,
        parse_constant=_bad_number,
    )
    if type(parsed) is not dict or _canonical(parsed) != data:
        _deny()
    return parsed


def _socket_tuple(socket, expected_number):
    number = socket.fileno()
    if type(number) is not int or number != expected_number:
        _deny()
    local, remote = socket.getsockname(), socket.getpeername()
    if (
        type(local) is not tuple
        or type(remote) is not tuple
        or len(local) != 2
        or len(remote) != 2
        or local[0] != "127.0.0.1"
        or remote[0] != "127.0.0.1"
        or not _int(local[1], 65535)
        or not _int(remote[1], 65535)
        or local[1] == remote[1]
    ):
        _deny()
    return (local[1], remote[1])


class _ParentProofFactory:
    """One irreversible invocation per inherited dedicated pair."""

    def __init__(
        self,
        instance_id: str,
        expected_launch: dict,
        expected_client: dict,
        expected_scope: TerminalReleaseScope,
        pair: _InheritedPair,
        *,
        clock: Callable[[], float] = time.monotonic,
        fixture_loop_current: Callable[[], None] | None = None,
    ):
        self._instance_id = instance_id
        self._launch = _pin(
            expected_launch, _LAUNCH_HASHES, {"server_pid", "creation_filetime", "port"}
        )
        self._client = _pin(expected_client, _CLIENT_HASHES, {"pid", "creation_filetime"})
        if (
            self._client["pid"] == self._launch["server_pid"]
            or self._client["owner_sid"] != self._launch["owner_sid"]
            or type(expected_scope) is not TerminalReleaseScope
            or expected_scope.new_build_sha256 != self._client["image_sha256"]
        ):
            _deny()
        self._scope = TerminalReleaseScope.model_validate(expected_scope.model_dump())
        # Validate launch instance with the exact invocation parser, not caller JSON.
        TerminalReleaseInvocation(instance_id=instance_id, nonce="1" * 64)
        self._pair = pair
        self._clock = clock
        if fixture_loop_current is not None and not callable(fixture_loop_current):
            _deny()
        self._fixture_loop_current = fixture_loop_current
        self._used = False
        self._lock = threading.Lock()

    def accept(self, socket, deadline):
        with self._lock:
            if self._used:
                _deny()
            self._used = True
        peer = None
        try:
            peer = _ParentProofPeer(self, socket)
            peer._exchange("accept", "accept", None, None, deadline)
            return peer
        except BaseException:
            if peer is not None:
                peer.close()
            else:
                try:
                    self._pair.abort()
                except BaseException:
                    _deny()
            _deny()


class _ParentProofPeer:
    def __init__(self, factory, socket):
        self._factory = factory
        self._pair = factory._pair
        self._socket = socket
        self._socket_number = socket.fileno()
        if type(self._socket_number) is not int or self._socket_number < 0:
            _deny()
        self._ports = _socket_tuple(socket, self._socket_number)
        if self._ports[0] != factory._launch["port"]:
            _deny()
        self._nonce = secrets.token_hex(32)
        self._seq = 0
        self._phase = -1
        self._invocation = None
        self._gesture = None
        self._owner = None
        self._closed = False
        self._closure_unknown = False
        self._closed_guard = threading.Lock()
        self._busy = threading.Lock()
        self._last_now = factory._clock()
        if type(self._last_now) not in (int, float) or not math.isfinite(self._last_now):
            _deny()
        self._deadline = self._last_now + _TOTAL_SECONDS
        if not math.isfinite(self._deadline) or self._deadline <= self._last_now:
            _deny()

    def close(self):
        # Also invoked by connection_lost: never block on graceful RPC.
        # EOF/closure of this private inherited pair permanently ends proof.
        with self._closed_guard:
            if self._closed:
                if self._closure_unknown:
                    _deny()
                return
            self._closed = True
            # Until abort returns successfully, concurrent cleanup cannot
            # treat this native close as proven.
            self._closure_unknown = True
            self._gesture = None
            self._owner = None
        try:
            self._pair.abort()
        except BaseException:
            _deny()
        else:
            with self._closed_guard:
                self._closure_unknown = False

    def _check(self, deadline):
        now = self._factory._clock()
        if (
            self._closed
            or type(now) not in (int, float)
            or not math.isfinite(now)
            or now < self._last_now
            or not math.isfinite(deadline)
            or now >= min(self._deadline, deadline)
            or _socket_tuple(self._socket, self._socket_number) != self._ports
        ):
            _deny()
        fixture_loop_current = self._factory._fixture_loop_current
        if fixture_loop_current is not None:
            if fixture_loop_current() is not None:
                _deny()
            # Native metadata capture must not outlive the same immutable
            # deadline even when this is the last check before returning.
            after = self._factory._clock()
            if (
                self._closed
                or type(after) not in (int, float)
                or not math.isfinite(after)
                or after < now
                or after >= min(self._deadline, deadline)
            ):
                _deny()
            now = after
        self._last_now = now

    def _exchange(self, kind, stage, invocation, principal, deadline):
        if not self._busy.acquire(blocking=False):
            self.close()
            _deny()
        try:
            deadline = min(deadline, self._deadline)
            self._check(deadline)
            if self._seq >= _MAX_SEQUENCE:
                _deny()
            self._seq += 1
            request = {
                "version": _VERSION,
                "kind": kind,
                "stage": stage,
                "instance_id": self._factory._instance_id,
                "connection_nonce": self._nonce,
                "invocation_nonce": invocation.nonce if invocation is not None else None,
                "sequence": self._seq,
                "local_ip": "127.0.0.1",
                "local_port": self._ports[0],
                "remote_ip": "127.0.0.1",
                "remote_port": self._ports[1],
                "principal": principal.model_dump(mode="json") if principal is not None else None,
            }
            body = _canonical(request)
            if not 0 < len(body) <= _MAX_BYTES:
                _deny()
            self._pair.require_empty(deadline)
            self._check(deadline)
            self._pair.send_all(struct.pack("<I", len(body)) + body, deadline)
            self._check(deadline)
            head = self._pair.receive_exact(4, deadline)
            self._check(deadline)
            if type(head) is not bytes or len(head) != 4:
                _deny()
            size = struct.unpack("<I", head)[0]
            if not 0 < size <= _MAX_BYTES:
                _deny()
            data = self._pair.receive_exact(size, deadline)
            self._check(deadline)
            if type(data) is not bytes or len(data) != size:
                _deny()
            reply = _decode(data)
            self._pair.require_empty(deadline)
            self._check(deadline)
            _exact_keys(reply, set(request) | _RESPONSE_FIELDS)
            expected_kind = {
                "accept": "accepted",
                "require_scope": "scope_proof",
                "foreground": "foreground_proof",
            }[kind]
            if reply["kind"] != expected_kind:
                _deny()
            for key, value in request.items():
                if key not in {"kind", "principal"} and (
                    type(reply[key]) is not type(value) or reply[key] != value
                ):
                    _deny()
            factory = self._factory
            if (
                _pin(reply["launch"], _LAUNCH_HASHES, {"server_pid", "creation_filetime", "port"})
                != factory._launch
                or _pin(reply["client"], _CLIENT_HASHES, {"pid", "creation_filetime"})
                != factory._client
                or TerminalReleaseScope.model_validate(reply["scope"]) != factory._scope
            ):
                _deny()
            phase = reply["client_phase"]
            if type(phase) is not str or phase not in _PHASES:
                _deny()
            i = _PHASES.index(phase)
            if (kind == "accept" and i != 0) or i < self._phase or i > self._phase + 1:
                _deny()
            gesture = reply["gesture_nonce"]
            if kind == "foreground":
                if (
                    phase != "approve"
                    or self._gesture is not None
                    or principal is None
                    or not _sha(gesture)
                    or _principal(reply["principal"], factory._scope) != principal
                ):
                    _deny()
                self._gesture = gesture
                self._owner = principal
            elif self._gesture is None:
                if i > 2 or gesture is not None or reply["principal"] is not None:
                    _deny()
            elif (
                gesture != self._gesture
                or _principal(reply["principal"], factory._scope) != self._owner
            ):
                _deny()
            self._phase = i
            self._check(deadline)
            return factory._scope
        except BaseException:
            self.close()
            _deny()
        finally:
            self._busy.release()

    def _bind(self, socket, invocation):
        if (
            socket is not self._socket
            or type(invocation) is not TerminalReleaseInvocation
            or invocation.instance_id != self._factory._instance_id
        ):
            _deny()
        TerminalReleaseInvocation.model_validate(invocation.model_dump())
        if self._invocation is None:
            self._invocation = invocation
        elif self._invocation is not invocation:
            _deny()

    def require_scope(self, socket, invocation, deadline):
        try:
            self._bind(socket, invocation)
            return self._exchange("require_scope", "scope", invocation, None, deadline)
        except BaseException:
            self.close()
            _deny()

    def foreground(self, socket, websocket, invocation, principal, scope, deadline):
        try:
            self._bind(socket, invocation)
            if (
                self._gesture is not None
                or self._phase != 2
                or scope != self._factory._scope
                or type(principal) is not OwnerPrincipal
                or _principal(principal.model_dump(mode="json"), scope) != principal
            ):
                _deny()
            approved = self._exchange("foreground", "foreground", invocation, principal, deadline)
            return _Foreground(websocket, invocation, principal, approved)
        except BaseException:
            self.close()
            _deny()
