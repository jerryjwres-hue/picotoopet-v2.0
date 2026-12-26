"""Static source contract only; DOES NOT import or run Uvicorn or open a socket."""

import ast
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "src/picotoopet_core/production/private_terminal_socket_bridge.py"


def test_exact_bridge_source_has_closed_transport_hooks():
    assert SOURCE.is_file(), "Expected inactive native-verifier protocol bridge source"
    tree = ast.parse(SOURCE.read_text(encoding="utf-8"))
    classes = {n.name: n for n in ast.walk(tree) if isinstance(n, ast.ClassDef)}
    protocol = classes["_TerminalProtocol"]
    assert any(
        isinstance(base, ast.Name) and base.id == "WebSocketsSansIOProtocol"
        for base in protocol.bases
    )
    methods = {
        n.name for n in protocol.body if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef))
    }
    assert {
        "connection_made",
        "connection_lost",
        "run_asgi",
        "send",
        "handle_connect",
        "handle_bytes",
        "handle_cont",
        "handle_text",
        "handle_close",
        "shutdown",
        "data_received",
    } <= methods
    config = next(
        n
        for n in ast.walk(tree)
        if isinstance(n, ast.Call) and isinstance(n.func, ast.Name) and n.func.id == "Config"
    )
    settings = {k.arg: k.value for k in config.keywords}
    for name, value in {
        "ws_max_size": 256,
        "ws_per_message_deflate": False,
        "proxy_headers": False,
        "reload": False,
        "workers": 1,
        "access_log": False,
        "lifespan": "off",
        "log_level": "warning",
    }.items():
        assert isinstance(settings[name], ast.Constant) and settings[name].value == value
    assert settings["http"].id == "_TerminalH11"
    http = classes["_TerminalH11"]
    assert http.bases[0].id == "H11Protocol"
    hm = {n.name for n in http.body if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef))}
    assert {
        "connection_made",
        "connection_lost",
        "data_received",
        "handle_events",
        "shutdown",
    } <= hm
    run = next(
        n for n in protocol.body if isinstance(n, ast.AsyncFunctionDef) and n.name == "run_asgi"
    )
    assert not any(
        isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute) and n.func.attr == "run_asgi"
        for n in ast.walk(run)
    )
    assert any(
        isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute) and n.func.attr == "app"
        for n in ast.walk(run)
    )
    assert settings["ws"].id == "_TerminalProtocol"
    assert not any(
        isinstance(n, ast.Call)
        and (
            isinstance(n.func, ast.Name)
            and n.func.id in {"Server", "run"}
            or isinstance(n.func, ast.Attribute)
            and n.func.attr in {"serve", "create_server", "create_connection"}
        )
        for n in ast.walk(tree)
    )
