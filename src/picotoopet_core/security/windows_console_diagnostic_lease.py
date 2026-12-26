"""Inactive diagnostic-only composition of the existing Windows console collectors.

Never use a diagnostic lease as pairing, enrollment, owner review, DB access or
production authority. The production open_windows_local_console() remains
unconditionally denied; no existing caller is wired to this module. All real
acquisition, full evidence policy and lifetime checks are delegated to the
existing collectors and _EvidenceLease. Public diagnostics expose fixed
denial buckets, not session/account/path/ACL observations.
"""
from __future__ import annotations

from collections.abc import Callable
from contextlib import suppress
from dataclasses import dataclass

from .windows_console_session_capture import sample_own_windows_console_session
from .windows_held_path_capture import _HeldPathLease, open_held_windows_path_metadata
from .windows_local_console import (
    _DENIAL,
    ConsoleEvidence,
    HeldConsoleEvidence,
    _check_console,
    _denied,
    _EvidenceLease,
    _expected_paths,
)

_ROLES = frozenset(("ancestor", "parent", "leaf", "unknown"))
_ACL_CATEGORIES = frozenset((
    "owner_mismatch", "ancestor_create_only", "dangerous_acl_owner_write",
    "dangerous_delete", "dangerous_rights", "unknown",
))


@dataclass(frozen=True, slots=True)
class DiagnosticDenial:
    stage: str
    role: str = "unknown"
    category: str = "unknown"


class DiagnosticLeaseDenied(ValueError):
    """Stable failure message and only sanitized diagnostic category fields."""

    def __init__(self, denial: DiagnosticDenial) -> None:
        super().__init__(_DENIAL)
        self.denial = denial


class _CombinedCapture:
    """Concrete _HeldCapture adapter; owns the already-acquired path lease."""

    def __init__(self, initial: ConsoleEvidence, session: Callable[[], ConsoleEvidence],
                 paths: _HeldPathLease, *, owner_namespace: bool = False) -> None:
        self._initial = initial
        self._owner_namespace = owner_namespace
        self._session = session
        self._paths = paths
        self._first_sample = True
        self._closed = False
        self.denial: DiagnosticDenial | None = None

    def _note(self, stage: str, role: str = "unknown", category: str = "unknown") -> None:
        if self.denial is None:
            self.denial = DiagnosticDenial(stage, role, category)

    def _current_session(self, stage: str) -> ConsoleEvidence:
        try:
            observed = self._session()
            _check_console(observed)
            # Full typed facts, including console membership, not the narrower
            # stable observation subset. Conservative one-attempt diagnostic.
            if observed != self._initial:
                self._note(stage, category="changed")
                raise _denied()
            return observed
        except Exception:
            self._note(stage)
            raise _denied() from None

    def sample(self) -> HeldConsoleEvidence:
        if self._closed:
            self._note("closed")
            raise _denied()
        # Initial sample was obtained before opening any path handle. On every
        # later check, take another pre-path sample, then another after ACL
        # metadata. This is still sampled evidence, not atomic authorization.
        before = self._initial if self._first_sample else self._current_session("session_before")
        self._first_sample = False
        try:
            rows = self._paths._require_acl_for_sid(
                before.token_user_sid, owner_namespace=self._owner_namespace,
            )
        except Exception:
            denial = self._paths._acl_denial
            if (denial is not None and denial.role in _ROLES
                and denial.category in _ACL_CATEGORIES):
                self._note("held_path_or_acl", denial.role, denial.category)
            else:
                self._note("held_path_or_acl")
            raise _denied() from None
        after = self._current_session("session_after")
        return HeldConsoleEvidence(after, rows)

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        try:
            self._paths.close()
        except Exception:
            self._note("cleanup")
            raise _denied() from None


class _DiagnosticLease:
    """Non-authorizing, closeable diagnostic interface, no raw evidence output."""

    def __init__(self, lease: _EvidenceLease, capture: _CombinedCapture) -> None:
        self._lease = lease
        self._capture = capture
        self._closed = False

    def _failure(self, stage: str) -> DiagnosticLeaseDenied:
        return DiagnosticLeaseDenied(self._capture.denial or DiagnosticDenial(stage))

    def recheck(self) -> None:
        """Return no data; fail closed if any sampled evidence is no longer current."""
        if self._closed:
            raise self._failure("closed")
        try:
            self._lease.recheck()
        except Exception:
            self._closed = True  # existing evidence lease already closed/latches
            self._capture._note("combined_evidence")
            raise self._failure("combined_evidence") from None
        except BaseException:
            self._closed = True
            with suppress(Exception):
                self._lease.close()
            raise

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        try:
            self._lease.close()
        except Exception:
            raise self._failure("cleanup") from None

    def __enter__(self) -> _DiagnosticLease:
        if self._closed:
            raise self._failure("closed")
        return self

    def __exit__(self, exc_type, *_exc: object) -> None:
        if exc_type is None:
            self.close()
        else:
            # Don't replace an existing failure with a cleanup diagnostic.
            with suppress(Exception):
                self.close()


def _open_diagnostic_lease(
    database_path: str,
    session: Callable[[], ConsoleEvidence],
    path_opener: Callable[[str], _HeldPathLease],
    *, owner_namespace: bool = False,
) -> _DiagnosticLease:
    # Inactive, explicit owner namespace opt-in. The public generic diagnostic
    # and production entry points remain unchanged and confer no authority.
    try:
        if type(owner_namespace) is not bool:
            raise _denied()
        _expected_paths(database_path)
    except Exception:
        raise DiagnosticLeaseDenied(DiagnosticDenial("path_syntax")) from None
    try:
        initial = session()
        _check_console(initial)
    except Exception:
        raise DiagnosticLeaseDenied(DiagnosticDenial("initial_session")) from None
    try:
        paths = path_opener(database_path)
    except Exception:
        # Existing path lease constructor is responsible for partial acquisition.
        raise DiagnosticLeaseDenied(DiagnosticDenial("held_path_open")) from None

    try:
        capture = _CombinedCapture(initial, session, paths, owner_namespace=owner_namespace)
        try:
            lease = _EvidenceLease(database_path, capture, owner_namespace=owner_namespace)
            return _DiagnosticLease(lease, capture)
        except Exception:
            raise DiagnosticLeaseDenied(
                capture.denial or DiagnosticDenial("combined_evidence"),
            ) from None
    except BaseException:
        # Construction failure, including interrupt before ownership transfer.
        with suppress(Exception):
            paths.close()
        raise


def open_windows_console_diagnostic_lease(database_path: str) -> _DiagnosticLease:
    """Explicit, unwired metadata-only diagnostic, NOT an operator gate."""
    return _open_diagnostic_lease(
        database_path, sample_own_windows_console_session, open_held_windows_path_metadata,
    )
