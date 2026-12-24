"""Synthetic, inert fixture checks for the reviewed native companion package receipt."""

from __future__ import annotations

import hashlib
import tempfile
import unittest
from pathlib import Path

from r7_offline_package_attestation import verify_native_leaf

LEAF = "media-native/PicotooPet.LocalEditorialMedia.v1.dll"
DATA = b"synthetic package check; not a PE, never loaded"
SHA = hashlib.sha256(DATA).hexdigest()


class PackageBindingTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.file = self.root / LEAF
        self.file.parent.mkdir()
        self.file.write_bytes(DATA)
        self.entries = [{"path": LEAF, "size_bytes": len(DATA), "sha256": SHA}]

    def check(self):
        verify_native_leaf(self.root, self.entries, SHA, len(DATA))

    def test_exact_generated_digest_and_size(self):
        self.check()

    def test_no_missing_leaf(self):
        self.file.unlink()
        with self.assertRaises(ValueError):
            self.check()

    def test_equal_length_byte_change_fails(self):
        self.file.write_bytes(DATA[::-1])
        with self.assertRaises(ValueError):
            self.check()

    def test_manifest_size_and_sha_are_independently_checked(self):
        for key, bad in (("size_bytes", 0), ("sha256", "0" * 64)):
            with self.subTest(key=key):
                saved = self.entries[0][key]
                self.entries[0][key] = bad
                with self.assertRaises(ValueError):
                    self.check()
                self.entries[0][key] = saved

    def test_duplicate_or_wrong_case_manifest_leaf_fails(self):
        self.entries.append({**self.entries[0], "path": LEAF.swapcase()})
        with self.assertRaises(ValueError):
            self.check()
        self.entries.pop(0)
        with self.assertRaises(ValueError):
            self.check()

    def test_unlisted_or_extra_native_files_fail(self):
        for other in ("other.dll", "README.txt", "nested/other.txt"):
            with self.subTest(name=other):
                path = self.file.parent / other
                path.parent.mkdir(exist_ok=True)
                path.write_bytes(b"not shipped")
                with self.assertRaises(ValueError):
                    self.check()
                path.unlink()
                if path.parent != self.file.parent:
                    path.parent.rmdir()
        (self.root / "extra.dll").write_bytes(b"not shipped")
        with self.assertRaises(ValueError):
            self.check()


if __name__ == "__main__":
    unittest.main()
