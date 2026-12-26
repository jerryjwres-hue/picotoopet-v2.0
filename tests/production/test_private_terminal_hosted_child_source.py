"""Static hosted fixture guard/entry verification, no child import or execution."""

import ast
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "tests/integration/windows_core_terminal_proof_child.py"


def test_hosted_child_source_not_shipping_launcher():
    assert SOURCE.is_file()
    source = SOURCE.read_text(encoding="utf-8")
    tree = ast.parse(source)
    compile(tree, str(SOURCE), "exec")
    assert "refs/heads/validation/windows-core-terminal-proof-eval-20261226-r9" in source
    for marker in (
        "WINDOWS_CORE_TERMINAL_PROOF_WAIT",
        "WINDOWS_CORE_TERMINAL_PROOF_READY",
        "WINDOWS_CORE_TERMINAL_PROOF_CLEAN",
    ):
        assert marker in source
    assert "github-hosted" in source and "workflow_dispatch" in source
    assert "create_app(" not in source and "apply_migrations(" not in source
    assert "_candidate_config(" in source and "_open_transferred_pair(" in source
    assert source.index('sys.stdout.write("WINDOWS_CORE_TERMINAL_PROOF_WAIT') < source.index(
        "sys.stdin.buffer.read(21)"
    )
    assert source.index("sys.stdin.buffer.read(21)") < source.index("import hashlib")
    assert source.index('importlib.import_module("pywin32_bootstrap")') < source.index(
        "from picotoopet_core"
    )
    assert "os._exit(1)" in source and "_require_clean_native_state()" in source
    assert "TERMINAL_RELEASE_SCHEMA" in source
    assert "consumed_at_ms" in source and "SO_EXCLUSIVEADDRUSE" in source
    # The sole real Uvicorn loop is measured before the listener and READY.
    assert "class FixtureServer(uvicorn.Server)" in source
    assert source.index("hold.announce(pair, time.monotonic() + 5)") < source.index(
        "await super().serve(sockets=sockets)"
    )
    assert source.index("hold.require_current()") < source.index("server.run(sockets=[listener])")
    assert source.index("server.run(sockets=[listener])") < source.index(
        "loop_hold[0].require_closed()"
    )
    assert "fixture_loop_current=require_loop_current" in source
    assert "new_event_loop(" not in source and "socket.socketpair(" not in source
