"""Private candidate only: a single in-process, no-authority terminal conversation.

There is deliberately no native acceptor, foreground UI, provisioning, ASGI export,
lifespan service, executable or production-action hook. Only the TEMP acceptance
suite supplies a peer. A future native acceptor (not an ASGI client tuple/header)
must own/prove the same socket through every check and cap frames before buffering.
"""

from __future__ import annotations

import asyncio
import hmac
import secrets
import sqlite3
from collections.abc import Callable
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import NoReturn, Protocol

from fastapi import FastAPI, WebSocket, WebSocketDisconnect

from picotoopet_core.config.windows_owner_registry import (
    _excluded_fingerprints,
    load_windows_owner_review_registry,
)
from picotoopet_core.db.database import Database
from picotoopet_core.production.terminal_disposition_release import (
    TERMINAL_DISPOSITION_PERMISSION,
    TERMINAL_RELEASE_SCHEMA,
    TerminalDispositionRelease,
    TerminalReleaseInvocation,
    TerminalReleaseScope,
)
from picotoopet_core.security.owner_principal import (
    OwnerPrincipal,
    OwnerReviewRegistry,
    _owner_from_fingerprint,
    _strict_owner_fingerprint,
)


def _deny() -> NoReturn:
    raise PermissionError("TERMINAL_SESSION_UNAVAILABLE")


def open_terminal_app() -> NoReturn:
    """Shipping callers never get an app/transport; native boundary not implemented."""
    _deny()


@dataclass(frozen=True, slots=True)
class _Ledger:
    # Trusted supervisor must designate an already-open exclusive terminal ledger
    # with verified non-replacing native handles; this layer does not open a path.
    database: Database
    connection: sqlite3.Connection
    path: Path
    identity: tuple[int, int]
    instance_id: str

    def check_locked(self, c: sqlite3.Connection) -> None:
        if c is not self.connection or c is not self.database.connection or not c.in_transaction:
            _deny()
        if self.path != self.database.path or not self.path.is_absolute():
            _deny()
        st = self.path.stat()
        if (st.st_dev, st.st_ino) != self.identity or not st.st_ino:
            _deny()
        databases = {name: path for _, name, path in c.execute("PRAGMA database_list")}
        if (
            databases.pop("main", "") != str(self.path)
            or databases not in ({}, {"temp": ""})
            or c.execute("PRAGMA main.synchronous").fetchone()[0] != 2
            or c.execute("PRAGMA main.journal_mode").fetchone()[0] != "wal"
            or c.execute("PRAGMA writable_schema").fetchone()[0] != 0
            or c.execute("SELECT 1 FROM temp.sqlite_schema LIMIT 1").fetchone() is not None
        ):
            _deny()
        name = "terminal_disposition_releases"
        objects = {
            (k, n, t, s)
            for k, n, t, s in c.execute(
                "SELECT type,name,tbl_name,sql FROM main.sqlite_schema LIMIT 12"
            )
        }
        expected = {("table", name, name, TERMINAL_RELEASE_SCHEMA.lstrip())}
        expected.update(("index", f"sqlite_autoindex_{name}_{i}", name, None) for i in range(1, 11))
        if objects != expected:
            _deny()


@dataclass(frozen=True, slots=True)
class _Binding:
    owner_root: str
    instance_id: str
    owner_sid: str
    device_fingerprint: str
    worker_fingerprints: tuple[str, ...]


@dataclass(frozen=True, slots=True)
class _Foreground:
    socket: WebSocket
    invocation: TerminalReleaseInvocation
    principal: OwnerPrincipal
    scope: TerminalReleaseScope


class _Peer(Protocol):
    # Private trusted adapter contracts, not a DTO protocol. current_scope raises
    # on disconnect/identity change; foreground returns ONLY after an independent
    # contemporaneous on-console gesture for its exact transaction. No implementation
    # exists here, especially no one accepting a user-controlled bool or JSON.
    def current_scope(
        self,
        socket: WebSocket,
        invocation: TerminalReleaseInvocation,
    ) -> TerminalReleaseScope: ...

    def foreground(
        self,
        socket: WebSocket,
        invocation: TerminalReleaseInvocation,
        principal: OwnerPrincipal,
        scope: TerminalReleaseScope,
    ) -> _Foreground: ...


async def _frame(ws: WebSocket, maximum: int) -> bytes:
    msg = await asyncio.wait_for(ws.receive(), timeout=30)
    if msg.get("type") == "websocket.disconnect":
        raise WebSocketDisconnect()
    data = msg.get("bytes")
    if (
        msg.get("type") != "websocket.receive"
        or msg.get("text") is not None
        or type(data) is not bytes
        or not 0 < len(data) <= maximum
    ):
        _deny()
    return data


def _compose(
    ledger: _Ledger,
    binding: _Binding,
    accepted_peer: Callable[[WebSocket, TerminalReleaseInvocation], _Peer],
    *,
    registry: Callable[..., OwnerReviewRegistry] = load_windows_owner_review_registry,
    clock: Callable[[], datetime] = lambda: datetime.now(UTC),
) -> FastAPI:
    """Inactive private integration seam, never a shipping opener or actual server."""
    if ledger.instance_id != binding.instance_id:
        _deny()
    exclusions = _excluded_fingerprints(binding.device_fingerprint, binding.worker_fingerprints)
    with ledger.database.terminal_release_transaction() as c:
        ledger.check_locked(c)
    app = FastAPI(
        openapi_url=None,
        docs_url=None,
        redoc_url=None,
        redirect_slashes=False,
        debug=False,
    )

    @app.websocket("/terminal")
    async def terminal(ws: WebSocket) -> None:
        try:
            # Metadata never carries authority, and URLs, cookies, subprotocols
            # and authentication/forwarding headers cannot be credential inputs.
            if (
                ws.scope.get("query_string")
                or ws.scope.get("subprotocols")
                or ws.scope.get("root_path")
                or ws.scope.get("raw_path") != b"/terminal"
                or any(
                    k.lower()
                    not in {
                        b"host",
                        b"connection",
                        b"upgrade",
                        b"sec-websocket-key",
                        b"sec-websocket-version",
                    }
                    for k, _ in ws.scope.get("headers", ())
                )
            ):
                _deny()
            invocation = TerminalReleaseInvocation(
                instance_id=binding.instance_id,
                nonce=secrets.token_hex(32),
            )
            peer = accepted_peer(ws, invocation)
            original = peer.current_scope(ws, invocation)
            if type(original) is not TerminalReleaseScope:
                _deny()
            scope = TerminalReleaseScope.model_validate(original.model_dump())
            await ws.accept()
            raw = await _frame(ws, 256)
            if peer.current_scope(ws, invocation) != scope:
                _deny()
            fingerprint = _strict_owner_fingerprint(raw.decode("ascii"))
            del raw
            if any(hmac.compare_digest(fingerprint, f) for f in exclusions):
                _deny()
            principal: OwnerPrincipal | None = None
            approval_deadline: datetime | None = None
            challenge_deadline: datetime | None = None

            def require_deadlines() -> None:
                now = clock()
                if (
                    now.utcoffset() is None
                    or approval_deadline is not None
                    and now >= approval_deadline
                    or challenge_deadline is not None
                    and now >= challenge_deadline
                ):
                    _deny()

            def current() -> tuple[OwnerReviewRegistry, OwnerPrincipal]:
                if peer.current_scope(ws, invocation) != scope:
                    _deny()
                grants = registry(
                    binding.owner_root,
                    binding.instance_id,
                    binding.owner_sid,
                    binding.device_fingerprint,
                    binding.worker_fingerprints,
                )
                require_deadlines()
                now = clock()
                if (
                    type(grants) is not OwnerReviewRegistry
                    or now.utcoffset() is None
                    or len(grants.credentials) != 1
                ):
                    _deny()
                owner = _owner_from_fingerprint(fingerprint, grants, now)
                if (
                    owner.registry_revision != 1
                    or owner.permissions != (TERMINAL_DISPOSITION_PERMISSION,)
                    or owner.subject_keys != (scope.subject_key,)
                    or principal is not None
                    and owner != principal
                ):
                    _deny()
                grant = next(
                    g for g in grants.credentials if g.credential_id == owner.credential_id
                )
                if (
                    grant.expires_at is None
                    or grant.reference_source_grants
                    or peer.current_scope(ws, invocation) != scope
                ):
                    _deny()
                require_deadlines()
                return grants, owner

            def locked_registry() -> OwnerReviewRegistry:
                # Invoked by the retained service *under each BEGIN IMMEDIATE*.
                ledger.check_locked(ledger.database.connection)
                result = current()[0]
                ledger.check_locked(ledger.database.connection)
                return result

            _, principal = current()
            service = TerminalDispositionRelease(ledger.database, locked_registry, clock=clock)
            await ws.send_bytes(b"authenticated")

            async def step(command: bytes) -> None:
                if await _frame(ws, len(command)) != command:
                    _deny()
                current()

            await step(b"approve")
            gesture = peer.foreground(ws, invocation, principal, scope)
            if (
                type(gesture) is not _Foreground
                or gesture.socket is not ws
                or gesture.invocation is not invocation
                or gesture.principal != principal
                or gesture.scope != scope
            ):
                _deny()
            approval = service.approve(scope, 120, principal, fingerprint)
            approval_deadline = approval.expires_at
            require_deadlines()
            await ws.send_bytes(b"approved")
            await step(b"claim")
            challenge = service.claim(
                approval.approval_id, scope, invocation, principal, fingerprint
            )
            challenge_deadline = challenge.expires_at
            require_deadlines()
            await ws.send_bytes(b"claimed")
            await step(b"consume")
            consumed = service.consume(
                approval.approval_id,
                scope,
                invocation,
                challenge.challenge_nonce,
                principal,
                fingerprint,
            )
            require_deadlines()
            challenge_deadline = None
            await ws.send_bytes(b"consumed")
            # Four and only four external release checks in the reviewed
            # binder's order: before proof reads, before opening current
            # evidence, and the journal's two CAS callbacks. Require the same retained
            # private handle; no reconstruction/reissue or reply credential.
            for phase in (b"preflight", b"before-current-evidence", b"first-cas", b"final-cas"):
                await step(b"current-" + phase)
                service.require_current(consumed, scope, invocation, principal, fingerprint)
                require_deadlines()
                await ws.send_bytes(b"checked-" + phase + b"-no-authority")
        except WebSocketDisconnect:
            return
        except Exception:
            # No raw input, internal exception or credential in close reason/log.
            await ws.close(code=1008)
            return
        await ws.close(code=1000)

    return app
