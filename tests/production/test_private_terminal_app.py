"""In-process ASGI only, TEMP pre-provisioned ledger, synthetic identity and user gesture."""

from __future__ import annotations

import asyncio
import hashlib
import importlib.util
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace
from uuid import uuid4

import pytest

from picotoopet_core.db.database import Database
from picotoopet_core.production.terminal_disposition_release import (
    TERMINAL_DISPOSITION_PERMISSION,
    TERMINAL_RELEASE_SCHEMA,
    TerminalReleaseScope,
)
from picotoopet_core.security.owner_principal import OwnerCredentialConfig, OwnerReviewRegistry


def test_inactive_composition_exists():
    assert importlib.util.find_spec(
        "picotoopet_core.production.private_terminal_app"
    ), "Missing restricted no-start composition"


TOK = "A" * 50
FP = hashlib.sha256(TOK.encode()).hexdigest()
SUB = "pet:test-dog"
INSTANCE = "99000000-0000-4000-8000-000000000001"
PHASES = (
    b"current-preflight",
    b"current-before-current-evidence",
    b"current-first-cas",
    b"current-final-cas",
)
CHECKS = (
    b"checked-preflight-no-authority",
    b"checked-before-current-evidence-no-authority",
    b"checked-first-cas-no-authority",
    b"checked-final-cas-no-authority",
)


@pytest.fixture
def rig(tmp_path):
    from picotoopet_core.production import private_terminal_app as app

    db = Database(tmp_path / "owner-designated-terminal.sqlite")
    db.open()
    with db.transaction() as c:
        c.execute(TERMINAL_RELEASE_SCHEMA)
    st = db.path.stat()
    target = app._Ledger(db, db.connection, db.path, (st.st_dev, st.st_ino), INSTANCE)
    scope = TerminalReleaseScope(
        subject_key=SUB,
        action="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY",
        terminal_run_id=str(uuid4()),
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
    now = datetime(2050, 1, 1, tzinfo=UTC)
    grant = OwnerCredentialConfig(
        actor_id="actor",
        credential_id="owner",
        token_sha256=FP,
        subject_keys=(SUB,),
        permissions=(TERMINAL_DISPOSITION_PERMISSION,),
        registry_revision=1,
        enabled=True,
        expires_at=now + timedelta(hours=1),
    )
    r = SimpleNamespace(
        mod=app,
        db=db,
        target=target,
        scope=scope,
        now=now,
        grant=grant,
        extra=(),
        approvals=[],
        reads=[],
        proofs=[],
        peers={},
        accept=True,
        accept_foreground=True,
        bad_proof="",
        device="d" * 64,
        workers=("e" * 64,),
        inside=None,
    )

    class Peer:
        def __init__(self, ws, inv):
            self.ws, self.inv = ws, inv

        def current_scope(self, ws, inv):
            assert self.ws is ws and self.inv is inv
            r.proofs.append((id(ws), inv.nonce))
            if not r.accept:
                raise PermissionError
            return r.scope

        def foreground(self, ws, inv, principal, scope):
            if not r.accept_foreground:
                return None
            return app._Foreground(
                object() if r.bad_proof == "connection" else ws,
                inv.model_copy() if r.bad_proof == "invocation" else inv,
                (
                    principal.model_copy(update={"actor_id": "other"})
                    if r.bad_proof == "actor"
                    else principal
                ),
                (
                    scope.model_copy(update={"subject_key": "pet:other"})
                    if r.bad_proof == "scope"
                    else scope
                ),
            )

    def accept(ws, inv):
        if not r.accept:
            raise PermissionError
        assert inv.instance_id == INSTANCE
        return Peer(ws, inv)

    def registry(root, instance, sid, device, workers):
        assert (root, instance, sid, device, workers) == (
            "synthetic",
            INSTANCE,
            "synthetic",
            r.device,
            r.workers,
        )
        within = db.connection.in_transaction
        r.reads.append(within)
        if within and r.inside is not None:
            r.inside(r)
        return OwnerReviewRegistry(credentials=(r.grant, *r.extra))

    def build():
        return app._compose(
            target,
            app._Binding("synthetic", INSTANCE, "synthetic", r.device, r.workers),
            accept,
            registry=registry,
            clock=lambda: r.now,
        )

    r.build = build
    try:
        yield r
    finally:
        db.close()


def exchange(app, commands=None, *, on=None, query=b"", headers=(), path="/terminal"):
    commands = (
        [TOK.encode(), b"approve", b"claim", b"consume", *PHASES] if commands is None else commands
    )
    frames = [{"type": "websocket.connect"}] + [
        {"type": "websocket.receive", "bytes": s} if type(s) is bytes else s for s in commands
    ]
    sent = []
    scope = dict(
        type="websocket",
        asgi={"version": "3.0"},
        scheme="ws",
        path=path,
        root_path="",
        raw_path=path.encode(),
        query_string=query,
        headers=list(headers),
        subprotocols=[],
        client=("127.0.0.1", 5555),
        server=("127.0.0.1", 1),
    )

    async def run():
        async def receive():
            if on:
                on(len(sent))
            return frames.pop(0) if frames else {"type": "websocket.disconnect", "code": 1001}

        async def send(msg):
            sent.append(msg)

        await app(scope, receive, send)

    asyncio.run(run())
    return sent


def row(r):
    return r.db.fetchone("SELECT * FROM terminal_disposition_releases")


def test_single_private_route_durable_no_authority(rig):
    r = rig
    app = r.build()
    assert [route.path for route in app.routes] == ["/terminal"]
    assert not app.router.redirect_slashes and not app.user_middleware
    result = exchange(app)
    assert [m.get("bytes") for m in result if m["type"] == "websocket.send"] == [
        b"authenticated",
        b"approved",
        b"claimed",
        b"consumed",
        *CHECKS,
    ]
    assert result[-1]["code"] == 1000
    assert row(r)["consumed_at_ms"] is not None
    assert sum(r.reads) == 7
    assert len(set(r.proofs)) == 1
    assert not any(v in str(result) for v in (TOK, FP, row(r)["approval_id"], r.scope.scope_sha256))
    assert r.mod.open_terminal_app is not None
    with pytest.raises(PermissionError):
        r.mod.open_terminal_app()


@pytest.mark.parametrize(
    "frames",
    [
        [b"A" * 257],
        [b"A" * 42],
        [b"a/" * 33],
        [b"\xff" * 43],
        [{"type": "websocket.receive", "text": TOK}],
        [TOK.encode(), b"consume"],
        [TOK.encode(), b'{"approved":true}'],
        [TOK.encode(), b"approve" * 5000],
    ],
)
def test_bad_input_denied(rig, frames):
    assert exchange(rig.build(), frames)[-1]["code"] == 1008
    assert row(rig) is None


@pytest.mark.parametrize(
    "case",
    [
        "query",
        "header",
        "unproved",
        "device",
        "worker",
        "broader",
        "no-expiry",
        "foreground",
        "wrong-connection",
        "changed-scope",
        "revoked-inside",
        "invocation",
        "actor",
    ],
)
def test_fail_closed(rig, case):
    r = rig
    if case == "unproved":
        r.accept = False
    if case == "device":
        r.device = FP
    if case == "worker":
        r.workers = (FP,)
    if case == "broader":
        r.grant = r.grant.model_copy(update={"subject_keys": (SUB, "pet:extra")})
    if case == "no-expiry":
        r.grant = r.grant.model_copy(update={"expires_at": None})
    if case in {"invocation", "actor"}:
        r.bad_proof = case
    if case == "foreground":
        r.accept_foreground = False
    if case == "wrong-connection":
        r.bad_proof = "connection"
    if case == "changed-scope":
        r.bad_proof = "scope"
    if case == "revoked-inside":
        r.inside = lambda ctx: setattr(
            ctx, "grant", ctx.grant.model_copy(update={"enabled": False})
        )
    out = exchange(
        r.build(),
        query=b"owner=x" if case == "query" else b"",
        headers=[(b"authorization", b"Bearer synthetic")] if case == "header" else [],
    )
    assert out[-1]["code"] == 1008
    assert row(r) is None
    if case in {"unproved", "query", "header"}:
        assert not r.reads


@pytest.mark.parametrize(
    "phase", ["disconnect", "expiry", "scope", "revision", "loss", "reconnect"]
)
def test_no_resume_refund_or_reapproval(rig, phase):
    r = rig

    def change(n):
        if n == 3:
            if phase == "expiry":
                r.now += timedelta(hours=2)
            if phase == "scope":
                r.scope = r.scope.model_copy(update={"settled_baseline_sha256": "9" * 64})
            if phase == "revision":
                r.grant = r.grant.model_copy(update={"registry_revision": 2})
            if phase == "loss":
                r.accept = False

    cmds = [TOK.encode(), b"approve"]
    if phase not in {"disconnect", "reconnect"}:
        cmds += [b"claim"]
    exchange(r.build(), cmds, on=change)
    assert row(r) is not None and row(r)["claimed_at_ms"] is None
    # Fresh app/connection. Actual original row never becomes claimable/reissued.
    r.accept = True
    assert exchange(r.build(), [TOK.encode(), b"claim"])[-1]["code"] == 1008
    assert exchange(r.build())[-1]["code"] == 1008
    assert int(r.db.scalar("SELECT COUNT(*) FROM terminal_disposition_releases")) == 1


@pytest.mark.parametrize(
    "bad", ["schema", "missing", "extra", "temp", "index", "sync", "closed", "reopened", "identity"]
)
def test_ledger_must_be_exact_and_already_open_no_recreation(rig, bad):
    r = rig
    c = r.db.connection
    if bad in {"schema", "missing"}:
        c.execute("DROP TABLE terminal_disposition_releases")
        if bad == "schema":
            c.execute("CREATE TABLE terminal_disposition_releases(stub TEXT)")
    if bad == "extra":
        c.execute("CREATE TABLE jobs(x)")
    if bad == "temp":
        c.execute("CREATE TEMP TABLE terminal_disposition_releases(x)")
    if bad == "index":
        c.execute("CREATE INDEX other ON terminal_disposition_releases(owner_actor_id)")
    if bad == "sync":
        c.execute("PRAGMA synchronous=NORMAL")
    if bad in {"closed", "reopened"}:
        r.db.close()
        if bad == "reopened":
            r.db.open()
    if bad == "identity":
        object.__setattr__(r.target, "identity", (0, 0))
    with pytest.raises((PermissionError, RuntimeError)):
        r.build()
    if bad == "missing":
        assert not c.execute("SELECT name FROM sqlite_schema").fetchall()


def test_other_instance_designation_cannot_be_composed(rig):
    r = rig
    # A private caller cannot silently reuse a ledger designated to another instance.
    with pytest.raises(PermissionError):
        r.mod._compose(
            r.target,
            r.mod._Binding("synthetic", str(uuid4()), "synthetic", r.device, ()),
            lambda *_: None,
        )


def test_connection_lost_during_locked_registry_sample_no_commit(rig):
    r = rig
    r.inside = lambda s: setattr(s, "accept", False)
    assert exchange(r.build())[-1]["code"] == 1008
    assert row(r) is None


def test_unknown_paths_stock_http_and_reconnect_after_consumed(rig):
    r = rig
    app = r.build()
    assert exchange(app, path="/terminal/")[-1]["type"] == "websocket.close"

    async def http(path):
        out = []

        async def send(msg):
            out.append(msg)

        async def recv():
            return {"type": "http.request", "body": b""}

        await app(
            {
                "type": "http",
                "http_version": "1.1",
                "scheme": "http",
                "method": "GET",
                "path": path,
                "raw_path": path.encode(),
                "headers": [],
                "query_string": b"",
                "root_path": "",
            },
            recv,
            send,
        )
        return out[0]["status"]

    for path in ("/", "/terminal", "/docs", "/openapi.json", "/tasks", "/workers", "/production"):
        assert asyncio.run(http(path)) == 404
    exchange(app, [TOK.encode(), b"approve", b"claim", b"consume"])
    before = dict(row(r))
    assert before["consumed_at_ms"] is not None
    for cmd in (b"current", b"consume", b"claim", b"approve"):
        assert exchange(r.build(), [TOK.encode(), cmd])[-1]["code"] == 1008
    assert dict(row(r)) == before


def replies(output):
    return tuple(m["bytes"] for m in output if m["type"] == "websocket.send")


@pytest.mark.parametrize("extra", [True, False])
def test_exact_single_revision_one_registry(rig, extra):
    if extra:
        rig.extra = (
            rig.grant.model_copy(
                update={
                    "token_sha256": "a" * 64,
                    "credential_id": "other",
                    "enabled": False,
                }
            ),
        )
    else:
        rig.grant = rig.grant.model_copy(update={"registry_revision": 2})
    out = exchange(rig.build(), [TOK.encode(), b"approve", b"claim", b"consume", b"current"])
    assert out[-1]["code"] == 1008
    assert row(rig) is None
    assert not replies(out)


@pytest.mark.parametrize(
    "tail",
    [
        (PHASES[1],),
        (PHASES[2],),
        (PHASES[0], PHASES[0]),
        (PHASES[0], PHASES[2]),
        (PHASES[0], PHASES[1], PHASES[1]),
        (PHASES[0], PHASES[1], PHASES[3]),
        (PHASES[0], PHASES[1], PHASES[2], PHASES[2]),
        (PHASES[0], PHASES[1], PHASES[2], PHASES[0]),
        (b"current",),
        (PHASES[0], b"approve"),
    ],
)
def test_consumed_phase_commands_strict_order(rig, tail):
    out = exchange(rig.build(), [TOK.encode(), b"approve", b"claim", b"consume", *tail])
    assert out[-1]["code"] == 1008
    assert row(rig)["consumed_at_ms"] is not None
    assert CHECKS[-1] not in replies(out)
    before = dict(row(rig))
    for phase in PHASES:
        assert exchange(rig.build(), [TOK.encode(), phase])[-1]["code"] == 1008
    assert dict(row(rig)) == before


@pytest.mark.parametrize("phase", [1, 2, 3])
@pytest.mark.parametrize(
    ("change", "during_locked"),
    [
        (c, locked)
        for c in ("transport", "scope", "revision", "expiry", "disabled", "extra")
        for locked in (True, False)
    ]
    + [("disconnect", False)],
)
def test_late_checks_resample_live_transport_registry_and_scope(rig, phase, change, during_locked):
    def mutate():
        if change in {"transport", "disconnect"}:
            rig.accept = False
        elif change == "scope":
            rig.scope = rig.scope.model_copy(update={"settled_baseline_sha256": "a" * 64})
        elif change == "revision":
            rig.grant = rig.grant.model_copy(update={"registry_revision": 2})
        elif change == "expiry":
            # Grant still current, but approval max=120s exceeded.
            rig.now += timedelta(seconds=121)
        elif change == "disabled":
            rig.grant = rig.grant.model_copy(update={"enabled": False})
        elif change == "extra":
            rig.extra = (
                rig.grant.model_copy(
                    update={"credential_id": "other", "token_sha256": "a" * 64, "enabled": False}
                ),
            )

    def at_receive(n):
        if n == 5 + phase:
            if not during_locked:
                mutate()
            else:
                rig.inside = lambda _: mutate()

    tail = list(PHASES)
    if change == "disconnect":
        tail = tail[:phase] + [{"type": "websocket.disconnect", "code": 1001}]
    out = exchange(
        rig.build(), [TOK.encode(), b"approve", b"claim", b"consume", *tail], on=at_receive
    )
    assert replies(out)[-phase:] == CHECKS[:phase]
    assert CHECKS[phase] not in replies(out)
    assert row(rig)["consumed_at_ms"] is not None
    assert len(set(rig.proofs)) == 1
    before = dict(row(rig))
    assert exchange(rig.build(), [TOK.encode(), PHASES[phase]])[-1]["code"] == 1008
    assert dict(row(rig)) == before


def test_exactly_one_private_handle_used_for_four_live_checks(rig, monkeypatch):
    handles = []
    original = rig.mod.TerminalDispositionRelease.require_current

    def inspect(service, consumed, scope, invocation, principal, fingerprint):
        handles.append((id(consumed), id(invocation), id(principal), id(scope), fingerprint))
        return original(service, consumed, scope, invocation, principal, fingerprint)

    monkeypatch.setattr(rig.mod.TerminalDispositionRelease, "require_current", inspect)
    out = exchange(rig.build())
    assert out[-1]["code"] == 1000
    assert len(handles) == 4 and len(set(handles)) == 1


@pytest.mark.parametrize("during_locked", [True, False])
def test_challenge_expiry_before_or_inside_consume_no_consumption(rig, during_locked):
    def mutate():
        rig.now += timedelta(seconds=31)

    def at_receive(n):
        if n == 4:
            if during_locked:
                rig.inside = lambda _: mutate()
            else:
                mutate()

    out = exchange(rig.build(), on=at_receive)
    assert out[-1]["code"] == 1008
    assert replies(out)[-1] == b"claimed"
    assert row(rig)["claimed_at_ms"] is not None
    assert row(rig)["consumed_at_ms"] is None


def test_fifth_command_never_receives_a_fifth_check(rig):
    out = exchange(
        rig.build(), [TOK.encode(), b"approve", b"claim", b"consume", *PHASES, PHASES[-1]]
    )
    assert replies(out)[-4:] == CHECKS
    assert len(replies(out)) == 8
    assert out[-1]["code"] == 1000
    assert sum(rig.reads) == 7


def test_racing_connections_one_consumption(rig):
    r = rig
    app = r.build()
    with ThreadPoolExecutor(max_workers=2) as pool:
        results = list(pool.map(lambda _: exchange(app), range(2)))
    assert sorted(x[-1]["code"] for x in results) == [1000, 1008]
    assert row(r)["consumed_at_ms"] is not None
