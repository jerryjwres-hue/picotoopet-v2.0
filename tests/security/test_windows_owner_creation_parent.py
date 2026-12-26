"""Pure exact creation-parent role tests; no native creation or ACL operation."""
from dataclasses import replace

import pytest
from test_windows_held_path_capture import DB, FakeApi
from test_windows_held_path_capture import OTHER as FILE_OTHER
from test_windows_held_path_capture import USER as FILE_USER
from test_windows_owner_ancestor_policy import add_allow
from test_windows_owner_creation import OTHER, OWNER_ACE, SYSTEM, USER, MemoryNative, through_stage

from picotoopet_core.config import windows_owner_creation as creation
from picotoopet_core.security import windows_held_path_capture as capture
from picotoopet_core.security.windows_local_console import AceEvidence


def index(f):
    return 100 + len(f.parents) - 1


def test_creation_parent_role_read_only_and_previous_penultimate_true_ancestor():
    f = MemoryNative()
    i = index(f)
    f.rows[i] = add_allow(f.rows[i], OTHER, 0x001200A9)
    f.rows[i-1] = add_allow(f.rows[i-1], OTHER, 0x2)
    f.rows[i-1] = add_allow(f.rows[i-1], OTHER, 0x4)
    with f.adapter(creation) as held:
        raw = through_stage(f, held)
        held.commit_registry(f.plan)
        held.require_final(f.plan, raw)
        assert held._committed
        assert held._root_row.dacl == held._stage.row.dacl == held._secret.row.dacl == (OWNER_ACE,)


@pytest.mark.parametrize("mask", [
    0x2, 0x4, 0x10, 0x40, 0x100, 0x10000, 0x40000, 0x80000, 0x01000000,
    0x40000000, 0x10000000, 0x80000000, 0x20000000, 0x02000000,
])
def test_creation_parent_nonread_explicit_or_generic_denies_before_any_create(mask):
    f = MemoryNative()
    i = index(f)
    f.rows[i] = add_allow(f.rows[i], OTHER, 0x001200A9)
    f.rows[i] = add_allow(f.rows[i], OTHER + "3", mask)
    with pytest.raises(ValueError):
        f.adapter(creation)
    assert f.root is None and not f.files and "mkdir_before" not in f.events


@pytest.mark.parametrize("changes", [
    {"owner_sid": SYSTEM},
    {"owner_sid": OTHER},
    {"dacl": (AceEvidence(0, 0, 0x1F01FF, SYSTEM), AceEvidence(0, 0, 1, OTHER))},
    {"reparse": True},
    {"held_without_delete_share": False},
])
def test_creation_parent_actual_identity_owner_allow_and_ordinary_held_chain(changes):
    f = MemoryNative()
    i = index(f)
    f.rows[i] = replace(add_allow(f.rows[i], OTHER, 1), **changes)
    with pytest.raises(ValueError):
        f.adapter(creation)
    assert f.root is None and not f.files and "mkdir_before" not in f.events


def test_creation_parent_role_does_not_apply_to_existing_file_chain():
    f = FakeApi()
    for i in (-2, -1):
        f.rows[i] = replace(f.rows[i], dacl=tuple(
            ace for ace in f.rows[i].dacl if ace.sid != FILE_OTHER
        ))
    with capture._HeldPathLease(DB, f) as lease:
        assert lease._require_acl_for_sid(FILE_USER, owner_namespace=True) == tuple(f.rows)
        with pytest.raises(ValueError):
            lease._require_creation_parent_for_sid(FILE_USER)


@pytest.mark.parametrize("kind,category", [
    ("nonread", "creation_parent_foreign_nonread"),
    ("no_user_allow", "creation_parent_owner_allow_missing"),
    ("owner", "owner_mismatch"),
])
def test_creation_parent_exact_sanitized_denial_role(kind, category):
    f = MemoryNative()
    i = index(f)
    if kind == "nonread":
        f.rows[i] = add_allow(f.rows[i], OTHER, 0x4)
    elif kind == "no_user_allow":
        f.rows[i] = replace(f.rows[i], dacl=(AceEvidence(0, 0, 1, SYSTEM),))
    else:
        f.rows[i] = replace(f.rows[i], owner_sid=SYSTEM)
    with capture._HeldPathLease(f.plan.scope.existing_parent, f, directory_leaf=True) as held:
        with pytest.raises(ValueError):
            held._require_creation_parent_for_sid(USER)
        assert held._acl_denial == capture._AclDenial("creation_parent", category)
    assert f.closed == list(reversed(range(100, 100 + len(f.parents))))


def test_creation_parent_late_explicit_read_drift_preserves_orphan_no_replay():
    f = MemoryNative()
    i = index(f)
    f.rows[i] = add_allow(f.rows[i], OTHER, 1)
    with f.adapter(creation) as held:
        through_stage(f, held)
        before = dict(f.files)
        f.rows[i] = add_allow(f.rows[i], OTHER, 0x20)
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.files == before and "rename_before" not in f.events
        with pytest.raises(ValueError):
            held.commit_registry(f.plan)
        assert f.files == before


def test_creation_parent_inherit_only_foreign_add_is_not_accepted():
    f = MemoryNative()
    i = index(f)
    f.rows[i] = replace(f.rows[i], dacl=f.rows[i].dacl + (
        AceEvidence(0, 0xB, 0x4, OTHER),
    ))
    with pytest.raises(ValueError):
        f.adapter(creation)
    assert f.root is None and not f.files and "mkdir_before" not in f.events
