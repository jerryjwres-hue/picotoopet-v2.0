"""Inactive provisioning transaction: synthetic memory only, no native or real secrets."""

from __future__ import annotations

import base64
import hashlib
from dataclasses import replace
from datetime import UTC, datetime, timedelta
from pathlib import PureWindowsPath

import pytest
from pydantic import ValidationError
from test_windows_local_console_evidence import console
from test_windows_owner_registry import (
    DEVICE,
    DEVICE_SHA,
    INSTANCE,
    PERMISSION,
    USER,
    WORKER,
    RegistryReader,
)

from picotoopet_core.security.owner_principal import (
    OwnerAuthFailure,
    require_owner_scope,
    resolve_owner_principal,
)

PARENT = r"C:\Users\synthetic\Core"
NOW = datetime(2040, 1, 1, tzinfo=UTC)
DUMMY_SEED = bytes(range(32))  # public fixture, not generated
DUMMY_TOKEN = base64.urlsafe_b64encode(DUMMY_SEED).rstrip(b"=")
DUMMY_FP = hashlib.sha256(DUMMY_TOKEN).hexdigest()
DUMMY_CIPHER = b"public-synthetic-cipher-not-a-real-DPAPI-credential"


def test_inactive_foreground_provisioner_exists():
    try:
        import picotoopet_core.config.windows_owner_provisioning  # noqa: F401
    except ModuleNotFoundError as exc:
        if exc.name != "picotoopet_core.config.windows_owner_provisioning":
            raise
        pytest.fail("WINDOWS_OWNER_PROVISIONING_RED: inactive one-use transaction absent")


@pytest.fixture
def api():
    from picotoopet_core.config import windows_owner_provisioning
    return windows_owner_provisioning


def scope(api, **changes):
    data = {
        "instance_id": INSTANCE, "credential_id": "owner-1", "actor_id": "actor-owner-1",
        "subject_key": "pet:synthetic", "owner_sid": USER,
        "existing_parent": PARENT, "core_profile_sha256": "1" * 64,
        "official_build_sha256": "2" * 64,
        "device_fingerprint": DEVICE_SHA, "worker_fingerprints": (WORKER,),
        "permission": PERMISSION, "registry_revision": 1,
        "expires_at": NOW + timedelta(hours=1),
    }
    return api.WindowsOwnerProvisionScope(**(data | changes))


class MemoryNamespace:
    """Synthetic held/create API contract; no path or native calls."""

    def __init__(self, api, target):
        self.api = api
        self.scope = target
        self.events = []
        self.files = {}
        self.root_created = False
        self.parent_held = False
        self.secret_held = False
        self.stage_held = False
        self.final_held = False
        self.plan = None
        self.fault = None
        self.auth = None
        self.approved = False
        self.confirm_mode = "true"
        self.session = console(token_user_sid=USER, lsa_sid=USER)
        self.now = NOW
        self.seed = None
        self.token = None
        self.cipher = None
        self.staged_raw = None
        self.random_count = 0
        self.protect_count = 0
        self.open_count = 0
        self.session_change_at = None
        self.time_change_at = None
        self.fp_mismatch = False

    def signal(self, name):
        self.events.append(name)
        if name == self.session_change_at:
            self.session = replace(self.session, token_auth_id=999, lsa_auth_id=999)
        if name == self.time_change_at:
            self.now = self.scope.expires_at
        if self.fault == name:
            raise OSError("synthetic failure")

    def sample(self):
        return self.session

    def open_parent(self, parent, sid):
        self.open_count += 1
        assert parent == PARENT and sid == USER
        self.signal("open_parent")
        return self

    def __enter__(self):
        assert not self.parent_held
        self.parent_held = True
        return self

    def __exit__(self, *_exc):
        self.parent_held = self.secret_held = self.stage_held = self.final_held = False
        self.signal("close")

    def confirm(self, request):
        assert self.parent_held and not self.root_created and not self.files
        self.signal("confirm")
        self.auth = request
        if self.confirm_mode == "decline":
            return None
        if self.confirm_mode == "bool":
            return True
        if self.confirm_mode == "stale":
            return self.api._ForegroundConfirmation(replace(request))
        self.approved = True
        return self.api._ForegroundConfirmation(request)

    def random32(self):
        assert self.approved and not self.root_created and self.parent_held
        self.signal("random")
        self.random_count += 1
        self.seed = bytearray(DUMMY_SEED)
        return self.seed

    def protect(self, token):
        assert self.approved and not self.root_created
        self.signal("protect")
        self.protect_count += 1
        assert bytes(token) == DUMMY_TOKEN
        self.token = token
        self.cipher = bytearray(DUMMY_CIPHER)
        return self.cipher

    def require_fresh(self, plan):
        assert self.parent_held
        self.signal("require_fresh")
        if self.root_created or self.files:
            raise OSError("existing or orphan")

    def create_root(self, plan):
        assert self.parent_held and self.approved and not self.root_created
        self.signal("root_before")
        self.plan = plan
        self.root_created = True
        self.signal("root_after")

    def require_root(self, plan):
        assert self.parent_held and self.root_created and plan == self.plan
        self.signal("require_root")

    def create_secret(self, plan, cipher):
        self.require_root(plan)
        assert bytes(cipher) == DUMMY_CIPHER and plan.secret_leaf not in self.files
        self.signal("secret_before")
        self.files[plan.secret_leaf] = bytes(cipher)
        self.secret_held = True
        self.signal("secret_after_flush")

    def verify_secret(self, plan, fingerprint):
        assert self.secret_held and self.parent_held and plan == self.plan
        assert fingerprint == DUMMY_FP
        self.signal("verify_secret")
        return not self.fp_mismatch

    def stage_registry(self, plan, registry):
        assert self.parent_held and self.secret_held and not self.stage_held
        assert plan.registry_leaf not in self.files and plan.staging_leaf not in self.files
        self.signal("stage_before")
        self.staged_raw = registry
        self.files[plan.staging_leaf] = bytes(registry)
        self.stage_held = True
        self.signal("stage_after_flush")

    def require_staged(self, plan, registry):
        assert self.parent_held and self.secret_held and self.stage_held
        assert self.files[plan.staging_leaf] == bytes(registry)
        assert plan.registry_leaf not in self.files
        self.signal("require_staged")

    def commit_registry(self, plan):
        assert self.parent_held and self.secret_held and self.stage_held
        assert plan.registry_leaf not in self.files
        self.signal("commit_before")
        # Pure model of one no-replace same-parent rename.
        self.files[plan.registry_leaf] = self.files.pop(plan.staging_leaf)
        self.stage_held = False
        self.final_held = True
        self.signal("commit_after")

    def require_final(self, plan, registry):
        assert self.parent_held and self.secret_held and self.final_held
        assert self.files[plan.registry_leaf] == bytes(registry)
        assert plan.staging_leaf not in self.files
        self.signal("require_final")

    def run(self):
        return self.api._provision_windows_owner_once(
            self.scope, self.sample, self.confirm, self.open_parent, self.random32,
            self.protect, clock=lambda: self.now,
        )


def test_exact_synthetic_success_and_existing_registry_loader(api):
    from picotoopet_core.config import windows_owner_registry as read_api

    f = MemoryNamespace(api, scope(api))
    result = f.run()
    assert result.state == "STORED_PENDING_INDEPENDENT_VERIFICATION_NO_AUTHORITY"
    assert result.runtime_readiness_verified is False and result.render_or_post_allowed is False
    assert result.enrollment_allowed is False and result.successor_allowed is False
    assert result.token_sha256 == DUMMY_FP
    assert DUMMY_TOKEN.decode() not in repr(result)
    assert f.auth.plan.scope == f.scope
    assert f.events.index("confirm") < f.events.index("random") < f.events.index("root_before")
    assert f.events.index("secret_after_flush") < f.events.index("stage_before")
    assert f.events.index("stage_after_flush") < f.events.index("commit_before")
    assert f.events.index("commit_after") < f.events.index("require_final")
    assert f.events.index("require_final") < f.events.index("close")
    assert set(f.files) == {f.plan.secret_leaf, f.plan.registry_leaf}
    assert f.plan.owner_root.startswith(PARENT + "\\")
    assert f.plan.registry_leaf == read_api.windows_owner_registry_leaf_name(INSTANCE)
    assert f.plan.staging_leaf != f.plan.registry_leaf
    assert f.seed == bytearray(32) and f.token == bytearray(43)
    assert f.cipher == bytearray(len(DUMMY_CIPHER))
    assert type(f.staged_raw) is bytes and DUMMY_TOKEN not in f.staged_raw
    assert all(DUMMY_TOKEN not in v for v in f.files.values())
    assert result.registry_sha256 == hashlib.sha256(f.files[f.plan.registry_leaf]).hexdigest()
    # Use actual inactive registry *reader* with synthetic held evidence. Never
    # open a real path/DPAPI blob or grant production authority.
    reader = RegistryReader(read_api)
    leaf = PureWindowsPath(f.plan.owner_root) / f.plan.registry_leaf
    reader.paths = tuple(str(p) for p in reversed(leaf.parents)) + (str(leaf),)
    assert len(reader.rows) == len(reader.paths)
    reader.rows = [replace(row, canonical_path=path)
                   for row, path in zip(reader.rows, reader.paths, strict=True)]
    reader.data = f.files[f.plan.registry_leaf]
    registry = reader.load(root=f.plan.owner_root)
    assert len(registry.credentials) == 1
    grant = registry.credentials[0]
    assert grant.enabled and grant.registry_revision == 1
    assert grant.permissions == (PERMISSION,) and grant.reference_source_grants == ()
    assert grant.subject_keys == ("pet:synthetic",) and grant.expires_at == f.scope.expires_at
    principal = resolve_owner_principal(
        supplied_token=DUMMY_TOKEN.decode(), device_token=DEVICE, registry=registry, now=NOW
    )
    with pytest.raises(OwnerAuthFailure):
        require_owner_scope(principal, "pet:synthetic")
    # A valid completed root is never a second provisioning opportunity.
    before = dict(f.files)
    random_count = f.random_count
    with pytest.raises(api.WindowsOwnerProvisionError):
        f.run()
    assert f.files == before and f.random_count == random_count


@pytest.mark.parametrize("mode", ["decline", "bool", "stale"])
def test_no_random_or_writes_without_exact_fresh_confirmation(api, mode):
    f = MemoryNamespace(api, scope(api))
    f.confirm_mode = mode
    with pytest.raises(api.WindowsOwnerProvisionError, match="HELD_BEFORE_CREATION"):
        f.run()
    assert f.random_count == f.protect_count == 0 and not f.root_created and not f.files


@pytest.mark.parametrize("kind", ["locked", "remote", "elevated", "wrong_sid", "unsafe_parent",
                                 "existing", "orphan"])
def test_bad_initial_session_or_existing_namespace_no_confirmation_or_writes(api, kind):
    f = MemoryNamespace(api, scope(api))
    if kind == "locked":
        f.session = replace(f.session, wts_unlocked=False)
    elif kind == "remote":
        f.session = replace(f.session, protocol_type=2)
    elif kind == "elevated":
        f.session = replace(f.session, token_elevated=True)
    elif kind == "wrong_sid":
        other = "S-1-5-21-10-20-30-9999"
        f.session = replace(f.session, token_user_sid=other, lsa_sid=other)
    elif kind == "unsafe_parent":
        f.fault = "open_parent"
    elif kind == "existing":
        f.root_created = True
    else:
        f.files["orphan"] = b"old"
    before = dict(f.files)
    with pytest.raises(api.WindowsOwnerProvisionError):
        f.run()
    assert "confirm" not in f.events and f.random_count == 0
    assert f.files == before


@pytest.mark.parametrize("event", ["confirm", "protect", "secret_after_flush", "stage_after_flush",
                                  "commit_after"])
def test_session_drift_holds_at_every_boundary_without_retry(api, event):
    f = MemoryNamespace(api, scope(api))
    f.session_change_at = event
    with pytest.raises(api.WindowsOwnerProvisionError) as error:
        f.run()
    if event in ("confirm", "protect"):
        assert not f.root_created and not f.files
    elif event == "commit_after":
        assert f.plan.registry_leaf in f.files
        assert error.value.state == "HELD_COMMIT_UNKNOWN_NO_AUTHORITY"
    else:
        assert f.root_created and f.plan.registry_leaf not in f.files
    if f.token is not None:
        assert not any(f.token)
    if f.seed is not None:
        assert not any(f.seed)


@pytest.mark.parametrize("event", ["confirm", "verify_secret", "stage_after_flush", "commit_after"])
def test_expired_scope_never_completes_provisioning(api, event):
    f = MemoryNamespace(api, scope(api))
    f.time_change_at = event
    with pytest.raises(api.WindowsOwnerProvisionError):
        f.run()
    if event == "confirm":
        assert f.random_count == 0 and not f.files
    elif event == "commit_after":
        assert f.plan.registry_leaf in f.files  # durable/unknown, never erase
    else:
        assert f.plan.registry_leaf not in f.files


@pytest.mark.parametrize("fault", [
    "random", "protect", "root_before", "root_after", "secret_before", "secret_after_flush",
    "stage_before", "stage_after_flush", "require_staged", "commit_before",
    "commit_after", "require_final", "close",
])
def test_fault_boundaries_preserve_partial_or_committed_data_without_rollback(api, fault):
    f = MemoryNamespace(api, scope(api))
    f.fault = fault
    with pytest.raises(api.WindowsOwnerProvisionError) as error:
        f.run()
    if fault in ("random", "protect", "root_before"):
        assert not f.files
    elif fault in ("commit_after", "require_final", "close"):
        assert f.plan.registry_leaf in f.files
        assert error.value.state == "HELD_COMMIT_UNKNOWN_NO_AUTHORITY"
    elif f.plan is not None:
        assert f.plan.registry_leaf not in f.files
    before = dict(f.files)
    if f.root_created:
        f.fault = None
        with pytest.raises(api.WindowsOwnerProvisionError):
            f.run()
        assert f.files == before
    for held in (f.seed, f.token, f.cipher):
        if held is not None:
            assert not any(held)


def test_wrong_fingerprint_no_registry_commit(api):
    f = MemoryNamespace(api, scope(api))
    f.fp_mismatch = True
    with pytest.raises(api.WindowsOwnerProvisionError):
        f.run()
    assert f.files == {f.plan.secret_leaf: DUMMY_CIPHER}
    assert not any(f.token) and not any(f.seed)


def test_generated_device_or_worker_collision_no_creation(api):
    for changes in ({"device_fingerprint": DUMMY_FP}, {"worker_fingerprints": (DUMMY_FP,)}):
        f = MemoryNamespace(api, scope(api, **changes))
        with pytest.raises(api.WindowsOwnerProvisionError):
            f.run()
        assert f.random_count == 1 and not any(f.seed)
        assert f.protect_count == 0 and not f.root_created and not f.files


@pytest.mark.parametrize("changes", [
    {"permission": "production.prepared_project"}, {"registry_revision": 2},
    {"registry_revision": True}, {"subject_key": "pet:*"}, {"instance_id": "../bad"},
    {"owner_sid": "S-1-5-18"}, {"official_build_sha256": "0" * 64},
])
def test_bad_plan_types_or_authority_denied(api, changes):
    with pytest.raises((ValidationError, ValueError)):
        scope(api, **changes)


def test_actual_public_opener_remains_unavailable(api):
    with pytest.raises(api.WindowsOwnerProvisionError, match="HELD_NATIVE_PROVISIONER_UNAVAILABLE"):
        api.provision_windows_owner_once()



def test_staging_helper_cannot_mutate_owner_approved_registry_bytes(api):
    f = MemoryNamespace(api, scope(api))
    actual_stage = f.stage_registry

    def mutate_then_stage(plan, registry):
        # A mutable reference lets an accidental staging implementation alter
        # the caller's authority bytes and then make all later equality
        # comparisons agree on the wrong registry. No real file operation.
        registry[:] = registry.replace(b'"registry_revision":1', b'"registry_revision":2')
        actual_stage(plan, registry)

    f.stage_registry = mutate_then_stage
    with pytest.raises(api.WindowsOwnerProvisionError):
        f.run()
    assert f.plan.registry_leaf not in f.files, (
        "WINDOWS_OWNER_PROVISION_REGISTRY_MUTATION_RED: changed grant committed"
    )



@pytest.mark.parametrize("kind", ["short_seed", "raw_cipher", "embedded_raw_cipher"])
def test_malformed_entropy_or_plaintext_protector_never_creates_files(api, kind):
    f = MemoryNamespace(api, scope(api))

    def bad_random():
        f.random_count += 1
        f.seed = bytearray(b"dummy")
        return f.seed

    def bad_protect(token):
        f.protect_count += 1
        f.token = token
        f.cipher = bytearray(token if kind == "raw_cipher" else b"cipher" + token)
        return f.cipher

    if kind == "short_seed":
        f.random32 = bad_random
    else:
        f.protect = bad_protect
    with pytest.raises(api.WindowsOwnerProvisionError):
        f.run()
    assert not f.root_created and not f.files
    assert not any(f.seed)
    if f.token is not None:
        assert not any(f.token) and not any(f.cipher)
