"""Inactive, injected first-use Windows owner provisioning transaction.

No real opener, RNG, DPAPI protection, file creation, user prompt, or transport
is wired here. The future independently reviewed foreground adapter must use
actual own-console evidence, genuine owner input, independently trusted Core
instance/owner/profile/exclusions, and native canonical held creation. A
synthetic callback (or TTY alone) is not owner confirmation. This is not a
provisioning command, migration, terminal release or production capability.
"""

from __future__ import annotations

import hashlib
import json
import re
from collections.abc import Callable
from contextlib import AbstractContextManager
from dataclasses import dataclass, field
from datetime import UTC, datetime
from typing import Literal, Never, Protocol

from pydantic import AwareDatetime, BaseModel, ConfigDict, Field, field_validator, model_validator

from picotoopet_core.security.owner_principal import (
    _ID_PATTERN,
    _SUBJECT_PATTERN,
    OwnerCredentialConfig,
    OwnerReviewRegistry,
)
from picotoopet_core.security.windows_local_console import (
    _TRUSTED_OS,
    ConsoleEvidence,
    _check_console,
    _expected_paths,
    _sid,
)
from picotoopet_core.security.windows_owner_dpapi import _MAX_CIPHER, owner_secret_leaf_name

from .windows_owner_registry import (
    _SCHEMA,
    _excluded_fingerprints,
    _parse_registry,
    _valid_fingerprint,
    windows_owner_registry_leaf_name,
)

_ROOT_DOMAIN = b"PicotooPet.WindowsOwnerReview.Root.v1\0"
_ACTION = "CREATE_NEW_LOCAL_TERMINAL_OWNER_V1_NO_AUTHORITY"
_ALPHABET = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"
_PERMISSION = "diagnostic.terminal_disposition"
_PRE = "HELD_BEFORE_CREATION"
_PARTIAL = "HELD_PARTIAL_PRESERVED_NO_AUTHORITY"
_COMMIT = "HELD_COMMIT_UNKNOWN_NO_AUTHORITY"


class WindowsOwnerProvisionError(RuntimeError):
    """Fixed state only, never protected path/SID, raw evidence or token."""

    def __init__(self, state: str) -> None:
        super().__init__(state)
        self.state = state


class WindowsOwnerProvisionScope(BaseModel):
    """Only independently measured/owner-reviewed setup facts, not authority."""

    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    instance_id: str = Field(pattern=_ID_PATTERN, max_length=80)
    credential_id: str = Field(pattern=_ID_PATTERN, max_length=80)
    actor_id: str = Field(pattern=_ID_PATTERN, max_length=80)
    subject_key: str = Field(pattern=r"^pet:[a-z0-9][a-z0-9-]{1,63}$", max_length=68)
    owner_sid: str = Field(min_length=1, max_length=184)
    existing_parent: str = Field(min_length=1, max_length=1024)
    core_profile_sha256: str = Field(min_length=64, max_length=64)
    official_build_sha256: str = Field(min_length=64, max_length=64)
    device_fingerprint: str = Field(min_length=64, max_length=64)
    worker_fingerprints: tuple[str, ...] = Field(max_length=128)
    permission: Literal["diagnostic.terminal_disposition"]
    registry_revision: Literal[1]
    expires_at: AwareDatetime

    @field_validator("registry_revision", mode="before")
    @classmethod
    def _exact_revision(cls, value: object) -> object:
        if type(value) is not int:
            raise ValueError("WINDOWS_OWNER_PROVISION_REVISION_INVALID")
        return value

    @model_validator(mode="after")
    def _exact_scope(self) -> WindowsOwnerProvisionScope:
        if (
            not _sid(self.owner_sid)
            or self.owner_sid in _TRUSTED_OS | {"S-1-5-19", "S-1-5-20"}
            or not re.fullmatch(_SUBJECT_PATTERN, self.subject_key)
            or not _valid_fingerprint(self.core_profile_sha256)
            or not _valid_fingerprint(self.official_build_sha256)
        ):
            raise ValueError("WINDOWS_OWNER_PROVISION_SCOPE_INVALID")
        _excluded_fingerprints(self.device_fingerprint, self.worker_fingerprints)
        # Validate the deterministic intended paths lexically, before any
        # injected helper. Actual parent/identity/ACL checks are mandatory.
        root = _owner_root(self.existing_parent, self.instance_id)
        _expected_paths(root + "\\" + windows_owner_registry_leaf_name(self.instance_id))
        _expected_paths(root + "\\" + owner_secret_leaf_name(
            self.instance_id, self.credential_id
        ))
        return self


def _owner_root(parent: str, instance_id: str) -> str:
    # Existing registry identifier helper already validates the exact instance.
    windows_owner_registry_leaf_name(instance_id)
    leaf = hashlib.sha256(_ROOT_DOMAIN + instance_id.encode("ascii")).hexdigest() + ".owner-review"
    return parent + "\\" + leaf


@dataclass(frozen=True, slots=True, repr=False)
class _ProvisionPlan:
    scope: WindowsOwnerProvisionScope
    owner_root: str
    secret_leaf: str
    registry_leaf: str
    staging_leaf: str
    scope_sha256: str


def _plan(scope: WindowsOwnerProvisionScope) -> _ProvisionPlan:
    if type(scope) is not WindowsOwnerProvisionScope:
        raise ValueError("WINDOWS_OWNER_PROVISION_SCOPE_INVALID")
    # Reject unchecked construct/copy changes at this boundary as well.
    scope = WindowsOwnerProvisionScope.model_validate(scope.model_dump())
    root = _owner_root(scope.existing_parent, scope.instance_id)
    secret = owner_secret_leaf_name(scope.instance_id, scope.credential_id)
    registry = windows_owner_registry_leaf_name(scope.instance_id)
    staging = registry + ".pending"
    _expected_paths(root + "\\" + staging)
    material = {
        "action": _ACTION, "scope": scope.model_dump(mode="json"),
        "owner_root": root, "secret_leaf": secret, "registry_leaf": registry,
        "staging_leaf": staging,
    }
    digest = hashlib.sha256(json.dumps(
        material, sort_keys=True, separators=(",", ":"), allow_nan=False,
    ).encode("utf-8")).hexdigest()
    return _ProvisionPlan(scope, root, secret, registry, staging, digest)


@dataclass(frozen=True, slots=True, repr=False)
class _ForegroundRequest:
    """Fresh request object held by this invocation, never a serialized approval."""

    plan: _ProvisionPlan
    session: ConsoleEvidence


@dataclass(frozen=True, slots=True, repr=False)
class _ForegroundConfirmation:
    """Only the future actual user-interaction helper may return this result.

    Matching object identity prevents reuse of an earlier request in this
    process. It does not establish genuine physical owner input by itself.
    """

    request: _ForegroundRequest


class _HeldCreationParent(Protocol):
    """Future native-only custody; no concrete implementation in this module.

    The context holds the existing ordinary canonical fixed NTFS parent chain
    and retains newly opened root and secret file handles until exit. Check
    methods raise on uncertainty. Create methods use CREATE_NEW, explicit
    protected owner-only DACL at creation and nofollow actual same-handle
    identity checks; secret/staging flush all bytes before returning.
    Commit is same-parent atomic rename without overwrite, retaining parent
    and secret custody and exact staged/final file identity. No operation
    deletes, overwrites, repairs ACLs, rolls back files or refunds a use.
    Context exit releases custody only, never suppresses/undoes failures.
    """

    def require_fresh(self, plan: _ProvisionPlan) -> None: ...
    def create_root(self, plan: _ProvisionPlan) -> None: ...
    def require_root(self, plan: _ProvisionPlan) -> None: ...
    def create_secret(self, plan: _ProvisionPlan, encrypted: bytearray) -> None: ...
    def verify_secret(self, plan: _ProvisionPlan, fingerprint: str) -> bool: ...
    def stage_registry(self, plan: _ProvisionPlan, raw: bytes) -> None: ...
    def require_staged(self, plan: _ProvisionPlan, raw: bytes) -> None: ...
    def commit_registry(self, plan: _ProvisionPlan) -> None: ...
    def require_final(self, plan: _ProvisionPlan, raw: bytes) -> None: ...


@dataclass(frozen=True, slots=True)
class WindowsOwnerProvisionResult:
    """Fingerprint-only result; independent acceptance still mandatory."""

    scope_sha256: str
    token_sha256: str
    registry_sha256: str
    state: Literal["STORED_PENDING_INDEPENDENT_VERIFICATION_NO_AUTHORITY"] = field(
        default="STORED_PENDING_INDEPENDENT_VERIFICATION_NO_AUTHORITY", init=False,
    )
    candidate_only: Literal[True] = field(default=True, init=False)
    no_post: Literal[True] = field(default=True, init=False)
    runtime_readiness_verified: Literal[False] = field(default=False, init=False)
    render_or_post_allowed: Literal[False] = field(default=False, init=False)
    enrollment_allowed: Literal[False] = field(default=False, init=False)
    successor_allowed: Literal[False] = field(default=False, init=False)


def _wipe(value: object) -> None:
    if type(value) is bytearray:
        # Mutable buffers only; best-effort zero, no unbounded second copy.
        for offset in range(0, len(value), 4096):
            length = min(len(value) - offset, 4096)
            value[offset:offset + length] = b"\0" * length


def _mutable_url_token(seed: bytearray) -> bytearray:
    """Encode exactly 256 bits into 43 URL-safe octets, no plaintext string."""
    if type(seed) is not bytearray or len(seed) != 32:
        raise ValueError("WINDOWS_OWNER_PROVISION_ENTROPY_INVALID")
    token = bytearray(43)
    try:
        position = accumulator = bits = 0
        for value in seed:
            accumulator = (accumulator << 8) | value
            bits += 8
            while bits >= 6:
                bits -= 6
                token[position] = _ALPHABET[(accumulator >> bits) & 63]
                position += 1
            accumulator &= (1 << bits) - 1
        if bits:
            token[position] = _ALPHABET[(accumulator << (6 - bits)) & 63]
            position += 1
        if position != len(token):
            raise ValueError("WINDOWS_OWNER_PROVISION_ENCODING_INVALID")
        return token
    except BaseException:
        _wipe(token)
        raise


def _registry_bytes(plan: _ProvisionPlan, fingerprint: str) -> bytes:
    scope = plan.scope
    credential = OwnerCredentialConfig(
        credential_id=scope.credential_id, actor_id=scope.actor_id,
        token_sha256=fingerprint, subject_keys=(scope.subject_key,),
        permissions=(_PERMISSION,), reference_source_grants=(),
        registry_revision=1, enabled=True, expires_at=scope.expires_at,
    )
    model = OwnerReviewRegistry(credentials=(credential,))
    raw = bytearray(json.dumps(
        {"schema_version": _SCHEMA, "instance_id": scope.instance_id,
         "registry": model.model_dump(mode="json")},
        sort_keys=True, separators=(",", ":"), allow_nan=False,
    ).encode("utf-8"))
    # Exact preflight through the real inactive registry parser, not a new
    # schema or a loosely matching metadata record.
    try:
        if _parse_registry(raw, scope.instance_id) != model:
            raise ValueError("WINDOWS_OWNER_PROVISION_REGISTRY_INVALID")
        # Fingerprint-only metadata, not a secret. Immutable authority bytes
        # prevent a staging helper from altering the approved grant and then
        # passing later equality checks against its own modified reference.
        return bytes(raw)
    finally:
        _wipe(raw)


def _no_result(value: object) -> None:
    if value is not None:
        raise ValueError("WINDOWS_OWNER_PROVISION_CUSTODY_UNVERIFIED")


def _provision_windows_owner_once(
    scope: WindowsOwnerProvisionScope,
    session: Callable[[], ConsoleEvidence],
    confirm: Callable[[_ForegroundRequest], _ForegroundConfirmation | None],
    open_parent: Callable[[str, str], AbstractContextManager[_HeldCreationParent]],
    random32: Callable[[], bytearray],
    protect_current_user: Callable[[bytearray], bytearray],
    *,
    clock: Callable[[], datetime],
) -> WindowsOwnerProvisionResult:
    """Pure injectable implementation; all actual native adapters remain absent.

    The RNG must be a real CSPRNG supplying a mutable 32-byte buffer only
    after genuine user confirmation. The protection helper must use exact
    CurrentUser DPAPI (existing entropy, UI_FORBIDDEN, no LOCAL_MACHINE), zero
    its own mutable/native buffers on every exit and return ciphertext only.
    This function never activates either helper or an owner grant on its own.
    """
    phase = _PRE
    result: WindowsOwnerProvisionResult | None = None
    failure: str | None = None
    seed: bytearray | None = None
    token: bytearray | None = None
    encrypted: bytearray | None = None
    registry: bytes | None = None
    prior: datetime | None = None
    try:
        plan = _plan(scope)
        scope = plan.scope
        excluded = _excluded_fingerprints(scope.device_fingerprint, scope.worker_fingerprints)

        def require_time() -> None:
            nonlocal prior
            now = clock()
            if not isinstance(now, datetime) or now.tzinfo is None or now.utcoffset() is None:
                raise ValueError("WINDOWS_OWNER_PROVISION_CLOCK_INVALID")
            now = now.astimezone(UTC)
            if (prior is not None and now < prior) or now >= scope.expires_at:
                raise ValueError("WINDOWS_OWNER_PROVISION_EXPIRED")
            prior = now

        require_time()
        initial = session()
        _check_console(initial)
        if initial.token_user_sid != scope.owner_sid:
            raise ValueError("WINDOWS_OWNER_PROVISION_OWNER_MISMATCH")

        def require_session() -> None:
            require_time()
            current = session()
            _check_console(current)
            if current != initial:
                raise ValueError("WINDOWS_OWNER_PROVISION_SESSION_CHANGED")
            require_time()

        with open_parent(scope.existing_parent, scope.owner_sid) as held:
            _no_result(held.require_fresh(plan))
            require_session()
            request = _ForegroundRequest(plan, initial)
            approval = confirm(request)
            if type(approval) is not _ForegroundConfirmation or approval.request is not request:
                raise ValueError("WINDOWS_OWNER_PROVISION_NOT_CONFIRMED")
            require_session()
            _no_result(held.require_fresh(plan))
            # No RNG or file mutation above this exact current confirmation.
            seed = random32()
            try:
                token = _mutable_url_token(seed)
            finally:
                _wipe(seed)
            fingerprint = hashlib.sha256(token).hexdigest()
            if fingerprint in excluded:
                raise ValueError("WINDOWS_OWNER_PROVISION_CREDENTIAL_COLLISION")
            try:
                encrypted = protect_current_user(token)
                if (
                    type(encrypted) is not bytearray or not 0 < len(encrypted) <= _MAX_CIPHER
                    or encrypted is token or token in encrypted
                ):
                    raise ValueError("WINDOWS_OWNER_PROVISION_CIPHER_INVALID")
            finally:
                _wipe(token)
            registry = _registry_bytes(plan, fingerprint)
            registry_sha256 = hashlib.sha256(registry).hexdigest()
            require_session()
            _no_result(held.require_fresh(plan))
            # A failure from here on may have created a path; never retry or
            # remove anything. Phase is changed before that operation.
            phase = _PARTIAL
            _no_result(held.create_root(plan))
            _no_result(held.require_root(plan))
            require_session()
            try:
                _no_result(held.create_secret(plan, encrypted))
            finally:
                _wipe(encrypted)
            _no_result(held.require_root(plan))
            require_session()
            if held.verify_secret(plan, fingerprint) is not True:
                raise ValueError("WINDOWS_OWNER_PROVISION_SECRET_UNVERIFIED")
            require_session()
            _no_result(held.stage_registry(plan, registry))
            _no_result(held.require_root(plan))
            _no_result(held.require_staged(plan, registry))
            require_session()
            if held.verify_secret(plan, fingerprint) is not True:
                raise ValueError("WINDOWS_OWNER_PROVISION_SECRET_UNVERIFIED")
            _no_result(held.require_root(plan))
            _no_result(held.require_staged(plan, registry))
            # Last exact current owner/scope and custody before sole publish.
            require_session()
            phase = _COMMIT
            _no_result(held.commit_registry(plan))
            _no_result(held.require_root(plan))
            _no_result(held.require_final(plan, registry))
            if held.verify_secret(plan, fingerprint) is not True:
                raise ValueError("WINDOWS_OWNER_PROVISION_SECRET_UNVERIFIED")
            _no_result(held.require_final(plan, registry))
            require_session()
            # No return until context exit also succeeded. Even a complete
            # registry cannot activate the still-unwired backend by itself.
            result = WindowsOwnerProvisionResult(plan.scope_sha256, fingerprint, registry_sha256)
    except BaseException:
        # All outward failures are fixed phase-only, including interruption.
        # Never echo underlying exceptions (may contain input or path data).
        failure = phase
    finally:
        for buffer in (seed, token, encrypted):
            try:
                _wipe(buffer)
            except BaseException:
                # Attempt every remaining buffer and never return success
                # if cleanup itself was interrupted or uncertain.
                failure = phase
    if failure is not None or result is None:
        raise WindowsOwnerProvisionError(failure or phase)
    return result


def provision_windows_owner_once() -> Never:
    """Unconditionally unavailable pending separately reviewed native/owner wiring."""
    raise WindowsOwnerProvisionError("HELD_NATIVE_PROVISIONER_UNAVAILABLE")
