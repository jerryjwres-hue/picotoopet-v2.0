"""Inactive native held namespace for the reviewed Windows owner provisioning flow.

Only deterministic new app-owned objects, never ordinary user/production paths.
This adapter is not wired to the public provisioner. The trusted existing
parent, verified foreground owner and Core profile are separate prerequisites.
CreateDirectoryW then immediate nofollow open relies on held protected parent
and the trusted owner/OS model; it is not a sandbox against hostile same-SID
modification. FlushFileBuffers is not a guarantee of power-loss rename durability.

Win32 ABI: SECURITY_ATTRIBUTES, FILE_RENAME_INFO (class 3, not Ex),
FILE_ID_BOTH_DIR_INFO (classes 10/11) and FILE_STREAM_INFO (class 7), documented
in Microsoft Learn's corresponding Win32 structure/API references. Native
layouts are explicitly x64 and all new native calls remain inactive.
"""

from __future__ import annotations

import ctypes as ct
import hashlib
import hmac
import re
from collections.abc import Callable, Iterator
from contextlib import contextmanager, suppress
from dataclasses import dataclass, replace
from pathlib import PureWindowsPath
from typing import Protocol

from picotoopet_core.security.windows_console_session_capture import _bind
from picotoopet_core.security.windows_held_path_capture import (
    _INVALID_HANDLE,
    _MAX_DESCRIPTOR,
    _check_row,
    _HeldPathLease,
    _PathApi,
)
from picotoopet_core.security.windows_local_console import (
    _DENIAL,
    _MAX_UINT32,
    _MAX_UINT64,
    _TRUSTED_OS,
    AceEvidence,
    PathEvidence,
    _denied,
    _expected_paths,
    _sid,
    _uint,
)
from picotoopet_core.security.windows_owner_dpapi import (
    _MAX_CIPHER,
    verify_owner_dpapi_fingerprint,
)

from .owner_registry import _MAX_REGISTRY_BYTES
from .windows_owner_provisioning import _no_result, _plan, _ProvisionPlan, _registry_bytes, _wipe
from .windows_owner_registry import _NativeRegistryPathApi, _valid_fingerprint

_U32, _I32, _PTR = ct.c_uint32, ct.c_int32, ct.c_void_p
_ROOT_NAME = r"[0-9a-f]{64}\.owner-review"
_SECRET_NAME = r"[0-9a-f]{64}\.dpapi"
_REGISTRY_NAME = r"[0-9a-f]{64}\.owner-registry\.json"
_DIRECTORY = 0x10
_REPARSE = 0x400
_BUFFER = 4096


class _SecurityAttributes(ct.Structure):
    _fields_ = [("length", _U32), ("descriptor", _PTR), ("inherit", _I32)]


class _FileRenameInfo(ct.Structure):
    # FileRenameInfo: BOOLEAN ReplaceIfExists at offset 0, zero padding;
    # HANDLE RootDirectory and length-delimited WCHAR filename.
    _fields_ = [("replace", ct.c_uint8), ("root", _PTR), ("name_length", _U32),
                ("name", ct.c_uint16 * 1)]


class _DirectoryHeader(ct.Structure):
    # FILE_ID_BOTH_DIR_INFO prefix preceding the variable WCHAR FileName.
    _fields_ = [
        ("next", _U32), ("index", _U32), ("creation", ct.c_int64),
        ("access", ct.c_int64), ("write", ct.c_int64), ("change", ct.c_int64),
        ("end", ct.c_int64), ("allocation", ct.c_int64), ("attrs", _U32),
        ("name_length", _U32), ("ea", _U32), ("short_length", ct.c_int8),
        ("short_name", ct.c_uint16 * 12), ("file_id", ct.c_int64),
    ]


class _StreamHeader(ct.Structure):
    _fields_ = [
        ("next", _U32), ("name_length", _U32), ("size", ct.c_int64),
        ("allocation", ct.c_int64),
    ]


def _check_layout() -> None:
    if (
        ct.sizeof(_PTR) != 8 or ct.sizeof(_SecurityAttributes) != 24
        or (_SecurityAttributes.descriptor.offset, _SecurityAttributes.inherit.offset) != (8, 16)
        or ct.sizeof(_FileRenameInfo) != 24
        or (_FileRenameInfo.root.offset, _FileRenameInfo.name_length.offset,
            _FileRenameInfo.name.offset) != (8, 16, 20)
        or ct.sizeof(_DirectoryHeader) != 104 or _DirectoryHeader.name_length.offset != 60
        or _DirectoryHeader.file_id.offset != 96
        or ct.sizeof(_StreamHeader) != 24
    ):
        raise _denied()


def _owner_sid(sid: str) -> None:
    if not _sid(sid) or sid in _TRUSTED_OS | {"S-1-5-19", "S-1-5-20"}:
        raise _denied()


def _root_path(path: str) -> None:
    _expected_paths(path)
    if not re.fullmatch(_ROOT_NAME, PureWindowsPath(path).name):
        raise _denied()


def _leaf_path(path: str, *, stage: bool) -> None:
    _expected_paths(path)
    _root_path(str(PureWindowsPath(path).parent))
    if not re.fullmatch(
        _REGISTRY_NAME + r"\.pending" if stage else _SECRET_NAME,
        PureWindowsPath(path).name,
    ):
        raise _denied()


def _valid_handle(handle: object) -> bool:
    return _uint(handle, _MAX_UINT64, minimum=1) and handle != _INVALID_HANDLE


def _name_at(data: bytes, offset: int, prefix: int, length: int, following: int) -> str:
    limit = offset + following if following else len(data)
    if (
        not 0 < length <= 510 or length % 2
        or (following and (following % 8 or following < prefix + length))
        or limit > len(data) or offset + prefix + length > limit
    ):
        raise _denied()
    result = data[offset + prefix:offset + prefix + length].decode("utf-16-le", "strict")
    if "\0" in result:
        raise _denied()
    return result


def _directory_records(data: bytes) -> tuple[str, ...]:
    """Bounded root-only directory sample; reject unknown/reparse/non-leaf names."""
    if type(data) is not bytes or len(data) != _BUFFER:
        raise _denied()
    prefix = ct.sizeof(_DirectoryHeader)
    names: list[str] = []
    offset = 0
    while True:
        if offset + prefix > len(data) or len(names) >= 4:
            raise _denied()
        row = _DirectoryHeader.from_buffer_copy(data, offset)
        name = _name_at(data, offset, prefix, row.name_length, row.next)
        if row.attrs & _REPARSE or name in names:
            raise _denied()
        if name in (".", ".."):
            if not row.attrs & _DIRECTORY:
                raise _denied()
        elif row.attrs & _DIRECTORY or not re.fullmatch(
            _SECRET_NAME + "|" + _REGISTRY_NAME + r"(?:\.pending)?", name
        ):
            raise _denied()
        names.append(name)
        if not row.next:
            return tuple(names)
        offset += row.next


def _unnamed_stream(data: bytes, size: int) -> None:
    if type(data) is not bytes or len(data) != _BUFFER:
        raise _denied()
    row = _StreamHeader.from_buffer_copy(data)
    name = _name_at(data, 0, ct.sizeof(_StreamHeader), row.name_length, row.next)
    if row.next or name != "::$DATA" or row.size != size:
        raise _denied()


class _CreationApi(_PathApi, Protocol):
    def require_absent(self, path: str) -> None: ...
    def create_directory(self, path: str, sid: str) -> None: ...
    def open_created_root(self, path: str) -> int: ...
    def observe_private(self, handle: int, path: str, directory: bool) -> PathEvidence: ...
    def create_leaf(self, path: str, sid: str, *, stage: bool) -> int: ...
    def write_flush(self, handle: int, data: bytes | bytearray, maximum: int) -> None: ...
    def read_leaf(self, handle: int, maximum: int) -> bytearray: ...
    def members(self, root_handle: int) -> tuple[str, ...]: ...
    def rename_registry(
        self, handle: int, root: int, leaf: str, *, root_path: str,
    ) -> None: ...


@dataclass(frozen=True, slots=True)
class _RenameDenial:
    """Private sanitized native failure only; no raw path or exception."""

    code: int | None
    category: str


def _rename_denial(code: object) -> _RenameDenial:
    if not _uint(code, _MAX_UINT32):
        return _RenameDenial(None, "unknown")
    categories = {
        5: "access_denied", 32: "sharing_violation", 87: "invalid_parameter",
        183: "already_exists",
    }
    return _RenameDenial(code, categories.get(code, "unknown"))


class _NativeRenameFailure(ValueError):
    def __init__(self, denial: _RenameDenial) -> None:
        super().__init__(_DENIAL)
        self.denial = denial


class _NativeCreationPathApi(_NativeRegistryPathApi):
    """Unwired Win32 API surface, no deletion/replacement/ACL repair APIs."""

    def __init__(self) -> None:
        _check_layout()
        super().__init__()
        kernel = ct.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        advapi = ct.WinDLL("advapi32.dll", use_last_error=True, winmode=0x800)
        self._convert_descriptor = _bind(
            advapi, "ConvertStringSecurityDescriptorToSecurityDescriptorW", _I32,
            ct.c_wchar_p, _U32, ct.POINTER(_PTR), ct.POINTER(_U32),
        )
        self._create_directory = _bind(
            kernel, "CreateDirectoryW", _I32, ct.c_wchar_p, _PTR,
        )
        self._attributes = _bind(kernel, "GetFileAttributesW", _U32, ct.c_wchar_p)
        self._write_file = _bind(
            kernel, "WriteFile", _I32, _PTR, _PTR, _U32, ct.POINTER(_U32), _PTR,
        )
        self._flush_file = _bind(kernel, "FlushFileBuffers", _I32, _PTR)
        self._set_info = _bind(
            kernel, "SetFileInformationByHandle", _I32, _PTR, _U32, _PTR, _U32,
        )
        self._last_rename_denial: _RenameDenial | None = None

    @contextmanager
    def _private_attributes(self, sid: str) -> Iterator[_SecurityAttributes]:
        _owner_sid(sid)
        descriptor, size = _PTR(), _U32()
        try:
            if (
                not self._convert_descriptor(
                    f"O:{sid}D:P(A;;FA;;;{sid})", 1, ct.byref(descriptor), ct.byref(size)
                )
                or not descriptor.value or not 20 <= size.value <= _MAX_DESCRIPTOR
                or not self._valid_sd(descriptor) or self._sd_length(descriptor) != size.value
            ):
                raise _denied()
            control, revision = ct.c_uint16(), _U32()
            if (
                not self._sd_control(descriptor, ct.byref(control), ct.byref(revision))
                or revision.value != 1 or control.value & 0x9004 != 0x9004
            ):
                raise _denied()
            yield _SecurityAttributes(ct.sizeof(_SecurityAttributes), descriptor.value, 0)
        finally:
            if descriptor.value and self._local_free(descriptor):
                raise _denied()

    def open(self, path: str, directory: bool) -> int:
        if not directory:
            raise _denied()
        # Existing parent chain metadata only, no WRITE/DELETE sharing.
        handle = self._create("\\\\?\\" + path, 0x20080, 1, None, 3, 0x02200000, None)
        if not _valid_handle(handle):
            raise _denied()
        return handle

    def require_absent(self, path: str) -> None:
        _expected_paths(path)
        ct.set_last_error(0)
        result = self._attributes("\\\\?\\" + path)
        if result != 0xFFFFFFFF or ct.get_last_error() != 2:  # ERROR_FILE_NOT_FOUND only
            raise _denied()

    def create_directory(self, path: str, sid: str) -> None:
        _root_path(path)
        with self._private_attributes(sid) as attrs:
            if not self._create_directory("\\\\?\\" + path, ct.byref(attrs)):
                raise _denied()

    def open_created_root(self, path: str) -> int:
        _root_path(path)
        # List directory, traverse, READ_CONTROL/ATTRIBUTES only. Allow the
        # kernel's destination directory write open for FileRenameInfo, not a
        # write-capable retained handle. Still never share DELETE; this is the
        # new owner-only root, not an existing parent or either file handle.
        handle = self._create("\\\\?\\" + path, 0x200A1, 3, None, 3, 0x02200000, None)
        if not _valid_handle(handle):
            raise _denied()
        return handle

    def observe_private(self, handle: int, path: str, directory: bool) -> PathEvidence:
        return self.observe(handle, path, directory, require_protected=True)

    def create_leaf(self, path: str, sid: str, *, stage: bool) -> int:
        if type(stage) is not bool:
            raise _denied()
        _leaf_path(path, stage=stage)
        handle = None
        try:
            with self._private_attributes(sid) as attrs:
                # Exclusive CREATE_NEW; retained stage handle alone has DELETE
                # for FileRenameInfo. Never DELETE_ON_CLOSE or replacement.
                access = 0xC0020080 | (0x10000 if stage else 0)
                handle = self._create(
                    "\\\\?\\" + path, access, 0, ct.byref(attrs), 1, 0x80200080, None,
                )
                if not _valid_handle(handle):
                    raise _denied()
            return handle
        except BaseException:
            if _valid_handle(handle):
                with suppress(BaseException):
                    self.close(handle)
            raise

    def write_flush(self, handle: int, data: bytes | bytearray, maximum: int) -> None:
        if (
            maximum not in (_MAX_CIPHER, _MAX_REGISTRY_BYTES)
            or type(data) not in (bytes, bytearray) or not 0 < len(data) <= maximum
        ):
            raise _denied()
        buffer = (ct.c_ubyte * len(data)).from_buffer_copy(data)
        written = _U32()
        try:
            if (not self._write_file(handle, buffer, len(buffer), ct.byref(written), None)
                or written.value != len(buffer) or not self._flush_file(handle)):
                raise _denied()
        finally:
            ct.memset(ct.addressof(buffer), 0, len(buffer))

    def read_leaf(self, handle: int, maximum: int) -> bytearray:
        position = ct.c_int64(-1)
        if not self._seek_file(handle, 0, ct.byref(position), 0) or position.value != 0:
            raise _denied()
        data = self._read_bounded_leaf(handle, maximum)
        try:
            # A sole ordinary unnamed stream: no ADS in a new secret/registry.
            buffer = (ct.c_uint64 * (_BUFFER // 8))()
            if not self._file_info(handle, 7, buffer, _BUFFER):
                raise _denied()
            _unnamed_stream(bytes(buffer), len(data))
            return data
        except BaseException:
            _wipe(data)
            raise

    def members(self, root_handle: int) -> tuple[str, ...]:
        names: list[str] = []
        # At most 2 real leaves plus . and ..; an additional entry fails
        # rather than expanding enumeration. Only this newly owned root.
        for index in range(5):
            buffer = (ct.c_uint64 * (_BUFFER // 8))()
            ct.set_last_error(0)
            if not self._file_info(root_handle, 11 if index == 0 else 10, buffer, _BUFFER):
                if ct.get_last_error() == 18:  # ERROR_NO_MORE_FILES
                    return tuple(x for x in names if x not in (".", ".."))
                raise _denied()
            batch = _directory_records(bytes(buffer))
            for name in batch:
                if name in names or len(names) >= 4:
                    raise _denied()
                names.append(name)
        raise _denied()

    def rename_registry(
        self, handle: int, root: int, leaf: str, *, root_path: str,
    ) -> None:
        # Unknown until this exact call returns success or false with a
        # captured last error. Never retain a stale failure from another call.
        self._last_rename_denial = _RenameDenial(None, "unknown")
        _check_layout()
        if (
            not _valid_handle(handle) or not _valid_handle(root) or handle == root
            or type(leaf) is not str or not re.fullmatch(_REGISTRY_NAME, leaf)
        ):
            raise _denied()
        # The caller held and rechecked the exact R/ancestors and the staged
        # file, including absent final target. Rebind its verified canonical
        # root to both actual held handle names here. A different path spelling,
        # volume target, source parent, suffix or stream is not a rename target.
        try:
            _root_path(root_path)
            source = root_path + "\\" + leaf + ".pending"
            destination = root_path + "\\" + leaf
            _leaf_path(source, stage=True)
            _expected_paths(destination)
            if (
                str(PureWindowsPath(source).parent) != root_path
                or str(PureWindowsPath(destination).parent) != root_path
                or len(destination.encode("utf-16-le")) // 2 > 259
            ):
                raise _denied()
            root_dos = self._canonical(root, 0)
            native_root = self._native_volume_target(root_path[:3]) + "\\" + root_path[3:]
            if (
                root_dos != "\\\\?\\" + root_path
                or self._canonical(root, 2) != native_root
                or self._canonical(handle, 0) != "\\\\?\\" + source
                or self._canonical(handle, 2) != native_root + "\\" + leaf + ".pending"
            ):
                raise _denied()
            # Ordinary fully-qualified drive pathname from verified actual R,
            # not extended DOS syntax, a CWD-relative leaf or a fallback.
            name = (root_dos[4:] + "\\" + leaf).encode("utf-16-le")
        except Exception:
            raise _denied() from None
        offset = _FileRenameInfo.name.offset
        # The lower native structure bound includes sizeof, not only the
        # WCHAR member offset. Keep the whole passed buffer aligned and zeroed,
        # with room for a NUL but do not count it in FileNameLength.
        size = (ct.sizeof(_FileRenameInfo) + len(name) + 2 + 7) & ~7
        storage = (ct.c_uint64 * (size // 8))()
        header = _FileRenameInfo.from_buffer(storage)
        header.replace = 0
        header.root = 0
        header.name_length = len(name)
        ct.memmove(ct.addressof(storage) + offset, name, len(name))
        # FileRenameInfo=3, no ReplaceIfExists, RootDirectory NULL and exact
        # same-R absolute drive path. Both held handles survive; no alternative
        # or retry if this one publication call fails.
        try:
            ct.set_last_error(0)
            if not self._set_info(handle, 3, storage, size):
                # Capture immediately, before any other native call/cleanup.
                code = ct.get_last_error()
                self._last_rename_denial = _rename_denial(code)
                raise _NativeRenameFailure(self._last_rename_denial)
        except _NativeRenameFailure:
            raise
        except Exception:
            self._last_rename_denial = _RenameDenial(None, "unknown")
            raise _NativeRenameFailure(self._last_rename_denial) from None
        # If interrupted by BaseException, the private fact remains unknown
        # and the held transaction poisons/preserves. No fallback or retry.
        self._last_rename_denial = None


@dataclass(frozen=True, slots=True)
class _CreatedLeaf:
    handle: int
    row: PathEvidence
    maximum: int
    size: int | None = None
    digest: str | None = None


class _NativeHeldCreationParent:
    """Private create-only transaction custody, injected in synthetic tests."""

    def __init__(
        self, parent: str, sid: str, api: _CreationApi,
        verify: Callable[[bytearray, str], bool],
    ) -> None:
        _owner_sid(sid)
        _expected_paths(parent)
        self._parent_path, self._sid, self._api, self._verify = parent, sid, api, verify
        self._owned: list[int] = []
        self._closed = self._poisoned = False
        self._root_attempted = self._commit_attempted = self._committed = False
        self._plan: _ProvisionPlan | None = None
        self._root_handle: int | None = None
        self._root_row: PathEvidence | None = None
        self._secret: _CreatedLeaf | None = None
        self._stage: _CreatedLeaf | None = None
        self._verified_fp: str | None = None
        self._registry_raw: bytes | None = None
        self._parents = _HeldPathLease(parent, api, directory_leaf=True)
        try:
            self._parent_rows()
        except BaseException:
            with suppress(BaseException):
                self.close()
            raise

    @contextmanager
    def _operation(self) -> Iterator[None]:
        if self._closed or self._poisoned:
            raise _denied()
        try:
            yield
        except BaseException:
            self._poisoned = True
            raise

    def _parent_rows(self) -> tuple[PathEvidence, ...]:
        # The held chain ends at the existing P, not at a credential leaf.
        # New root and created leaves still have exact owner-only DACLs via
        # _row; no ACL edits to P or any ancestor.
        return self._parents._require_creation_parent_for_sid(self._sid)

    def _bind_plan(self, plan: _ProvisionPlan) -> None:
        if (
            type(plan) is not _ProvisionPlan or plan != _plan(plan.scope)
            or plan.scope.existing_parent != self._parent_path
            or plan.scope.owner_sid != self._sid
            or (self._plan is not None and plan != self._plan)
        ):
            raise _denied()
        self._plan = plan

    def _adopt(self, handle: int) -> None:
        if (
            not _valid_handle(handle)
            or handle in self._owned or handle in self._parents._handles
        ):
            raise _denied()
        self._owned.append(handle)

    def _row(
        self, handle: int, path: str, directory: bool, previous: tuple[PathEvidence, ...],
    ) -> PathEvidence:
        row = self._api.observe_private(handle, path, directory)
        _check_row(row, path, directory=directory, previous=previous)
        # Actual protected bit checked by native observe_private. Exact new
        # owner-only ACL, not merely absence of known dangerous foreign ACEs.
        if row.owner_sid != self._sid or row.dacl != (AceEvidence(0, 0, 0x001F01FF, self._sid),):
            raise _denied()
        return row

    def _metadata(self, plan: _ProvisionPlan) -> tuple[PathEvidence, ...]:
        self._bind_plan(plan)
        rows = self._parent_rows()
        if self._root_handle is None or self._root_row is None:
            raise _denied()
        root = self._row(self._root_handle, plan.owner_root, True, rows)
        if root != self._root_row:
            raise _denied()
        rows += (root,)
        expected = set()
        for record, name in (
            (self._secret, plan.secret_leaf),
            (self._stage, plan.registry_leaf if self._committed else plan.staging_leaf),
        ):
            if record is not None:
                path = plan.owner_root + "\\" + name
                row = self._row(record.handle, path, False, rows)
                if row != record.row:
                    raise _denied()
                rows += (row,)
                expected.add(name)
        observed = self._api.members(self._root_handle)
        if (
            type(observed) is not tuple or len(observed) != len(expected)
            or set(observed) != expected
        ):
            raise _denied()
        return rows

    def _read(self, record: _CreatedLeaf) -> bytearray:
        data = self._api.read_leaf(record.handle, record.maximum)
        try:
            if (
                type(data) is not bytearray or not 0 < len(data) <= record.maximum
                or (record.size is not None and len(data) != record.size)
                or (record.digest is not None
                    and hashlib.sha256(data).hexdigest() != record.digest)
            ):
                raise _denied()
            return data
        except BaseException:
            _wipe(data)
            raise

    def _current(self, plan: _ProvisionPlan) -> None:
        self._metadata(plan)
        for record in (self._secret, self._stage):
            if record is not None and record.digest is not None:
                data = self._read(record)
                _wipe(data)
        self._metadata(plan)

    def _fresh(self, plan: _ProvisionPlan) -> None:
        self._bind_plan(plan)
        if self._root_attempted:
            raise _denied()
        self._parent_rows()
        _no_result(self._api.require_absent(plan.owner_root))
        self._parent_rows()

    def require_fresh(self, plan: _ProvisionPlan) -> None:
        with self._operation():
            self._fresh(plan)

    def create_root(self, plan: _ProvisionPlan) -> None:
        with self._operation():
            self._fresh(plan)
            self._root_attempted = True
            _no_result(self._api.create_directory(plan.owner_root, self._sid))
            handle = self._api.open_created_root(plan.owner_root)
            self._adopt(handle)
            self._root_handle = handle
            self._root_row = self._row(handle, plan.owner_root, True, self._parent_rows())
            self._metadata(plan)

    def require_root(self, plan: _ProvisionPlan) -> None:
        with self._operation():
            self._current(plan)

    def _create_file(
        self, plan: _ProvisionPlan, data: bytes | bytearray, *, stage: bool,
    ) -> None:
        maximum = _MAX_REGISTRY_BYTES if stage else _MAX_CIPHER
        if not 0 < len(data) <= maximum:
            raise _denied()
        rows = self._metadata(plan)
        path = plan.owner_root + "\\" + (plan.staging_leaf if stage else plan.secret_leaf)
        handle = self._api.create_leaf(path, self._sid, stage=stage)
        self._adopt(handle)
        baseline = self._row(handle, path, False, rows)
        pending = _CreatedLeaf(handle, baseline, maximum)
        if stage:
            self._stage = pending
        else:
            self._secret = pending
        self._metadata(plan)
        # No retry on a short write, failed flush or reread mismatch.
        size, digest = len(data), hashlib.sha256(data).hexdigest()
        _no_result(self._api.write_flush(handle, data, maximum))
        complete = replace(pending, size=size, digest=digest)
        if stage:
            self._stage = complete
        else:
            self._secret = complete
        self._current(plan)

    def create_secret(self, plan: _ProvisionPlan, encrypted: bytearray) -> None:
        with self._operation():
            if (
                self._secret is not None or self._stage is not None
                or type(encrypted) is not bytearray
            ):
                raise _denied()
            self._create_file(plan, encrypted, stage=False)

    def verify_secret(self, plan: _ProvisionPlan, fingerprint: str) -> bool:
        with self._operation():
            if (
                self._secret is None or self._secret.digest is None
                or not _valid_fingerprint(fingerprint)
                or (self._verified_fp is not None and self._verified_fp != fingerprint)
            ):
                raise _denied()
            self._current(plan)
            cipher = self._read(self._secret)
            try:
                if self._verify(cipher, fingerprint) is not True:
                    raise _denied()
            finally:
                _wipe(cipher)
            self._current(plan)
            self._verified_fp = fingerprint
            return True

    def stage_registry(self, plan: _ProvisionPlan, raw: bytes) -> None:
        with self._operation():
            self._bind_plan(plan)
            if (
                self._stage is not None or self._verified_fp is None or type(raw) is not bytes
                or not hmac.compare_digest(raw, _registry_bytes(plan, self._verified_fp))
            ):
                raise _denied()
            self._current(plan)
            self._create_file(plan, raw, stage=True)
            self._registry_raw = raw

    def _require_registry(self, plan: _ProvisionPlan, raw: bytes, *, final: bool) -> None:
        if (
            self._stage is None or self._registry_raw is None
            or self._committed is not final or type(raw) is not bytes
            or not hmac.compare_digest(raw, self._registry_raw)
        ):
            raise _denied()
        self._current(plan)
        # Compare exact immutable authoritative metadata bytes, not merely a
        # matching length or the caller-supplied digest.
        actual = self._read(self._stage)
        try:
            if not hmac.compare_digest(actual, raw):
                raise _denied()
        finally:
            _wipe(actual)
        self._metadata(plan)

    def require_staged(self, plan: _ProvisionPlan, raw: bytes) -> None:
        with self._operation():
            self._require_registry(plan, raw, final=False)

    def commit_registry(self, plan: _ProvisionPlan) -> None:
        with self._operation():
            if (
                self._commit_attempted or self._stage is None or self._root_handle is None
                or self._root_row is None or self._registry_raw is None
            ):
                raise _denied()
            self._require_registry(plan, self._registry_raw, final=False)
            final = plan.owner_root + "\\" + plan.registry_leaf
            _no_result(self._api.require_absent(final))
            self._current(plan)
            # One no-replace rename, through the retained source file handle.
            # Interrupt/failed reply may mean committed, never retry/delete.
            self._commit_attempted = True
            _no_result(self._api.rename_registry(
                self._stage.handle, self._root_handle, plan.registry_leaf,
                root_path=self._root_row.canonical_path,
            ))
            self._committed = True
            self._stage = replace(self._stage, row=replace(self._stage.row, canonical_path=final))
            self._require_registry(plan, self._registry_raw, final=True)

    def require_final(self, plan: _ProvisionPlan, raw: bytes) -> None:
        with self._operation():
            self._require_registry(plan, raw, final=True)

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        failed = False
        interrupted: BaseException | None = None
        for handle in reversed(self._owned):
            try:
                _no_result(self._api.close(handle))
            except Exception:
                failed = True
            except BaseException as error:
                if interrupted is None:
                    interrupted = error
        self._owned.clear()
        try:
            self._parents.close()
        except Exception:
            failed = True
        except BaseException as error:
            if interrupted is None:
                interrupted = error
        if interrupted is not None:
            raise interrupted
        if failed:
            raise _denied()

    def __enter__(self) -> _NativeHeldCreationParent:
        if self._closed or self._poisoned:
            raise _denied()
        return self

    def __exit__(self, *_exc: object) -> None:
        self.close()


def _open_native_creation_parent(parent: str, sid: str) -> _NativeHeldCreationParent:
    """Internal future injection only; no public provisioner invokes this."""
    _expected_paths(parent)
    _owner_sid(sid)
    return _NativeHeldCreationParent(
        parent, sid, _NativeCreationPathApi(), verify_owner_dpapi_fingerprint,
    )
