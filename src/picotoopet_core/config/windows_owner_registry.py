"""Inactive Windows registry read adapter for independently provisioned local Core.

A future verified foreground provisioner/transport must independently bind the
actual instance, owner SID, root, device and worker fingerprints, and the
DPAPI CurrentUser scope. Deterministic names, ordinary held files and a matching
DPAPI fingerprint alone are not an authorization or a sandbox. This module
never reads a live registry unless its future trusted adapter calls it, returns
only the existing fingerprint-only OwnerReviewRegistry model, and wires no
loader, public endpoint, secret provisioning, or terminal/production authority.
"""

from __future__ import annotations

import ctypes as ct
import hashlib
import hmac
import json
import re
import sys
from collections.abc import Callable
from datetime import UTC, datetime
from typing import Protocol

from picotoopet_core.security.owner_principal import (
    _ID_PATTERN,
    OwnerCredentialConfig,
    OwnerReviewRegistry,
)
from picotoopet_core.security.windows_console_session_capture import _bind
from picotoopet_core.security.windows_held_path_capture import _HeldPathLease, _PathApi
from picotoopet_core.security.windows_local_console import (
    _TRUSTED_OS,
    _denied,
    _expected_paths,
    _sid,
)
from picotoopet_core.security.windows_owner_dpapi import (
    _fingerprint_valid,
    _NativeSecretPathApi,
    _require_secret_acl,
    verify_held_windows_owner_secret,
)

from .owner_registry import _MAX_REGISTRY_BYTES

_SCHEMA = "picotoopet.windows-owner-review-registry/1"
_REGISTRY_DOMAIN = b"PicotooPet.WindowsOwnerReview.Registry.v1\0"
_MAX_WORKER_FINGERPRINTS = 128
_U32 = ct.c_uint32
_PTR = ct.c_void_p


def windows_owner_registry_leaf_name(instance_id: str) -> str:
    """Domain-separated, exact case-sensitive name; never a supplied file path."""
    if type(instance_id) is not str or not re.fullmatch(_ID_PATTERN, instance_id):
        raise _denied()
    return hashlib.sha256(
        _REGISTRY_DOMAIN + instance_id.encode("ascii")
    ).hexdigest() + ".owner-registry.json"


class _RegistryPathApi(_PathApi, Protocol):
    def read_registry(self, handle: int) -> bytearray: ...


class _NativeRegistryPathApi(_NativeSecretPathApi):
    """Same ordinary nofollow READ-only/no-write-or-delete-share leaf."""

    def __init__(self) -> None:
        super().__init__()
        kernel = ct.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        self._seek_file = _bind(
            kernel, "SetFilePointerEx", ct.c_int32, _PTR, ct.c_int64,
            ct.POINTER(ct.c_int64), _U32,
        )

    def read_registry(self, handle: int) -> bytearray:
        # Both samples use the identical retained handle; no path reopen.
        position = ct.c_int64(-1)
        if not self._seek_file(handle, 0, ct.byref(position), 0) or position.value != 0:
            raise _denied()
        return self._read_bounded_leaf(handle, _MAX_REGISTRY_BYTES)


def _valid_fingerprint(value: object) -> bool:
    return _fingerprint_valid(value) and value != "0" * 64


def _excluded_fingerprints(
    device_fingerprint: str, worker_fingerprints: tuple[str, ...],
) -> frozenset[str]:
    # Trusted future caller must explicitly supply all relevant exclusions;
    # no worker/device credentials are read here or accepted as an owner grant.
    if (
        not _valid_fingerprint(device_fingerprint)
        or type(worker_fingerprints) is not tuple
        or len(worker_fingerprints) > _MAX_WORKER_FINGERPRINTS
        or not all(_valid_fingerprint(value) for value in worker_fingerprints)
    ):
        raise _denied()
    values = frozenset((device_fingerprint, *worker_fingerprints))
    if len(values) != len(worker_fingerprints) + 1:
        raise _denied()
    return values


def _unique_pairs(pairs: list[tuple[str, object]]) -> dict[str, object]:
    value: dict[str, object] = {}
    for name, child in pairs:
        if name in value:
            raise _denied()
        value[name] = child
    return value


def _reject_number(_value: str) -> object:
    raise _denied()


def _parse_registry(raw: bytearray, instance_id: str) -> OwnerReviewRegistry:
    if type(raw) is not bytearray or not 0 < len(raw) <= _MAX_REGISTRY_BYTES:
        raise _denied()
    doc = json.loads(
        raw.decode("utf-8"), object_pairs_hook=_unique_pairs,
        parse_float=_reject_number, parse_constant=_reject_number,
    )
    if (
        type(doc) is not dict
        or set(doc) != {"schema_version", "instance_id", "registry"}
        or doc["schema_version"] != _SCHEMA
        or doc["instance_id"] != instance_id
    ):
        raise _denied()
    registry = doc["registry"]
    if (
        type(registry) is not dict
        or set(registry) != {"schema_version", "credentials"}
        or registry["schema_version"] != "owner_review_registry.v1"
        or type(registry["credentials"]) is not list
        or len(registry["credentials"]) > 32
    ):
        raise _denied()
    # All grant fields explicitly reviewed; no implicit enabled/permission,
    # revision or expiry defaults. The existing registry/credential models
    # still perform the actual scope, permission and identity validation.
    fields = set(OwnerCredentialConfig.model_fields)
    for row in registry["credentials"]:
        if (
            type(row) is not dict
            or set(row) != fields
            or type(row["enabled"]) is not bool
            or type(row["registry_revision"]) is not int
            or (row["expires_at"] is not None and type(row["expires_at"]) is not str)
            or (row["enabled"] and row["expires_at"] is None)
            or not _valid_fingerprint(row["token_sha256"])
        ):
            raise _denied()
    return OwnerReviewRegistry.model_validate_json(
        json.dumps(registry, separators=(",", ":"), allow_nan=False), strict=True,
    )


def _load_windows_owner_review_registry(
    owner_root: str,
    instance_id: str,
    owner_sid: str,
    device_fingerprint: str,
    worker_fingerprints: tuple[str, ...],
    path_api: Callable[[], _RegistryPathApi],
    verify: Callable[[str, str, str, str, str], bool],
    *,
    clock: Callable[[], datetime],
) -> OwnerReviewRegistry:
    """Internal synthetic seam. Callers cannot authenticate a SID/profile merely by naming it."""
    disabled = OwnerReviewRegistry()
    prior: datetime | None = None
    first: bytearray | None = None
    second: bytearray | None = None

    def current_time() -> datetime:
        nonlocal prior
        now = clock()
        if not isinstance(now, datetime) or now.tzinfo is None or now.utcoffset() is None:
            raise _denied()
        instant = now.astimezone(UTC)
        if prior is not None and instant < prior:
            raise _denied()
        prior = instant
        return instant

    try:
        if (
            type(owner_root) is not str
            or not _sid(owner_sid)
            or owner_sid in _TRUSTED_OS | {"S-1-5-19", "S-1-5-20"}
        ):
            return disabled
        excluded = _excluded_fingerprints(device_fingerprint, worker_fingerprints)
        path = owner_root + "\\" + windows_owner_registry_leaf_name(instance_id)
        _expected_paths(path)
        current_time()
        api = path_api()
        with _HeldPathLease(path, api) as lease:
            def require_held() -> None:
                _require_secret_acl(
                    lease._require_acl_for_sid(owner_sid, owner_namespace=True), owner_sid,
                )

            require_held()
            first = api.read_registry(lease._handles[-1])
            require_held()
            configured = _parse_registry(first, instance_id)
            if any(grant.token_sha256 in excluded for grant in configured.credentials):
                raise _denied()
            verified: list[OwnerCredentialConfig] = []
            for grant in configured.credentials:
                now = current_time()
                if not grant.enabled:
                    verified.append(grant)
                    continue
                if grant.expires_at is None or grant.expires_at <= now:
                    verified.append(grant.model_copy(update={"enabled": False}))
                    continue
                # Existing held DPAPI verifier returns precisely a boolean,
                # retaining neither plaintext nor a caller-chosen secret path.
                require_held()
                matched = verify(
                    owner_root, instance_id, grant.credential_id, owner_sid, grant.token_sha256
                ) is True
                require_held()
                verified.append(
                    grant if matched else grant.model_copy(update={"enabled": False})
                )

            require_held()
            second = api.read_registry(lease._handles[-1])
            require_held()
            if (
                type(second) is not bytearray
                or not 0 < len(second) <= _MAX_REGISTRY_BYTES
                or not hmac.compare_digest(first, second)
            ):
                raise _denied()
            # Current/rotation decisions never rely on a previously loaded
            # registry. The sampled registry and its ACL stayed exact through
            # verification; no claim against hostile same-SID/OS modification.
            now = current_time()
            final = tuple(
                grant.model_copy(update={"enabled": False})
                if grant.enabled and (grant.expires_at is None or grant.expires_at <= now)
                else grant
                for grant in verified
            )
            return OwnerReviewRegistry(credentials=final)
    except Exception:
        return disabled
    finally:
        # Registry has fingerprints/metadata only; do not retain its raw bytes.
        for value in (first, second):
            if type(value) is bytearray:
                length = min(len(value), _MAX_REGISTRY_BYTES + 1)
                value[:length] = b"\0" * length


def load_windows_owner_review_registry(
    owner_root: str,
    instance_id: str,
    owner_sid: str,
    device_fingerprint: str,
    worker_fingerprints: tuple[str, ...],
) -> OwnerReviewRegistry:
    """Inactive, read-only sampler; never authenticates a transport or owner."""
    if sys.platform != "win32":
        return OwnerReviewRegistry()
    return _load_windows_owner_review_registry(
        owner_root, instance_id, owner_sid, device_fingerprint, worker_fingerprints,
        _NativeRegistryPathApi, verify_held_windows_owner_secret, clock=lambda: datetime.now(UTC),
    )
