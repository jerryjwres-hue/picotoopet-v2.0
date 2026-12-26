"""Inactive Win32 held-path/ACL metadata collector, never database authority.

Exact named local NTFS ancestors and leaf only, READ_CONTROL + READ_ATTRIBUTES,
never file contents, permission changes, traversal/enumeration, token acquisition
or SQLite. Hold nofollow handles without DELETE sharing and reobserve metadata.
A separately reviewed, transaction-bound caller must bind actual console SID,
SQLite DB identity and WAL/SHM custody. This module does not activate any gate.
The retained observations are sampling, not a sandbox against same-SID/OS admins.
"""
from __future__ import annotations

import ctypes as ct
import re
import sys
from contextlib import suppress
from dataclasses import dataclass
from typing import Never, Protocol

from .windows_console_session_capture import _bind, _decode_sid
from .windows_local_console import (
    _CREATION_PARENT_READ_RIGHTS,
    _DANGEROUS_FILE_RIGHTS,
    _DENIAL,
    _KNOWN_FILE_RIGHTS,
    _MAX_FILE_ID,
    _MAX_UINT32,
    _MAX_UINT64,
    _TRUSTED_OS,
    AceEvidence,
    PathEvidence,
    _check_acl,
    _denied,
    _expected_paths,
    _sid,
    _uint,
)

_U32 = ct.c_uint32
_U16 = ct.c_uint16
_I32 = ct.c_int32
_PTR = ct.c_void_p
_MAX_DESCRIPTOR = 65536
_MAX_PATH_CHARS = 2048
_INVALID_HANDLE = ct.c_void_p(-1).value


def _check_ace(ace: AceEvidence) -> None:
    if (type(ace) is not AceEvidence or type(ace.ace_type) is not int
        or ace.ace_type not in (0, 1)
        or not _uint(ace.flags, 0x1F)
        or (ace.flags & 0x8 and not ace.flags & 0x3)
        or not _uint(ace.mask, _MAX_UINT32, minimum=1)
        or ace.mask & ~_KNOWN_FILE_RIGHTS or not _sid(ace.sid)):
        raise _denied()


def _decode_acl(raw: bytes, count: int, free_bytes: int) -> tuple[AceEvidence, ...]:
    """Exact ACL bytes in use, corroborated by native ACL_SIZE_INFORMATION."""
    if (type(raw) is not bytes or not 8 <= len(raw) <= _MAX_DESCRIPTOR
        or not _uint(count, 256, minimum=1)
        or not _uint(free_bytes, _MAX_DESCRIPTOR)
        or raw[0] not in (2, 4) or raw[1] != 0 or raw[6:8] != b"\0\0"
        or int.from_bytes(raw[2:4], "little") != len(raw) + free_bytes
        or int.from_bytes(raw[4:6], "little") != count):
        raise _denied()
    rows = []
    offset = 8
    for _ in range(count):
        if offset + 8 > len(raw):
            raise _denied()
        size = int.from_bytes(raw[offset + 2:offset + 4], "little")
        if not 20 <= size <= 76 or size % 4 or offset + size > len(raw):
            raise _denied()
        ace = AceEvidence(
            raw[offset], raw[offset + 1],
            int.from_bytes(raw[offset + 4:offset + 8], "little"),
            _decode_sid(raw[offset + 8:offset + size]),
        )
        _check_ace(ace)
        rows.append(ace)
        offset += size
    if offset != len(raw):
        raise _denied()
    return tuple(rows)


def _check_row(row: PathEvidence, path: str, *, directory: bool,
               previous: tuple[PathEvidence, ...]) -> None:
    if (type(row) is not PathEvidence or row.canonical_path != path
        or row.kind != ("directory" if directory else "file")
        or row.fixed_local is not True or row.filesystem != "NTFS"
        or not _uint(row.volume, _MAX_UINT64, minimum=1)
        or not _uint(row.file_id, _MAX_FILE_ID, minimum=1)
        or not _uint(row.links, _MAX_UINT32, minimum=1)
        or (not directory and row.links != 1)
        or row.reparse is not False
        or row.case_sensitive is not (False if directory else None)
        or row.held_without_delete_share is not True
        or not _sid(row.owner_sid)
        or type(row.dacl) is not tuple or not 0 < len(row.dacl) <= 256):
        raise _denied()
    if previous and (row.volume != previous[0].volume
                     or row.file_id in {parent.file_id for parent in previous}):
        raise _denied()
    for ace in row.dacl:
        _check_ace(ace)


@dataclass(frozen=True, slots=True)
class _AclDenial:
    """Private first-row bucket; never a SID, address, ACE, path or grant."""

    role: str
    category: str


def _acl_denial_bucket(
    row: PathEvidence, sid: str, role: str, *, owner_namespace: bool = False,
) -> _AclDenial:
    # For diagnostics only, after the unchanged actual policy denied a validated
    # row. In particular, create-only never means other rows would pass or that
    # such rights are safe. It neither authorizes nor changes any ACL predicate.
    protected = role != "ancestor"
    trusted = _TRUSTED_OS | {sid}
    if row.owner_sid not in ({sid} if protected else trusted):
        return _AclDenial(role, "owner_mismatch")
    if role == "creation_parent":
        if any(
            ace.ace_type == 0 and ace.sid not in trusted
            and ace.mask & ~_CREATION_PARENT_READ_RIGHTS
            for ace in row.dacl or ()
        ):
            return _AclDenial(role, "creation_parent_foreign_nonread")
        if not any(
            ace.ace_type == 0 and ace.sid == sid and not ace.flags & 0x8
            for ace in row.dacl or ()
        ):
            return _AclDenial(role, "creation_parent_owner_allow_missing")
        return _AclDenial(role, "unknown")
    foreign_danger = 0
    generic_create = False
    for ace in row.dacl or ():
        if (ace.ace_type == 0 and ace.sid not in trusted
            and (protected or not ace.flags & 0x8)):
            dangerous = ace.mask & _DANGEROUS_FILE_RIGHTS
            foreign_danger |= dangerous
            generic_create |= bool(dangerous & 0x6 and ace.mask & 0xF0000000)
    if foreign_danger:
        if not protected and not foreign_danger & ~0x6:
            # ALL effective foreign dangerous rights on this row are explicit
            # FILE_ADD_FILE / FILE_ADD_SUBDIRECTORY. Not GENERIC_WRITE/ALL.
            return _AclDenial(
                role, "dangerous_rights" if owner_namespace and generic_create
                else "ancestor_create_only",
            )
        if foreign_danger & 0xC0000:
            return _AclDenial(role, "dangerous_acl_owner_write")
        if foreign_danger & 0x10040:
            return _AclDenial(role, "dangerous_delete")
        return _AclDenial(role, "dangerous_rights")
    return _AclDenial(role, "unknown")


class _PathApi(Protocol):
    def open(self, path: str, directory: bool) -> int: ...
    def observe(self, handle: int, path: str, directory: bool) -> PathEvidence: ...
    def close(self, handle: int) -> None: ...


class _HeldPathLease:
    """Read-only metadata and custody, no proof of an actual console identity."""

    def __init__(
        self, database_path: str, api: _PathApi, *, directory_leaf: bool = False,
    ) -> None:
        if type(directory_leaf) is not bool:
            raise _denied()
        self._directory_leaf = directory_leaf
        self._expected = _expected_paths(database_path)
        self._api = api
        self._handles: list[int] = []
        self._closed = False
        self._acl_denial: _AclDenial | None = None
        try:
            rows: tuple[PathEvidence, ...] = ()
            for index, path in enumerate(self._expected):
                directory = self._directory_leaf or index < len(self._expected) - 1
                # Held ordinary ancestors preclude path rename/delete under
                # ordinary access. No claim against actively hostile same-user
                # reparse modification; never treat the initial sample as final.
                handle = api.open(path, directory)
                if not _uint(handle, _MAX_UINT64, minimum=1) or handle == _INVALID_HANDLE:
                    raise _denied()
                if handle in self._handles:
                    raise _denied()
                self._handles.append(handle)
                observed = api.observe(handle, path, directory)
                _check_row(observed, path, directory=directory, previous=rows)
                rows += (observed,)
            self._baseline = rows
            self.sample()
        except Exception:
            self._deny_and_close()
        except BaseException:
            with suppress(Exception):
                self.close()
            raise

    def sample(self) -> tuple[PathEvidence, ...]:
        if self._closed:
            raise _denied()
        try:
            rows: tuple[PathEvidence, ...] = ()
            for index, (handle, path) in enumerate(zip(self._handles, self._expected, strict=True)):
                directory = self._directory_leaf or index < len(self._expected) - 1
                row = self._api.observe(handle, path, directory)
                _check_row(row, path, directory=directory, previous=rows)
                rows += (row,)
            if rows != self._baseline:
                raise _denied()
            return rows
        except Exception:
            self._deny_and_close()
        except BaseException:
            with suppress(Exception):
                self.close()
            raise

    def _require_acl_for_sid(
        self, sid: str, *, owner_namespace: bool = False, creation_parent: bool = False,
    ) -> tuple[PathEvidence, ...]:
        """Policy comparison only; owner namespace opt-in is not authority."""
        if self._closed:
            raise _denied()
        try:
            if (
                not _sid(sid) or type(owner_namespace) is not bool
                or type(creation_parent) is not bool
                or (creation_parent and (not owner_namespace or not self._directory_leaf))
            ):
                raise _denied()
            rows = self.sample()
            for index, row in enumerate(rows):
                if creation_parent:
                    # This held chain ends at P, a directory containing the
                    # *future* new root. The former penultimate row is truly a
                    # higher ancestor, not a secret file's direct parent.
                    role = "creation_parent" if index == len(rows) - 1 else "ancestor"
                else:
                    role = "leaf" if index == len(rows) - 1 else (
                        "parent" if index == len(rows) - 2 else "ancestor"
                    )
                try:
                    if owner_namespace:
                        _check_acl(
                            row, sid, protected=role != "ancestor", owner_namespace=True,
                            creation_parent=role == "creation_parent",
                        )
                    else:
                        _check_acl(row, sid, protected=role != "ancestor")
                except Exception as error:
                    self._acl_denial = _AclDenial(role, "unknown")
                    if type(error) is ValueError and str(error) == _DENIAL:
                        self._acl_denial = _acl_denial_bucket(
                            row, sid, role, owner_namespace=owner_namespace,
                        )
                    raise
            return rows
        except Exception:
            if self._acl_denial is None:
                self._acl_denial = _AclDenial("unknown", "unknown")
            self._deny_and_close()
        except BaseException:
            with suppress(Exception):
                self.close()
            raise

    def _require_creation_parent_for_sid(self, sid: str) -> tuple[PathEvidence, ...]:
        """Dedicated inactive creation custody, never credential-reader policy."""
        return self._require_acl_for_sid(sid, owner_namespace=True, creation_parent=True)

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        failed = False
        interrupted: BaseException | None = None
        for handle in reversed(self._handles):
            try:
                self._api.close(handle)
            except Exception:
                failed = True
            except BaseException as error:
                if interrupted is None:
                    interrupted = error
        self._handles.clear()
        if interrupted is not None:
            raise interrupted
        if failed:
            raise _denied()

    def _deny_and_close(self) -> Never:
        with suppress(Exception):
            self.close()
        raise _denied() from None

    def __enter__(self) -> _HeldPathLease:
        if self._closed:
            raise _denied()
        return self

    def __exit__(self, *_exc: object) -> None:
        self.close()


class _AttributeTag(ct.Structure):
    _fields_ = [("attributes", _U32), ("reparse_tag", _U32)]


class _FileStandard(ct.Structure):
    _fields_ = [
        ("allocation", ct.c_int64), ("end_of_file", ct.c_int64),
        ("links", _U32), ("delete_pending", ct.c_uint8), ("directory", ct.c_uint8),
    ]


class _FileId(ct.Structure):
    _fields_ = [("volume", ct.c_uint64), ("id_bytes", ct.c_uint8 * 16)]


class _AclSize(ct.Structure):
    _fields_ = [("ace_count", _U32), ("used", _U32), ("free", _U32)]


def _within(base: int, size: int, address: int, length: int) -> bool:
    return (type(base) is int and type(address) is int and type(length) is int
            and base > 0 and 0 < length <= size and base <= address <= base + size - length)


class _NativePathApi:
    """Lazy Windows x64 API bindings; metadata handles only."""

    def __init__(self) -> None:
        if (sys.platform != "win32" or sys.getwindowsversion().major != 10
            or ct.sizeof(_PTR) != 8 or ct.sizeof(ct.c_wchar) != 2
            or ct.sizeof(_FileId) != 24 or ct.sizeof(_FileStandard) != 24
            or ct.sizeof(_AclSize) != 12):
            raise _denied()
        kernel = ct.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        advapi = ct.WinDLL("advapi32.dll", use_last_error=True, winmode=0x800)
        wchar_buffer = ct.POINTER(ct.c_wchar)
        self._create = _bind(kernel, "CreateFileW", _PTR, ct.c_wchar_p, _U32,
                             _U32, _PTR, _U32, _U32, _PTR)
        self._close = _bind(kernel, "CloseHandle", _I32, _PTR)
        self._file_type = _bind(kernel, "GetFileType", _U32, _PTR)
        self._file_info = _bind(kernel, "GetFileInformationByHandleEx", _I32, _PTR,
                                _U32, _PTR, _U32)
        self._final_path = _bind(kernel, "GetFinalPathNameByHandleW", _U32, _PTR,
                                 wchar_buffer, _U32, _U32)
        self._drive_type = _bind(kernel, "GetDriveTypeW", _U32, ct.c_wchar_p)
        self._dos_device = _bind(kernel, "QueryDosDeviceW", _U32, ct.c_wchar_p,
                                 wchar_buffer, _U32)
        self._volume_info = _bind(kernel, "GetVolumeInformationByHandleW", _I32,
                                   _PTR, wchar_buffer, _U32, ct.POINTER(_U32),
                                   ct.POINTER(_U32), ct.POINTER(_U32), wchar_buffer, _U32)
        self._get_security = _bind(advapi, "GetSecurityInfo", _U32, _PTR, _U32, _U32,
                                    ct.POINTER(_PTR), ct.POINTER(_PTR), ct.POINTER(_PTR),
                                    ct.POINTER(_PTR), ct.POINTER(_PTR))
        self._valid_sd = _bind(advapi, "IsValidSecurityDescriptor", _I32, _PTR)
        self._sd_length = _bind(advapi, "GetSecurityDescriptorLength", _U32, _PTR)
        self._sd_control = _bind(advapi, "GetSecurityDescriptorControl", _I32,
                                  _PTR, ct.POINTER(_U16), ct.POINTER(_U32))
        self._valid_sid = _bind(advapi, "IsValidSid", _I32, _PTR)
        self._sid_length = _bind(advapi, "GetLengthSid", _U32, _PTR)
        self._valid_acl = _bind(advapi, "IsValidAcl", _I32, _PTR)
        self._acl_info = _bind(advapi, "GetAclInformation", _I32, _PTR, _PTR,
                               _U32, _U32)
        self._local_free = _bind(kernel, "LocalFree", _PTR, _PTR)

    def open(self, path: str, directory: bool) -> int:
        # READ_CONTROL (0x20000) + FILE_READ_ATTRIBUTES (0x80) only.
        # OPEN_EXISTING, SHARE_READ|SHARE_WRITE (no DELETE), nofollow final
        # component, BACKUP_SEMANTICS only to open directory handles.
        flags = 0x00200000 | (0x02000000 if directory else 0)
        handle = self._create("\\\\?\\" + path, 0x00020080, 3, None, 3, flags, None)
        if handle in (None, 0, _INVALID_HANDLE):
            raise _denied()
        return handle

    def close(self, handle: int) -> None:
        if not self._close(handle):
            raise _denied()

    def _info(self, handle, info_class: int, target) -> None:
        if not self._file_info(handle, info_class, ct.byref(target), ct.sizeof(target)):
            raise _denied()

    def _canonical(self, handle, flags: int) -> str:
        buffer = ct.create_unicode_buffer(_MAX_PATH_CHARS)
        length = self._final_path(handle, buffer, len(buffer), flags)
        if not 0 < length < len(buffer):
            raise _denied()
        return buffer.value

    def _native_volume_target(self, root: str) -> str:
        if self._drive_type(root) != 3:  # DRIVE_FIXED
            raise _denied()
        buffer = ct.create_unicode_buffer(_MAX_PATH_CHARS)
        length = self._dos_device(root[:2], buffer, len(buffer))
        if not 0 < length < len(buffer):
            raise _denied()
        targets = [item for item in buffer[:length].split("\x00") if item]
        if len(targets) != 1 or not re.fullmatch(r"\\Device\\HarddiskVolume[0-9]+", targets[0]):
            raise _denied()
        return targets[0]

    def _filesystem(self, handle) -> str:
        fs = ct.create_unicode_buffer(32)
        flags = _U32()
        if not self._volume_info(handle, None, 0, None, None, ct.byref(flags), fs, len(fs)):
            raise _denied()
        if fs.value != "NTFS" or not flags.value & 0x8:  # FILE_PERSISTENT_ACLS
            raise _denied()
        return fs.value

    def _security(
        self, handle, *, require_protected: bool = False,
    ) -> tuple[str, tuple[AceEvidence, ...]]:
        descriptor, owner, dacl = _PTR(), _PTR(), _PTR()
        # SE_FILE_OBJECT + OWNER_SECURITY_INFORMATION|DACL_SECURITY_INFORMATION.
        status = self._get_security(handle, 1, 5, ct.byref(owner), None,
                                     ct.byref(dacl), None, ct.byref(descriptor))
        if not descriptor.value:
            raise _denied()
        try:
            if status != 0 or not owner.value or not dacl.value or not self._valid_sd(descriptor):
                raise _denied()
            length = self._sd_length(descriptor)
            control, revision = _U16(), _U32()
            if (not 20 <= length <= _MAX_DESCRIPTOR
                or not self._sd_control(descriptor, ct.byref(control), ct.byref(revision))
                or revision.value != 1 or control.value & 0x8004 != 0x8004
                or (require_protected and not control.value & 0x1000)):
                raise _denied()
            base = descriptor.value
            if not _within(base, length, owner.value, 8):
                raise _denied()
            header = ct.string_at(owner.value, 8)
            sid_size = 8 + 4 * header[1]
            if (not 12 <= sid_size <= 68 or not _within(base, length, owner.value, sid_size)
                or not self._valid_sid(owner) or self._sid_length(owner) != sid_size):
                raise _denied()
            owner_sid = _decode_sid(ct.string_at(owner.value, sid_size))
            if not _within(base, length, dacl.value, 8):
                raise _denied()
            header = ct.string_at(dacl.value, 8)
            acl_size = int.from_bytes(header[2:4], "little")
            sizes = _AclSize()
            if (not 8 <= acl_size <= _MAX_DESCRIPTOR
                or not _within(base, length, dacl.value, acl_size)
                or not self._valid_acl(dacl)
                or not self._acl_info(dacl, ct.byref(sizes), ct.sizeof(sizes), 2)
                or not 8 <= sizes.used <= acl_size
                or sizes.used + sizes.free != acl_size
                or not 0 < sizes.ace_count <= 256):
                raise _denied()
            return owner_sid, _decode_acl(
                ct.string_at(dacl.value, sizes.used), sizes.ace_count, sizes.free,
            )
        finally:
            if self._local_free(descriptor):
                raise _denied()

    def observe(self, handle: int, path: str, directory: bool, *,
                require_protected: bool = False) -> PathEvidence:
        if self._file_type(handle) != 1:  # FILE_TYPE_DISK
            raise _denied()
        attributes, standard, identity = _AttributeTag(), _FileStandard(), _FileId()
        self._info(handle, 9, attributes)  # FileAttributeTagInfo
        self._info(handle, 1, standard)  # FileStandardInfo
        self._info(handle, 18, identity)  # FileIdInfo
        if (attributes.attributes & 0x400 or bool(attributes.attributes & 0x10) != directory
            or standard.directory != int(directory) or standard.delete_pending != 0
            or standard.links == 0 or (not directory and standard.links != 1)):
            raise _denied()
        case_sensitive = None
        if directory:
            case_flags = _U32()
            self._info(handle, 23, case_flags)  # FileCaseSensitiveInfo
            if case_flags.value != 0:
                raise _denied()
            case_sensitive = False
        target = self._native_volume_target(path[:3])
        # Actual normalized DOS and NT names must both bind the exact path;
        # aliases, SUBST drives, unexpected mount points and casing are not repaired.
        if (self._canonical(handle, 0) != "\\\\?\\" + path
            or self._canonical(handle, 2) != target + "\\" + path[3:]):
            raise _denied()
        filesystem = self._filesystem(handle)
        owner_sid, dacl = (self._security(handle, require_protected=True)
                           if require_protected else self._security(handle))
        return PathEvidence(
            path, "directory" if directory else "file", True, filesystem,
            identity.volume, int.from_bytes(bytes(identity.id_bytes), "little"),
            standard.links, False, case_sensitive, True, owner_sid, dacl,
        )


def open_held_windows_path_metadata(database_path: str) -> _HeldPathLease:
    """Metadata custody only. Never opens SQLite or grants operator permission."""
    try:
        # Syntax validated before any native call or library load.
        _expected_paths(database_path)
        return _HeldPathLease(database_path, _NativePathApi())
    except Exception:
        raise _denied() from None
