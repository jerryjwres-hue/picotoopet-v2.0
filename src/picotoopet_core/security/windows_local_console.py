"""Inactive Windows console evidence policy; NOT an operator-authorization API.

Only synthetic evidence is currently supported. A separately reviewed native
adapter must acquire own-process primary token/LSA/WTS observations and hold
ordinary NTFS handles (including ACL reads from those same handles). No caller,
SQLite handle, real console, credential, registry or network is accessed here.
The existing Darwin-only worker-pairing gate is intentionally unchanged.

Treat same-SID software and the trusted OS administration boundary as out of
scope, not as human presence or remote process attestation. An eventual caller
must retain the native lease through confirmation, opening the exact database
and transaction, including separate SQLite sidecar custody; do not reuse a
detached observation as authority.
"""
from __future__ import annotations

import re
from contextlib import suppress
from dataclasses import dataclass
from pathlib import PureWindowsPath
from typing import Never, Protocol

_DENIAL = "PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"
_SYSTEM = "S-1-5-18"
_ADMINS = "S-1-5-32-544"
_INSTALLER = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"
_TRUSTED_OS = frozenset((_SYSTEM, _ADMINS, _INSTALLER))
# ACCESS_ALLOWED_ACE / ACCESS_DENIED_ACE with ordinary SID and file access mask.
# No object-specific, callback, compound or unknown ACE may stand in for these.
_KNOWN_FILE_RIGHTS = 0xF11F01FF
_DANGEROUS_FILE_RIGHTS = (
    0x40000000 | 0x10000000  # GENERIC_WRITE / GENERIC_ALL
    | 0x01000000  # ACCESS_SYSTEM_SECURITY
    | 0x00010000 | 0x00040000 | 0x00080000  # DELETE / WRITE_DAC / WRITE_OWNER
    | 0x2 | 0x4 | 0x10 | 0x40 | 0x100  # file write/append/EA/delete-child/attributes
)
# Creation-only existing P: explicit list/read/traverse, read control and
# synchronize. Neither generic mapping nor any mutation of P is admitted.
_CREATION_PARENT_READ_RIGHTS = 0x001200A9
_MAX_UINT32 = (1 << 32) - 1
_MAX_UINT64 = (1 << 64) - 1
_MAX_FILE_ID = (1 << 128) - 1
_RESERVED_DOS_NAMES = frozenset(
    ("CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$")
    + tuple(f"{kind}{digit}" for kind in ("COM", "LPT") for digit in "123456789\u00b9\u00b2\u00b3")
)


def _denied() -> ValueError:
    return ValueError(_DENIAL)


def _uint(value: object, maximum: int, *, minimum: int = 0) -> bool:
    return type(value) is int and minimum <= value <= maximum


def _sid(value: object) -> bool:
    # Native adapter must supply canonical strings from actual binary SIDs.
    if type(value) is not str or len(value) > 184:
        return False
    if not re.fullmatch(r"S-1-(?:0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*)){1,15}", value):
        return False
    authority, *sub_authorities = (int(piece) for piece in value.split("-")[2:])
    return authority < 1 << 48 and all(part <= _MAX_UINT32 for part in sub_authorities)


@dataclass(frozen=True, slots=True, repr=False)
class ConsoleEvidence:
    # Future adapter: actual isatty + GetConsoleMode on stdin/out, own PID in
    # GetConsoleProcessList, own primary token and AuthenticationId. Query only
    # that LSA logon and the current physical WTS session; never WTSQueryUserToken.
    process_id: int
    console_process_ids: tuple[int, ...]
    process_session: int
    token_session: int
    wts_console_session: int
    wts_state: int
    wts_unlocked: bool
    protocol_type: int
    stdin_console: bool
    stdout_console: bool
    token_user_sid: str
    token_auth_id: int
    lsa_auth_id: int
    lsa_session: int
    lsa_logon_type: int
    lsa_sid: str
    lsa_account: tuple[str, str]
    wts_account: tuple[str, str]
    token_elevated: bool
    integrity_rid: int
    impersonating: bool


@dataclass(frozen=True, slots=True, repr=False)
class AceEvidence:
    ace_type: int
    flags: int
    mask: int
    sid: str


@dataclass(frozen=True, slots=True, repr=False)
class PathEvidence:
    # Future adapter: observed handle facts only (including full ACL from the
    # held handle). No path-based ACL stat, inferred case or omitted ACEs.
    canonical_path: str
    kind: str
    fixed_local: bool
    filesystem: str
    volume: int
    file_id: int
    links: int
    reparse: bool
    case_sensitive: bool | None
    held_without_delete_share: bool
    owner_sid: str
    dacl: tuple[AceEvidence, ...] | None


@dataclass(frozen=True, slots=True, repr=False)
class HeldConsoleEvidence:
    session: ConsoleEvidence
    paths: tuple[PathEvidence, ...]


@dataclass(frozen=True, slots=True, repr=False)
class _ConsoleObservation:
    """Structural validation result only; not a local-console authorization."""
    operator_sid: str
    process_id: int
    session_id: int
    authentication_id: int
    account: tuple[str, str]
    paths: tuple[PathEvidence, ...]


def _account(value: object) -> bool:
    return (
        type(value) is tuple
        and len(value) == 2
        and all(type(piece) is str and 0 < len(piece) <= 256 and "\x00" not in piece
                for piece in value)
    )


def _check_console(facts: ConsoleEvidence) -> None:
    if type(facts) is not ConsoleEvidence:
        raise _denied()
    if (not _uint(facts.process_id, _MAX_UINT32, minimum=1)
        or type(facts.console_process_ids) is not tuple
        or not 0 < len(facts.console_process_ids) <= 4096
        or not all(_uint(pid, _MAX_UINT32, minimum=1) for pid in facts.console_process_ids)
        or len(set(facts.console_process_ids)) != len(facts.console_process_ids)
        or facts.process_id not in facts.console_process_ids):
        raise _denied()
    sessions = (facts.process_session, facts.token_session, facts.wts_console_session,
                facts.lsa_session)
    if (not all(_uint(session, _MAX_UINT32 - 1, minimum=1) for session in sessions)
        or len(set(sessions)) != 1
        or type(facts.wts_state) is not int or facts.wts_state != 0  # WTSActive
        or facts.wts_unlocked is not True
        or type(facts.protocol_type) is not int or facts.protocol_type != 0
        or facts.stdin_console is not True or facts.stdout_console is not True):
        raise _denied()
    if (not _sid(facts.token_user_sid)
        or facts.token_user_sid in _TRUSTED_OS | {"S-1-5-19", "S-1-5-20"}
        or not _sid(facts.lsa_sid) or facts.lsa_sid != facts.token_user_sid
        or not _uint(facts.token_auth_id, _MAX_UINT64, minimum=1)
        or not _uint(facts.lsa_auth_id, _MAX_UINT64, minimum=1)
        or facts.lsa_auth_id != facts.token_auth_id
        or type(facts.lsa_logon_type) is not int or facts.lsa_logon_type != 2
        or not _account(facts.lsa_account) or not _account(facts.wts_account)
        or facts.wts_account != facts.lsa_account
        or facts.token_elevated is not False
        or type(facts.integrity_rid) is not int or facts.integrity_rid != 0x2000
        or facts.impersonating is not False):
        raise _denied()


def _expected_paths(database_path: str) -> tuple[str, ...]:
    if (type(database_path) is not str or len(database_path) > 1024
        or not re.match(r"^[A-Z]:\\", database_path)):
        raise _denied()
    parts = database_path[3:].split("\\")
    # Require an explicit protected parent, not a database in a volume root.
    if not 2 <= len(parts) <= 32:
        raise _denied()
    for part in parts:
        if (not part or len(part) > 255 or part.endswith((".", " "))
            or any(ord(character) < 32 or character in '<>:"/|?*~' for character in part)
            or part.split(".")[0].rstrip(" ").upper() in _RESERVED_DOS_NAMES):
            raise _denied()
    path = PureWindowsPath(database_path)
    if str(path) != database_path:
        raise _denied()
    return tuple(str(parent) for parent in reversed(path.parents)) + (database_path,)


def _check_acl(
    path: PathEvidence, user: str, *, protected: bool, owner_namespace: bool = False,
    creation_parent: bool = False,
) -> None:
    # Only the private owner namespace held-chain callers opt in, after the
    # full ordinary canonical directory/file identity checks. Default remains
    # the original strict console/production policy. This is not an ACL edit
    # or effective AccessCheck for a foreign user.
    if type(owner_namespace) is not bool or type(creation_parent) is not bool:
        raise _denied()
    if creation_parent and not (
        owner_namespace and protected is True and path.kind == "directory"
        and path.fixed_local is True and path.filesystem == "NTFS"
        and path.reparse is False and path.case_sensitive is False
        and path.held_without_delete_share is True
    ):
        raise _denied()
    trusted = _TRUSTED_OS | {user}
    if (not _sid(path.owner_sid)
        or path.owner_sid not in ({user} if protected else trusted)
        or type(path.dacl) is not tuple or not 0 < len(path.dacl) <= 256):
        raise _denied()
    user_allow = False
    for ace in path.dacl:
        if (type(ace) is not AceEvidence or type(ace.ace_type) is not int
            or ace.ace_type not in (0, 1)
            or not _uint(ace.flags, 0x1F)
            or (ace.flags & 0x8 and not ace.flags & 0x3)
            or not _uint(ace.mask, _MAX_UINT32, minimum=1)
            or ace.mask & ~_KNOWN_FILE_RIGHTS or not _sid(ace.sid)):
            raise _denied()
        if ace.ace_type != 0:
            continue
        if ace.sid not in trusted:
            # Credential leaf/containing root stay private. The dedicated
            # creation-parent role is ONLY the existing user-owned directory
            # above the new protected namespace; an explicit read-only allow
            # is safe there, never on the credential root or leaf. Check all
            # foreign allow ACEs on this role, including inherit-only.
            if owner_namespace and protected and (
                not creation_parent or ace.mask & ~_CREATION_PARENT_READ_RIGHTS
            ):
                raise _denied()
            dangerous = ace.mask & _DANGEROUS_FILE_RIGHTS
            # For validated, held *higher* directories only, allow the
            # explicit add-file/add-subdirectory bits. Every relevant ACE
            # is checked: a second foreign ACE cannot hide other rights,
            # and generic permission bits cannot stand in for explicit add.
            if dangerous and (protected or not ace.flags & 0x8) and not (
                owner_namespace and not protected and path.kind == "directory"
                and path.fixed_local is True and path.filesystem == "NTFS"
                and path.reparse is False and path.case_sensitive is False
                and path.held_without_delete_share is True
                and not dangerous & ~0x6 and not ace.mask & 0xF0000000
            ):
                raise _denied()
        if ace.sid == user and not ace.flags & 0x8:
            user_allow = True
    if protected and not user_allow:
        raise _denied()


def _evaluate_snapshot(
    database_path: str, evidence: HeldConsoleEvidence, *, owner_namespace: bool = False,
) -> _ConsoleObservation:
    """Evaluate only typed observations. Native acquisition is intentionally absent."""
    if type(owner_namespace) is not bool:
        raise _denied()
    expected = _expected_paths(database_path)
    if type(evidence) is not HeldConsoleEvidence or type(evidence.paths) is not tuple:
        raise _denied()
    _check_console(evidence.session)
    if len(evidence.paths) != len(expected):
        raise _denied()

    user = evidence.session.token_user_sid
    file_ids: set[int] = set()
    volume = None
    for index, (row, path) in enumerate(zip(evidence.paths, expected, strict=True)):
        leaf = index == len(expected) - 1
        if (type(row) is not PathEvidence or row.canonical_path != path
            or row.kind != ("file" if leaf else "directory")
            or row.fixed_local is not True or row.filesystem != "NTFS"
            or not _uint(row.volume, _MAX_UINT64, minimum=1)
            or not _uint(row.file_id, _MAX_FILE_ID, minimum=1)
            or row.file_id in file_ids
            or not _uint(row.links, _MAX_UINT32, minimum=1) or (leaf and row.links != 1)
            or row.reparse is not False
            or row.case_sensitive is not (None if leaf else False)
            or row.held_without_delete_share is not True):
            raise _denied()
        if volume is None:
            volume = row.volume
        elif row.volume != volume:
            raise _denied()
        file_ids.add(row.file_id)
        _check_acl(
            row, user, protected=index >= len(expected) - 2, owner_namespace=owner_namespace,
        )

    return _ConsoleObservation(
        user, evidence.session.process_id, evidence.session.process_session,
        evidence.session.token_auth_id, evidence.session.lsa_account, evidence.paths,
    )


class _HeldCapture(Protocol):
    """Future native adapter must retain real namespace handles until close()."""

    def sample(self) -> HeldConsoleEvidence: ...

    def close(self) -> None: ...


class _EvidenceLease:
    """Private, injectable lease comparison. Does not acquire OS handles itself."""

    def __init__(
        self, database_path: str, capture: _HeldCapture, *, owner_namespace: bool = False,
    ) -> None:
        self._path = database_path
        self._capture = capture
        self._owner_namespace = owner_namespace
        self._closed = False
        try:
            self._baseline = _evaluate_snapshot(
                database_path, capture.sample(), owner_namespace=self._owner_namespace,
            )
        except Exception:
            self._deny_and_close()
        except BaseException:
            with suppress(Exception):
                self.close()
            raise

    def recheck(self) -> _ConsoleObservation:
        if self._closed:
            raise _denied()
        try:
            observed = _evaluate_snapshot(
                self._path, self._capture.sample(), owner_namespace=self._owner_namespace,
            )
            if observed != self._baseline:
                raise _denied()
            return observed
        except Exception:
            self._deny_and_close()
        except BaseException:
            with suppress(Exception):
                self.close()
            raise

    def _deny_and_close(self) -> Never:
        with suppress(Exception):
            self.close()
        raise _denied() from None

    def close(self) -> None:
        if not self._closed:
            self._closed = True
            try:
                self._capture.close()
            except Exception:
                raise _denied() from None

    def __enter__(self) -> _EvidenceLease:
        if self._closed:
            raise _denied()
        return self

    def __exit__(self, *_exc: object) -> None:
        self.close()


def open_windows_local_console(_database_path: str) -> Never:
    """Always fail closed: no native capture exists, on Windows or any other OS.

    Do not plug caller-supplied facts into this entry point. Native acquisition,
    transaction lifetime, SQLite sidecars and owner transport require separate
    review before changing or wiring this function.
    """
    raise _denied()
