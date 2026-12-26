"""Synthetic only: never ask the OS for a console token or open SQLite."""
from dataclasses import replace
from importlib import import_module
from pathlib import PureWindowsPath
from unittest import TestCase

try:
    proof = import_module("picotoopet_core.security.windows_local_console")
except ModuleNotFoundError as exc:
    if exc.name != "picotoopet_core.security.windows_local_console":
        raise
    proof = None

USER = "S-1-5-21-101-102-103-1001"
OTHER = "S-1-5-21-101-102-103-1002"
SYSTEM = "S-1-5-18"
ADMINS = "S-1-5-32-544"
INSTALLER = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"
DB = r"C:\Users\owner\Core\core.db"
ERROR = "PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"


def console(**overrides):
    return replace(proof.ConsoleEvidence(
        process_id=73,
        console_process_ids=(20, 73),
        process_session=2,
        token_session=2,
        wts_console_session=2,
        wts_state=0,
        wts_unlocked=True,
        protocol_type=0,
        stdin_console=True,
        stdout_console=True,
        token_user_sid=USER,
        token_auth_id=17921,
        lsa_auth_id=17921,
        lsa_session=2,
        lsa_logon_type=2,
        lsa_sid=USER,
        lsa_account=("DESKTOP", "owner"),
        wts_account=("DESKTOP", "owner"),
        token_elevated=False,
        integrity_rid=0x2000,
        impersonating=False,
    ), **overrides)


def allow(sid, mask=0x001F01FF, flags=0):
    return proof.AceEvidence(0, flags, mask, sid)


def snapshot():
    paths = tuple(reversed(PureWindowsPath(DB).parents)) + (PureWindowsPath(DB),)
    return proof.HeldConsoleEvidence(
        session=console(),
        paths=tuple(
            proof.PathEvidence(
                canonical_path=str(path),
                kind="file" if index == len(paths) - 1 else "directory",
                fixed_local=True,
                filesystem="NTFS",
                volume=12,
                file_id=30 + index,
                links=1,
                reparse=False,
                case_sensitive=None if index == len(paths) - 1 else False,
                held_without_delete_share=True,
                owner_sid=(SYSTEM, INSTALLER, USER, USER, USER)[index],
                dacl=(
                    allow(USER), allow(ADMINS), allow(SYSTEM),
                    allow(OTHER, 0x001200A9),
                ),
            )
            for index, path in enumerate(paths)
        ),
    )


def changed_path(evidence, index, **changes):
    rows = list(evidence.paths)
    rows[index] = replace(rows[index], **changes)
    return replace(evidence, paths=tuple(rows))


class SyntheticCapture:
    """Only injected test facts; no handles, token retrieval, or file operations."""

    def __init__(self, current):
        self.current = current
        self.closed = 0
        self.fail = False
        self.interrupt = False
        self.close_fail = False

    def sample(self):
        if self.interrupt:
            raise KeyboardInterrupt()
        if self.fail:
            raise OSError("synthetic observation failure")
        return self.current

    def close(self):
        self.closed += 1
        if self.close_fail:
            raise OSError("synthetic close failure")


class WindowsConsoleEvidenceTests(TestCase):
    def setUp(self):
        self.assertIsNotNone(proof, "WINDOWS_LOCAL_CONSOLE_EVIDENCE_RED: module absent")

    def deny(self, evidence, path=DB):
        with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
            proof._evaluate_snapshot(path, evidence)

    def test_exact_local_interactive_evidence_is_structurally_valid_only(self):
        evidence = snapshot()
        observation = proof._evaluate_snapshot(DB, evidence)
        self.assertEqual(observation.operator_sid, USER)
        self.assertEqual(observation, proof._evaluate_snapshot(DB, evidence))
        # Even structurally valid data cannot activate the absent native adapter.
        with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
            proof.open_windows_local_console(DB)

    def test_wrong_or_unknown_interactive_facts_deny(self):
        for changes in (
            {"console_process_ids": (20,)},
            {"console_process_ids": (20, 73, 73)},
            {"process_id": True},
            {"process_session": 3},
            {"token_session": 3},
            {"wts_console_session": 0},
            {"wts_console_session": 0xFFFFFFFF},
            {"wts_state": 4},
            {"wts_unlocked": False},
            {"wts_unlocked": None},
            {"protocol_type": 2},
            {"stdin_console": False},
            {"stdout_console": None},
            {"token_user_sid": SYSTEM},
            {"token_auth_id": 0},
            {"lsa_auth_id": 17922},
            {"lsa_session": 3},
            {"lsa_logon_type": 10},
            {"lsa_logon_type": 3},
            {"lsa_logon_type": 5},
            {"lsa_sid": OTHER},
            {"lsa_account": ("DESKTOP", "")},
            {"wts_account": ("REMOTE", "owner")},
            {"wts_account": ("DESKTOP", "other")},
            {"token_elevated": True},
            {"integrity_rid": 0x3000},
            {"integrity_rid": 0x1000},
            {"impersonating": True},
            {"impersonating": None},
        ):
            with self.subTest(changes=changes):
                self.deny(replace(snapshot(), session=console(**changes)))

    def test_noncanonical_or_ambiguous_requested_names_deny(self):
        for path in (
            r"core.db",
            r"\\server\share\core.db",
            r"\\?\C:\Users\owner\Core\core.db",
            r"C:\Users\owner\Core\core.db:alt",
            r"C:\Users\owner\Core\..\Core\core.db",
            r"C:\Users\owner\Core\core.db.",
            r"C:\Users\OWNER~1\Core\core.db",
            r"C:\Users\owner\Core\NUL.txt",
            r"c:\Users\owner\Core\core.db",
        ):
            with self.subTest(path=path):
                self.deny(snapshot(), path)

    def test_exact_held_namespace_and_file_id_required(self):
        for index, changes in (
            (0, {"fixed_local": False}),
            (0, {"filesystem": "FAT32"}),
            (1, {"reparse": True}),
            (1, {"case_sensitive": True}),
            (1, {"case_sensitive": None}),
            (1, {"held_without_delete_share": False}),
            (1, {"canonical_path": "C:\\USERS"}),
            (2, {"volume": 13}),
            (2, {"file_id": 31}),  # repeats the prior ID
            (3, {"kind": "file"}),
            (3, {"owner_sid": ADMINS}),
            (-1, {"kind": "directory"}),
            (-1, {"links": 2}),
            (-1, {"file_id": 0}),
            (-1, {"owner_sid": OTHER}),
            (-1, {"held_without_delete_share": None}),
        ):
            with self.subTest(index=index, changes=changes):
                self.deny(changed_path(snapshot(), index, **changes))
        self.deny(replace(snapshot(), paths=snapshot().paths[:-1]))

    def test_acl_is_handle_evidence_not_path_or_group_inference(self):
        evidence = snapshot()
        for index, changes in (
            (0, {"owner_sid": OTHER}),
            (0, {"dacl": None}),
            (-1, {"dacl": ()}),
            (0, {"dacl": (allow(USER), allow(OTHER, 0x40))}),  # delete child
            (1, {"dacl": (allow(USER), allow(OTHER, 0x00040000))}),  # write DACL
            (2, {"dacl": (allow(USER), allow(OTHER, 0x40000000))}),  # generic write
            (3, {"dacl": (allow(USER), allow(OTHER, 0x2, flags=0x9))}),  # inherit-only
            (3, {"dacl": (allow(USER), allow(OTHER, 0x00080000))}),  # write owner
            (-1, {"dacl": (allow(USER), allow(OTHER, 0x10000))}),  # delete
            (-1, {"dacl": (proof.AceEvidence(9, 0, 1, USER),)}),  # callback ACE
            (-1, {"dacl": (proof.AceEvidence(0, 0x80, 1, USER),)}),
            (-1, {"dacl": (allow(USER, 0x02000000),)}),  # maximum allowed
            (-1, {"dacl": (allow(OTHER, 1),)}),  # no direct owner allow
        ):
            with self.subTest(index=index, changes=changes):
                self.deny(changed_path(evidence, index, **changes))

    def test_lease_rechecks_exact_session_path_and_security_and_closes_once(self):
        evidence = snapshot()
        for change in (
            replace(evidence, session=console(token_auth_id=17922, lsa_auth_id=17922)),
            changed_path(evidence, -1, file_id=404),
            changed_path(evidence, -1, dacl=(allow(USER),)),
            replace(evidence, session=console(wts_unlocked=False)),
        ):
            capture = SyntheticCapture(evidence)
            lease = proof._EvidenceLease(DB, capture)
            self.assertEqual(lease.recheck().operator_sid, USER)
            capture.current = change
            with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
                lease.recheck()
            self.assertEqual(capture.closed, 1)
            lease.close()
            self.assertEqual(capture.closed, 1)
            with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
                lease.recheck()

    def test_sample_errors_and_initial_denials_release_all_injected_custody(self):
        initially_invalid = SyntheticCapture(replace(snapshot(), session=console(wts_state=4)))
        with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
            proof._EvidenceLease(DB, initially_invalid)
        self.assertEqual(initially_invalid.closed, 1)
        capture = SyntheticCapture(snapshot())
        with proof._EvidenceLease(DB, capture) as lease:
            capture.fail = True
            with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
                lease.recheck()
        self.assertEqual(capture.closed, 1)

    def test_interrupt_and_close_failure_never_leave_a_usable_lease(self):
        capture = SyntheticCapture(snapshot())
        lease = proof._EvidenceLease(DB, capture)
        capture.interrupt = True
        with self.assertRaises(KeyboardInterrupt):
            lease.recheck()
        self.assertEqual(capture.closed, 1)
        with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
            lease.recheck()
        capture = SyntheticCapture(snapshot())
        lease = proof._EvidenceLease(DB, capture)
        capture.close_fail = True
        with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
            lease.close()
        with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
            lease.recheck()
        self.assertEqual(capture.closed, 1)

    def test_superscript_dos_device_names_deny_before_identity_comparison(self):
        for prefix in ("COM", "LPT"):
            for digit in "\u00b9\u00b2\u00b3":
                with self.subTest(prefix=prefix, digit=ord(digit)):
                    path = str(PureWindowsPath(DB).parent / (prefix + digit + ".db"))
                    with self.assertRaisesRegex(ValueError, "^" + ERROR + "$"):
                        proof._expected_paths(path)
