"""Inactive Windows child adapter: consume only two transferred handles.

No opening named pipes, duplicating handles or finding processes here.
The future measured parent passes exact connected, overlapped client ends
into its own retained strict-Job child after WAIT and before private G.
Native APIs below have NOT been executed locally; hosted fixture is required.
"""

from __future__ import annotations

import ctypes as ct
from ctypes import wintypes as w
import math
import os
import sys
import threading
import time
from dataclasses import dataclass

from picotoopet_core.production.private_terminal_app import _deny
from picotoopet_core.production.private_terminal_pair_io import (
    _BoundedInheritedPair,
    _parse_permit,
)

_READ_MASK = 0x120089
_WRITE_MASK = 0x120196
_ERROR_IO_PENDING = 997
_ERROR_OPERATION_ABORTED = 995
_WAIT_OBJECT_0 = 0
_STATUS_PENDING = 0x103
_SYNC_MODE_BITS = 0x30
_MAX_TRANSFER = 4100
# Unknown native pending state is deliberately retained until strict Job
# teardown. Never reuse/free OVERLAPPED, event, storage or handle prematurely.
_QUARANTINE: list[object] = []
_ACTIVE_NATIVE: dict[int, object] = {}


def _require_clean_native_state():
    if _ACTIVE_NATIVE or _QUARANTINE:
        _deny()


def _wait_ms(clock, deadline):
    now = clock()
    if (
        type(now) not in (int, float)
        or type(deadline) not in (int, float)
        or not math.isfinite(now)
        or not math.isfinite(deadline)
    ):
        _deny()
    remaining = (deadline - now) * 1000
    if not math.isfinite(remaining) or remaining < 1:
        _deny()
    return min(int(remaining), 0xFFFFFFFE)


class _Overlapped(ct.Structure):
    _fields_ = [
        ("Internal", ct.c_size_t),
        ("InternalHigh", ct.c_size_t),
        ("Offset", w.DWORD),
        ("OffsetHigh", w.DWORD),
        ("hEvent", w.HANDLE),
    ]


class _ObjectBasic(ct.Structure):
    _fields_ = [
        ("Attributes", w.ULONG),
        ("GrantedAccess", w.ULONG),
        ("HandleCount", w.ULONG),
        ("PointerCount", w.ULONG),
        ("Reserved", w.ULONG * 10),
    ]


class _IoStatus(ct.Structure):
    # IO_STATUS_BLOCK first member is pointer-sized union Status/Pointer.
    _fields_ = [("StatusOrPointer", ct.c_void_p), ("Information", ct.c_size_t)]


@dataclass(slots=True)
class _Pending:
    handle: int
    event: int
    overlap: _Overlapped
    buffer: object
    transferred: object


class _Api:
    """Exact Win32/NT signatures; no calls until the hosted post-G opener."""

    def __init__(self):
        if sys.platform != "win32" or ct.sizeof(ct.c_void_p) != 8:
            _deny()
        kernel = ct.WinDLL("kernel32", use_last_error=True)
        nt = ct.WinDLL("ntdll", use_last_error=True)

        def bind(lib, name, result, *args):
            f = getattr(lib, name)
            f.restype = result
            f.argtypes = list(args)
            return f

        D = w.DWORD
        P = ct.POINTER(D)
        H = w.HANDLE
        B = w.BOOL
        V = ct.c_void_p
        O = ct.POINTER(_Overlapped)
        self.std = bind(kernel, "GetStdHandle", H, D)
        self.file_type = bind(kernel, "GetFileType", D, H)
        self.handle_info = bind(kernel, "GetHandleInformation", B, H, P)
        self.pipe_info = bind(kernel, "GetNamedPipeInfo", B, H, P, P, P, P)
        self.pipe_state = bind(kernel, "GetNamedPipeHandleStateW", B, H, P, P, P, P, V, D)
        self.pipe_server = bind(kernel, "GetNamedPipeServerProcessId", B, H, P)
        self.query_object = bind(nt, "NtQueryObject", w.LONG, H, ct.c_int, V, D, P)
        self.query_file = bind(
            nt, "NtQueryInformationFile", w.LONG, H, ct.POINTER(_IoStatus), V, D, ct.c_int
        )
        self.event = bind(kernel, "CreateEventW", H, V, B, B, w.LPCWSTR)
        self.read = bind(kernel, "ReadFile", B, H, V, D, P, O)
        self.write = bind(kernel, "WriteFile", B, H, V, D, P, O)
        self.wait = bind(kernel, "WaitForSingleObject", D, H, D)
        self.result = bind(kernel, "GetOverlappedResult", B, H, O, P, B)
        self.cancel = bind(kernel, "CancelIoEx", B, H, O)
        self.peek = bind(kernel, "PeekNamedPipe", B, H, V, D, P, P, P)
        self.close = bind(kernel, "CloseHandle", B, H)


class _NativePipeOps:
    def __init__(self, api, read, write, parent_pid):
        self._api = api
        self._read = read
        self._write = write
        self._parent = parent_pid
        self._guard = threading.Lock()
        self._active = None
        self._closed = False
        self._unknown = False
        self._validate(read, _READ_MASK)
        self._validate(write, _WRITE_MASK)

    def _validate(self, handle, mask):
        api = self._api
        flags = w.DWORD()
        pipe_flags = w.DWORD()
        maximum_instances = w.DWORD()
        current_instances = w.DWORD()
        mode = w.DWORD()
        pid = w.DWORD()
        basic = _ObjectBasic()
        length = w.DWORD()
        # Noninherit and not protect-from-close; client end byte-mode with
        # PIPE_REJECT_REMOTE_CLIENTS (8), exactly one max/current instance.
        # Server PID is queried from the actual handle, never its name.
        if (
            api.file_type(handle) != 3
            or not api.handle_info(handle, ct.byref(flags))
            or flags.value != 0
            or not api.pipe_info(
                handle, ct.byref(pipe_flags), None, None, ct.byref(maximum_instances)
            )
            or pipe_flags.value != 8
            or maximum_instances.value != 1
            or not api.pipe_state(
                handle, ct.byref(mode), ct.byref(current_instances), None, None, None, 0
            )
            or mode.value != 0
            or current_instances.value != 1
            or not api.pipe_server(handle, ct.byref(pid))
            or pid.value != self._parent
            or api.query_object(handle, 0, ct.byref(basic), ct.sizeof(basic), ct.byref(length)) != 0
            or length.value != ct.sizeof(basic)
            or basic.GrantedAccess != mask
        ):
            _deny()
        # FILE_MODE_INFORMATION (16): reject synchronous handles. On a
        # pending/uncertain metadata operation retain the status/storage too.
        io = _IoStatus()
        file_mode = w.DWORD()
        _ACTIVE_NATIVE[id(io)] = (self, io, file_mode)
        try:
            status = api.query_file(
                handle, ct.byref(io), ct.byref(file_mode), ct.sizeof(file_mode), 16
            )
        except BaseException:
            _QUARANTINE.append((self, io, file_mode))
            self._unknown = True
            _deny()
        if status == _STATUS_PENDING:
            _QUARANTINE.append((self, io, file_mode))
            self._unknown = True
            _deny()
        _ACTIVE_NATIVE.pop(id(io))
        if (
            status != 0
            or io.Information != ct.sizeof(file_mode)
            or file_mode.value & _SYNC_MODE_BITS
        ):
            _deny()

    def _quarantine(self):
        self._unknown = True
        self._closed = True
        _QUARANTINE.append(self)

    def _finish(self, pending):
        with self._guard:
            if self._active is not pending or self._closed:
                self._quarantine()
                _deny()
            if not self._api.close(pending.event):
                self._quarantine()
                _deny()
            self._active = None
            _ACTIVE_NATIVE.pop(id(pending))

    def _cancel_or_quarantine(self, pending):
        # Cancellation isn't completion. Only a private event signal and
        # completed result (including confirmed operation-aborted) allows
        # release; otherwise strict Job teardown owns cleanup.
        try:
            self._api.cancel(pending.handle, ct.byref(pending.overlap))
            completed = self._api.wait(pending.event, 0) == _WAIT_OBJECT_0
            if completed:
                ok = self._api.result(
                    pending.handle, ct.byref(pending.overlap), ct.byref(pending.transferred), False
                )
                completed = bool(ok) or ct.get_last_error() == _ERROR_OPERATION_ABORTED
            if completed:
                self._finish(pending)
                return
        except BaseException:
            pass
        with self._guard:
            self._quarantine()

    def _transfer(self, handle, data, count, deadline):
        if not 0 < count <= _MAX_TRANSFER:
            _deny()
        api = self._api
        pending = None
        with self._guard:
            if self._closed or self._active is not None:
                _deny()
            _wait_ms(time.monotonic, deadline)
            event = api.event(None, True, False, None)
            if not event:
                _deny()
            try:
                overlap = _Overlapped(hEvent=event)
                buffer = (ct.c_ubyte * count)()
                if data is not None:
                    ct.memmove(buffer, data, count)
                pending = _Pending(handle, event, overlap, buffer, w.DWORD())
                self._active = pending
                _ACTIVE_NATIVE[id(pending)] = (self, pending)
            except BaseException:
                # No native transfer issued yet; event close must still be known.
                try:
                    if not api.close(event):
                        _deny()
                except BaseException:
                    _QUARANTINE.append((self, event))
                    self._quarantine()
                _deny()
            try:
                operation = api.read if data is None else api.write
                ok = operation(
                    handle, buffer, count, ct.byref(pending.transferred), ct.byref(overlap)
                )
                error = 0 if ok else ct.get_last_error()
            except BaseException:
                # Issue/completion could have happened despite interruption.
                self._quarantine()
                _deny()
        if not ok and error != _ERROR_IO_PENDING:
            # API definitively returned non-pending failure.
            self._finish(pending)
            _deny()
        try:
            if not ok and api.wait(event, _wait_ms(time.monotonic, deadline)) != _WAIT_OBJECT_0:
                _deny()
            if not api.result(handle, ct.byref(overlap), ct.byref(pending.transferred), False):
                _deny()
            n = pending.transferred.value
            if n > count:
                _deny()
        except BaseException:
            self._cancel_or_quarantine(pending)
            _deny()
        # Complete result only; no storage freed while native I/O pending.
        self._finish(pending)
        if time.monotonic() >= deadline:
            _deny()
        return bytes(buffer[:n]) if data is None else n

    def read(self, count, deadline):
        return self._transfer(self._read, None, count, deadline)

    def write(self, data, deadline):
        return self._transfer(self._write, data, len(data), deadline)

    def peek(self, deadline):
        with self._guard:
            if self._closed or self._active is not None:
                _deny()
            _wait_ms(time.monotonic, deadline)
            count = w.DWORD()
            if not self._api.peek(self._read, None, 0, None, ct.byref(count), None):
                _deny()
            if time.monotonic() >= deadline:
                _deny()
            return count.value

    def abort(self):
        with self._guard:
            if self._closed:
                if self._unknown:
                    _deny()
                return
            self._closed = True
            pending = self._active
            if pending is not None:
                # May be racing with ReadFile/WriteFile. Retain object and
                # handles; only request cancellation, no close/retry.
                self._quarantine()
            else:
                failed = False
                for handle in (self._read, self._write):
                    try:
                        failed = not self._api.close(handle) or failed
                    except BaseException:
                        failed = True
                if failed:
                    self._quarantine()
                    _deny()
                return
        try:
            self._api.cancel(pending.handle, ct.byref(pending.overlap))
        except BaseException:
            pass
        _deny()


def _open_transferred_pair(permit: bytes, parent_pid: int):
    """Private hosted use only after G, exact pinned child and parent custody."""
    if parent_pid != os.getppid():
        _deny()
    api = _Api()
    std = tuple(int(api.std(n & 0xFFFFFFFF) or 0) for n in (-10, -11, -12))
    read, write, parent = _parse_permit(permit, std, parent_pid)
    # Never open by name, enumerate or duplicate handles in the child. The
    # parent owns strict Job teardown if any validation fails.
    ops = _NativePipeOps(api, read, write, parent)
    return _BoundedInheritedPair(ops)
