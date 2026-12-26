"""Pure fake own-session API; no WTS/token/LSA call or actual account access."""
import ctypes as ct
from dataclasses import replace
from importlib import import_module
from unittest import TestCase

try:
    capture = import_module("picotoopet_core.security.windows_console_session_capture")
except ModuleNotFoundError as exc:
    if exc.name != "picotoopet_core.security.windows_console_session_capture":
        raise
    capture = None

USER = "S-1-5-21-101-102-103-1001"
OTHER = "S-1-5-21-101-102-103-1002"
DENIAL = "PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"


class FakeApi:
    def __init__(self):
        self.proc = capture._ProcessFacts(73, 2, 2, (20, 73), True, True)
        self.tok = capture._TokenFacts(USER, 2, 17921, False, 0x2000, False)
        self.logon = capture._LsaFacts(17921, 2, 2, USER, ("DESKTOP", "owner"))
        self.console = capture._WtsFacts(2, 0, True, 0, ("DESKTOP", "owner"))
        self.calls = []
        self.fail = None
        self.late_process = None
        self.late_token = None
        self.late_wts = None

    def process(self):
        self.calls.append(("process",))
        if self.fail == "process":
            raise OSError("not for display")
        if self.late_process is not None and self.calls.count(("process",)) > 1:
            return self.late_process
        return self.proc

    def token(self):
        self.calls.append(("token",))
        if self.fail == "token":
            raise OSError("not for display")
        if self.late_token is not None and self.calls.count(("token",)) > 1:
            return self.late_token
        return self.tok

    def own_logon(self, auth_id):
        self.calls.append(("own_logon", auth_id))
        if self.fail == "lsa":
            raise OSError("not for display")
        return self.logon

    def own_wts(self, session_id):
        self.calls.append(("own_wts", session_id))
        if self.fail == "wts":
            raise OSError("not for display")
        if self.late_wts is not None and self.calls.count(("own_wts", session_id)) > 1:
            return self.late_wts
        return self.console


class WindowsOwnSessionCaptureTests(TestCase):
    def setUp(self):
        self.assertIsNotNone(capture, "WINDOWS_OWN_SESSION_CAPTURE_RED: collector absent")

    def denied(self, api):
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$") as err:
            capture._collect_own_session(api)
        self.assertNotIn("not for display", str(err.exception))

    def test_exact_session_uses_only_own_luid_and_current_physical_session(self):
        api = FakeApi()
        observed = capture._collect_own_session(api)
        self.assertEqual(observed.token_user_sid, USER)
        self.assertEqual(observed.token_auth_id, 17921)
        self.assertEqual(observed.wts_console_session, 2)
        self.assertTrue(observed.wts_unlocked)
        self.assertEqual(
            api.calls, [("process",), ("token",), ("own_wts", 2),
                        ("own_logon", 17921), ("token",), ("own_wts", 2), ("process",)],
        )

    def test_non_console_and_invalid_input_stop_before_token_and_wts(self):
        for changes in (
            {"session": 3}, {"active_session": 0xFFFFFFFF},
            {"active_session": 0}, {"stdin_console": False}, {"stdout_console": False},
            {"console_pids": (20,)},
        ):
            with self.subTest(changes=changes):
                api = FakeApi()
                api.proc = replace(api.proc, **changes)
                self.denied(api)
                self.assertEqual(api.calls, [("process",)])

    def test_elevated_impersonated_or_unbound_token_never_queries_lsa(self):
        for changes in (
            {"session": 6}, {"auth_id": 0}, {"elevated": True},
            {"impersonating": True}, {"integrity_rid": 0x3000},
        ):
            with self.subTest(changes=changes):
                api = FakeApi()
                api.tok = replace(api.tok, **changes)
                self.denied(api)
                self.assertEqual(api.calls, [("process",), ("token",)])

    def test_locked_remote_or_other_session_wts_denies_before_lsa(self):
        for changes in (
            {"session": 3}, {"state": 4}, {"unlocked": False}, {"protocol": 2},
        ):
            with self.subTest(changes=changes):
                api = FakeApi()
                api.console = replace(api.console, **changes)
                self.denied(api)
                self.assertEqual(api.calls, [("process",), ("token",), ("own_wts", 2)])

    def test_lsa_must_bind_own_auth_sid_session_and_account(self):
        for changes in (
            {"auth_id": 17922}, {"sid": OTHER}, {"session": 3},
            {"logon_type": 10}, {"account": ("REMOTE", "owner")},
        ):
            with self.subTest(changes=changes):
                api = FakeApi()
                api.logon = replace(api.logon, **changes)
                self.denied(api)
                self.assertIn(("own_logon", 17921), api.calls)
        api = FakeApi()
        api.late_process = replace(api.proc, active_session=3)
        self.denied(api)

    def test_failed_api_is_sanitized_no_fallback(self):
        for name in ("process", "token", "lsa", "wts"):
            with self.subTest(name=name):
                api = FakeApi()
                api.fail = name
                self.denied(api)

    def test_binary_sid_bounds_and_exact_canonical_format(self):
        raw = bytes((1, 2, 0, 0, 0, 0, 0, 5)) + (21).to_bytes(4, "little") + (1).to_bytes(
            4, "little",
        )
        self.assertEqual(capture._decode_sid(raw), "S-1-5-21-1")
        for bad in (raw[:-1], raw + b"\x00", bytes((2,)) + raw[1:],
                    raw[:1] + bytes((16,)) + raw[2:]):
            with (self.subTest(length=len(bad)),
                  self.assertRaisesRegex(ValueError, "^" + DENIAL + "$")):
                capture._decode_sid(bad)

    def test_fixed_utf16_payload_validation(self):
        self.assertEqual(capture._decode_name("owner".encode("utf-16-le"), terminated=False),
                         "owner")
        self.assertEqual(capture._decode_name("owner\0".encode("utf-16-le"), terminated=True),
                         "owner")
        for bad, terminated in ((b"x", False), (b"\x00\x00", False),
                                ("owner".encode("utf-16-le"), True),
                                ("a\0b".encode("utf-16-le"), False),
                                (b"x\x00" * 300, False)):
            with (self.subTest(length=len(bad), terminated=terminated),
                  self.assertRaisesRegex(ValueError, "^" + DENIAL + "$")):
                capture._decode_name(bad, terminated=terminated)


    def test_late_token_or_locked_wts_change_denies_without_retry(self):
        api = FakeApi()
        api.late_token = replace(api.tok, auth_id=17922)
        self.denied(api)
        self.assertEqual(api.calls.count(("token",)), 2)
        api = FakeApi()
        api.late_wts = replace(api.console, unlocked=False)
        self.denied(api)
        self.assertEqual(api.calls.count(("own_wts", 2)), 2)

    def test_wts_native_buffer_mock_is_local_bounded_and_always_freed(self):
        for success, reported_size in ((1, 2), (1, 65537), (0, 2)):
            with self.subTest(success=success, reported_size=reported_size):
                api = capture._NativeSessionApi.__new__(capture._NativeSessionApi)
                buf = ct.create_string_buffer(b"AB")
                released = []
                calls = []

                def query(server, session_id, info_class, pointer, size, *,
                          calls=calls, buf=buf, reported_size=reported_size, success=success):
                    calls.append((server, session_id, info_class))
                    ct.cast(pointer, ct.POINTER(ct.c_void_p))[0] = ct.addressof(buf)
                    ct.cast(size, ct.POINTER(ct.c_uint32))[0] = reported_size
                    return success

                api._wts_query = query
                api._wts_free = lambda pointer, released=released: released.append(pointer.value)
                if success and reported_size <= 65536:
                    self.assertEqual(api._wts_bytes(16), b"AB")
                else:
                    with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
                        api._wts_bytes(16)
                self.assertEqual(calls, [(None, 0xFFFFFFFF, 16)])
                self.assertEqual(released, [ct.addressof(buf)])

    def test_lsa_native_mock_uses_exact_luid_frees_declared_buffer_on_denial(self):
        api = capture._NativeSessionApi.__new__(capture._NativeSessionApi)
        row = capture._LsaSessionPrefix()
        row.size = ct.sizeof(row)
        row.auth = capture._Luid(99, 0)  # differs from requested
        observed = []
        freed = []

        def query(luid, output):
            observed.append(ct.cast(luid, ct.POINTER(capture._Luid)).contents.integer())
            ct.cast(output, ct.POINTER(ct.c_void_p))[0] = ct.addressof(row)
            return 0

        api._lsa_query = query
        api._lsa_free = lambda pointer: freed.append(pointer.value) or 0
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            api.own_logon(17921)
        self.assertEqual(observed, [17921])
        self.assertEqual(freed, [ct.addressof(row)])

    def test_token_native_mock_requests_query_only_and_closes_on_info_failure(self):
        api = capture._NativeSessionApi.__new__(capture._NativeSessionApi)
        observed = []
        closed = []

        def open_token(process, access, output):
            observed.append((process, access))
            ct.cast(output, ct.POINTER(ct.c_void_p))[0] = 123
            return 1

        def read_info(_handle, _kind):
            raise OSError("synthetic info failure")

        api._require_unimpersonated = lambda: None
        api._process_handle = lambda: 7
        api._open_process_token = open_token
        api._read_token = read_info
        api._close = lambda handle: closed.append(handle.value) or 1
        with self.assertRaises(OSError):
            api.token()
        self.assertEqual(observed, [(7, 0x8)])
        self.assertEqual(closed, [123])


    def test_token_native_mock_rejects_changed_token_modified_id_and_closes(self):
        api = capture._NativeSessionApi.__new__(capture._NativeSessionApi)
        closed = []

        def open_token(_process, _access, output):
            ct.cast(output, ct.POINTER(ct.c_void_p))[0] = 123
            return 1

        before = capture._TokenStatistics()
        before.token_type = 1
        before.token_id = capture._Luid(7, 0)
        before.auth = capture._Luid(17921, 0)
        before.modified_id = capture._Luid(3, 0)
        after = capture._TokenStatistics.from_buffer_copy(before)
        after.modified_id = capture._Luid(4, 0)
        observations = iter((before, after))
        api._require_unimpersonated = lambda: None
        api._process_handle = lambda: 7
        api._open_process_token = open_token
        api._statistics = lambda _handle: next(observations)
        api._token_sid = lambda _handle, kind: USER if kind == 1 else "S-1-16-8192"
        api._token_scalar = lambda _handle, kind: 2 if kind == 12 else 0
        api._close = lambda handle: closed.append(handle.value) or 1
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            api.token()
        self.assertEqual(closed, [123])
