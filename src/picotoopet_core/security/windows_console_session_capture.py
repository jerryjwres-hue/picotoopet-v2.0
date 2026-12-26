"""Own-process Windows console session observations, not an authorization gate.

No database, filesystem, account lookup, impersonation operation, remote WTS
server, WTSQueryUserToken, credentials or privilege adjustment. Import is
portable; native libraries are loaded lazily from System32 on Windows x64.
A successful sample is still only a point-in-time session observation. The
inactive open_windows_local_console() in the policy module continues to deny.
"""
from __future__ import annotations

import ctypes as ct
import sys
from dataclasses import dataclass
from typing import Protocol

from .windows_local_console import (
    _MAX_UINT32,
    _MAX_UINT64,
    _TRUSTED_OS,
    ConsoleEvidence,
    _check_console,
    _denied,
    _sid,
    _uint,
)

_MAX_NATIVE_BUFFER = 65536
_MAX_CONSOLE_PIDS = 4096
_U16 = ct.c_uint16
_U32 = ct.c_uint32
_I32 = ct.c_int32
_I64 = ct.c_int64
_PTR = ct.c_void_p


@dataclass(frozen=True, slots=True, repr=False)
class _ProcessFacts:
    pid: int
    session: int
    active_session: int
    console_pids: tuple[int, ...]
    stdin_console: bool
    stdout_console: bool


@dataclass(frozen=True, slots=True, repr=False)
class _TokenFacts:
    sid: str
    session: int
    auth_id: int
    elevated: bool
    integrity_rid: int
    impersonating: bool


@dataclass(frozen=True, slots=True, repr=False)
class _LsaFacts:
    auth_id: int
    session: int
    logon_type: int
    sid: str
    account: tuple[str, str]


@dataclass(frozen=True, slots=True, repr=False)
class _WtsFacts:
    session: int
    state: int
    unlocked: bool
    protocol: int
    account: tuple[str, str]


class _SessionApi(Protocol):
    def process(self) -> _ProcessFacts: ...
    def token(self) -> _TokenFacts: ...
    def own_logon(self, auth_id: int) -> _LsaFacts: ...
    def own_wts(self, session_id: int) -> _WtsFacts: ...


def _check_process(process: _ProcessFacts) -> None:
    if (type(process) is not _ProcessFacts
        or not _uint(process.pid, _MAX_UINT32, minimum=1)
        or not _uint(process.session, _MAX_UINT32 - 1, minimum=1)
        or not _uint(process.active_session, _MAX_UINT32 - 1, minimum=1)
        or process.session != process.active_session
        or process.stdin_console is not True or process.stdout_console is not True
        or type(process.console_pids) is not tuple
        or not 0 < len(process.console_pids) <= _MAX_CONSOLE_PIDS
        or not all(_uint(pid, _MAX_UINT32, minimum=1) for pid in process.console_pids)
        or len(set(process.console_pids)) != len(process.console_pids)
        or process.pid not in process.console_pids):
        raise _denied()


def _collect_own_session(api: _SessionApi) -> ConsoleEvidence:
    try:
        process = api.process()
        _check_process(process)
        token = api.token()
        if (type(token) is not _TokenFacts
            or not _uint(token.session, _MAX_UINT32 - 1, minimum=1)
            or token.session != process.session
            or not _uint(token.auth_id, _MAX_UINT64, minimum=1)
            or not _sid(token.sid) or token.sid in _TRUSTED_OS | {"S-1-5-19", "S-1-5-20"}
            or token.elevated is not False or token.impersonating is not False
            or type(token.integrity_rid) is not int or token.integrity_rid != 0x2000):
            raise _denied()
        wts = api.own_wts(process.session)
        if (type(wts) is not _WtsFacts
            or not _uint(wts.session, _MAX_UINT32 - 1, minimum=1)
            or wts.session != process.session or type(wts.state) is not int or wts.state != 0
            or wts.unlocked is not True or type(wts.protocol) is not int or wts.protocol != 0):
            raise _denied()
        logon = api.own_logon(token.auth_id)
        if type(logon) is not _LsaFacts:
            raise _denied()
        evidence = ConsoleEvidence(
            process.pid, process.console_pids, process.session, token.session,
            process.active_session, wts.state, wts.unlocked, wts.protocol,
            process.stdin_console, process.stdout_console, token.sid, token.auth_id,
            logon.auth_id, logon.session, logon.logon_type, logon.sid,
            logon.account, wts.account, token.elevated, token.integrity_rid, token.impersonating,
        )
        _check_console(evidence)
        # One bounded final re-observation; no restart or retry. Still not
        # atomic and not a substitute for a future transaction-bound recheck.
        final_token = api.token()
        if type(final_token) is not _TokenFacts or final_token != token:
            raise _denied()
        final_wts = api.own_wts(process.session)
        if type(final_wts) is not _WtsFacts or final_wts != wts:
            raise _denied()
        final_process = api.process()
        _check_process(final_process)
        if final_process != process:
            raise _denied()
        return evidence
    except Exception:
        raise _denied() from None


def _decode_sid(raw: bytes) -> str:
    if (type(raw) is not bytes or not 12 <= len(raw) <= 68 or raw[0] != 1
        or not 1 <= raw[1] <= 15 or len(raw) != 8 + 4 * raw[1]):
        raise _denied()
    authority = int.from_bytes(raw[2:8], "big")
    sub = (int.from_bytes(raw[index:index + 4], "little") for index in range(8, len(raw), 4))
    return "S-1-" + str(authority) + "-" + "-".join(map(str, sub))


def _decode_name(raw: bytes, *, terminated: bool) -> str:
    if type(raw) is not bytes or not 2 <= len(raw) <= 514 or len(raw) % 2:
        raise _denied()
    try:
        name = raw.decode("utf-16-le", errors="strict")
    except UnicodeError:
        raise _denied() from None
    if terminated:
        if not name.endswith("\x00"):
            raise _denied()
        name = name[:-1]
    if not 0 < len(name) <= 256 or "\x00" in name:
        raise _denied()
    return name


class _Luid(ct.Structure):
    _fields_ = [("low", _U32), ("high", _I32)]

    def integer(self) -> int:
        return ((self.high & _MAX_UINT32) << 32) | self.low


class _SidAttributes(ct.Structure):
    _fields_ = [("sid", _PTR), ("attributes", _U32)]


class _TokenStatistics(ct.Structure):
    _fields_ = [
        ("token_id", _Luid), ("auth", _Luid), ("expiry", _I64),
        ("token_type", _U32), ("impersonation_level", _U32),
        ("charged", _U32), ("available", _U32), ("groups", _U32),
        ("privileges", _U32), ("modified_id", _Luid),
    ]


class _LsaString(ct.Structure):
    _fields_ = [("length", _U16), ("maximum_length", _U16), ("buffer", _PTR)]


class _LsaSessionPrefix(ct.Structure):
    _fields_ = [
        ("size", _U32), ("auth", _Luid), ("user", _LsaString),
        ("domain", _LsaString), ("auth_package", _LsaString),
        ("logon_type", _U32), ("session", _U32), ("sid", _PTR),
    ]


class _WtsLevel1Prefix(ct.Structure):
    _fields_ = [("session", _U32), ("state", _I32), ("flags", _I32)]


class _WtsLevelUnionPrefix(ct.Union):
    # Native level-1 structure contains aligned LARGE_INTEGER members later.
    _fields_ = [("level1", _WtsLevel1Prefix), ("_alignment", _I64)]


class _WtsInfoExPrefix(ct.Structure):
    _fields_ = [("level", _U32), ("data", _WtsLevelUnionPrefix)]


def _bind(dll, name, result, *args):
    function = getattr(dll, name)
    function.restype = result
    function.argtypes = list(args)
    return function


class _NativeSessionApi:
    """Windows x64 only. All OS-returned owned buffers and handles released."""

    def __init__(self) -> None:
        if (sys.platform != "win32" or sys.getwindowsversion().major != 10
            or ct.sizeof(_PTR) != 8 or ct.sizeof(ct.c_wchar) != 2
            or _WtsInfoExPrefix.data.offset != 8 or ct.sizeof(_TokenStatistics) != 56
            or _LsaSessionPrefix.sid.offset != 72):
            raise _denied()
        # LOAD_LIBRARY_SEARCH_SYSTEM32, never the working directory or PATH.
        kernel = ct.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        advapi = ct.WinDLL("advapi32.dll", use_last_error=True, winmode=0x800)
        wts = ct.WinDLL("wtsapi32.dll", use_last_error=True, winmode=0x800)
        secur = ct.WinDLL("secur32.dll", use_last_error=True, winmode=0x800)
        self._pid = _bind(kernel, "GetCurrentProcessId", _U32)
        self._session = _bind(kernel, "ProcessIdToSessionId", _I32, _U32, ct.POINTER(_U32))
        self._active = _bind(kernel, "WTSGetActiveConsoleSessionId", _U32)
        self._console_pids = _bind(kernel, "GetConsoleProcessList", _U32,
                                   ct.POINTER(_U32), _U32)
        self._mode = _bind(kernel, "GetConsoleMode", _I32, _PTR, ct.POINTER(_U32))
        self._process_handle = _bind(kernel, "GetCurrentProcess", _PTR)
        self._thread_handle = _bind(kernel, "GetCurrentThread", _PTR)
        self._close = _bind(kernel, "CloseHandle", _I32, _PTR)
        self._open_process_token = _bind(advapi, "OpenProcessToken", _I32, _PTR, _U32,
                                         ct.POINTER(_PTR))
        self._open_thread_token = _bind(advapi, "OpenThreadToken", _I32, _PTR, _U32, _I32,
                                        ct.POINTER(_PTR))
        self._token_info = _bind(advapi, "GetTokenInformation", _I32, _PTR, _U32,
                                 _PTR, _U32, ct.POINTER(_U32))
        self._valid_sid = _bind(advapi, "IsValidSid", _I32, _PTR)
        self._sid_length = _bind(advapi, "GetLengthSid", _U32, _PTR)
        self._wts_query = _bind(wts, "WTSQuerySessionInformationW", _I32, _PTR, _U32,
                                _U32, ct.POINTER(_PTR), ct.POINTER(_U32))
        self._wts_free = _bind(wts, "WTSFreeMemory", None, _PTR)
        self._lsa_query = _bind(secur, "LsaGetLogonSessionData", _I32,
                                ct.POINTER(_Luid), ct.POINTER(_PTR))
        self._lsa_free = _bind(secur, "LsaFreeReturnBuffer", _I32, _PTR)

    def _console_stream(self, stream) -> bool:
        import msvcrt

        if stream is None or not stream.isatty():
            return False
        handle = msvcrt.get_osfhandle(stream.fileno())
        mode = _U32()
        return handle not in (0, -1, -2) and bool(self._mode(handle, ct.byref(mode)))

    def process(self) -> _ProcessFacts:
        pid = self._pid()
        session = _U32()
        if not self._session(pid, ct.byref(session)):
            raise _denied()
        active = self._active()
        stdin = self._console_stream(sys.stdin)
        stdout = self._console_stream(sys.stdout)
        if not stdin or not stdout or not 0 < session.value < _MAX_UINT32:
            raise _denied()
        if active != session.value:
            raise _denied()
        pids = (_U32 * _MAX_CONSOLE_PIDS)()
        count = self._console_pids(pids, len(pids))
        if not 0 < count <= len(pids):
            raise _denied()
        return _ProcessFacts(pid, session.value, active, tuple(pids[:count]), stdin, stdout)

    def _require_unimpersonated(self) -> None:
        handle = _PTR()
        ct.set_last_error(0)
        success = self._open_thread_token(self._thread_handle(), 0x8, True, ct.byref(handle))
        error = ct.get_last_error()
        if handle.value:
            if not self._close(handle):
                raise _denied()
            raise _denied()
        # ERROR_NO_TOKEN only; any denied/unknown result is not proof.
        if success or error != 1008:
            raise _denied()

    def _read_token(self, handle, info_class: int):
        size = _U32()
        ct.set_last_error(0)
        if (self._token_info(handle, info_class, None, 0, ct.byref(size))
            or ct.get_last_error() != 122 or not 0 < size.value <= 16384):
            raise _denied()
        buffer = ct.create_string_buffer(size.value)
        used = _U32()
        if (not self._token_info(handle, info_class, buffer, len(buffer), ct.byref(used))
            or not 0 < used.value <= len(buffer)):
            raise _denied()
        return buffer, used.value

    def _token_scalar(self, handle, info_class: int) -> int:
        buffer, used = self._read_token(handle, info_class)
        if used != ct.sizeof(_U32):
            raise _denied()
        return _U32.from_buffer_copy(buffer).value

    def _token_sid(self, handle, info_class: int) -> str:
        buffer, used = self._read_token(handle, info_class)
        if used < ct.sizeof(_SidAttributes):
            raise _denied()
        sid = _SidAttributes.from_buffer_copy(buffer).sid
        start = ct.addressof(buffer)
        if sid is None or sid < start or sid + 8 > start + used:
            raise _denied()
        prefix = ct.string_at(sid, 8)
        size = 8 + 4 * prefix[1]
        if not 12 <= size <= 68 or sid + size > start + used:
            raise _denied()
        return _decode_sid(ct.string_at(sid, size))

    def _statistics(self, handle) -> _TokenStatistics:
        buffer, size = self._read_token(handle, 10)  # TokenStatistics
        if size != ct.sizeof(_TokenStatistics):
            raise _denied()
        stats = _TokenStatistics.from_buffer_copy(buffer)
        if stats.token_type != 1:  # TokenPrimary
            raise _denied()
        return stats

    def token(self) -> _TokenFacts:
        self._require_unimpersonated()
        handle = _PTR()
        # TOKEN_QUERY only, never AdjustTokenPrivileges or a remote token.
        ok = self._open_process_token(self._process_handle(), 0x8, ct.byref(handle))
        if not handle.value:
            raise _denied()
        try:
            if not ok:
                raise _denied()
            stats = self._statistics(handle)
            user = self._token_sid(handle, 1)  # TokenUser
            session = self._token_scalar(handle, 12)  # TokenSessionId
            elevation = self._token_scalar(handle, 20)  # TokenElevation
            integrity = self._token_sid(handle, 25).split("-")  # TokenIntegrityLevel
            if elevation not in (0, 1) or len(integrity) != 4 or integrity[:3] != ["S", "1", "16"]:
                raise _denied()
            after = self._statistics(handle)
            if (stats.token_id.integer() != after.token_id.integer()
                or stats.auth.integer() != after.auth.integer()
                or stats.modified_id.integer() != after.modified_id.integer()):
                raise _denied()
            self._require_unimpersonated()
            return _TokenFacts(user, session, stats.auth.integer(), bool(elevation),
                               int(integrity[3]), False)
        finally:
            if not self._close(handle):
                raise _denied()

    def _lsa_name(self, data: _LsaString) -> str:
        if (not data.buffer or not 0 < data.length <= 512 or data.length % 2
            or not data.length <= data.maximum_length <= 514
            or data.maximum_length % 2):
            raise _denied()
        return _decode_name(ct.string_at(data.buffer, data.length), terminated=False)

    def own_logon(self, auth_id: int) -> _LsaFacts:
        if not _uint(auth_id, _MAX_UINT64, minimum=1):
            raise _denied()
        luid = _Luid(auth_id & _MAX_UINT32, ct.c_int32(auth_id >> 32).value)
        pointer = _PTR()
        result = self._lsa_query(ct.byref(luid), ct.byref(pointer))
        if not pointer.value:
            raise _denied()
        try:
            if result != 0:
                raise _denied()
            size = _U32.from_address(pointer.value).value
            if not ct.sizeof(_LsaSessionPrefix) <= size <= _MAX_NATIVE_BUFFER:
                raise _denied()
            value = _LsaSessionPrefix.from_address(pointer.value)
            if value.auth.integer() != auth_id or not value.sid or not self._valid_sid(value.sid):
                raise _denied()
            sid_size = self._sid_length(value.sid)
            if not 12 <= sid_size <= 68:
                raise _denied()
            return _LsaFacts(
                value.auth.integer(), value.session, value.logon_type,
                _decode_sid(ct.string_at(value.sid, sid_size)),
                (self._lsa_name(value.domain), self._lsa_name(value.user)),
            )
        finally:
            if self._lsa_free(pointer) != 0:
                raise _denied()

    def _wts_bytes(self, info_class: int) -> bytes:
        pointer = _PTR()
        size = _U32()
        # WTS_CURRENT_SERVER_HANDLE + WTS_CURRENT_SESSION: no remote/other SID query.
        ok = self._wts_query(None, _MAX_UINT32, info_class, ct.byref(pointer), ct.byref(size))
        if not pointer.value:
            raise _denied()
        try:
            if not ok or not 0 < size.value <= _MAX_NATIVE_BUFFER:
                raise _denied()
            return ct.string_at(pointer.value, size.value)
        finally:
            self._wts_free(pointer)

    def own_wts(self, session_id: int) -> _WtsFacts:
        data = self._wts_bytes(25)  # WTSSessionInfoEx
        if len(data) < ct.sizeof(_WtsInfoExPrefix):
            raise _denied()
        info = _WtsInfoExPrefix.from_buffer_copy(data)
        row = info.data.level1
        if (info.level != 1 or row.session != session_id
            or row.state != 0 or row.flags != 1):
            raise _denied()
        proto = self._wts_bytes(16)  # WTSClientProtocolType
        if len(proto) != 2 or int.from_bytes(proto, "little") != 0:
            raise _denied()
        return _WtsFacts(row.session, row.state, True, 0,
                         (_decode_name(self._wts_bytes(7), terminated=True),
                          _decode_name(self._wts_bytes(5), terminated=True)))


def sample_own_windows_console_session() -> ConsoleEvidence:
    """Read-only own-session sample; all ambiguities give the same closed error."""
    try:
        # Reject the common background/redirected case before loading native APIs.
        if (sys.platform != "win32" or sys.stdin is None or sys.stdout is None
            or not sys.stdin.isatty() or not sys.stdout.isatty()):
            raise _denied()
        return _collect_own_session(_NativeSessionApi())
    except Exception:
        raise _denied() from None
