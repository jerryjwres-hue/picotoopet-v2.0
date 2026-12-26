"""Pure one-shot closed diagnostics; no protocol import/runtime/socket."""

import ast
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor

import pytest

ROOT = Path(__file__).resolve().parents[2]


def test_exact_hosted_peer_diagnostic_exists():
    from picotoopet_core.production import private_terminal_socket_bridge as bridge

    assert hasattr(bridge, "_FixturePeerDiagnostic")
    source = (ROOT / "tests/integration/windows_core_terminal_proof_child.py").read_text(
        encoding="utf-8"
    )
    tree = ast.parse(source)
    assert any(
        isinstance(n, ast.keyword) and n.arg == "fixture_peer_diagnostic" for n in ast.walk(tree)
    )


def test_one_shot_closed_marker_and_no_unsafe_values():
    from picotoopet_core.production.private_terminal_socket_bridge import _FixturePeerDiagnostic

    lines = []
    d = _FixturePeerDiagnostic(lines.append)
    d.note("raw/path/credential", "DENIED")
    d.note("H11_PARSE", "private exception text")
    assert lines == []
    d.note("H11_HEADERS", "DENIED")
    d.note("WS_FRAME", "INVALID_WIRE")
    assert lines == ["WINDOWS_CORE_TERMINAL_PROOF_CHILD_PEER_FAILURE=H11_HEADERS,DENIED"]
    assert len(lines[0]) < 192


@pytest.mark.parametrize(
    "error,category",
    [
        (PermissionError("private path"), "DENIED"),
        (TimeoutError("token"), "TIMEOUT"),
        (OSError("private PID"), "OS_ERROR"),
        (ValueError("private raw"), "INVALID_WIRE"),
        (RuntimeError("private nonce"), "INTERNAL"),
        (KeyboardInterrupt(), "INTERRUPTED"),
    ],
)
def test_exception_category_does_not_render_exception(error, category):
    from picotoopet_core.production.private_terminal_socket_bridge import _FixturePeerDiagnostic

    lines = []
    _FixturePeerDiagnostic(lines.append).note_exception("NATIVE_ACCEPT", error)
    assert lines == [f"WINDOWS_CORE_TERMINAL_PROOF_CHILD_PEER_FAILURE=NATIVE_ACCEPT,{category}"]


def test_one_shot_even_on_sink_failure_and_concurrent_reports():
    from picotoopet_core.production.private_terminal_socket_bridge import _FixturePeerDiagnostic

    lines = []

    def broken(value):
        lines.append(value)
        raise KeyboardInterrupt

    d = _FixturePeerDiagnostic(broken)
    with ThreadPoolExecutor(max_workers=3) as pool:
        list(pool.map(lambda _: d.note("WS_PARSE", "INVALID_WIRE"), range(20)))
    assert len(lines) == 1
    d.note("ASGI_RUN", "INTERNAL")
    assert len(lines) == 1


def test_interrupted_diagnostic_guard_or_classification_never_replaces_abort():
    from picotoopet_core.production.private_terminal_socket_bridge import _FixturePeerDiagnostic

    lines = []

    class BrokenGuard:
        def __enter__(self):
            raise KeyboardInterrupt

        def __exit__(self, *_):
            return False

    d = _FixturePeerDiagnostic(lines.append)
    d._guard = BrokenGuard()
    d.note("H11_PARSE", "DENIED")
    d.note_exception("WS_HANDSHAKE", PermissionError("private"))
    assert lines == []
