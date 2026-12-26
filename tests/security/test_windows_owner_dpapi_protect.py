"""Inactive native DPAPI protector: public synthetic mutable bytes, no OS call."""

from __future__ import annotations

import ctypes as ct
from types import SimpleNamespace
from unittest.mock import patch

import pytest

from picotoopet_core.security import windows_owner_dpapi as dpapi

# Invented public bytes; never a generated/provisioned credential.
DUMMY = b"A" * 43
ENC = b"synthetic-cipher-for-public-fixture"
ENTROPY = b"PicotooPet.OwnerReview.Credential.v1"


def test_exact_inactive_current_user_protector_exists():
    assert hasattr(dpapi, "_NativeDpapiProtector"), (
        "WINDOWS_OWNER_DPAPI_PROTECT_RED: inactive CurrentUser protector absent"
    )
    assert hasattr(dpapi, "protect_owner_dpapi_current_user")


@pytest.mark.parametrize("invalid", [
    DUMMY, DUMMY.decode(), bytearray(b"A" * 42), bytearray(b"A" * 257),
    bytearray(b"A" * 42 + b"\0"), bytearray(b"A" * 42 + b"\xff"),
    bytearray(b"A" * 42 + b" "),
])
def test_invalid_nonmutable_or_noncanonical_token_never_loads_native(invalid):
    with patch.object(dpapi, "_NativeDpapiProtector") as native:
        with pytest.raises(ValueError, match="OWNER_REVIEW_DPAPI_PROTECT"):
            dpapi.protect_owner_dpapi_current_user(invalid)
        native.assert_not_called()


def test_exact_native_binding_uses_system_dll_and_protect_not_unprotect(monkeypatch):
    libraries = []
    calls = []

    def fake_dll(name, **kwargs):
        libraries.append((name, kwargs))
        return name

    def bind(library, name, result, *args):
        calls.append((library, name, result, args))
        return object()

    monkeypatch.setattr(dpapi, "sys", SimpleNamespace(platform="win32"))
    monkeypatch.setattr(dpapi.ct, "WinDLL", fake_dll, raising=False)
    monkeypatch.setattr(dpapi, "_bind", bind)
    codec = dpapi._NativeDpapiProtector()
    assert codec is not None
    assert libraries == [("crypt32.dll", {"use_last_error": True, "winmode": 0x800}),
                         ("kernel32.dll", {"use_last_error": True, "winmode": 0x800})]
    assert calls == [
        ("crypt32.dll", "CryptProtectData", ct.c_int32,
         (ct.POINTER(dpapi._DataBlob), ct.c_wchar_p, ct.POINTER(dpapi._DataBlob),
          ct.c_void_p, ct.c_void_p, ct.c_uint32, ct.POINTER(dpapi._DataBlob))),
        ("kernel32.dll", "LocalFree", ct.c_void_p, (ct.c_void_p,)),
    ]


class FakeNative:
    """Synthetic ctypes output allocation only; never DPAPI or a system DLL."""

    def __init__(self, payload=ENC, *, native_success=True, fail_free=False, fault=False):
        self.payload = payload
        self.codec = dpapi._NativeDpapiProtector.__new__(dpapi._NativeDpapiProtector)
        self.native_success = native_success
        self.fail_free = fail_free
        self.fault = fault
        self.output = (ct.c_ubyte * len(payload)).from_buffer_copy(payload)
        self.input_pointer = None
        self.input_length = None
        self.entropy_pointer = None
        self.entropy_length = None
        self.observed = []
        self.freed = []
        self.codec._protect = self.protect
        self.codec._local_free = self.free

    def protect(self, plain_blob, description, entropy_blob, reserved, prompt, flags, result):
        clear = ct.cast(plain_blob, ct.POINTER(dpapi._DataBlob)).contents
        entropy = ct.cast(entropy_blob, ct.POINTER(dpapi._DataBlob)).contents
        self.input_pointer, self.input_length = clear.data, clear.length
        self.entropy_pointer, self.entropy_length = entropy.data, entropy.length
        self.observed.append((ct.string_at(clear.data, clear.length),
                              ct.string_at(entropy.data, entropy.length),
                              description, reserved, prompt, flags))
        out = ct.cast(result, ct.POINTER(dpapi._DataBlob)).contents
        out.length, out.data = len(self.payload), ct.addressof(self.output)
        if self.fault:
            raise KeyboardInterrupt("synthetic native interruption")
        return int(self.native_success)

    def free(self, pointer):
        # Observe real Python ctypes memory before helper releases its copies.
        self.freed.append((
            pointer,
            not any(ct.string_at(self.input_pointer, self.input_length)),
            not any(ct.string_at(self.entropy_pointer, self.entropy_length)),
            not any(self.output[:min(len(self.output), 16384)]),
        ))
        return pointer if self.fail_free else 0

    def assert_closed(self):
        assert self.observed == [(DUMMY, ENTROPY, None, None, None, 1)]
        assert self.freed == [(ct.addressof(self.output), True, True, True)]


def test_protect_returns_ciphertext_only_and_zeros_native_buffers_before_free():
    f = FakeNative()
    owned = bytearray(DUMMY)
    result = f.codec.protect(owned)
    assert type(result) is bytearray and result == ENC
    assert DUMMY not in result
    # The provisioner owns this original buffer and must wipe it after
    # checking the encrypted result; native copies are already destroyed.
    assert owned == DUMMY
    f.assert_closed()


@pytest.mark.parametrize(
    "kind", ["native_false", "oversize", "zero_length", "plaintext", "free_failure"],
)
def test_failed_or_invalid_native_output_never_returns_cipher_and_frees(kind):
    f = FakeNative(
        b"x" * 16385 if kind == "oversize" else b"" if kind == "zero_length" else
        b"plaintext:" + DUMMY if kind == "plaintext" else ENC,
        native_success=kind != "native_false",
        fail_free=kind == "free_failure",
    )
    with pytest.raises(ValueError, match="OWNER_REVIEW_DPAPI_PROTECT"):
        f.codec.protect(bytearray(DUMMY))
    f.assert_closed()


def test_interrupt_after_native_output_still_zeros_every_buffer_and_frees():
    f = FakeNative(fault=True)
    with pytest.raises(KeyboardInterrupt):
        f.codec.protect(bytearray(DUMMY))
    f.assert_closed()


def test_public_primitive_sanitizes_native_error_without_accepting_plaintext(monkeypatch):
    class Unavailable:
        def protect(self, _plain):
            raise OSError("private native detail")

    monkeypatch.setattr(dpapi, "_NativeDpapiProtector", Unavailable)
    with pytest.raises(ValueError, match="^OWNER_REVIEW_DPAPI_PROTECT_FAILED$") as failure:
        dpapi.protect_owner_dpapi_current_user(bytearray(DUMMY))
    assert "private native detail" not in str(failure.value)
