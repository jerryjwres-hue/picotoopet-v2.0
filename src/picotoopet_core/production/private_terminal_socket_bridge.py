"""Inactive candidate source for exact locked Uvicorn 0.58.0 / websockets 17.4.

No runner, listener, native peer verifier, owner UI or credential access is
implemented or exported. Actual protocol imports and execution await an
authorized hosted exact-wheel acceptance. The ordinary Core is untouched.
"""

from __future__ import annotations

import asyncio
import base64
import time
from collections.abc import Callable
from contextvars import ContextVar
from dataclasses import dataclass
from importlib.metadata import version
from typing import Protocol

from picotoopet_core.production.private_terminal_app import (
    _Binding,
    _Foreground,
    _Ledger,
    _compose,
    _deny,
)
from picotoopet_core.production.terminal_disposition_release import (
    TerminalReleaseInvocation,
    TerminalReleaseScope,
)
from picotoopet_core.security.owner_principal import OwnerPrincipal

_FRAME_BYTES = 256
_FRAME_SECONDS = 30.0
_SESSION_SECONDS = 180.0
_READ_BYTES = 16384
_HANDSHAKE_BYTES = 4096
_HANDSHAKE_SECONDS = 5.0


class _VerifiedNativePeer(Protocol):
    """Held expected GUI and Core identity, native endpoint census and consent.

    All methods must reverify the actual accepted socket object plus native
    held process identities; no scope/header/tuple or caller-supplied proof.
    Must fail closed when transport or scope changes or evidence is missing.
    Native calls are bounded by the supplied monotonic deadline; async
    cancellation cannot interrupt an unbounded synchronous native call.
    Foreground uses real exact-scope trusted local UI confirmation, not token
    possession or an approve message. No implementation exists here.
    """

    def require_scope(
        self,
        socket: object,
        invocation: TerminalReleaseInvocation,
        monotonic_deadline: float,
    ) -> TerminalReleaseScope: ...

    def foreground(
        self,
        socket: object,
        websocket: object,
        invocation: TerminalReleaseInvocation,
        principal: OwnerPrincipal,
        scope: TerminalReleaseScope,
        monotonic_deadline: float,
    ) -> _Foreground: ...

    def close(self) -> None:
        """Release every held native handle, no retry or resurrection."""
        ...


@dataclass(slots=True)
class _AcceptedTransport:
    transport: asyncio.Transport
    socket: object
    socket_number: int
    deadline: float
    frame_deadline: float
    closed: bool = False
    task: asyncio.Task | None = None
    websocket: object | None = None
    invocation: TerminalReleaseInvocation | None = None
    native: _VerifiedNativePeer | None = None
    scope: TerminalReleaseScope | None = None

    def check(self, protocol: object) -> None:
        now = time.monotonic()
        if (
            self.closed
            or self.transport.is_closing()
            or now >= self.deadline
            or now >= self.frame_deadline
            or self.transport.get_protocol() is not protocol
            or self.transport.get_extra_info("socket") is not self.socket
            or self.socket.fileno() != self.socket_number
        ):
            _deny()


def _candidate_config(
    ledger: _Ledger,
    binding: _Binding,
    native_accept: Callable[[object, float], _VerifiedNativePeer],
    *,
    fixture_registry=None,
):
    """Private source-only config. Never call without the exact hosted lock,
    actual verified native adapter, genuine foreground and held ledger custody.
    """
    if version("uvicorn") != "0.58.0" or version("websockets") != "17.4":
        _deny()
    # Deliberate lazy imports: do not install or run a substitute runtime.
    import h11
    from websockets.frames import Frame, Opcode
    from websockets.http11 import Request as WSRequest
    from uvicorn import Config
    from uvicorn.protocols.http.h11_impl import H11Protocol
    from uvicorn.protocols.websockets.websockets_sansio_impl import WebSocketsSansIOProtocol

    context: ContextVar[tuple[object, _AcceptedTransport] | None] = ContextVar(
        "terminal_accepted_transport",
        default=None,
    )

    def current(protocol, lease, ws, inv) -> TerminalReleaseScope:
        lease.check(protocol)
        bound = context.get()
        if (
            bound is None
            or bound[0] is not protocol
            or bound[1] is not lease
            or lease.task is not asyncio.current_task()
            or lease.websocket is not ws
            or lease.invocation is not inv
            or lease.native is None
        ):
            _deny()
        try:
            scope = lease.native.require_scope(
                lease.socket, inv, min(lease.deadline, lease.frame_deadline)
            )
        except Exception:
            _deny()
        lease.check(protocol)
        if type(scope) is not TerminalReleaseScope:
            _deny()
        exact = TerminalReleaseScope.model_validate(scope.model_dump())
        if lease.scope is None:
            lease.scope = exact
        elif lease.scope != exact:
            _deny()
        return exact

    class _BoundPeer:
        def __init__(self, protocol, lease):
            self.protocol, self.lease = protocol, lease

        def current_scope(self, ws, inv):
            return current(self.protocol, self.lease, ws, inv)

        def foreground(self, ws, inv, principal, scope):
            if self.current_scope(ws, inv) != scope:
                _deny()
            try:
                result = self.lease.native.foreground(
                    self.lease.socket,
                    ws,
                    inv,
                    principal,
                    scope,
                    min(self.lease.deadline, self.lease.frame_deadline),
                )
            except Exception:
                _deny()
            if self.current_scope(ws, inv) != scope:
                _deny()
            return result

    def accepted_peer(ws, inv):
        bound = context.get()
        if bound is None:
            _deny()
        protocol, lease = bound
        lease.check(protocol)
        if (
            lease.task is not asyncio.current_task()
            or lease.invocation is not None
            or lease.websocket is not None
            or lease.native is None
        ):
            _deny()
        lease.websocket, lease.invocation = ws, inv
        peer = _BoundPeer(protocol, lease)
        peer.current_scope(ws, inv)
        return peer

    # Optional synthetic registry injection is only for the separate hosted
    # fixture. The ordinary default stays the exact protected Windows loader.
    if fixture_registry is None:
        app = _compose(ledger, binding, accepted_peer)
    else:
        app = _compose(ledger, binding, accepted_peer, registry=fixture_registry)

    # Only during synchronous H11 -> WS upgrade, never a lookup/reconnect key.
    upgrading: dict[int, tuple[asyncio.Transport, float]] = {}

    class _TerminalH11(H11Protocol):
        """Never enter the ordinary HTTP request/response machinery."""

        def __init__(self, *args, **kwargs):
            super().__init__(*args, **kwargs)
            self._terminal_invalid = False
            self._terminal_bytes = 0
            self._terminal_accepted = 0.0
            self._terminal_timer = None

        def _terminal_invalidate(self):
            self._terminal_invalid = True
            if self._terminal_timer is not None:
                self._terminal_timer.cancel()
                self._terminal_timer = None

        def _terminal_abort(self):
            self._terminal_invalidate()
            self.transport.abort()

        def connection_made(self, transport):
            self._terminal_accepted = time.monotonic()
            super().connection_made(transport)
            self._terminal_timer = self.loop.call_later(_HANDSHAKE_SECONDS, self._terminal_abort)

        def connection_lost(self, exc):
            self._terminal_invalidate()
            super().connection_lost(exc)

        def shutdown(self):
            self._terminal_abort()

        def data_received(self, data):
            if self._terminal_invalid:
                return
            try:
                self._terminal_bytes += len(data)
                if (
                    self._terminal_bytes > _HANDSHAKE_BYTES
                    or time.monotonic() >= self._terminal_accepted + _HANDSHAKE_SECONDS
                ):
                    _deny()
                self.conn.receive_data(data)
                self.handle_events()
            except Exception:
                self._terminal_abort()

        def handle_events(self):
            if self._terminal_invalid:
                return
            event = self.conn.next_event()
            if event is h11.NEED_DATA:
                return
            if (
                not isinstance(event, h11.Request)
                or event.method != b"GET"
                or event.target != b"/terminal"
                or event.http_version != b"1.1"
                or self.conn.trailing_data != (b"", False)
                or self.transport.get_protocol() is not self
                or self.transport.get_extra_info("ssl_object") is not None
                or self.ws_protocol_class is not _TerminalProtocol
            ):
                _deny()
            # Header grammar: no body, auth, cookie, proxy, extension,
            # subprotocol, query, duplicates or unrelated HTTP route.
            headers = [(k.lower(), v) for k, v in event.headers]
            values = dict(headers)
            sockname = self.transport.get_extra_info("sockname")
            if (
                len(headers) != 5
                or set(values)
                != {
                    b"host",
                    b"connection",
                    b"upgrade",
                    b"sec-websocket-key",
                    b"sec-websocket-version",
                }
                or type(sockname) is not tuple
                or len(sockname) != 2
                or sockname[0] != "127.0.0.1"
                or values[b"host"] != f"127.0.0.1:{sockname[1]}".encode("ascii")
                or values[b"connection"].lower() != b"upgrade"
                or values[b"upgrade"].lower() != b"websocket"
                or values[b"sec-websocket-version"] != b"13"
            ):
                _deny()
            key = values[b"sec-websocket-key"]
            decoded = base64.b64decode(key, validate=True)
            if len(decoded) != 16 or base64.b64encode(decoded) != key:
                _deny()
            if time.monotonic() >= self._terminal_accepted + _HANDSHAKE_SECONDS:
                _deny()
            self.headers = headers
            self._terminal_invalidate()
            # Base upgrade drops trailing_data. Required empty above.
            marker = id(self.transport)
            if marker in upgrading:
                _deny()
            upgrading[marker] = (self.transport, self._terminal_accepted)
            try:
                super().handle_websocket_upgrade(event)
                if marker in upgrading:
                    _deny()
            finally:
                upgrading.pop(marker, None)

    class _TerminalProtocol(WebSocketsSansIOProtocol):
        # Exact 0.58.0 source hooks: h11 passes the same asyncio.Transport into
        # connection_made before set_protocol. No claim about real runtime
        # behavior is made until hosted test of this source against the lock.
        def __init__(self, *args, **kwargs):
            super().__init__(*args, **kwargs)
            self._lease = None
            self._permit_frame = False
            self._invalid = False
            self._closure_unknown = False

        def _invalidate(self):
            self._invalid = True
            self._permit_frame = False
            if self._lease is not None:
                self._lease.closed = True
                native, self._lease.native = self._lease.native, None
                if native is not None:
                    try:
                        native.close()
                    except BaseException:
                        # Invalidation is irreversible; never report a clean
                        # close when native cleanup was interrupted or lost.
                        self._closure_unknown = True

        def _abort(self):
            self._invalidate()
            self.transport.abort()

        def connection_made(self, transport):
            super().connection_made(transport)
            try:
                prior = upgrading.pop(id(transport), None)
                if prior is None or prior[0] is not transport:
                    _deny()
                sock = transport.get_extra_info("socket")
                number = sock.fileno() if sock is not None else -1
                if type(number) is not int or number < 0:
                    _deny()
                now = time.monotonic()
                self._lease = _AcceptedTransport(
                    transport,
                    sock,
                    number,
                    prior[1] + _SESSION_SECONDS,
                    now + _FRAME_SECONDS,
                )
            except Exception:
                self._abort()

        def connection_lost(self, exc):
            self._invalidate()
            super().connection_lost(exc)

        def shutdown(self):
            self._abort()

        def handle_close(self, event):
            self._abort()

        def handle_parser_exception(self):
            self._abort()

        def handle_handshake_exception(self):
            self._abort()

        def handle_events(self):
            for event in self.conn.events_received():
                if self._invalid:
                    return
                if isinstance(event, WSRequest):
                    self.handle_connect(event)
                elif isinstance(event, Frame):
                    if event.opcode is Opcode.BINARY:
                        self.handle_bytes(event)
                    elif event.opcode is Opcode.CLOSE:
                        self.handle_close(event)
                    else:
                        # Private command protocol disables keepalive; reject
                        # ping/pong, fragments, text and unknown control frames.
                        self._abort()
                else:
                    self._abort()

        def data_received(self, data):
            if self._invalid:
                return
            # Prevent unbounded batches of tiny frames reaching the SansIO
            # parser; websocket frame max_size independently caps payload.
            if len(data) > _READ_BYTES:
                self._abort()
                return
            try:
                super().data_received(data)
            except Exception:
                self._abort()

        def handle_connect(self, event):
            # The stock server logs URL on accept/reject. Do not pass any
            # arbitrary path/query onward, even at warning-level logging.
            if self._invalid or event.path != "/terminal":
                self._abort()
                return
            if self.handshake_initiated:
                self._abort()
                return
            # Exact base accept/queue/task hooks, but no stock rejection body.
            self.request = event
            self.response = self.conn.accept(event)
            self.handshake_initiated = True
            if self.response.status_code != 101:
                self._abort()
                return
            self.scope = {
                "type": "websocket",
                "asgi": {"version": self.asgi_version, "spec_version": "2.4"},
                "http_version": "1.1",
                "scheme": self.scheme,
                "server": self.server,
                "client": self.client,
                "root_path": "",
                "path": "/terminal",
                "raw_path": b"/terminal",
                "query_string": b"",
                "subprotocols": [],
                "headers": [
                    (k.encode("ascii"), v.encode("latin-1")) for k, v in event.headers.raw_items()
                ],
                "state": self.app_state.copy(),
                "extensions": {"websocket.http.response": {}},
            }
            self.queue.put_nowait({"type": "websocket.connect"})
            task = self.loop.create_task(self.run_asgi())
            task.add_done_callback(self.on_task_complete)
            self.tasks.add(task)

        def handle_cont(self, event):
            self._abort()  # no fragments in this tiny private binary protocol

        def handle_text(self, event):
            self._abort()

        def handle_bytes(self, event):
            # Permit one complete binary command after the preceding response.
            # After delivering a command, deny pipelining until the app replies.
            if (
                self._invalid
                or not self._permit_frame
                or event.fin is not True
                or not 0 < len(event.data) <= _FRAME_BYTES
            ):
                self._abort()
                return
            self._permit_frame = False
            try:
                self._lease.check(self)
            except Exception:
                self._abort()
                return
            super().handle_bytes(event)

        async def run_asgi(self):
            lease = self._lease
            if self._invalid or lease is None:
                self._abort()
                return
            try:
                lease.check(self)
                lease.native = native_accept(
                    lease.socket, min(lease.deadline, lease.frame_deadline)
                )
                if lease.native is None:
                    _deny()
                lease.check(self)
                lease.task = asyncio.current_task()
                key = context.set((self, lease))
                try:
                    remaining = lease.deadline - time.monotonic()
                    if remaining <= 0:
                        _deny()
                    async with asyncio.timeout(remaining):
                        result = await self.app(self.scope, self.receive, self.send)
                        if result is not None or not self.handshake_complete or not self.close_sent:
                            _deny()
                finally:
                    context.reset(key)
            except BaseException:
                # No stock run_asgi traceback/500, even on cancellation.
                self._abort()
            finally:
                self._invalidate()
                # No reuse or second session; never leave a live transport
                # holding an invalidated identity after the app returns.
                self.transport.close()

        async def send(self, message):
            kind = message.get("type")
            if kind == "websocket.close":
                self._invalidate()
                if self._closure_unknown:
                    self.transport.abort()
                    return
                await super().send(message)
                return
            if kind not in {"websocket.accept", "websocket.send"} or self._invalid:
                self._abort()
                _deny()
            lease = self._lease
            # Before any authentication/phase status goes over the actual
            # socket, perform a fresh native verification too. The underlying
            # _compose performs further checks within each DB transaction.
            current(self, lease, lease.websocket, lease.invocation)
            if kind == "websocket.send":
                data = message.get("bytes")
                if (
                    type(data) is not bytes
                    or len(data) > _FRAME_BYTES
                    or message.get("text") is not None
                    or self._permit_frame
                ):
                    self._abort()
                    _deny()
            try:
                # Wait before the final native sample to prevent stale proof
                # while backpressured. The base send's writable wait is ready.
                remaining = min(lease.deadline, lease.frame_deadline) - time.monotonic()
                if remaining <= 0:
                    _deny()
                await asyncio.wait_for(self.writable.wait(), timeout=remaining)
                current(self, lease, lease.websocket, lease.invocation)
                if not self.writable.is_set():
                    _deny()
                await super().send(message)
                current(self, lease, lease.websocket, lease.invocation)
            except BaseException:
                self._abort()
                raise
            # First or next command may arrive only after the response; all
            # frame checks additionally respect the fixed total deadline.
            lease.frame_deadline = min(lease.deadline, time.monotonic() + _FRAME_SECONDS)
            self._permit_frame = True

    return Config(
        app,
        http=_TerminalH11,
        ws=_TerminalProtocol,
        host="127.0.0.1",
        port=0,
        ws_max_size=256,
        ws_max_queue=1,
        ws_per_message_deflate=False,
        ws_ping_interval=None,
        ws_ping_timeout=None,
        proxy_headers=False,
        access_log=False,
        log_level="warning",
        lifespan="off",
        interface="asgi3",
        reload=False,
        workers=1,
        timeout_keep_alive=5,
        h11_max_incomplete_event_size=4096,
    )
