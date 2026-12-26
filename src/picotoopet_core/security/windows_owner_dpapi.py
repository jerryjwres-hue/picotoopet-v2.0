"""Inactive local owner DPAPI verifier, ciphertext protector and held reader.

Matches the existing C# owner credential codec's UTF-8 entropy and UI-forbidden
DPAPI operation; successful decryption does NOT attest that a blob was created
with CurrentUser rather than LOCAL_MACHINE scope, nor bind an instance by
itself. A trusted, separately reviewed provisioner must create the exact
CurrentUser blob and bind instance, credential, fingerprint and owner SID.
No registry, existing credential, DB, pairing or transport caller is wired.
The verifier returns only a boolean; the unwired protector returns bounded
ciphertext only. Neither returns plaintext token bytes.
"""
from __future__ import annotations

import ctypes as ct
import hashlib
import hmac
import re
import sys
from collections.abc import Callable
from typing import Protocol

from .windows_console_session_capture import _bind
from .windows_held_path_capture import _FileStandard, _HeldPathLease, _NativePathApi, _PathApi
from .windows_local_console import _TRUSTED_OS, PathEvidence, _denied, _expected_paths, _sid

_ENTROPY = b"PicotooPet.OwnerReview.Credential.v1"
_FILE_DOMAIN = b"PicotooPet.WindowsOwnerReview.File.v1\0"
_MAX_CIPHER = 16 * 1024
_MIN_PLAIN = 43
_MAX_PLAIN = 256
_TOKEN_BYTES = frozenset(b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_")
_U32 = ct.c_uint32
_PTR = ct.c_void_p


def _fingerprint_valid(value: object) -> bool:
    return type(value) is str and re.fullmatch(r"[0-9a-f]{64}", value) is not None


def _cipher_valid(value: object) -> bool:
    return type(value) in (bytes, bytearray) and 0 < len(value) <= _MAX_CIPHER


def owner_secret_leaf_name(instance_id: str, credential_id: str) -> str:
    """Exact case-sensitive ASCII identity pair, not a caller-supplied filename."""
    if not all(
        type(value) is str and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,79}", value)
        for value in (instance_id, credential_id)
    ):
        raise _denied()
    material = _FILE_DOMAIN + instance_id.encode("ascii") + b"\0" + credential_id.encode("ascii")
    return hashlib.sha256(material).hexdigest() + ".dpapi"


def _matches_plaintext(view: memoryview, expected_fingerprint: str) -> bool:
    """Internal ephemeral bounded view only; do not materialize secret strings."""
    if not _fingerprint_valid(expected_fingerprint):
        return False
    try:
        octets = view.cast("B")
        if (not _MIN_PLAIN <= len(octets) <= _MAX_PLAIN
            or any(value not in _TOKEN_BYTES for value in octets)):
            return False
        return hmac.compare_digest(hashlib.sha256(octets).hexdigest(), expected_fingerprint)
    except (TypeError, ValueError, BufferError):
        return False


class _DataBlob(ct.Structure):
    _fields_ = [("length", _U32), ("data", _PTR)]


class _DpapiCodec:
    """Verify via CurrentUser-compatible DPAPI decoding only, never provision."""

    def __init__(self) -> None:
        if sys.platform != "win32" or ct.sizeof(_PTR) != 8 or ct.sizeof(_DataBlob) != 16:
            raise _denied()
        crypt = ct.WinDLL("crypt32.dll", use_last_error=True, winmode=0x800)
        kernel = ct.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        self._unprotect = _bind(
            crypt, "CryptUnprotectData", ct.c_int32,
            ct.POINTER(_DataBlob), _PTR, ct.POINTER(_DataBlob), _PTR, _PTR, _U32,
            ct.POINTER(_DataBlob),
        )
        self._local_free = _bind(kernel, "LocalFree", _PTR, _PTR)

    def verify(self, ciphertext: bytes | bytearray, expected_fingerprint: str) -> bool:
        if not _cipher_valid(ciphertext) or not _fingerprint_valid(expected_fingerprint):
            return False
        data = (ct.c_ubyte * len(ciphertext)).from_buffer_copy(ciphertext)
        entropy = (ct.c_ubyte * len(_ENTROPY)).from_buffer_copy(_ENTROPY)
        data_blob = _DataBlob(len(data), ct.addressof(data))
        entropy_blob = _DataBlob(len(entropy), ct.addressof(entropy))
        output = _DataBlob()
        matched = False
        try:
            # ppszDataDescr omitted, no reserved/prompt, CRYPTPROTECT_UI_FORBIDDEN.
            success = self._unprotect(
                ct.byref(data_blob), None, ct.byref(entropy_blob), None, None, 1, ct.byref(output),
            )
            if success and output.data and _MIN_PLAIN <= output.length <= _MAX_PLAIN:
                plaintext = (ct.c_ubyte * output.length).from_address(output.data)
                matched = _matches_plaintext(memoryview(plaintext), expected_fingerprint)
        finally:
            try:
                ct.memset(ct.addressof(data), 0, len(data))
                ct.memset(ct.addressof(entropy), 0, len(entropy))
            finally:
                if output.data:
                    try:
                        # Normal plaintext is <=256. Even malformed native
                        # results receive bounded best-effort zeroing before free.
                        ct.memset(output.data, 0, min(output.length, _MAX_CIPHER))
                    finally:
                        if self._local_free(output.data):
                            matched = False
        return matched


def verify_owner_dpapi_fingerprint(
    ciphertext: bytes | bytearray, expected_fingerprint: str,
) -> bool:
    """Unwired boolean-only verifier; decryption alone is not an authority proof."""
    if not _cipher_valid(ciphertext) or not _fingerprint_valid(expected_fingerprint):
        return False
    try:
        return _DpapiCodec().verify(ciphertext, expected_fingerprint) is True
    except Exception:
        return False



def _protect_input_valid(plaintext: object) -> bool:
    return (
        type(plaintext) is bytearray
        and _MIN_PLAIN <= len(plaintext) <= _MAX_PLAIN
        and all(value in _TOKEN_BYTES for value in plaintext)
    )


_PROTECT_FAILURE = "OWNER_REVIEW_DPAPI_PROTECT_FAILED"


class _NativeDpapiProtector:
    """Inactive CurrentUser byte protection; separate from the read-only verifier.

    The caller retains and must wipe the original mutable token after checking
    the returned ciphertext. This codec never provisions a secret, user grant,
    path or instance. All copies created here are bounded and wiped.
    """

    def __init__(self) -> None:
        if sys.platform != "win32" or ct.sizeof(_PTR) != 8 or ct.sizeof(_DataBlob) != 16:
            raise ValueError(_PROTECT_FAILURE)
        crypt = ct.WinDLL("crypt32.dll", use_last_error=True, winmode=0x800)
        kernel = ct.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        self._protect = _bind(
            crypt, "CryptProtectData", ct.c_int32,
            ct.POINTER(_DataBlob), ct.c_wchar_p, ct.POINTER(_DataBlob), _PTR, _PTR, _U32,
            ct.POINTER(_DataBlob),
        )
        self._local_free = _bind(kernel, "LocalFree", _PTR, _PTR)

    def protect(self, plaintext: bytearray) -> bytearray:
        if not _protect_input_valid(plaintext):
            raise ValueError(_PROTECT_FAILURE)
        data = entropy = encrypted = None
        output = _DataBlob()
        try:
            try:
                # Mutable owned native copies only; do not create a Python
                # plaintext bytes/string or expose caller memory to DPAPI.
                entropy = (ct.c_ubyte * len(_ENTROPY)).from_buffer_copy(_ENTROPY)
                data = (ct.c_ubyte * len(plaintext)).from_buffer_copy(plaintext)
                data_blob = _DataBlob(len(data), ct.addressof(data))
                entropy_blob = _DataBlob(len(entropy), ct.addressof(entropy))
                # Exact existing C# entropy. NULL description/reserved/UI
                # prompt; CRYPTPROTECT_UI_FORBIDDEN=1, never LOCAL_MACHINE.
                success = self._protect(
                    ct.byref(data_blob), None, ct.byref(entropy_blob),
                    None, None, 1, ct.byref(output),
                )
                if not success or not output.data or not 0 < output.length <= _MAX_CIPHER:
                    raise ValueError(_PROTECT_FAILURE)
                native_cipher = (ct.c_ubyte * output.length).from_address(output.data)
                encrypted = bytearray(memoryview(native_cipher).cast("B"))
                # Do not permit an erroneous helper/native result to carry
                # the original plaintext. Future same-held verify remains required.
                if plaintext in encrypted:
                    raise ValueError(_PROTECT_FAILURE)
            finally:
                # Nested finally ensures cleanup attempts even if a previous
                # wipe throws, including interruption during the native call.
                try:
                    if data is not None:
                        ct.memset(ct.addressof(data), 0, len(data))
                finally:
                    try:
                        if entropy is not None:
                            ct.memset(ct.addressof(entropy), 0, len(entropy))
                    finally:
                        if output.data:
                            try:
                                # Invalid native output is never copied. For
                                # malformed lengths wipe only the known bound.
                                ct.memset(output.data, 0, min(output.length, _MAX_CIPHER))
                            finally:
                                if self._local_free(output.data):
                                    raise ValueError(_PROTECT_FAILURE)
        except BaseException:
            if encrypted is not None and encrypted:
                ct.memset(
                    (ct.c_ubyte * len(encrypted)).from_buffer(encrypted), 0, len(encrypted),
                )
            raise
        if encrypted is None:
            raise ValueError(_PROTECT_FAILURE)
        return encrypted


def protect_owner_dpapi_current_user(plaintext: bytearray) -> bytearray:
    """Unwired CurrentUser primitive; ciphertext only, never generates a token.

    A future trusted foreground provisioner must independently establish the
    actual owner SID/instance and hold the creation namespace, and wipe its
    original plaintext. This helper does not authenticate or grant anything.
    """
    if not _protect_input_valid(plaintext):
        raise ValueError(_PROTECT_FAILURE)
    try:
        return _NativeDpapiProtector().protect(plaintext)
    except Exception:
        raise ValueError(_PROTECT_FAILURE) from None


class _SecretPathApi(_PathApi, Protocol):
    def read_cipher(self, handle: int) -> bytearray: ...


class _NativeSecretPathApi(_NativePathApi):
    """Same held ancestry/identity/ACL implementation, readable LEAF only."""

    def __init__(self) -> None:
        super().__init__()
        kernel = ct.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        self._read_file = _bind(
            kernel, "ReadFile", ct.c_int32, _PTR, _PTR, _U32, ct.POINTER(_U32), _PTR,
        )

    def open(self, path: str, directory: bool) -> int:
        if directory:
            return super().open(path, True)
        # One existing ordinary leaf, GENERIC_READ + READ_CONTROL + ATTRIBUTES,
        # FILE_SHARE_READ only (neither WRITE nor DELETE), nofollow. The base
        # lease observes canonical identity and ACL from this exact handle.
        handle = self._create("\\\\?\\" + path, 0x80020080, 1, None, 3, 0x00200000, None)
        if handle in (None, 0, ct.c_void_p(-1).value):
            raise _denied()
        return handle

    def _leaf_size(self, handle: int, maximum: int) -> int:
        info = _FileStandard()
        self._info(handle, 1, info)
        if (info.directory != 0 or info.delete_pending != 0 or info.links != 1
            or not 0 < info.end_of_file <= maximum):
            raise _denied()
        return info.end_of_file

    def _read_bounded_leaf(self, handle: int, maximum: int) -> bytearray:
        # Two fixed private consumers: 16 KiB cipher or 64 KiB registry.
        if type(maximum) is not int or maximum not in (_MAX_CIPHER, 64 * 1024):
            raise _denied()
        expected = self._leaf_size(handle, maximum)
        # One bounded max+1 read from the SAME handle; no filename re-open.
        buffer = (ct.c_ubyte * (maximum + 1))()
        used = _U32()
        try:
            if (not self._read_file(handle, buffer, len(buffer), ct.byref(used), None)
                or used.value != expected or self._leaf_size(handle, maximum) != expected):
                raise _denied()
            return bytearray(memoryview(buffer).cast("B")[:used.value])
        finally:
            ct.memset(ct.addressof(buffer), 0, len(buffer))

    def read_cipher(self, handle: int) -> bytearray:
        return self._read_bounded_leaf(handle, _MAX_CIPHER)


def _require_secret_acl(rows: tuple[PathEvidence, ...], sid: str) -> None:
    # Base held-path policy already denies foreign mutation. At the secret leaf
    # AND its immediate protected parent, reject foreign allow ACEs including
    # read-only and inherited-only; ordinary higher ancestors may read/traverse.
    trusted = _TRUSTED_OS | {sid}
    for row in rows[-2:]:
        if row.owner_sid != sid or any(
            ace.ace_type == 0 and ace.sid not in trusted for ace in row.dacl or ()
        ):
            raise _denied()


def _verify_held_owner_secret(
    secret_root: str,
    instance_id: str,
    credential_id: str,
    owner_sid: str,
    expected_fingerprint: str,
    path_api: Callable[[], _SecretPathApi],
    verify: Callable[[bytearray, str], bool],
) -> bool:
    """Private injected contract. Supplied SID/profile are not themselves trust."""
    try:
        if (type(secret_root) is not str or not _sid(owner_sid)
            or not _fingerprint_valid(expected_fingerprint)):
            return False
        path = secret_root + "\\" + owner_secret_leaf_name(instance_id, credential_id)
        _expected_paths(path)
        api = path_api()
        with _HeldPathLease(path, api) as lease:
            _require_secret_acl(
                lease._require_acl_for_sid(owner_sid, owner_namespace=True), owner_sid,
            )
            # Private same-handle operation, never expose file data or raw
            # identity to a caller. Existing lease owns all opened handles.
            cipher = api.read_cipher(lease._handles[-1])
            try:
                if type(cipher) is not bytearray or not _cipher_valid(cipher):
                    return False
                _require_secret_acl(
                    lease._require_acl_for_sid(owner_sid, owner_namespace=True), owner_sid,
                )
                matched = verify(cipher, expected_fingerprint) is True
                # FILE_SHARE_READ protects ordinary data handles, not necessarily
                # WRITE_DAC/owner changes. Recheck the same held identity+ACL
                # after the potentially nontrivial DPAPI operation, before result.
                _require_secret_acl(
                    lease._require_acl_for_sid(owner_sid, owner_namespace=True), owner_sid,
                )
                return matched
            finally:
                if type(cipher) is bytearray and cipher:
                    length = min(len(cipher), _MAX_CIPHER + 1)
                    ct.memset((ct.c_ubyte * length).from_buffer(cipher), 0, length)
    except Exception:
        return False


def verify_held_windows_owner_secret(
    secret_root: str, instance_id: str, credential_id: str,
    owner_sid: str, expected_fingerprint: str,
) -> bool:
    """Inactive verifier for a future independently bound profile; never a grant."""
    return _verify_held_owner_secret(
        secret_root, instance_id, credential_id, owner_sid, expected_fingerprint,
        _NativeSecretPathApi, verify_owner_dpapi_fingerprint,
    )
