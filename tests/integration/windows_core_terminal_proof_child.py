"""Hosted-only restricted terminal proof child; never a user Core launcher.

Preserves the proven #787 exact isolated Pythonw bootstrap and WAIT/G gate,
but uses a separate TEMP terminal ledger and synthetic fingerprint-only
registry. No actual owner setup, marker/use, production or renderer action.
"""

from __future__ import annotations

import os
import sys

_stage = "PREPERMIT"


def require(value: bool, reason: str) -> None:
    if not value:
        raise RuntimeError(reason)


def main() -> None:
    global _stage
    # Match the actual #787 guard. Nothing beyond stdlib os/sys, no site,
    # dependency/native handles, Core, owner fingerprint, socket or DB before G.
    require(
        sys.flags.isolated
        and sys.flags.no_site
        and sys.dont_write_bytecode
        and "site" not in sys.modules
        and "picotoopet_core" not in sys.modules
        and sys.version_info[:3] == (3, 12, 13)
        and os.environ.get("GITHUB_ACTIONS") == "true"
        and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
        and os.environ.get("RUNNER_OS") == "Windows"
        and os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
        and os.environ.get("GITHUB_REF")
        == "refs/heads/validation/windows-core-terminal-proof-eval-20261226-r8"
        and len(sys.argv) == 3,
        "TERMINAL_PROOF_HOSTED_ONLY",
    )
    sys.stdout.write("WINDOWS_CORE_TERMINAL_PROOF_WAIT\n")
    sys.stdout.flush()
    permit = sys.stdin.buffer.read(21)
    require(len(permit) == 21 and permit[:1] == b"G", "TERMINAL_PROOF_PERMIT_ABSENT")
    _stage = "POST_G_PLAN"
    head = sys.stdin.buffer.read(4)
    require(len(head) == 4, "TERMINAL_PROOF_PLAN_HEADER")
    size = int.from_bytes(head, "little")
    require(0 < size <= 4096, "TERMINAL_PROOF_PLAN_LENGTH")
    body = sys.stdin.buffer.read(size)
    require(len(body) == size, "TERMINAL_PROOF_PLAN_TRUNCATED")

    _stage = "PATH_BOOTSTRAP"
    import hashlib
    import importlib
    import json
    import socket
    import threading
    import time
    from datetime import UTC, datetime, timedelta
    from pathlib import Path

    slot, root = (Path(x).resolve() for x in sys.argv[1:3])
    runner = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    require(
        slot.is_relative_to(runner)
        and slot != runner
        and root.is_relative_to(runner)
        and root != runner
        and not root.is_relative_to(slot)
        and not slot.is_relative_to(root)
        and not root.exists()
        and root.parent.resolve(strict=True).is_relative_to(runner)
        and not (slot / "pyvenv.cfg").exists()
        and Path(sys.executable).resolve(strict=True) == slot / "pythonw.exe"
        and Path(sys.prefix).resolve(strict=True) == slot
        and all(
            p and Path(p).is_absolute() and Path(p).resolve().is_relative_to(slot) for p in sys.path
        ),
        "TERMINAL_PROOF_STANDALONE_PATH",
    )
    site = slot / "core-site"
    hook = site / "win32/lib/pywin32_bootstrap.py"
    require(
        {p.name for p in site.glob("*.pth")} == {"pywin32.pth"}
        and hashlib.sha256((site / "pywin32.pth").read_bytes()).hexdigest()
        == "e7cd73df98b91c407dfd96d1f4dd18b7f9a60f29902b92cf5ece79b6eb637b81"
        and hashlib.sha256(hook.read_bytes()).hexdigest()
        == "fd31f27bc85a6b9c974670838b6eefafb32991be4a9f840f96a4f5524df3b3c3",
        "TERMINAL_PROOF_EXACT_ONLY_ADMITTED_HOOK",
    )
    paths = [site, site / "win32", site / "win32/lib", site / "pythonwin"]
    require(all(p.is_dir() for p in paths), "TERMINAL_PROOF_ADMITTED_PATHS")
    sys.path.extend(str(p) for p in paths)
    loaded = importlib.import_module("pywin32_bootstrap")
    require(
        Path(loaded.__file__).resolve(strict=True) == hook and "site" not in sys.modules,
        "TERMINAL_PROOF_EXACT_BOOTSTRAP_ORIGIN",
    )

    _stage = "CORE_IMPORTS"
    import picotoopet_core
    import uvicorn
    from picotoopet_core.db.database import Database
    from picotoopet_core.production.private_terminal_app import _Ledger, _Binding
    from picotoopet_core.production.private_terminal_socket_bridge import (
        _candidate_config,
        _FixturePeerDiagnostic,
    )
    from picotoopet_core.production.private_terminal_pair_io import (
        _parse_fixture_plan,
        _FixtureLoopPairHold,
        _FIXTURE_DEVICE,
        _FIXTURE_WORKER,
    )
    from picotoopet_core.production.private_terminal_pair_win32 import (
        _open_transferred_pair,
        _require_clean_native_state,
    )
    from picotoopet_core.production.private_terminal_parent_proof import _ParentProofFactory
    from picotoopet_core.production.terminal_disposition_release import TERMINAL_RELEASE_SCHEMA
    from picotoopet_core.security.owner_principal import OwnerCredentialConfig, OwnerReviewRegistry

    require(
        picotoopet_core.__version__ == "2.3.27.1"
        and Path(picotoopet_core.__file__).resolve(strict=True).is_relative_to(site)
        and Path(uvicorn.__file__).resolve(strict=True).is_relative_to(site)
        and all(p and Path(p).resolve().is_relative_to(slot) for p in sys.path),
        "TERMINAL_PROOF_INSTALLED_CORE_ORIGIN",
    )

    parent = os.getppid()
    plan = _parse_fixture_plan(head + body, parent, os.getpid())
    _stage = "TRANSFERRED_PAIR"
    pair = _open_transferred_pair(permit, parent)
    db = None
    try:
        # Disposable exact ledger only (no normal migrations or authorities).
        _stage = "TEMP_LEDGER"
        root.mkdir()
        db = Database(root / "terminal-disposable.sqlite")
        db.open()
        with db.transaction() as conn:
            conn.execute(TERMINAL_RELEASE_SCHEMA)
        st = db.path.stat()
        ledger = _Ledger(db, db.connection, db.path, (st.st_dev, st.st_ino), plan.instance_id)
        binding = _Binding(
            str(root),
            plan.instance_id,
            plan.launch["owner_sid"],
            _FIXTURE_DEVICE,
            (_FIXTURE_WORKER,),
        )
        # Only synthetic owner fingerprint supplied after G, never a raw
        # credential or actual owner registry/permission. The fixture's GUI
        # has its own independently measured synthetic principal and proof.
        p = plan.principal
        grant = OwnerCredentialConfig(
            actor_id=p.actor_id,
            credential_id=p.credential_id,
            token_sha256=plan.token_sha256,
            subject_keys=p.subject_keys,
            permissions=p.permissions,
            registry_revision=p.registry_revision,
            enabled=True,
            expires_at=datetime.now(UTC) + timedelta(seconds=180),
        )
        registry = OwnerReviewRegistry(credentials=(grant,))

        def fixture_registry(owner_root, instance, sid, device, workers):
            require(
                (owner_root, instance, sid, device, workers)
                == (
                    str(root),
                    plan.instance_id,
                    binding.owner_sid,
                    _FIXTURE_DEVICE,
                    (_FIXTURE_WORKER,),
                ),
                "TERMINAL_PROOF_SYNTHETIC_REGISTRY_CONTEXT",
            )
            return registry

        # The hosted Uvicorn Server.run creates its own actual Proactor loop.
        # Measure that exact loop's existing self-pipe before serving any
        # listener; retain the same objects throughout this sole invocation.
        loop_hold = []

        def require_loop_current():
            require(len(loop_hold) == 1, "TERMINAL_PROOF_LOOP_PAIR_MISSING")
            return loop_hold[0].require_current()

        factory = _ParentProofFactory(
            plan.instance_id, plan.launch, plan.client, plan.scope, pair,
            fixture_loop_current=require_loop_current,
        )

        class FixtureServer(uvicorn.Server):
            async def serve(self, sockets=None):
                require(not loop_hold, "TERMINAL_PROOF_LOOP_PAIR_REISSUE")
                hold = _FixtureLoopPairHold(plan.instance_id, plan.launch["port"])
                loop_hold.append(hold)
                # Exactly one fixed private topology prelude before READY,
                # separate from all normal RPC/approval sequence numbers.
                hold.announce(pair, time.monotonic() + 5)
                try:
                    await super().serve(sockets=sockets)
                finally:
                    hold.require_current()

        def fixture_peer_marker(line):
            sys.stderr.write(line + "\n")
            sys.stderr.flush()

        config = _candidate_config(
            ledger,
            binding,
            factory.accept,
            fixture_registry=fixture_registry,
            fixture_peer_diagnostic=_FixturePeerDiagnostic(fixture_peer_marker),
        )
        _stage = "LISTENER"
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            listener.bind(("127.0.0.1", plan.launch["port"]))
            server = FixtureServer(config)
            failures = []

            def run():
                try:
                    server.run(sockets=[listener])
                    require(len(loop_hold) == 1, "TERMINAL_PROOF_LOOP_PAIR_MISSING")
                    loop_hold[0].require_closed()
                except BaseException:
                    failures.append(True)

            thread = threading.Thread(target=run, daemon=True)
            thread.start()
            try:
                deadline = time.monotonic() + 20
                while not server.started:
                    require(
                        thread.is_alive() and not failures and time.monotonic() < deadline,
                        "TERMINAL_PROOF_NOT_READY",
                    )
                    time.sleep(0.025)
                require(not failures, "TERMINAL_PROOF_NOT_READY")
                print("WINDOWS_CORE_TERMINAL_PROOF_READY " + plan.instance_id, flush=True)
                _stage = "STOP"
                require(sys.stdin.buffer.read(1) == b"S", "TERMINAL_PROOF_STOP_ABSENT")
            finally:
                server.should_exit = True
                thread.join(timeout=10)
                require(not thread.is_alive() and not failures, "TERMINAL_PROOF_STOP_FAILED")
        _stage = "FINAL_SYNTHETIC_LEDGER"
        pair.abort()
        tables = db.connection.execute(
            "SELECT name FROM main.sqlite_schema WHERE type='table'"
        ).fetchall()
        require(
            [r[0] for r in tables] == ["terminal_disposition_releases"],
            "TERMINAL_PROOF_NOT_DEDICATED_LEDGER",
        )
        rows = db.connection.execute(
            "SELECT * FROM terminal_disposition_releases LIMIT 2"
        ).fetchall()
        require(
            len(rows) == 1
            and rows[0]["consumed_at_ms"] is not None
            and rows[0]["canonical_scope_json"]
            == json.dumps(
                plan.scope.model_dump(mode="json"),
                sort_keys=True,
                separators=(",", ":"),
                allow_nan=False,
            )
            and rows[0]["owner_actor_id"] == p.actor_id
            and rows[0]["owner_credential_id"] == p.credential_id
            and rows[0]["registry_revision"] == 1,
            "TERMINAL_PROOF_SYNTHETIC_RESULT_MISMATCH",
        )
    finally:
        # Known clean native closure and DB close both required before CLEAN.
        try:
            pair.abort()
        finally:
            if db is not None:
                db.close()
    _require_clean_native_state()
    print("WINDOWS_CORE_TERMINAL_PROOF_CLEAN " + plan.instance_id, flush=True)


if __name__ == "__main__":
    try:
        main()
    except BaseException:
        # Fixed stage only; do not expose handles, fingerprints or tracebacks.
        try:
            sys.stderr.write("WINDOWS_CORE_TERMINAL_PROOF_CHILD_ERROR=" + _stage + "\n")
            sys.stderr.flush()
        except BaseException:
            pass
        # The sole measured child must not run interpreter finalizers while
        # kernel I/O may still own globally anchored OVERLAPPED/storage.
        os._exit(1)
