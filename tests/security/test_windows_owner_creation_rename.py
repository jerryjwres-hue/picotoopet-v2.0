"""Pure Win32 call-shape/failure fixtures, never invoke native filesystem APIs."""
import ctypes as ct

import pytest
from test_windows_owner_creation import MemoryNative, bind_native_rename_names, through_stage

from picotoopet_core.config import windows_owner_creation as creation


def test_created_root_uses_read_only_access_no_delete_share_and_parent_unchanged():
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    calls = []

    def create(*args):
        calls.append(args)
        return 200

    native._create = create
    p = fixture.plan
    assert native.open(p.scope.existing_parent, True) == 200
    assert native.open_created_root(p.owner_root) == 200
    assert calls[0] == (
        "\\\\?\\" + p.scope.existing_parent, 0x20080, 1, None, 3, 0x02200000, None,
    )
    assert calls[1] == (
        "\\\\?\\" + p.owner_root, 0x200A1, 3, None, 3, 0x02200000, None,
    )


def test_rename_full_native_struct_bound_aligned_zero_buffer_exact_absolute_name(monkeypatch):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    bind_native_rename_names(native, fixture.plan.owner_root, fixture.plan.registry_leaf)
    calls = []
    expected = (fixture.plan.owner_root + "\\" + fixture.plan.registry_leaf).encode("utf-16-le")
    required = (ct.sizeof(creation._FileRenameInfo) + len(expected) + 2 + 7) & ~7
    monkeypatch.setattr(ct, "set_last_error", lambda x: calls.append(("reset", x)))

    def set_info(handle, kind, buffer, size):
        calls.append(("call", handle, kind))
        assert ct.addressof(buffer) % 8 == 0 and size == required
        payload = ct.string_at(buffer, size)
        info = creation._FileRenameInfo.from_buffer_copy(payload)
        assert info.replace == 0 and info.root is None
        assert info.name_length == len(expected)
        assert payload[:8] == b"\0"*8
        assert payload[20:20 + info.name_length] == expected
        assert payload[20 + info.name_length:] == b"\0"*(size - 20 - len(expected))
        return 1

    native._set_info = set_info
    native.rename_registry(202, 200, fixture.plan.registry_leaf, root_path=fixture.plan.owner_root)
    assert calls == [("reset", 0), ("call", 202, 3)]
    assert native._last_rename_denial is None


@pytest.mark.parametrize("code,expected,category", [
    (32, 32, "sharing_violation"),
    (87, 87, "invalid_parameter"),
    (5, 5, "access_denied"),
    (183, 183, "already_exists"),
    (0, 0, "unknown"),
    (4294967295, 4294967295, "unknown"),
    (None, None, "unknown"),
    (True, None, "unknown"),
    (-1, None, "unknown"),
    (4294967296, None, "unknown"),
])
def test_false_native_rename_captures_bounded_error_immediately(
    monkeypatch, code, expected, category,
):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    bind_native_rename_names(native, fixture.plan.owner_root, fixture.plan.registry_leaf)
    events = []
    monkeypatch.setattr(ct, "set_last_error", lambda x: events.append(("reset", x)))

    def get_last():
        events.append(("read", code))
        return code

    def set_info(handle, kind, _buffer, _size):
        events.append(("call", handle, kind))
        return 0

    monkeypatch.setattr(ct, "get_last_error", get_last)
    native._set_info = set_info
    with pytest.raises(ValueError) as failure:
        native.rename_registry(
            202, 200, fixture.plan.registry_leaf, root_path=fixture.plan.owner_root,
        )
    assert events == [("reset", 0), ("call", 202, 3), ("read", code)]
    assert str(failure.value) == "PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"
    held = native._last_rename_denial
    assert held is failure.value.denial
    assert held.code == expected and held.category == category
    # A later unrelated API changing its last error cannot overwrite evidence.
    monkeypatch.setattr(ct, "get_last_error", lambda: 123)
    assert native._last_rename_denial == held


def test_native_exception_unknown_no_raw_detail_or_stale_last_error(monkeypatch):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    bind_native_rename_names(native, fixture.plan.owner_root, fixture.plan.registry_leaf)
    monkeypatch.setattr(ct, "set_last_error", lambda _x: None)

    def set_info(*_args):
        raise OSError("PRIVATE RAW PATH DO NOT EXPOSE")

    def no_read():
        pytest.fail("cannot infer last error from Python exception")

    monkeypatch.setattr(ct, "get_last_error", no_read)
    native._set_info = set_info
    with pytest.raises(ValueError) as failure:
        native.rename_registry(
            202, 200, fixture.plan.registry_leaf, root_path=fixture.plan.owner_root,
        )
    assert str(failure.value) == "PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"
    assert failure.value.denial.code is None and failure.value.denial.category == "unknown"
    assert native._last_rename_denial is failure.value.denial


def test_native_interrupt_never_returns_success_and_retains_unknown(monkeypatch):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    bind_native_rename_names(native, fixture.plan.owner_root, fixture.plan.registry_leaf)
    monkeypatch.setattr(ct, "set_last_error", lambda _x: None)

    def interrupt(*_args):
        raise KeyboardInterrupt()

    native._set_info = interrupt
    with pytest.raises(KeyboardInterrupt):
        native.rename_registry(
            202, 200, fixture.plan.registry_leaf, root_path=fixture.plan.owner_root,
        )
    assert native._last_rename_denial.code is None
    assert native._last_rename_denial.category == "unknown"


def test_actual_native_call_shape_failure_preserves_temp_stage_and_poisons(monkeypatch):
    f = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    bind_native_rename_names(native, f.plan.owner_root, f.plan.registry_leaf)
    calls = []
    monkeypatch.setattr(ct, "set_last_error", lambda _x: None)
    monkeypatch.setattr(ct, "get_last_error", lambda: 32)

    def set_info(*_args):
        calls.append("attempt")
        return 0

    native._set_info = set_info
    f.rename_registry = native.rename_registry
    with f.adapter(creation) as held:
        through_stage(f, held)
        before = dict(f.files)
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.files == before
        assert held._commit_attempted and not held._committed
        assert native._last_rename_denial.code == 32
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert calls == ["attempt"] and f.files == before


def test_native_absolute_target_same_verified_root_and_stage_no_relative_variant(monkeypatch):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    root_path = fixture.plan.owner_root
    leaf = fixture.plan.registry_leaf
    _names, queries = bind_native_rename_names(native, root_path, leaf)
    expected = (root_path + "\\" + leaf).encode("utf-16-le")
    calls = []
    monkeypatch.setattr(ct, "set_last_error", lambda x: calls.append(("reset", x)))

    def set_info(handle, kind, buffer, size):
        payload = ct.string_at(buffer, size)
        info = creation._FileRenameInfo.from_buffer_copy(payload)
        calls.append((handle, kind, info.replace, info.root, info.name_length,
                      payload[20:20 + info.name_length]))
        return 1

    native._set_info = set_info
    native.rename_registry(202, 200, leaf, root_path=root_path)
    assert calls == [("reset", 0), (202, 3, 0, None, len(expected), expected)]
    assert queries == [
        ("canonical", 200, 0), ("volume", root_path[:3]), ("canonical", 200, 2),
        ("canonical", 202, 0), ("canonical", 202, 2),
    ]

@pytest.mark.parametrize("key,change", [
    ((200, 0), lambda x: x.lower()),
    ((200, 2), lambda x: x.replace("Volume42", "Volume43")),
    ((202, 0), lambda x: x.replace(".owner-review\\", ".another-root\\")),
    ((202, 0), lambda x: x + ":other"),
    ((202, 0), lambda x: x.removesuffix(".pending")),
    ((202, 0), lambda x: x.replace("Users", "USERS~1")),
    ((202, 2), lambda x: x.replace("Volume42", "Volume43")),
])
def test_wrong_held_canonical_names_or_volume_deny_before_native_publish(key, change):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    root_path, leaf = fixture.plan.owner_root, fixture.plan.registry_leaf
    names, _queries = bind_native_rename_names(native, root_path, leaf)
    original = names[key]
    names[key] = change(original)
    assert names[key] != original
    native._set_info = lambda *_args: pytest.fail("wrong path reached native rename")
    with pytest.raises(ValueError):
        native.rename_registry(202, 200, leaf, root_path=root_path)
    assert native._last_rename_denial.code is None


@pytest.mark.parametrize("kind", ["relative", "unc", "short", "wrong_root", "ads", "lower"])
def test_wrong_planned_absolute_root_denies_before_native_publish(kind):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    root_path, leaf = fixture.plan.owner_root, fixture.plan.registry_leaf
    bind_native_rename_names(native, root_path, leaf)
    changed = {
        "relative": root_path[3:],
        "unc": "\\\\server\\share\\owner" + "\\" + root_path.split("\\")[-1],
        "short": root_path.replace("Users", "USERS~1"),
        "wrong_root": root_path.replace("Users", "Elsewhere"),
        "ads": root_path + ":stream",
        "lower": root_path.lower(),
    }[kind]
    native._set_info = lambda *_args: pytest.fail("wrong root reached native rename")
    with pytest.raises(ValueError):
        native.rename_registry(202, 200, leaf, root_path=changed)


@pytest.mark.parametrize("length", [259, 260])
def test_absolute_destination_max_259_utf16_units_or_hold(length, monkeypatch):
    fixture = MemoryNative()
    native = creation._NativeCreationPathApi.__new__(creation._NativeCreationPathApi)
    rootleaf = fixture.plan.owner_root.split("\\")[-1]
    leaf = fixture.plan.registry_leaf
    prefix = r"C:\Users\synthetic"
    count = length - len(prefix + "\\" + "\\" + rootleaf + "\\" + leaf)
    root_path = prefix + "\\" + "x"*count + "\\" + rootleaf
    assert len((root_path + "\\" + leaf).encode("utf-16-le")) // 2 == length
    bind_native_rename_names(native, root_path, leaf)
    calls = []
    monkeypatch.setattr(ct, "set_last_error", lambda _x: None)

    def set_info(_handle, _kind, raw, size):
        info = creation._FileRenameInfo.from_buffer_copy(ct.string_at(raw, size))
        calls.append(info.name_length)
        return 1

    native._set_info = set_info
    if length == 259:
        native.rename_registry(202, 200, leaf, root_path=root_path)
        assert calls == [518]
    else:
        with pytest.raises(ValueError):
            native.rename_registry(202, 200, leaf, root_path=root_path)
        assert not calls
