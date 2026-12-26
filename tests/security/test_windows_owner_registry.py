"""Inactive registry adapter tests: invented Windows paths, ACLs and fingerprints only."""

from __future__ import annotations

import ctypes as ct
import hashlib
import json
from dataclasses import replace
from datetime import UTC, datetime, timedelta
from pathlib import PureWindowsPath

import pytest

from picotoopet_core.security.owner_principal import (
    OwnerAuthFailure,
    owner_token_fingerprint,
    resolve_owner_principal,
)
from picotoopet_core.security.windows_local_console import AceEvidence, PathEvidence

ROOT = r"C:\Users\synthetic\Core\OwnerReview"
INSTANCE = "Synthetic.Core.A"
USER = "S-1-5-21-10-20-30-1001"
OTHER = "S-1-5-21-10-20-30-1002"
SYSTEM = "S-1-5-18"
DEVICE = "synthetic-device-never-owner"
DEVICE_SHA = owner_token_fingerprint(DEVICE)
WORKER = hashlib.sha256(b"synthetic-worker-separate").hexdigest()
OWNER = "a" * 64
NOW = datetime(2040, 1, 1, tzinfo=UTC)
SCHEMA = "picotoopet.windows-owner-review-registry/1"
PERMISSION = "diagnostic.terminal_disposition"


def leaf_name(instance=INSTANCE):
    return hashlib.sha256(
        b"PicotooPet.WindowsOwnerReview.Registry.v1\0" + instance.encode("ascii")
    ).hexdigest() + ".owner-registry.json"


def grant(credential="owner-1", token=OWNER, *, enabled=True, expires=NOW + timedelta(hours=1)):
    return {
        "credential_id": credential, "actor_id": "actor-" + credential,
        "token_sha256": owner_token_fingerprint(token), "subject_keys": ["pet:synthetic"],
        "permissions": [PERMISSION], "reference_source_grants": [],
        "enabled": enabled, "registry_revision": 7,
        "expires_at": expires.isoformat() if expires is not None else None,
    }


def document(*grants, instance=INSTANCE):
    return {"schema_version": SCHEMA, "instance_id": instance,
            "registry": {"schema_version": "owner_review_registry.v1",
                         "credentials": list(grants or (grant(),))}}


def raw(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":")).encode()


def test_windows_owner_registry_exact_component_exists():
    try:
        import picotoopet_core.config.windows_owner_registry  # noqa: F401
    except ModuleNotFoundError as exc:
        if exc.name != "picotoopet_core.config.windows_owner_registry":
            raise
        pytest.fail("WINDOWS_OWNER_REGISTRY_RED: inactive protected reader absent")


@pytest.fixture
def api():
    from picotoopet_core.config import windows_owner_registry
    return windows_owner_registry


class RegistryReader:
    """No Windows API, real ACL/held lease validation exercised with synthetic rows."""

    def __init__(self, api, doc=None):
        self.api = api
        self.data = raw(doc if doc is not None else document())
        self.live_time = NOW
        p = PureWindowsPath(ROOT) / leaf_name()
        self.paths = tuple(str(parent) for parent in reversed(p.parents)) + (str(p),)
        self.rows = [
            PathEvidence(
                path, "directory" if i < len(self.paths) - 1 else "file", True, "NTFS",
                6, 90 + i, 1, False, False if i < len(self.paths) - 1 else None, True,
                SYSTEM if i < 2 else USER,
                (AceEvidence(0, 0, 0x001F01FF, USER),
                 AceEvidence(0, 0, 0x001200A9, OTHER)) if i < len(self.paths) - 2
                else (AceEvidence(0, 0, 0x001F01FF, USER),),
            )
            for i, path in enumerate(self.paths)
        ]
        self.opened = []
        self.closed = []
        self.reads = []
        self.verifications = []
        self.on_read = None
        self.on_verify = None
        self.verdicts = {}

    def open(self, path, directory):
        i = self.paths.index(path)
        assert directory == (i < len(self.paths) - 1)
        self.opened.append(i)
        return 200 + i

    def observe(self, handle, path, directory):
        i = handle - 200
        assert self.paths[i] == path
        return self.rows[i]

    def close(self, handle):
        self.closed.append(handle - 200)

    def read_registry(self, handle):
        self.reads.append(handle)
        data = bytearray(self.data)
        if self.on_read is not None:
            self.on_read()
        return data

    def verify(self, root, instance, credential, sid, fingerprint):
        # Registry leaf and every ancestor must still be held when DPAPI is sampled.
        assert self.closed == []
        self.verifications.append((root, instance, credential, sid, fingerprint))
        if self.on_verify is not None:
            self.on_verify()
        return self.verdicts.get(credential, True)

    def load(self, *, instance=INSTANCE, root=ROOT, sid=USER,
             device=DEVICE_SHA, workers=(WORKER,)):
        return self.api._load_windows_owner_review_registry(
            root, instance, sid, device, workers, lambda: self, self.verify,
            clock=lambda: self.live_time,
        )


def test_exact_registry_name_instance_binding_and_current_principal(api):
    f = RegistryReader(api)
    assert api.windows_owner_registry_leaf_name(INSTANCE) == leaf_name()
    assert api.windows_owner_registry_leaf_name(INSTANCE.lower()) != leaf_name()
    result = f.load()
    assert len(result.credentials) == 1
    cfg = result.credentials[0]
    assert cfg.enabled and cfg.registry_revision == 7 and cfg.expires_at > NOW
    assert cfg.subject_keys == ("pet:synthetic",)
    assert cfg.permissions == (PERMISSION,)
    assert f.verifications == [(ROOT, INSTANCE, "owner-1", USER, owner_token_fingerprint(OWNER))]
    assert f.opened == list(range(len(f.paths)))
    assert len(f.reads) == 2 and len(set(f.reads)) == 1
    assert f.closed == list(reversed(range(len(f.paths))))
    # Existing principal resolver, not a new Windows authority or raw token return.
    assert OWNER not in result.model_dump_json()
    principal = resolve_owner_principal(
        supplied_token=OWNER, device_token=DEVICE, registry=result, now=NOW
    )
    assert principal.registry_revision == 7 and principal.permissions == (PERMISSION,)
    with pytest.raises(OwnerAuthFailure, match="DEVICE_TOKEN_FORBIDDEN"):
        resolve_owner_principal(
            supplied_token=DEVICE, device_token=DEVICE, registry=result, now=NOW
        )


def test_disabled_expired_and_missing_dpapi_are_not_enabled(api):
    f = RegistryReader(api, document(
        grant(), grant("owner-2", "b" * 64),
        grant("owner-3", "c" * 64, enabled=False, expires=None),
        grant("owner-4", "d" * 64, expires=NOW),
    ))
    f.verdicts["owner-2"] = False
    result = f.load()
    assert [g.enabled for g in result.credentials] == [True, False, False, False]
    assert [x[2] for x in f.verifications] == ["owner-1", "owner-2"]
    assert all(g.registry_revision == 7 for g in result.credentials)
    assert f.closed == list(reversed(range(len(f.paths))))


def test_grant_expiring_during_verification_is_disabled(api):
    f = RegistryReader(api, document(grant(expires=NOW + timedelta(seconds=1))))
    f.on_verify = lambda: setattr(f, "live_time", NOW + timedelta(seconds=1))
    assert [g.enabled for g in f.load().credentials] == [False]


@pytest.mark.parametrize("kind", ["device", "worker", "bad_device", "bad_worker", "bad_instance",
                                 "bad_sid", "path_alias"])
def test_device_worker_and_invalid_profile_do_not_verify_credentials(api, kind):
    value = grant()
    kw = {}
    if kind in ("device", "worker"):
        value["token_sha256"] = owner_token_fingerprint(DEVICE) if kind == "device" else WORKER
    elif kind == "bad_device":
        kw["device"] = "0" * 64
    elif kind == "bad_worker":
        kw["workers"] = ("not-a-fingerprint",)
    elif kind == "bad_instance":
        kw["instance"] = "../foreign"
    elif kind == "bad_sid":
        kw["sid"] = SYSTEM
    else:
        kw["root"] = r"C:\Users\SYNTH~1\Core\OwnerReview"
    f = RegistryReader(api, document(value))
    assert f.load(**kw).credentials == ()
    assert f.verifications == []
    if kind not in ("device", "worker"):
        assert f.opened == [] and f.reads == []


@pytest.mark.parametrize("kind", ["different_instance", "schema", "extra", "unknown_permission",
                                 "enabled_coercion", "revision_coercion", "naive_expiry",
                                 "missing_expiry", "missing_revision", "plaintext",
                                 "duplicate", "nested_duplicate", "oversized", "malformed"])
def test_strict_existing_registry_contract_fails_closed_before_secret(api, kind):
    value = document()
    item = value["registry"]["credentials"][0]
    if kind == "different_instance":
        value["instance_id"] = INSTANCE.lower()
    elif kind == "schema":
        value["registry"]["schema_version"] = "foreign"
    elif kind == "extra":
        value["unreviewed"] = True
    elif kind == "unknown_permission":
        item["permissions"] = ["terminal.*"]
    elif kind == "enabled_coercion":
        item["enabled"] = "true"
    elif kind == "revision_coercion":
        item["registry_revision"] = "7"
    elif kind == "naive_expiry":
        item["expires_at"] = "2040-01-01T01:00:00"
    elif kind == "missing_expiry":
        item["expires_at"] = None
    elif kind == "missing_revision":
        del item["registry_revision"]
    elif kind == "plaintext":
        item["token"] = OWNER
    f = RegistryReader(api, value)
    if kind == "duplicate":
        f.data = f.data.replace(b'"instance_id":', b'"instance_id":"foreign","instance_id":')
    elif kind == "nested_duplicate":
        f.data = f.data.replace(b'"enabled":', b'"enabled":false,"enabled":')
    elif kind == "oversized":
        f.data = b" " * 65537
    elif kind == "malformed":
        f.data = b"\xff{"
    assert f.load().credentials == ()
    assert f.verifications == []


@pytest.mark.parametrize("kind", ["foreign_read_leaf", "foreign_read_parent", "foreign_write",
                                 "reparse", "hardlink", "canonical_alias", "owner_mismatch"])
def test_unsafe_registry_custody_denies_before_bytes(api, kind):
    f = RegistryReader(api)
    index = -2 if kind == "foreign_read_parent" else -3 if kind == "foreign_write" else -1
    row = f.rows[index]
    if kind.startswith("foreign"):
        mask = 0x1200A9 if "read" in kind else 0x40000000
        f.rows[index] = replace(row, dacl=row.dacl + (AceEvidence(0, 0, mask, OTHER),))
    elif kind == "reparse":
        f.rows[index] = replace(row, reparse=True)
    elif kind == "hardlink":
        f.rows[index] = replace(row, links=2)
    elif kind == "canonical_alias":
        f.rows[index] = replace(row, canonical_path=row.canonical_path.upper())
    else:
        f.rows[index] = replace(row, owner_sid=OTHER)
    assert f.load().credentials == ()
    assert f.reads == [] and f.verifications == []


@pytest.mark.parametrize(
    "kind", ["after_read_id", "late_id", "late_acl", "late_bytes", "clock_back"],
)
def test_late_drift_disables_every_grant_and_closes_held_registry(api, kind):
    f = RegistryReader(api)
    if kind == "after_read_id":
        f.on_read = lambda: f.rows.__setitem__(-1, replace(f.rows[-1], file_id=888))
    elif kind == "late_id":
        f.on_verify = lambda: f.rows.__setitem__(-1, replace(f.rows[-1], file_id=888))
    elif kind == "late_acl":
        f.on_verify = lambda: f.rows.__setitem__(
            -2, replace(f.rows[-2], dacl=f.rows[-2].dacl + (AceEvidence(0, 0, 0x1200A9, OTHER),))
        )
    elif kind == "late_bytes":
        f.on_verify = lambda: setattr(f, "data", f.data.replace(b'"registry_revision":7',
                                                               b'"registry_revision":8'))
    else:
        f.on_verify = lambda: setattr(f, "live_time", NOW - timedelta(seconds=1))
    assert f.load().credentials == ()
    assert f.closed == list(reversed(range(len(f.paths))))
    if kind == "after_read_id":
        assert f.verifications == []


def test_native_registry_reads_same_handle_with_exact_bounded_reset(api):
    reader = api._NativeRegistryPathApi.__new__(api._NativeRegistryPathApi)
    data = b"{}"
    calls = []
    retained = []

    def seek(handle, distance, pointer, mode):
        calls.append(("seek", handle, distance, mode))
        ct.cast(pointer, ct.POINTER(ct.c_int64))[0] = 0
        return 1

    def info(handle, info_class, target):
        calls.append(("info", handle, info_class))
        target.end_of_file = len(data)
        target.links = 1
        target.directory = 0
        target.delete_pending = 0

    def read(handle, buffer, size, used, overlapped):
        calls.append(("read", handle, size, overlapped))
        retained.append(buffer)
        ct.memmove(buffer, data, len(data))
        ct.cast(used, ct.POINTER(ct.c_uint32))[0] = len(data)
        return 1

    reader._seek_file = seek
    reader._info = info
    reader._read_file = read
    assert reader.read_registry(321) == bytearray(data)
    assert reader.read_registry(321) == bytearray(data)
    expected = [("seek", 321, 0, 0), ("info", 321, 1), ("read", 321, 65537, None),
                ("info", 321, 1)]
    assert calls == expected * 2
    assert all(all(value == 0 for value in b) for b in retained)



@pytest.mark.parametrize("fault", ["seek_failed", "seek_nonzero", "size_over", "size_drift",
                                  "read_count"])
def test_native_registry_reader_denies_bad_seek_size_or_count(api, fault):
    reader = api._NativeRegistryPathApi.__new__(api._NativeRegistryPathApi)
    data = b"{}"
    counts = {"info": 0, "read": 0}
    retained = []

    def seek(_handle, _distance, pointer, _mode):
        ct.cast(pointer, ct.POINTER(ct.c_int64))[0] = 1 if fault == "seek_nonzero" else 0
        return 0 if fault == "seek_failed" else 1

    def info(_handle, _info_class, target):
        counts["info"] += 1
        target.end_of_file = (65537 if fault == "size_over" else
                              len(data) + 1 if fault == "size_drift" and counts["info"] > 1
                              else len(data))
        target.links = 1
        target.directory = 0
        target.delete_pending = 0

    def read(_handle, buffer, _size, used, _overlapped):
        counts["read"] += 1
        retained.append(buffer)
        ct.memmove(buffer, data, len(data))
        ct.cast(used, ct.POINTER(ct.c_uint32))[0] = len(data) + (fault == "read_count")
        return 1

    reader._seek_file = seek
    reader._info = info
    reader._read_file = read
    with pytest.raises(ValueError):
        reader.read_registry(321)
    assert counts["read"] == int(fault in ("size_drift", "read_count"))
    assert all(all(value == 0 for value in b) for b in retained)


def test_registry_revision_read_is_fresh_and_requires_literal_boolean(api):
    first = RegistryReader(api).load()
    changed = document()
    changed["registry"]["credentials"][0]["registry_revision"] = 8
    second = RegistryReader(api, changed)
    assert second.load().credentials[0].registry_revision == 8
    assert first.credentials[0].registry_revision == 7
    # A truthy non-boolean codec result is not verified DPAPI evidence.
    third = RegistryReader(api, changed)
    third.verdicts["owner-1"] = 1
    assert not third.load().credentials[0].enabled
