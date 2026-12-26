"""Synthetic role-specific owner namespace regression; never native filesystem."""
from dataclasses import replace

import pytest
from test_windows_console_diagnostic_lease import (
    DB as SESSION_DB,
)
from test_windows_console_diagnostic_lease import (
    OTHER as SESSION_OTHER,
)
from test_windows_console_diagnostic_lease import (
    FakeInputs,
    diagnostic,
)
from test_windows_held_path_capture import DB, OTHER, USER, FakeApi, capture
from test_windows_owner_creation import MemoryNative, through_stage
from test_windows_owner_dpapi import OTHER as SECRET_OTHER
from test_windows_owner_dpapi import FakeReader
from test_windows_owner_registry import OTHER as REGISTRY_OTHER
from test_windows_owner_registry import RegistryReader

from picotoopet_core.config import windows_owner_creation, windows_owner_registry
from picotoopet_core.security.windows_local_console import AceEvidence


@pytest.fixture
def api():
    return windows_owner_creation


def add_allow(row, sid, mask):
    return replace(row, dacl=row.dacl + (AceEvidence(0, 0, mask, sid),))


def _protected_only(row, sid):
    return replace(row, dacl=tuple(ace for ace in row.dacl if ace.sid != sid))


def test_creation_current_strict_ordinary_ancestor_explicit_add_only(api):
    f = MemoryNative()
    f.rows[100] = add_allow(f.rows[100], OTHER, 0x2)
    f.rows[100] = add_allow(f.rows[100], OTHER, 0x4)
    with f.adapter(api) as held:
        raw = through_stage(f, held)
        held.commit_registry(f.plan)
        held.require_final(f.plan, raw)
        assert held._committed
    assert sorted(f.files) == sorted((
        f.plan.owner_root + "\\" + f.plan.secret_leaf,
        f.plan.owner_root + "\\" + f.plan.registry_leaf,
    ))


def test_default_held_acl_unchanged_and_owner_only_opt_in():
    f = FakeApi()
    f.rows[0] = add_allow(f.rows[0], OTHER, 0x001200AF)
    with capture._HeldPathLease(DB, f) as lease, pytest.raises(ValueError):
        lease._require_acl_for_sid(USER)
    assert f.closed == list(reversed(range(len(f.rows))))
    f = FakeApi()
    f.rows[0] = add_allow(f.rows[0], OTHER, 0x2)
    f.rows[0] = add_allow(f.rows[0], OTHER, 0x4)
    for i in (-2, -1):
        f.rows[i] = _protected_only(f.rows[i], OTHER)
    with capture._HeldPathLease(DB, f) as lease:
        assert lease._require_acl_for_sid(USER, owner_namespace=True) == tuple(f.rows)
        f.rows[0] = add_allow(f.rows[0], OTHER, 0x2)
        with pytest.raises(ValueError):
            lease._require_acl_for_sid(USER, owner_namespace=True)
    assert f.closed == list(reversed(range(len(f.rows))))


@pytest.mark.parametrize("mask", [
    0x10, 0x40, 0x100, 0x10000, 0x40000, 0x80000, 0x01000000,
    0x40000000, 0x10000000, 0x80000002, 0x20000004, 0x02000000,
])
def test_second_ace_or_generic_unknown_does_not_hide_danger(api, mask):
    f = MemoryNative()
    f.rows[100] = add_allow(f.rows[100], OTHER, 0x2)
    f.rows[100] = add_allow(f.rows[100], OTHER + "3", mask)
    with pytest.raises(ValueError):
        f.adapter(api)
    assert f.root is None and not f.files and "mkdir_before" not in f.events


@pytest.mark.parametrize("role", ["parent", "leaf"])
@pytest.mark.parametrize("mask", [0x2, 0x4, 0x1200A9])
def test_direct_protected_roles_no_foreign_read_or_write(role, mask):
    # Existing credential/registry file path stays strict. The distinct
    # creation-only directory parent is not a credential direct parent.
    f = FakeApi()
    for i in (-2, -1):
        f.rows[i] = _protected_only(f.rows[i], OTHER)
    i = -2 if role == "parent" else -1
    f.rows[i] = add_allow(f.rows[i], OTHER, mask)
    with capture._HeldPathLease(DB, f) as held, pytest.raises(ValueError):
        held._require_acl_for_sid(USER, owner_namespace=True)


def test_late_allowed_right_sample_drift_preserves_orphan_without_retry(api):
    f = MemoryNative()
    f.rows[100] = add_allow(f.rows[100], OTHER, 0x2)
    with f.adapter(api) as held:
        through_stage(f, held)
        before = dict(f.files)
        f.rows[100] = add_allow(f.rows[100], OTHER, 0x4)
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.files == before and f.root == f.plan.owner_root
        assert "rename_before" not in f.events
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.files == before


def test_registry_and_secret_reader_same_opt_in_no_stale_verification():
    reader = RegistryReader(windows_owner_registry)
    reader.rows[0] = add_allow(reader.rows[0], REGISTRY_OTHER, 0x2)
    assert reader.load().credentials[0].enabled
    reader = RegistryReader(windows_owner_registry)
    reader.rows[0] = add_allow(reader.rows[0], REGISTRY_OTHER, 0x2)
    reader.on_verify = lambda: reader.rows.__setitem__(
        0, add_allow(reader.rows[0], REGISTRY_OTHER, 0x4)
    )
    assert not reader.load().credentials
    secret = FakeReader()
    secret.rows[0] = add_allow(secret.rows[0], SECRET_OTHER, 0x4)
    assert secret.verify() is True
    secret = FakeReader()
    secret.rows[0] = add_allow(secret.rows[0], SECRET_OTHER, 0x4)
    original = secret.codec

    def changed(cipher, fingerprint):
        result = original(cipher, fingerprint)
        secret.rows[0] = add_allow(secret.rows[0], SECRET_OTHER, 0x2)
        return result

    secret.codec = changed
    assert secret.verify() is False


def test_private_session_owner_namespace_opt_in_default_still_denies_and_drift():
    f = FakeInputs()
    f.api.rows[0] = add_allow(f.api.rows[0], SESSION_OTHER, 0x2)
    with pytest.raises(diagnostic.DiagnosticLeaseDenied):
        f.open()
    f = FakeInputs()
    f.api.rows[0] = add_allow(f.api.rows[0], SESSION_OTHER, 0x2)
    for i in (-2, -1):
        f.api.rows[i] = _protected_only(f.api.rows[i], SESSION_OTHER)
    with diagnostic._open_diagnostic_lease(
        SESSION_DB, f.session, f.path, owner_namespace=True,
    ) as lease:
        lease.recheck()
        f.api.rows[0] = add_allow(f.api.rows[0], SESSION_OTHER, 0x4)
        with pytest.raises(diagnostic.DiagnosticLeaseDenied):
            lease.recheck()
    assert f.api.closed == list(reversed(range(len(f.api.rows))))
    f = FakeInputs()
    f.api.rows[0] = add_allow(f.api.rows[0], SESSION_OTHER, 0x2)
    # Old generic diagnostic fixtures allow foreign read on protected rows.
    # Owner namespace must not do so even when ancestor-only bits are allowed.
    with pytest.raises(diagnostic.DiagnosticLeaseDenied):
        diagnostic._open_diagnostic_lease(
            SESSION_DB, f.session, f.path, owner_namespace=True,
        )
@pytest.mark.parametrize("changes", [
    {"owner_sid": OTHER},
    {"kind": "file"},
    {"reparse": True},
    {"held_without_delete_share": False},
    {"case_sensitive": True},
    {"canonical_path": "c:\\\\"},
])
def test_relaxed_bits_never_substitute_for_validated_ordinary_ancestor(api, changes):
    f = MemoryNative()
    f.rows[100] = replace(add_allow(f.rows[100], OTHER, 0x6), **changes)
    with pytest.raises(ValueError):
        f.adapter(api)
    assert f.root is None and not f.files and "mkdir_before" not in f.events
