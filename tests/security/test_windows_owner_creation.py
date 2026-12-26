"""Synthetic held-creation adapter; no native filesystem or credential operations."""

from __future__ import annotations

import ctypes as ct
from dataclasses import replace
from pathlib import PureWindowsPath

import pytest
from test_windows_owner_provisioning import DUMMY_CIPHER, DUMMY_FP, PARENT, USER, scope

from picotoopet_core.config import windows_owner_provisioning as provision
from picotoopet_core.security.windows_local_console import AceEvidence, PathEvidence

OTHER = "S-1-5-21-10-20-30-1002"
SYSTEM = "S-1-5-18"
OWNER_ACE = AceEvidence(0, 0, 0x001F01FF, USER)


def test_inactive_native_held_creation_adapter_exists():
    try:
        import picotoopet_core.config.windows_owner_creation  # noqa: F401
    except ModuleNotFoundError as exc:
        if exc.name != "picotoopet_core.config.windows_owner_creation":
            raise
        pytest.fail("WINDOWS_OWNER_CREATION_RED: held create-only adapter absent")


@pytest.fixture
def api():
    from picotoopet_core.config import windows_owner_creation
    return windows_owner_creation


class MemoryNative:
    def __init__(self):
        self.plan = provision._plan(scope(provision))
        p = PureWindowsPath(PARENT)
        self.parents = tuple(str(x) for x in reversed(p.parents)) + (str(p),)
        self.rows = {
            100 + i: PathEvidence(
                path, "directory", True, "NTFS", 1, 90 + i, 1, False, False, True,
                SYSTEM if i < 2 else USER,
                (OWNER_ACE, AceEvidence(0, 0, 0x1200A9, OTHER))
                if i < len(self.parents) - 2 else (OWNER_ACE,),
            )
            for i, path in enumerate(self.parents)
        }
        self.root = None
        self.files = {}
        self.events = []
        self.closed = []
        self.protected = True
        self.fault = None
        self.extra = ()
        self.counter = 201

    def signal(self, name):
        self.events.append(name)
        if self.fault == name:
            raise ValueError("synthetic native fault")

    def open(self, path, directory):
        assert directory and path in self.parents
        self.signal("open_parent")
        return 100 + self.parents.index(path)

    def observe(self, handle, path, directory):
        row = self.rows[handle]
        assert directory and row.kind == "directory"
        return row

    def observe_private(self, handle, path, directory):
        self.signal("private")
        if not self.protected:
            raise ValueError("synthetic no protected DACL")
        return self.rows[handle]

    def close(self, handle):
        self.closed.append(handle)
        self.signal("close")

    def require_absent(self, path):
        self.signal("absent")
        if self.root == path or path in self.files:
            raise ValueError("already exists")

    def create_directory(self, path, sid):
        self.signal("mkdir_before")
        assert sid == USER and path == self.plan.owner_root and self.root is None
        self.root = path
        self.rows[200] = PathEvidence(
            path, "directory", True, "NTFS", 1, 200, 1, False, False, True,
            USER, (OWNER_ACE,),
        )
        self.signal("mkdir_after")

    def open_created_root(self, path):
        self.signal("open_root")
        assert path == self.root
        return 200

    def members(self, root_handle):
        assert root_handle == 200
        self.signal("members")
        return tuple(PureWindowsPath(p).name for p in self.files) + self.extra

    def create_leaf(self, path, sid, *, stage):
        self.signal("leaf_before")
        assert sid == USER and self.root == str(PureWindowsPath(path).parent)
        assert path not in self.files
        assert stage == (PureWindowsPath(path).name == self.plan.staging_leaf)
        handle = self.counter
        self.counter += 1
        self.rows[handle] = PathEvidence(
            path, "file", True, "NTFS", 1, handle, 1, False, None, True,
            USER, (OWNER_ACE,),
        )
        self.files[path] = (handle, b"")
        return handle

    def write_flush(self, handle, data, maximum):
        self.signal("write")
        path = self.rows[handle].canonical_path
        assert self.files[path] == (handle, b"") and 0 < len(data) <= maximum
        self.files[path] = (handle, bytes(data))
        self.signal("flush")

    def read_leaf(self, handle, maximum):
        self.signal("read")
        h, data = self.files[self.rows[handle].canonical_path]
        assert h == handle and 0 < len(data) <= maximum
        return bytearray(data)

    def rename_registry(self, handle, root, leaf, *, root_path):
        self.signal("rename_before")
        assert root == 200 and leaf == self.plan.registry_leaf and root_path == self.root
        before = self.rows[handle].canonical_path
        after = self.root + "\\" + leaf
        assert before == self.root + "\\" + self.plan.staging_leaf
        self.require_absent(after)
        self.files[after] = self.files.pop(before)
        self.rows[handle] = replace(self.rows[handle], canonical_path=after)
        self.signal("rename_after")

    def adapter(self, api):
        return api._NativeHeldCreationParent(PARENT, USER, self, self.verify)

    def verify(self, ciphertext, fingerprint):
        self.signal("verify")
        return bytes(ciphertext) == DUMMY_CIPHER and fingerprint == DUMMY_FP


def through_secret(f, held):
    p = f.plan
    held.require_fresh(p)
    held.create_root(p)
    held.create_secret(p, bytearray(DUMMY_CIPHER))
    assert held.verify_secret(p, DUMMY_FP)


def through_stage(f, held):
    through_secret(f, held)
    raw = provision._registry_bytes(f.plan, DUMMY_FP)
    held.stage_registry(f.plan, raw)
    held.require_staged(f.plan, raw)
    return raw


def test_full_injected_namespace_same_held_file_identity_and_closed_membership(api):
    f = MemoryNative()
    p = f.plan
    with f.adapter(api) as held:
        raw = through_stage(f, held)
        stage = f.files[p.owner_root + "\\" + p.staging_leaf][0]
        held.commit_registry(p)
        held.require_final(p, raw)
        assert held.verify_secret(p, DUMMY_FP)
        assert f.files[p.owner_root + "\\" + p.registry_leaf] == (stage, raw)
        assert not f.closed
        assert set(f.members(200)) == {p.secret_leaf, p.registry_leaf}
    assert f.closed == [202, 201, 200, *reversed(range(100, 100 + len(f.parents)))]


@pytest.mark.parametrize("kind", [
    "foreign_write", "foreign_generic_read_parent", "reparse", "alias",
])
def test_unsafe_existing_parent_denies_before_creation(api, kind):
    f = MemoryNative()
    i = 100 + len(f.parents) - 1
    row = f.rows[i]
    if kind.startswith("foreign"):
        mask = 0x40000000 if kind == "foreign_write" else 0x80000000
        f.rows[i] = replace(row, dacl=row.dacl + (AceEvidence(0, 0, mask, OTHER),))
    elif kind == "reparse":
        f.rows[i] = replace(row, reparse=True)
    else:
        f.rows[i] = replace(row, canonical_path=row.canonical_path.upper())
    with pytest.raises(ValueError), f.adapter(api):
        pass
    assert f.root is None and not f.files and "mkdir_before" not in f.events


def test_existing_root_or_altered_plan_never_uses_create(api):
    f = MemoryNative()
    f.root = f.plan.owner_root
    with f.adapter(api) as held, pytest.raises(ValueError):
        held.require_fresh(f.plan)
    assert "mkdir_before" not in f.events
    f = MemoryNative()
    altered = replace(f.plan, registry_leaf="wrong:stream")
    with f.adapter(api) as held, pytest.raises(ValueError):
        held.require_fresh(altered)
    assert f.root is None


@pytest.mark.parametrize("fault", ["mkdir_before", "mkdir_after", "open_root", "leaf_before",
                                  "write", "flush", "rename_before", "rename_after"])
def test_fault_keeps_partial_and_poisoned_no_retry(api, fault):
    f = MemoryNative()
    with f.adapter(api) as held:
        f.fault = fault
        with pytest.raises(ValueError):
            raw = through_stage(f, held)
            held.commit_registry(f.plan)
            held.require_final(f.plan, raw)
        before = dict(f.files)
        f.fault = None
        with pytest.raises(ValueError):
            held.create_root(f.plan)
        assert f.files == before
        if fault == "rename_after":
            assert f.plan.owner_root + "\\" + f.plan.registry_leaf in f.files


@pytest.mark.parametrize("kind", ["extra", "alias", "identity", "foreign_acl", "secret_bytes",
                                 "stage_bytes", "unprotected"])
def test_current_namespace_drift_denies_before_publication(api, kind):
    f = MemoryNative()
    with f.adapter(api) as held:
        through_stage(f, held)
        if kind == "extra":
            f.extra = ("unknown",)
        elif kind == "alias":
            f.extra = (f.plan.registry_leaf.upper(),)
        elif kind == "identity":
            f.rows[202] = replace(f.rows[202], file_id=888)
        elif kind == "foreign_acl":
            f.rows[200] = replace(f.rows[200], dacl=(OWNER_ACE, AceEvidence(0, 0, 1, OTHER)))
        elif kind == "secret_bytes":
            f.files[f.rows[201].canonical_path] = (201, b"changed")
        elif kind == "stage_bytes":
            f.files[f.rows[202].canonical_path] = (202, b"changed")
        else:
            f.protected = False
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.plan.owner_root + "\\" + f.plan.registry_leaf not in f.files
        assert "rename_before" not in f.events


def test_bad_actual_final_identity_holds_committed_bytes_and_never_repeats(api):
    f = MemoryNative()
    with f.adapter(api) as held:
        raw = through_stage(f, held)
        held.commit_registry(f.plan)
        f.rows[202] = replace(f.rows[202], file_id=999)
        with pytest.raises(ValueError):
            held.require_final(f.plan, raw)
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.files[f.plan.owner_root + "\\" + f.plan.registry_leaf][1] == raw
        assert f.events.count("rename_before") == 1


def test_wrong_registry_bytes_denied_without_creating_stage(api):
    f = MemoryNative()
    with f.adapter(api) as held:
        through_secret(f, held)
        with pytest.raises(ValueError):
            held.stage_registry(f.plan, b'{"foreign":true}')
        assert tuple(f.members(200)) == (f.plan.secret_leaf,)


def test_close_attempts_every_handle_even_if_one_fails(api):
    f = MemoryNative()
    with pytest.raises(ValueError), f.adapter(api) as held:
        through_stage(f, held)
        f.fault = "close"
    assert f.closed == [202, 201, 200, *reversed(range(100, 100 + len(f.parents)))]


def test_native_exact_security_attributes_create_new_and_flags(api):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    calls = []
    freed = []
    mock_descriptor = ct.create_string_buffer(64)
    address = ct.addressof(mock_descriptor)

    def convert(sddl, revision, pointer, size):
        calls.append(("sddl", sddl, revision))
        ct.cast(pointer, ct.POINTER(ct.c_void_p))[0] = address
        ct.cast(size, ct.POINTER(ct.c_uint32))[0] = len(mock_descriptor)
        return 1

    def sd_control(_p, control, revision):
        ct.cast(control, ct.POINTER(ct.c_uint16))[0] = 0x9004
        ct.cast(revision, ct.POINTER(ct.c_uint32))[0] = 1
        return 1

    def attrs(pointer):
        sa = ct.cast(pointer, ct.POINTER(api._SecurityAttributes)).contents
        assert sa.length == 24 and sa.descriptor == address and sa.inherit == 0

    def mkdir(path, security):
        attrs(security)
        calls.append(("mkdir", path))
        return 1

    def create(path, access, share, security, disposition, flags, template):
        attrs(security)
        calls.append(("file", path, access, share, disposition, flags, template))
        return 333

    native._convert_descriptor = convert
    native._valid_sd = lambda _p: 1
    native._sd_control = sd_control
    native._sd_length = lambda _p: len(mock_descriptor)
    native._local_free = lambda p: freed.append(p.value) or 0
    native._create_directory = mkdir
    native._create = create
    p = provision._plan(scope(provision))
    native.create_directory(p.owner_root, USER)
    assert native.create_leaf(p.owner_root + "\\" + p.secret_leaf, USER, stage=False) == 333
    assert native.create_leaf(p.owner_root + "\\" + p.staging_leaf, USER, stage=True) == 333
    assert [x for x in calls if x[0] == "sddl"] == [("sddl", f"O:{USER}D:P(A;;FA;;;{USER})", 1)] * 3
    assert freed == [address] * 3
    files = [x for x in calls if x[0] == "file"]
    assert files[0][2:] == (0xC0020080, 0, 1, 0x80200080, None)
    assert files[1][2:] == (0xC0030080, 0, 1, 0x80200080, None)


def bind_native_rename_names(native, root_path, leaf):
    """Synthetic exact DOS/NT handle names; never native metadata reads."""
    target = "\\Device\\HarddiskVolume42"
    nt_root = target + "\\" + root_path[3:]
    names = {
        (200, 0): "\\\\?\\" + root_path,
        (200, 2): nt_root,
        (202, 0): "\\\\?\\" + root_path + "\\" + leaf + ".pending",
        (202, 2): nt_root + "\\" + leaf + ".pending",
    }
    queries = []

    def canonical(handle, flags):
        queries.append(("canonical", handle, flags))
        return names[handle, flags]

    def volume(drive):
        assert drive == root_path[:3]
        queries.append(("volume", drive))
        return target

    native._canonical = canonical
    native._native_volume_target = volume
    return names, queries


def test_native_rename_uses_absolute_same_root_no_replace_and_retained_handles(api):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    calls = []
    p = provision._plan(scope(provision))

    def set_info(handle, kind, buffer, size):
        payload = ct.string_at(buffer, size)
        info = api._FileRenameInfo.from_buffer_copy(payload)
        raw = payload[20:20 + info.name_length]
        calls.append((handle, kind, info.replace, info.root, info.name_length, raw, payload[-2:]))
        return 1

    native._set_info = set_info
    bind_native_rename_names(native, p.owner_root, p.registry_leaf)
    native.rename_registry(202, 200, p.registry_leaf, root_path=p.owner_root)
    expected = (p.owner_root + "\\" + p.registry_leaf).encode("utf-16-le")
    assert calls == [(202, 3, 0, None, len(expected), expected, b"\0\0")]
    for bad in ("x:ads", "../x", r"sub\x", p.registry_leaf.upper()):
        with pytest.raises(ValueError):
            native.rename_registry(202, 200, bad, root_path=p.owner_root)
    assert len(calls) == 1


def test_native_write_exact_count_and_flush_no_retry(api):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    calls = []
    short = False

    def write(handle, data, length, written, overlapped):
        calls.append(("write", handle, length, ct.string_at(data, length), overlapped))
        ct.cast(written, ct.POINTER(ct.c_uint32))[0] = length - int(short)
        return 1

    native._write_file = write
    native._flush_file = lambda h: calls.append(("flush", h)) or 1
    native.write_flush(202, b"abc", 65536)
    assert calls == [("write", 202, 3, b"abc", None), ("flush", 202)]
    short = True
    with pytest.raises(ValueError):
        native.write_flush(202, b"abc", 65536)
    assert calls[-1] == ("write", 202, 3, b"abc", None)



def _directory_buffer(api, entries):
    data = bytearray(4096)
    pos = 0
    for index, (name, attrs) in enumerate(entries):
        encoded = name.encode("utf-16-le")
        size = ct.sizeof(api._DirectoryHeader) + len(encoded)
        aligned = (size + 7) & ~7
        row = api._DirectoryHeader(
            next=aligned if index + 1 < len(entries) else 0,
            attrs=attrs, name_length=len(encoded),
        )
        prefix = ct.sizeof(row)
        data[pos:pos + prefix] = bytes(row)
        data[pos + prefix:pos + size] = encoded
        pos += aligned
    return bytes(data)


def test_native_root_membership_restart_then_next_exact_bounded(api, monkeypatch):
    p = provision._plan(scope(provision))
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    first = _directory_buffer(api, [(".", 0x10), ("..", 0x10), (p.secret_leaf, 0x80)])
    second = _directory_buffer(api, [(p.staging_leaf, 0x80)])
    calls = []
    last = [0]

    def info(handle, kind, buffer, size):
        calls.append((handle, kind, size))
        idx = len(calls)
        if idx <= 2:
            ct.memmove(buffer, first if idx == 1 else second, 4096)
            return 1
        last[0] = 18
        return 0

    native._file_info = info
    monkeypatch.setattr(ct, "set_last_error", lambda value: last.__setitem__(0, value),
                        raising=False)
    monkeypatch.setattr(ct, "get_last_error", lambda: last[0], raising=False)
    assert native.members(200) == (p.secret_leaf, p.staging_leaf)
    assert calls == [(200, 11, 4096), (200, 10, 4096), (200, 10, 4096)]


@pytest.mark.parametrize("kind", ["unknown", "reparse", "directory", "duplicate", "offset", "ads"])
def test_native_directory_record_parser_fails_closed(api, kind):
    leaf = provision._plan(scope(provision)).secret_leaf
    entries = [(leaf, 0x80)]
    if kind == "unknown":
        entries.append(("unlisted", 0x80))
    elif kind == "reparse":
        entries = [(leaf, 0x400)]
    elif kind == "directory":
        entries = [(leaf, 0x10)]
    elif kind == "duplicate":
        entries.append((leaf, 0x80))
    elif kind == "ads":
        entries = [(leaf + ":stream", 0x80)]
    data = bytearray(_directory_buffer(api, entries))
    if kind == "offset":
        data[:4] = (4).to_bytes(4, "little")
    with pytest.raises(ValueError):
        api._directory_records(bytes(data))


@pytest.mark.parametrize("kind", ["named", "second", "wrong_length"])
def test_native_stream_parser_only_unnamed_exact_size(api, kind):
    name = (":foreign:$DATA" if kind == "named" else "::$DATA").encode("utf-16-le")
    size = 3
    prefix = ct.sizeof(api._StreamHeader)
    row = api._StreamHeader(
        next=64 if kind == "second" else 0, name_length=len(name),
        size=size + int(kind == "wrong_length"),
    )
    data = bytearray(4096)
    data[:prefix] = bytes(row)
    data[prefix:prefix + len(name)] = name
    with pytest.raises(ValueError):
        api._unnamed_stream(bytes(data), 3)
    row = api._StreamHeader(next=0, name_length=len("::$DATA".encode("utf-16-le")), size=3)
    data = bytearray(4096)
    data[:prefix] = bytes(row)
    data[prefix:prefix + row.name_length] = "::$DATA".encode("utf-16-le")
    api._unnamed_stream(bytes(data), 3)


def test_existing_security_default_unchanged_new_protected_control_required(api):
    from test_windows_held_path_capture import raw_ace, raw_acl, raw_sid

    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    sid = raw_sid(21, 10, 20, 30, 1001)
    acl = raw_acl(raw_ace())
    packed = b"\0" * 20 + sid + acl
    buffer = ct.create_string_buffer(packed)
    base = ct.addressof(buffer)
    control_value = [0x8004]
    freed = []

    def sec_info(_handle, _kind, _flags, owner, _group, dacl, _sacl, descriptor):
        ct.cast(owner, ct.POINTER(ct.c_void_p))[0] = base + 20
        ct.cast(dacl, ct.POINTER(ct.c_void_p))[0] = base + 20 + len(sid)
        ct.cast(descriptor, ct.POINTER(ct.c_void_p))[0] = base
        return 0

    def sd_control(_ptr, control, revision):
        ct.cast(control, ct.POINTER(ct.c_uint16))[0] = control_value[0]
        ct.cast(revision, ct.POINTER(ct.c_uint32))[0] = 1
        return 1

    def acl_info(_acl, info, _size, _kind):
        from picotoopet_core.security.windows_held_path_capture import _AclSize
        result = ct.cast(info, ct.POINTER(_AclSize)).contents
        result.ace_count, result.used, result.free = 1, len(acl), 0
        return 1

    native._get_security = sec_info
    native._valid_sd = lambda _p: 1
    native._sd_length = lambda _p: len(packed)
    native._sd_control = sd_control
    native._valid_sid = lambda _p: 1
    native._sid_length = lambda _p: len(sid)
    native._valid_acl = lambda _p: 1
    native._acl_info = acl_info
    native._local_free = lambda p: freed.append(p.value) or 0
    assert native._security(200)[0] == USER  # previous read-only behavior remains
    with pytest.raises(ValueError):
        native._security(200, require_protected=True)
    control_value[0] = 0x9004
    assert native._security(200, require_protected=True)[0] == USER
    assert freed == [base] * 3


def test_target_created_after_preflight_no_replace_preserves_stage(api):
    f = MemoryNative()
    actual_rename = f.rename_registry

    def collide(handle, root, leaf, *, root_path):
        # Native atomic no-replace will reject if target appears in the gap.
        final = f.plan.owner_root + "\\" + leaf
        f.files[final] = (999, b"foreign")
        actual_rename(handle, root, leaf, root_path=root_path)

    with f.adapter(api) as held:
        raw = through_stage(f, held)
        f.rename_registry = collide
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.files[f.plan.owner_root + "\\" + f.plan.registry_leaf] == (999, b"foreign")
        assert f.files[f.plan.owner_root + "\\" + f.plan.staging_leaf][1] == raw
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.events.count("rename_before") == 1


def test_native_absence_only_exact_file_not_found(api, monkeypatch):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    error = [2]
    attrs = [0xFFFFFFFF]
    monkeypatch.setattr(ct, "set_last_error", lambda _x: None, raising=False)
    monkeypatch.setattr(ct, "get_last_error", lambda: error[0], raising=False)
    native._attributes = lambda _p: attrs[0]
    native.require_absent(provision._plan(scope(provision)).owner_root)
    error[0] = 3
    with pytest.raises(ValueError):
        native.require_absent(provision._plan(scope(provision)).owner_root)
    attrs[0], error[0] = 0x10, 2
    with pytest.raises(ValueError):
        native.require_absent(provision._plan(scope(provision)).owner_root)


def test_interrupt_in_close_attempts_every_retained_handle(api):
    f = MemoryNative()
    actual_close = f.close

    def interrupt(handle):
        actual_close(handle)
        if handle == 202:
            raise KeyboardInterrupt("synthetic close interruption")

    with pytest.raises(KeyboardInterrupt), f.adapter(api) as held:
        through_stage(f, held)
        f.close = interrupt
    assert f.closed == [202, 201, 200, *reversed(range(100, 100 + len(f.parents)))]



def test_new_descriptor_missing_protected_bit_frees_without_creation(api):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    descriptor = ct.create_string_buffer(64)
    address = ct.addressof(descriptor)
    freed = []

    def convert(_sddl, _revision, ptr, size):
        ct.cast(ptr, ct.POINTER(ct.c_void_p))[0] = address
        ct.cast(size, ct.POINTER(ct.c_uint32))[0] = 64
        return 1

    def control(_descriptor, flags, revision):
        ct.cast(flags, ct.POINTER(ct.c_uint16))[0] = 0x8004  # not protected
        ct.cast(revision, ct.POINTER(ct.c_uint32))[0] = 1
        return 1

    native._convert_descriptor = convert
    native._valid_sd = lambda _p: 1
    native._sd_length = lambda _p: 64
    native._sd_control = control
    native._local_free = lambda p: freed.append(p.value) or 0

    def forbidden(*_args):
        pytest.fail("attempt to create with an unprotected DACL")

    native._create_directory = forbidden
    with pytest.raises(ValueError):
        native.create_directory(provision._plan(scope(provision)).owner_root, USER)
    assert freed == [address]


def test_native_created_handle_closed_if_descriptor_cleanup_fails(api):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    descriptor = ct.create_string_buffer(64)
    address = ct.addressof(descriptor)
    closed = []

    def convert(_sddl, _revision, ptr, size):
        ct.cast(ptr, ct.POINTER(ct.c_void_p))[0] = address
        ct.cast(size, ct.POINTER(ct.c_uint32))[0] = 64
        return 1

    def control(_descriptor, flags, revision):
        ct.cast(flags, ct.POINTER(ct.c_uint16))[0] = 0x9004
        ct.cast(revision, ct.POINTER(ct.c_uint32))[0] = 1
        return 1

    native._convert_descriptor = convert
    native._valid_sd = lambda _p: 1
    native._sd_length = lambda _p: 64
    native._sd_control = control
    native._local_free = lambda _p: address  # did not free
    native._create = lambda *_args: 333
    native._close = lambda h: closed.append(h) or 1
    p = provision._plan(scope(provision))
    with pytest.raises(ValueError):
        native.create_leaf(p.owner_root + "\\" + p.secret_leaf, USER, stage=False)
    assert closed == [333]


def test_native_empty_root_only_exact_no_more_files_is_accepted(api, monkeypatch):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    error = [18]
    native._file_info = lambda *_args: 0
    monkeypatch.setattr(ct, "set_last_error", lambda _value: None, raising=False)
    monkeypatch.setattr(ct, "get_last_error", lambda: error[0], raising=False)
    assert native.members(200) == ()
    error[0] = 234
    with pytest.raises(ValueError):
        native.members(200)


def test_native_same_handle_read_and_stream_query_wipes_on_ads(api):
    native = api._NativeCreationPathApi.__new__(api._NativeCreationPathApi)
    names = ["::$DATA", ":foreign:$DATA"]
    read = []
    calls = []

    def seek(handle, distance, result, mode):
        calls.append(("seek", handle, distance, mode))
        ct.cast(result, ct.POINTER(ct.c_int64))[0] = 0
        return 1

    def read_bounded(handle, maximum):
        calls.append(("read", handle, maximum))
        data = bytearray(b"abc")
        read.append(data)
        return data

    def info(handle, kind, buffer, size):
        calls.append(("stream", handle, kind, size))
        name = names.pop(0).encode("utf-16-le")
        row = api._StreamHeader(next=0, name_length=len(name), size=3)
        prefix = ct.sizeof(row)
        ct.memmove(buffer, bytes(row) + name, prefix + len(name))
        return 1

    native._seek_file = seek
    native._read_bounded_leaf = read_bounded
    native._file_info = info
    assert native.read_leaf(202, 16384) == b"abc"
    with pytest.raises(ValueError):
        native.read_leaf(202, 16384)
    assert read[1] == bytearray(3)
    assert calls == [("seek", 202, 0, 0), ("read", 202, 16384),
                     ("stream", 202, 7, 4096)] * 2



@pytest.mark.parametrize("kind", ["absent", "flush", "rename"])
def test_non_success_native_contract_result_cannot_be_treated_as_success(api, kind):
    f = MemoryNative()
    with f.adapter(api) as held:
        if kind == "absent":
            f.require_absent = lambda _path: False
            with pytest.raises(ValueError):
                held.require_fresh(f.plan)
            assert f.root is None
        elif kind == "flush":
            actual_write = f.write_flush

            def incomplete_write(handle, data, maximum):
                actual_write(handle, data, maximum)
                return False  # bytes alone do not prove a successful durable flush

            f.write_flush = incomplete_write
            held.require_fresh(f.plan)
            held.create_root(f.plan)
            with pytest.raises(ValueError):
                held.create_secret(f.plan, bytearray(DUMMY_CIPHER))
            assert f.plan.owner_root + "\\" + f.plan.registry_leaf not in f.files
        else:
            through_stage(f, held)
            actual_rename = f.rename_registry

            def unknown_rename(handle, root, leaf, *, root_path):
                actual_rename(handle, root, leaf, root_path=root_path)
                return False  # actual rename but no verified success return

            f.rename_registry = unknown_rename
            with pytest.raises(ValueError):
                held.commit_registry(f.plan)
            assert f.plan.owner_root + "\\" + f.plan.registry_leaf in f.files
            with pytest.raises(ValueError):
                held.commit_registry(f.plan)
