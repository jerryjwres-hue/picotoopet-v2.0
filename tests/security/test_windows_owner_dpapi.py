"""Synthetic bytes/handles only; no real credential, vault or registry access."""
import ctypes as ct
import hashlib
from dataclasses import replace
from importlib import import_module
from pathlib import PureWindowsPath
from unittest import TestCase
from unittest.mock import patch

from picotoopet_core.security.windows_local_console import AceEvidence, PathEvidence

try:
    dpapi = import_module("picotoopet_core.security.windows_owner_dpapi")
except ModuleNotFoundError as exc:
    if exc.name != "picotoopet_core.security.windows_owner_dpapi":
        raise
    dpapi = None

USER = "S-1-5-21-10-20-30-1001"
OTHER = "S-1-5-21-10-20-30-1002"
SYSTEM = "S-1-5-18"
ROOT = r"C:\Users\owner\Core\OwnerReview"
INSTANCE = "LocalCore.A"
CREDENTIAL = "owner-1"
# Public, synthetic fixture text; not an actual generated or stored credential.
FAKE = b"A" * 43
HASH = hashlib.sha256(FAKE).hexdigest()
ENTROPY = b"PicotooPet.OwnerReview.Credential.v1"


def file_name(instance=INSTANCE, credential=CREDENTIAL):
    return hashlib.sha256(
        b"PicotooPet.WindowsOwnerReview.File.v1\0"
        + instance.encode("ascii") + b"\0" + credential.encode("ascii")
    ).hexdigest() + ".dpapi"


def path_chain():
    path = PureWindowsPath(ROOT) / file_name()
    return tuple(str(parent) for parent in reversed(path.parents)) + (str(path),)


class FakeReader:
    def __init__(self):
        self.paths = path_chain()
        self.rows = [
            PathEvidence(
                path, "directory" if i < len(self.paths) - 1 else "file", True, "NTFS",
                7, 80 + i, 1, False, False if i < len(self.paths) - 1 else None, True,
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
        self.cipher = bytearray(b"fake-cipher")
        self.change_on_read = False
        self.change_on_verify = None
        self.codec_calls = []

    def open(self, path, directory):
        i = self.paths.index(path)
        self.opened.append(i)
        return 100 + i

    def observe(self, handle, path, directory):
        i = handle - 100
        if self.paths[i] != path:
            raise AssertionError("mismatched fake handle")
        return self.rows[i]

    def read_cipher(self, handle):
        self.reads.append(handle)
        if self.change_on_read:
            self.rows[-1] = replace(self.rows[-1], file_id=999)
        return self.cipher

    def close(self, handle):
        self.closed.append(handle - 100)

    def codec(self, cipher, fingerprint):
        self.codec_calls.append((cipher is self.cipher, fingerprint))
        if self.change_on_verify is not None:
            self.rows[-1] = replace(self.rows[-1], **self.change_on_verify)
        return True

    def verify(self):
        return dpapi._verify_held_owner_secret(
            ROOT, INSTANCE, CREDENTIAL, USER, HASH, lambda: self, self.codec,
        )


class WindowsOwnerDpapiTests(TestCase):
    def setUp(self):
        self.assertIsNotNone(dpapi, "WINDOWS_OWNER_DPAPI_RED: inactive codec absent")

    def test_hashed_filename_is_exact_case_distinct_and_has_no_raw_id(self):
        self.assertEqual(dpapi.owner_secret_leaf_name(INSTANCE, CREDENTIAL), file_name())
        self.assertNotEqual(file_name(), dpapi.owner_secret_leaf_name(INSTANCE.lower(), CREDENTIAL))
        self.assertRegex(file_name(), r"^[0-9a-f]{64}\.dpapi$")
        with self.assertRaises(ValueError):
            dpapi.owner_secret_leaf_name("../escape", CREDENTIAL)

    def test_plaintext_policy_is_fingerprint_boolean_only(self):
        self.assertIs(dpapi._matches_plaintext(memoryview(FAKE), HASH), True)
        for fake, fingerprint in (
            (b"A" * 42, HASH), (b"A" * 257, HASH), (b"A" * 42 + b"\x00", HASH),
            (b"A" * 42 + b"\xff", HASH), (FAKE, "0" * 64), (FAKE, "F" * 64),
        ):
            with self.subTest(length=len(fake)):
                self.assertIs(dpapi._matches_plaintext(memoryview(fake), fingerprint), False)

    def test_native_mock_exact_entropy_no_ui_and_zero_before_free_even_failure(self):
        for success, expected, payload in (
            (1, True, FAKE), (1, False, FAKE + b"\0"), (1, False, b"A" * 257),
            (0, False, FAKE),
        ):
            with self.subTest(success=success, size=len(payload)):
                self._assert_native_mock(success, expected, payload)

    def _assert_native_mock(self, success, expected, payload):
        codec = dpapi._DpapiCodec.__new__(dpapi._DpapiCodec)
        output = (ct.c_ubyte * len(payload)).from_buffer_copy(payload)
        observed = []
        freed = []

        def unprotect(input_blob, description, entropy_blob, reserved, prompt, flags, result):
            cipher = ct.cast(input_blob, ct.POINTER(dpapi._DataBlob)).contents
            entropy = ct.cast(entropy_blob, ct.POINTER(dpapi._DataBlob)).contents
            observed.append((cipher.length, ct.string_at(entropy.data, entropy.length),
                             description, reserved, prompt, flags))
            out = ct.cast(result, ct.POINTER(dpapi._DataBlob)).contents
            out.length, out.data = len(payload), ct.addressof(output)
            return success

        def free(pointer):
            freed.append((pointer, all(value == 0 for value in output)))
            return 0

        codec._unprotect = unprotect
        codec._local_free = free
        self.assertIs(codec.verify(bytearray(b"fake-cipher"), HASH), expected)
        self.assertEqual(observed, [(11, ENTROPY, None, None, None, 1)])
        self.assertEqual(freed, [(ct.addressof(output), True)])

    def test_same_held_leaf_only_one_read_exact_fingerprint_and_zero(self):
        fake = FakeReader()
        self.assertIs(fake.verify(), True)
        self.assertEqual(fake.opened, list(range(len(fake.paths))))
        self.assertEqual(fake.reads, [100 + len(fake.paths) - 1])
        self.assertEqual(fake.codec_calls, [(True, HASH)])
        self.assertEqual(fake.closed, list(reversed(range(len(fake.paths)))))
        self.assertTrue(all(value == 0 for value in fake.cipher))

    def test_protected_parent_or_leaf_foreign_read_blocks_before_cipher_read(self):
        for index in (-1, -2):
            with self.subTest(index=index):
                fake = FakeReader()
                fake.rows[index] = replace(
                    fake.rows[index], dacl=fake.rows[index].dacl
                    + (AceEvidence(0, 0, 0x1200A9, OTHER),),
                )
                self.assertIs(fake.verify(), False)
                self.assertEqual(fake.reads, [])
                self.assertEqual(fake.codec_calls, [])
                self.assertEqual(fake.closed, list(reversed(range(len(fake.paths)))))

    def test_identity_change_or_over_limit_after_read_never_decrypts(self):
        for change, length in ((True, 11), (False, 16385)):
            with self.subTest(change=change, length=length):
                fake = FakeReader()
                fake.change_on_read = change
                fake.cipher = bytearray(b"x" * length)
                self.assertIs(fake.verify(), False)
                self.assertEqual(len(fake.reads), 1)
                self.assertEqual(fake.codec_calls, [])
                self.assertTrue(all(value == 0 for value in fake.cipher))
                self.assertEqual(fake.closed, list(reversed(range(len(fake.paths)))))

    def test_native_leaf_open_denies_write_delete_share_and_reads_existing_only(self):
        api = dpapi._NativeSecretPathApi.__new__(dpapi._NativeSecretPathApi)
        calls = []
        api._create = lambda *args: calls.append(args) or 123
        self.assertEqual(api.open(path_chain()[-1], False), 123)
        self.assertEqual(calls, [
            ("\\\\?\\" + path_chain()[-1], 0x80020080, 1, None, 3, 0x00200000, None),
        ])

    def test_native_read_mock_max_plus_one_and_same_handle_size(self):
        api = dpapi._NativeSecretPathApi.__new__(dpapi._NativeSecretPathApi)
        observed = []
        data = b"fake-cipher"

        def info(handle, info_class, target):
            observed.append(("info", handle, info_class))
            target.end_of_file = len(data)
            target.links = 1
            target.directory = 0
            target.delete_pending = 0

        def read(handle, buffer, size, used, overlapped):
            observed.append(("read", handle, size, overlapped))
            ct.memmove(buffer, data, len(data))
            ct.cast(used, ct.POINTER(ct.c_uint32))[0] = len(data)
            return 1

        api._info = info
        api._read_file = read
        self.assertEqual(api.read_cipher(123), bytearray(data))
        self.assertEqual(observed, [("info", 123, 1), ("read", 123, 16385, None),
                                    ("info", 123, 1)])


    def test_invalid_scope_or_cipher_denies_before_any_native_open(self):
        with patch.object(dpapi, "_DpapiCodec") as codec:
            self.assertIs(dpapi.verify_owner_dpapi_fingerprint(b"", HASH), False)
            self.assertIs(dpapi.verify_owner_dpapi_fingerprint(b"x" * 16385, HASH), False)
            self.assertIs(dpapi.verify_owner_dpapi_fingerprint(b"x", "bad"), False)
            codec.assert_not_called()
        fake = FakeReader()
        self.assertIs(dpapi._verify_held_owner_secret(
            ROOT, "../escape", CREDENTIAL, USER, HASH, lambda: fake, fake.codec,
        ), False)
        self.assertEqual(fake.opened, [])
        self.assertEqual(fake.reads, [])

    def test_native_read_mock_rejects_over_expected_count_and_zeros_scratch_buffer(self):
        api = dpapi._NativeSecretPathApi.__new__(dpapi._NativeSecretPathApi)
        retained = []

        def info(_handle, _kind, target):
            target.end_of_file = 3
            target.links = 1
            target.directory = 0
            target.delete_pending = 0

        def read(_handle, buffer, _size, used, _overlapped):
            retained.append(buffer)
            ct.memmove(buffer, b"extra", 5)
            ct.cast(used, ct.POINTER(ct.c_uint32))[0] = 5
            return 1

        api._info = info
        api._read_file = read
        with self.assertRaises(ValueError):
            api.read_cipher(123)
        self.assertEqual(len(retained), 1)
        self.assertTrue(all(value == 0 for value in retained[0]))


    def test_late_identity_or_foreign_read_after_fingerprint_match_denies_and_cleans(self):
        for kind in ("identity", "acl"):
            with self.subTest(kind=kind):
                fake = FakeReader()
                if kind == "identity":
                    fake.change_on_verify = {"file_id": 1234}
                else:
                    fake.change_on_verify = {
                        "dacl": fake.rows[-1].dacl + (AceEvidence(0, 0, 0x1200A9, OTHER),)
                    }
                self.assertIs(fake.verify(), False)
                self.assertEqual(fake.reads, [100 + len(fake.paths) - 1])
                self.assertEqual(fake.codec_calls, [(True, HASH)])
                self.assertTrue(all(value == 0 for value in fake.cipher))
                self.assertEqual(fake.closed, list(reversed(range(len(fake.paths)))))
