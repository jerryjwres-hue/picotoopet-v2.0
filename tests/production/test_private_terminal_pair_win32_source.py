"""No Windows native calls here: inspect ABI source and pure timeout arithmetic."""

import ast
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "src/picotoopet_core/production/private_terminal_pair_win32.py"


def test_native_source_boundary_exists():
    assert SOURCE.is_file()
    tree = ast.parse(SOURCE.read_text(encoding="utf-8"))
    compile(tree, str(SOURCE), "exec")
    required = {
        "ReadFile",
        "WriteFile",
        "CancelIoEx",
        "GetOverlappedResult",
        "WaitForSingleObject",
        "GetFileType",
        "GetHandleInformation",
        "GetNamedPipeInfo",
        "GetNamedPipeHandleStateW",
        "GetNamedPipeServerProcessId",
        "NtQueryObject",
        "NtQueryInformationFile",
        "PeekNamedPipe",
    }
    literal = {
        n.value for n in ast.walk(tree) if isinstance(n, ast.Constant) and type(n.value) is str
    }
    assert required <= literal
    assert not ({"CreateNamedPipeW", "CreateFileW", "DuplicateHandle", "OpenProcess"} & literal)


@pytest.mark.parametrize(
    "now,deadline,expected", [(100.0, 101.0, 1000), (100.0, 100.0019, 1), (100.0, 10000.0, 9900000)]
)
def test_wait_milliseconds_never_extends_deadline(now, deadline, expected):
    from picotoopet_core.production.private_terminal_pair_win32 import _wait_ms

    assert _wait_ms(lambda: now, deadline) == expected


@pytest.mark.parametrize(
    "now,deadline",
    [
        (100.0, 100.0),
        (100.0, 100.0001),
        (float("nan"), 101.0),
        (100.0, float("inf")),
        (101.0, 100.0),
    ],
)
def test_invalid_or_elapsed_wait_denied(now, deadline):
    from picotoopet_core.production.private_terminal_pair_win32 import _wait_ms

    with pytest.raises(PermissionError):
        _wait_ms(lambda: now, deadline)


def test_interrupted_native_issue_retains_entire_pending_record(monkeypatch):
    from picotoopet_core.production import private_terminal_pair_win32 as m
    import threading
    from types import SimpleNamespace

    monkeypatch.setattr(m, "_ACTIVE_NATIVE", {})
    monkeypatch.setattr(m, "_QUARANTINE", [])

    def interrupted(*_):
        raise KeyboardInterrupt

    api = SimpleNamespace(event=lambda *_: 987, read=interrupted)
    ops = object.__new__(m._NativePipeOps)
    ops._api = api
    ops._guard = threading.Lock()
    ops._active = None
    ops._closed = False
    ops._unknown = False
    with pytest.raises(PermissionError):
        ops._transfer(123, None, 4, m.time.monotonic() + 3)
    pending = ops._active
    assert pending is not None and ops._unknown
    assert m._ACTIVE_NATIVE[id(pending)] == (ops, pending)
    with pytest.raises(PermissionError):
        m._require_clean_native_state()


def test_successful_fake_transfer_releases_native_anchor(monkeypatch):
    from picotoopet_core.production import private_terminal_pair_win32 as m
    import threading
    from types import SimpleNamespace

    monkeypatch.setattr(m, "_ACTIVE_NATIVE", {})
    monkeypatch.setattr(m, "_QUARANTINE", [])

    def issue(handle, buffer, count, transferred, overlap):
        assert m._ACTIVE_NATIVE
        transferred._obj.value = count
        return True

    api = SimpleNamespace(
        event=lambda *_: 987, write=issue, result=lambda *_: True, close=lambda *_: True
    )
    ops = object.__new__(m._NativePipeOps)
    ops._api = api
    ops._guard = threading.Lock()
    ops._active = None
    ops._closed = False
    ops._unknown = False
    assert ops._transfer(123, b"test", 4, m.time.monotonic() + 3) == 4
    assert not m._ACTIVE_NATIVE and ops._active is None
    m._require_clean_native_state()

# The transferred handle is checked using only fake ABI outputs. The real
# child must require the remote-reject bit and exactly one max/current pipe
# instance, not confuse those flags with noninherit/protect-from-close.
@pytest.mark.parametrize(
    "pipe_flags,maximum,current,handle_flags,mode,info_ok,state_ok,accepted",
    [
        (8, 1, 1, 0, 0, True, True, True),
        (0, 1, 1, 0, 0, True, True, False),
        (1, 1, 1, 0, 0, True, True, False),
        (4, 1, 1, 0, 0, True, True, False),
        (9, 1, 1, 0, 0, True, True, False),
        (12, 1, 1, 0, 0, True, True, False),
        (16, 1, 1, 0, 0, True, True, False),
        (8, 0, 1, 0, 0, True, True, False),
        (8, 2, 1, 0, 0, True, True, False),
        (8, 255, 1, 0, 0, True, True, False),
        (8, 1, 0, 0, 0, True, True, False),
        (8, 1, 2, 0, 0, True, True, False),
        (8, 1, 1, 1, 0, True, True, False),
        (8, 1, 1, 2, 0, True, True, False),
        (8, 1, 1, 0, 2, True, True, False),
        (8, 1, 1, 0, 0, False, True, False),
        (8, 1, 1, 0, 0, True, False, False),
    ],
)
@pytest.mark.parametrize("desired", ["read", "write"])
def test_exact_transferred_pipe_metadata(
    monkeypatch, pipe_flags, maximum, current, handle_flags, mode, info_ok, state_ok, accepted,
    desired,
):
    from types import SimpleNamespace

    from picotoopet_core.production import private_terminal_pair_win32 as m

    monkeypatch.setattr(m, "_ACTIVE_NATIVE", {})
    monkeypatch.setattr(m, "_QUARANTINE", [])
    mask = m._READ_MASK if desired == "read" else m._WRITE_MASK

    def put(ptr, value):
        if ptr is not None:
            ptr._obj.value = value

    def handle_info(_handle, flags):
        put(flags, handle_flags)
        return True

    def pipe_info(_handle, flags, _out, _in, max_instances):
        put(flags, pipe_flags)
        put(max_instances, maximum)
        return info_ok

    def pipe_state(_handle, state, current_instances, _count, _timeout, _user, _user_length):
        put(state, mode)
        put(current_instances, current)
        return state_ok

    def pipe_server(_handle, pid):
        put(pid, 123)
        return True

    def query_object(_handle, _kind, basic, size, actual):
        basic._obj.GrantedAccess = mask
        put(actual, size)
        return 0

    def query_file(_handle, io, file_mode, size, _kind):
        io._obj.Information = size
        put(file_mode, 0)
        return 0

    ops = object.__new__(m._NativePipeOps)
    ops._api = SimpleNamespace(
        file_type=lambda _: 3, handle_info=handle_info, pipe_info=pipe_info,
        pipe_state=pipe_state, pipe_server=pipe_server, query_object=query_object,
        query_file=query_file,
    )
    ops._parent = 123
    ops._unknown = False
    if accepted:
        ops._validate(987, mask)
        m._require_clean_native_state()
    else:
        with pytest.raises(PermissionError):
            ops._validate(987, mask)
