"""Injected composition fixtures only; never invoke the native entry point."""
from dataclasses import asdict, replace
from importlib import import_module
from pathlib import PureWindowsPath
from unittest import TestCase
from unittest.mock import patch

from picotoopet_core.security.windows_held_path_capture import _HeldPathLease
from picotoopet_core.security.windows_local_console import (
    AceEvidence,
    ConsoleEvidence,
    PathEvidence,
    open_windows_local_console,
)

try:
    diagnostic = import_module("picotoopet_core.security.windows_console_diagnostic_lease")
except ModuleNotFoundError as exc:
    if exc.name != "picotoopet_core.security.windows_console_diagnostic_lease":
        raise
    diagnostic = None

USER = "S-1-5-21-101-102-103-1001"
OTHER = "S-1-5-21-101-102-103-1002"
SYSTEM = "S-1-5-18"
DB = r"C:\Users\owner\Core\core.db"
PATHS = tuple(str(p) for p in reversed(PureWindowsPath(DB).parents)) + (DB,)
DENIAL = "PRODUCTION_V11_OPERATOR_CONSOLE_REQUIRED"


def console():
    return ConsoleEvidence(
        73, (20, 73), 2, 2, 2, 0, True, 0, True, True, USER, 17921,
        17921, 2, 2, USER, ("DESKTOP", "owner"), ("DESKTOP", "owner"),
        False, 0x2000, False,
    )


def row(index):
    leaf = index == len(PATHS) - 1
    return PathEvidence(
        PATHS[index], "file" if leaf else "directory", True, "NTFS",
        12, 30 + index, 1, False, None if leaf else False, True,
        SYSTEM if index < 2 else USER,
        (AceEvidence(0, 0, 0x001F01FF, USER), AceEvidence(0, 0, 0x001200A9, OTHER)),
    )


class FakePathApi:
    def __init__(self):
        self.rows = [row(index) for index in range(len(PATHS))]
        self.opened = []
        self.closed = []
        self.observed = 0
        self.fail_close = False
        self.fail_open = False

    def open(self, path, directory):
        index = PATHS.index(path)
        if self.fail_open and index == 2:
            raise OSError("private path detail")
        self.opened.append(index)
        return index + 100

    def observe(self, handle, path, directory):
        self.observed += 1
        return self.rows[handle - 100]

    def close(self, handle):
        index = handle - 100
        self.closed.append(index)
        if self.fail_close and index == 3:
            raise OSError("private cleanup detail")


class FakeInputs:
    def __init__(self, sessions=()):
        self.api = FakePathApi()
        self.sessions = list(sessions)
        self.calls = []

    def session(self):
        self.calls.append("session")
        result = self.sessions.pop(0) if self.sessions else console()
        if isinstance(result, BaseException):
            raise result
        return result

    def path(self, path):
        self.calls.append("path")
        return _HeldPathLease(path, self.api)

    def open(self, path=DB):
        return diagnostic._open_diagnostic_lease(path, self.session, self.path)


class DiagnosticLeaseTests(TestCase):
    def setUp(self):
        self.assertIsNotNone(diagnostic, "WINDOWS_CONSOLE_DIAGNOSTIC_RED: adapter absent")

    def reason(self, error, stage, role="unknown", category="unknown"):
        self.assertEqual(str(error), DENIAL)
        self.assertEqual(asdict(error.denial), {
            "stage": stage, "role": role, "category": category,
        })
        self.assertNotIn(USER, repr(error))
        self.assertNotIn(DB, repr(error))

    def test_initial_and_each_recheck_bracket_held_path_with_exact_sessions(self):
        fake = FakeInputs()
        with fake.open() as lease:
            self.assertEqual(fake.calls, ["session", "path", "session"])
            self.assertIsNone(lease.recheck())
            self.assertEqual(fake.calls, ["session", "path", "session", "session", "session"])
            self.assertEqual(fake.api.closed, [])
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        lease.close()

    def test_invalid_path_or_initial_session_never_opens_path(self):
        fake = FakeInputs()
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            fake.open(r"\\server\share\core.db")
        self.reason(error.exception, "path_syntax")
        self.assertEqual(fake.calls, [])
        fake = FakeInputs([replace(console(), wts_unlocked=False)])
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            fake.open()
        self.reason(error.exception, "initial_session")
        self.assertEqual(fake.calls, ["session"])
        self.assertEqual(fake.api.opened, [])

    def test_path_open_failure_is_sanitized_and_partial_handles_close(self):
        fake = FakeInputs()
        fake.api.fail_open = True
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            fake.open()
        self.reason(error.exception, "held_path_open")
        self.assertEqual(fake.api.opened, [0, 1])
        self.assertEqual(fake.api.closed, [1, 0])

    def test_full_console_change_omitted_by_old_observation_subset_denies(self):
        changed = replace(console(), console_process_ids=(20, 73, 84))
        fake = FakeInputs([console(), changed])
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            fake.open()
        self.reason(error.exception, "session_after", category="changed")
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        fake = FakeInputs([console(), console(), console(), changed])
        lease = fake.open()
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            lease.recheck()
        self.reason(error.exception, "session_after", category="changed")
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as again:
            lease.recheck()
        self.reason(again.exception, "session_after", category="changed")

    def test_changed_session_before_recheck_never_resamples_held_paths(self):
        changed = replace(console(), token_auth_id=17922, lsa_auth_id=17922)
        fake = FakeInputs([console(), console(), changed])
        lease = fake.open()
        observed = fake.api.observed
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            lease.recheck()
        self.reason(error.exception, "session_before", category="changed")
        self.assertEqual(fake.api.observed, observed)
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))

    def test_exact_acl_first_row_category_preserved_without_permission_change(self):
        fake = FakeInputs()
        fake.api.rows[0] = replace(
            fake.api.rows[0], dacl=(AceEvidence(0, 0, 0x001F01FF, USER),
                                   AceEvidence(0, 0, 0x2, OTHER)),
        )
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            fake.open()
        self.reason(error.exception, "held_path_or_acl", "ancestor", "ancestor_create_only")
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        self.assertEqual(fake.calls, ["session", "path"])

    def test_changed_held_identity_during_recheck_denies_and_closes(self):
        fake = FakeInputs()
        lease = fake.open()
        fake.api.rows[-1] = replace(fake.api.rows[-1], file_id=999)
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            lease.recheck()
        self.reason(error.exception, "held_path_or_acl")
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))

    def test_initial_or_late_interrupt_closes_handles_and_preserves_interrupt(self):
        fake = FakeInputs([console(), KeyboardInterrupt()])
        with self.assertRaises(KeyboardInterrupt):
            fake.open()
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        fake = FakeInputs([console(), console(), console(), KeyboardInterrupt()])
        lease = fake.open()
        with self.assertRaises(KeyboardInterrupt):
            lease.recheck()
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied):
            lease.recheck()

    def test_close_error_latches_all_handles_and_diagnostic_does_not_expose_raw_facts(self):
        fake = FakeInputs()
        lease = fake.open()
        fake.api.fail_close = True
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied) as error:
            lease.close()
        self.reason(error.exception, "cleanup")
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        self.assertFalse(hasattr(lease, "operator_sid"))
        self.assertFalse(hasattr(lease, "paths"))
        self.assertFalse(hasattr(lease, "session"))
        with self.assertRaises(diagnostic.DiagnosticLeaseDenied):
            lease.recheck()


    def test_explicit_diagnostic_entry_uses_collectors_but_production_gate_stays_closed(self):
        fake = FakeInputs()
        with (patch.object(diagnostic, "sample_own_windows_console_session", fake.session),
              patch.object(diagnostic, "open_held_windows_path_metadata", fake.path),
              diagnostic.open_windows_console_diagnostic_lease(DB) as lease):
            self.assertIsNone(lease.recheck())
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
        with self.assertRaisesRegex(ValueError, "^" + DENIAL + "$"):
            open_windows_local_console(DB)

    def test_body_interrupt_not_replaced_by_cleanup_error(self):
        fake = FakeInputs()
        with self.assertRaises(KeyboardInterrupt), fake.open():
            fake.api.fail_close = True
            raise KeyboardInterrupt()
        self.assertEqual(fake.api.closed, list(reversed(range(len(PATHS)))))
