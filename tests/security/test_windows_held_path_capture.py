"""CPU fixtures only: injected handles and synthetic ACL byte buffers."""
import ctypes as ct
from dataclasses import asdict, replace
from importlib import import_module
from pathlib import PureWindowsPath
from unittest import TestCase
from unittest.mock import patch

from picotoopet_core.security.windows_local_console import AceEvidence, PathEvidence

try:
    capture = import_module("picotoopet_core.security.windows_held_path_capture")
except ModuleNotFoundError as exc:
    if exc.name != "picotoopet_core.security.windows_held_path_capture":
        raise
    capture = None

USER = "S-1-5-21-101-102-103-1001"
OTHER = "S-1-5-21-101-102-103-1002"
SYSTEM = "S-1-5-18"
DB = r"C:\Users\owner\Core\core.db"
DENIAL = "PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"
PATHS = tuple(str(p) for p in reversed(PureWindowsPath(DB).parents)) + (DB,)


def row(index, **changes):
    leaf = index == len(PATHS) - 1
    return replace(PathEvidence(
        canonical_path=PATHS[index],
        kind="file" if leaf else "directory",
        fixed_local=True,
        filesystem="NTFS",
        volume=12,
        file_id=30 + index,
        links=1,
        reparse=False,
        case_sensitive=None if leaf else False,
        held_without_delete_share=True,
        owner_sid=SYSTEM if index < 2 else USER,
        dacl=(AceEvidence(0, 0, 0x001F01FF, USER), AceEvidence(0, 0, 0x001200A9, OTHER)),
    ), **changes)


class FakeApi:
    def __init__(self):
        self.rows = [row(index) for index in range(len(PATHS))]
        self.opened = []
        self.closed = []
        self.observed = []
        self.fail_open_at = None
        self.fail_close_at = None
        self.fail_observe_at = None
        self.interrupt_close_at = None

    def open(self, path, directory):
        index = PATHS.index(path)
        if index == self.fail_open_at:
            raise OSError("not for display")
        if directory != (index != len(PATHS) - 1):
            raise AssertionError("wrong open type")
        self.opened.append(index)
        return index + 100

    def observe(self, handle, path, directory):
        index = handle - 100
        self.observed.append(index)
        if path != PATHS[index] or directory != (index != len(PATHS) - 1):
            raise AssertionError("wrong observe binding")
        if index == self.fail_observe_at:
            raise OSError("not for display")
        return self.rows[index]

    def close(self, handle):
        index = handle - 100
        self.closed.append(index)
        if index == self.interrupt_close_at:
            raise KeyboardInterrupt()
        if index == self.fail_close_at:
            raise OSError("not for display")


def raw_sid(*sub):
    return bytes((1, len(sub), 0, 0, 0, 0, 0, 5)) + b"".join(
        value.to_bytes(4, "little") for value in sub
    )


def raw_ace(ace_type=0, flags=0, mask=0x1200A9):
    payload = mask.to_bytes(4, "little") + raw_sid(21, 101, 102, 103, 1001)
    return bytes((ace_type, flags)) + (len(payload) + 4).to_bytes(2, "little") + payload


def raw_acl(*aces, free=0, declared_count=None):
    used = b"".join(aces)
    count = len(aces) if declared_count is None else declared_count
    return (b"\x02\x00" + (len(used) + 8 + free).to_bytes(2, "little")
            + count.to_bytes(2, "little") + b"\x00\x00" + used)


class WindowsHeldPathCaptureTests(TestCase):
    def setUp(self):
        self.assertIsNotNone(capture, "WINDOWS_HELD_PATH_CAPTURE_RED: collector absent")

    def deny_open(self, api):
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$") as failure:
            capture._HeldPathLease(DB, api)
        self.assertNotIn("not for display", str(failure.exception))

    def test_exact_chain_acquired_in_order_and_rechecked_held_metadata(self):
        api = FakeApi()
        with capture._HeldPathLease(DB, api) as lease:
            self.assertEqual(lease.sample(), tuple(api.rows))
            self.assertEqual(lease._require_acl_for_sid(USER), tuple(api.rows))
            self.assertEqual(api.opened, list(range(len(PATHS))))
            self.assertEqual(api.closed, [])
        self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            lease.sample()

    def test_invalid_namespace_fails_before_opening_any_later_descendant(self):
        for index, changes in (
            (0, {"fixed_local": False}),
            (0, {"filesystem": "FAT32"}),
            (1, {"canonical_path": r"C:\USERS"}),
            (1, {"reparse": True}),
            (1, {"case_sensitive": True}),
            (2, {"volume": 13}),
            (2, {"file_id": 31}),
            (2, {"held_without_delete_share": False}),
            (3, {"kind": "file"}),
            (4, {"links": 2}),
            (4, {"file_id": 0}),
            (4, {"dacl": None}),
            (4, {"dacl": (AceEvidence(9, 0, 1, USER),)}),
        ):
            with self.subTest(index=index, changes=changes):
                api = FakeApi()
                api.rows[index] = row(index, **changes)
                self.deny_open(api)
                self.assertEqual(api.opened, list(range(index + 1)))
                self.assertEqual(api.closed, list(reversed(range(index + 1))))

    def test_foreign_unsafe_acl_is_metadata_not_authority(self):
        api = FakeApi()
        api.rows[3] = row(3, dacl=(AceEvidence(0, 0, 0x001F01FF, USER),
                                  AceEvidence(0, 0, 0x40, OTHER)))
        lease = capture._HeldPathLease(DB, api)
        self.assertEqual(lease.sample(), tuple(api.rows))
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            lease._require_acl_for_sid(USER)
        self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))

    def test_unknown_sid_acl_or_handle_change_invalidates_lease(self):
        for changes in (
            {"owner_sid": "unknown"},
            {"dacl": (AceEvidence(0, 0, 0x02000000, USER),)},
            {"dacl": (AceEvidence(0, 0, 1, OTHER),)},
            {"file_id": 999},
            {"reparse": True},
        ):
            with self.subTest(changes=changes):
                api = FakeApi()
                lease = capture._HeldPathLease(DB, api)
                api.rows[4] = row(4, **changes)
                with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
                    lease.sample()
                self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))

    def test_open_observe_and_close_failure_release_all_owned_handles(self):
        for setting, limit in (("fail_open_at", 2), ("fail_observe_at", 3)):
            with self.subTest(setting=setting):
                api = FakeApi()
                setattr(api, setting, limit)
                self.deny_open(api)
                self.assertEqual(api.closed, list(reversed(api.opened)))
        api = FakeApi()
        lease = capture._HeldPathLease(DB, api)
        api.fail_close_at = 3
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            lease.close()
        self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))
        lease.close()

    def test_acl_complete_exact_bytes_and_known_simple_ace_only(self):
        ace0 = raw_ace()
        ace1 = raw_ace(ace_type=1, flags=0x10, mask=2)
        data = raw_acl(ace0, ace1, free=12)
        expected = (AceEvidence(0, 0, 0x1200A9, USER), AceEvidence(1, 0x10, 2, USER))
        self.assertEqual(capture._decode_acl(data, 2, 12), expected)
        for bad, count, free in (
            (raw_acl(ace0, declared_count=2), 2, 0),
            (raw_acl(raw_ace(ace_type=9)), 1, 0),
            (raw_acl(raw_ace(flags=0x80)), 1, 0),
            (raw_acl(raw_ace(mask=0x02000000)), 1, 0),
            (raw_acl(ace0)[:-1], 1, 0),
            (raw_acl(ace0) + b"\x00", 1, 0),
            (raw_acl(), 0, 0),
        ):
            with (self.subTest(size=len(bad)),
                  self.assertRaisesRegex(ValueError, "^" + DENIAL + "$")):
                capture._decode_acl(bad, count, free)


    def test_close_interrupt_still_releases_remaining_owned_handles(self):
        api = FakeApi()
        lease = capture._HeldPathLease(DB, api)
        api.interrupt_close_at = 3
        with self.assertRaises(KeyboardInterrupt):
            lease.close()
        self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            lease.sample()

    def test_native_open_flags_are_metadata_only_no_delete_share(self):
        api = capture._NativePathApi.__new__(capture._NativePathApi)
        calls = []
        api._create = lambda *args: calls.append(args) or 123
        self.assertEqual(api.open(PATHS[0], True), 123)
        self.assertEqual(api.open(PATHS[-1], False), 123)
        self.assertEqual(calls, [
            ("\\\\?\\" + PATHS[0], 0x20080, 3, None, 3, 0x02200000, None),
            ("\\\\?\\" + PATHS[-1], 0x20080, 3, None, 3, 0x00200000, None),
        ])

    def test_native_security_descriptor_mock_frees_exact_buffer_and_checks_bounds(self):
        for mode in ("valid", "pointer", "type", "native_failure"):
            with self.subTest(mode=mode):
                self._check_security_fixture(mode)

    def _check_security_fixture(self, mode):
        api = capture._NativePathApi.__new__(capture._NativePathApi)
        sid = raw_sid(21, 101, 102, 103, 1001)
        acl = raw_acl(raw_ace(ace_type=9 if mode == "type" else 0))
        # contiguous native-shaped descriptor-shaped synthetic bytes, not an OS ACL
        packed = b"\x00" * 20 + sid + acl
        buffer = ct.create_string_buffer(packed)
        base = ct.addressof(buffer)
        calls = []
        freed = []

        def security(handle, object_type, flags, owner, group, dacl, sacl, descriptor):
            calls.append((handle, object_type, flags, group, sacl))
            ct.cast(owner, ct.POINTER(ct.c_void_p))[0] = base + 20
            ct.cast(dacl, ct.POINTER(ct.c_void_p))[0] = (
                base + len(packed) + 1 if mode == "pointer" else base + 20 + len(sid)
            )
            ct.cast(descriptor, ct.POINTER(ct.c_void_p))[0] = base
            return 5 if mode == "native_failure" else 0

        def control(_descriptor, flags, revision):
            ct.cast(flags, ct.POINTER(ct.c_uint16))[0] = 0x8004
            ct.cast(revision, ct.POINTER(ct.c_uint32))[0] = 1
            return 1

        def acl_info(_acl, info, size, kind):
            self.assertEqual((size, kind), (12, 2))
            result = ct.cast(info, ct.POINTER(capture._AclSize)).contents
            result.ace_count, result.used, result.free = 1, len(acl), 0
            return 1

        api._get_security = security
        api._valid_sd = lambda _descriptor: 1
        api._sd_length = lambda _descriptor: len(packed)
        api._sd_control = control
        api._valid_sid = lambda _owner: 1
        api._sid_length = lambda _owner: len(sid)
        api._valid_acl = lambda _acl: 1
        api._acl_info = acl_info
        api._local_free = lambda descriptor: freed.append(descriptor.value) or 0
        if mode == "valid":
            self.assertEqual(api._security(123), (USER, (AceEvidence(0, 0, 0x1200A9, USER),)))
        else:
            with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
                api._security(123)
        self.assertEqual(calls, [(123, 1, 5, None, None)])
        self.assertEqual(freed, [base])


    def test_acl_policy_interrupt_after_first_row_closes_every_handle(self):
        api = FakeApi()
        lease = capture._HeldPathLease(DB, api)
        original = capture._check_acl
        checked = []

        def check(row, sid, *, protected):
            checked.append(protected)
            if len(checked) == 2:
                raise KeyboardInterrupt()
            return original(row, sid, protected=protected)

        with (patch.object(capture, "_check_acl", side_effect=check),
              self.assertRaises(KeyboardInterrupt)):
            lease._require_acl_for_sid(USER)
        self.assertEqual(checked, [False, False])
        self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            lease.sample()

    def test_private_first_denial_bucket_contains_only_role_and_category(self):
        user_full = AceEvidence(0, 0, 0x001F01FF, USER)
        foreign_create = AceEvidence(0, 0, 0x001200AF, OTHER)
        foreign_delete = AceEvidence(0, 0, 0x40, OTHER)
        foreign_acl = AceEvidence(0, 0, 0x00040000, OTHER)
        foreign_generic = AceEvidence(0, 0, 0x40000000, OTHER)
        foreign_attr = AceEvidence(0, 0, 0x100, OTHER)
        cases = (
            (3, {"owner_sid": SYSTEM}, "parent", "owner_mismatch"),
            (4, {"owner_sid": OTHER}, "leaf", "owner_mismatch"),
            (1, {"owner_sid": OTHER}, "ancestor", "owner_mismatch"),
            (0, {"dacl": (user_full, foreign_create)}, "ancestor", "ancestor_create_only"),
            (1, {"dacl": (user_full, foreign_create, foreign_delete)},
             "ancestor", "dangerous_delete"),
            (1, {"dacl": (user_full, foreign_create, foreign_acl)},
             "ancestor", "dangerous_acl_owner_write"),
            (1, {"dacl": (user_full, foreign_create, foreign_generic)},
             "ancestor", "dangerous_rights"),
            (1, {"dacl": (user_full, foreign_create, foreign_attr)},
             "ancestor", "dangerous_rights"),
            (3, {"dacl": (user_full, foreign_create)}, "parent", "dangerous_rights"),
            (4, {"dacl": (AceEvidence(0, 0, 1, OTHER),)}, "leaf", "unknown"),
        )
        for index, changes, role, category in cases:
            with self.subTest(index=index, role=role, category=category):
                api = FakeApi()
                api.rows[index] = row(index, **changes)
                lease = capture._HeldPathLease(DB, api)
                with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
                    lease._require_acl_for_sid(USER)
                self.assertEqual(asdict(lease._acl_denial), {"role": role, "category": category})
                self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))
                with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
                    lease._require_acl_for_sid(USER)
                self.assertEqual(asdict(lease._acl_denial), {"role": role, "category": category})

    def test_unknown_policy_exception_is_never_classified_as_create_only(self):
        api = FakeApi()
        lease = capture._HeldPathLease(DB, api)
        with (patch.object(capture, "_check_acl", side_effect=ValueError("unknown detail")),
              self.assertRaisesRegex(ValueError, "^" + DENIAL + "$")):
            lease._require_acl_for_sid(USER)
        self.assertEqual(asdict(lease._acl_denial), {"role": "ancestor", "category": "unknown"})
        self.assertEqual(api.closed, list(reversed(range(len(PATHS)))))
