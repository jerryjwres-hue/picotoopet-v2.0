"""Exercise the actual packaged same-EXE review entry on the exact disposable R5 runner."""
from __future__ import annotations

import ctypes
import json
import os
import socket
import subprocess
import threading
import time
from ctypes import wintypes
from pathlib import Path

from test_published_maintenance_exit import APP, digest, hosted, native, processes, read_json, require

REF = "refs/heads/validation/r5-offline-editorial-ui-preview-20261224"
PLAYER_REF = "refs/heads/validation/r7-offline-editorial-player-20261224"
WORKLIST_REF = "refs/heads/validation/r8-offline-editorial-project-worklist-20261224"
PREPARED_DIRECTOR_REF = "refs/heads/validation/r9-prepared-director-integrated-candidate-20261225"
FLAG = "--local-editorial-review"
TITLE = "Picotoo Pet AI - Local Editorial Review (Offline / Read-only)"
TARGET = "PicotooPetV2/MacCoreApiToken"
CANARY = "hosted-ci-offline-editorial-not-a-real-credential"
SETTINGS = b'{"macBaseUrl":"http://127.0.0.1:18766/"}'


class Credential(ctypes.Structure):
    _fields_ = [
        ("Flags", wintypes.DWORD), ("Type", wintypes.DWORD), ("TargetName", wintypes.LPWSTR),
        ("Comment", wintypes.LPWSTR), ("LastWritten", wintypes.FILETIME),
        ("CredentialBlobSize", wintypes.DWORD), ("CredentialBlob", ctypes.c_void_p),
        ("Persist", wintypes.DWORD), ("AttributeCount", wintypes.DWORD),
        ("Attributes", ctypes.c_void_p), ("TargetAlias", wintypes.LPWSTR), ("UserName", wintypes.LPWSTR),
    ]


def token_state(*, expected_canary: bool) -> bool:
    # Never inspect an unexpected credential's content. This guard runs only
    # on the disposable hosted profile, with the specific synthetic target.
    api = ctypes.WinDLL("Advapi32.dll", use_last_error=True)
    pointer = ctypes.POINTER(Credential)()
    api.CredReadW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                            ctypes.POINTER(ctypes.POINTER(Credential))]
    api.CredReadW.restype = wintypes.BOOL
    api.CredFree.argtypes = [ctypes.c_void_p]
    api.CredFree.restype = None
    if not api.CredReadW(TARGET, 1, 0, ctypes.byref(pointer)):
        require(ctypes.get_last_error() == 1168, "CI_CREDENTIAL_QUERY_FAILED")
        return not expected_canary
    try:
        if not expected_canary:
            return False
        value = pointer.contents
        expected = CANARY.encode("utf-16-le")
        return (
            value.UserName == "offline-editorial-ci"
            and value.CredentialBlobSize == len(expected)
            and bool(value.CredentialBlob)
            and ctypes.string_at(value.CredentialBlob, value.CredentialBlobSize) == expected
        )
    finally:
        api.CredFree(pointer)


def write_canary() -> None:
    require(token_state(expected_canary=False), "UNEXPECTED_CREDENTIAL_PRESENT")
    api = ctypes.WinDLL("Advapi32.dll", use_last_error=True)
    api.CredWriteW.argtypes = [ctypes.POINTER(Credential), wintypes.DWORD]
    api.CredWriteW.restype = wintypes.BOOL
    encoded = CANARY.encode("utf-16-le")
    blob = ctypes.create_string_buffer(encoded)
    value = Credential()
    value.Type = 1
    value.TargetName = TARGET
    value.CredentialBlobSize = len(encoded)
    value.CredentialBlob = ctypes.cast(blob, ctypes.c_void_p)
    value.Persist = 2
    value.UserName = "offline-editorial-ci"
    require(bool(api.CredWriteW(ctypes.byref(value), 0)), "CI_CANARY_WRITE_FAILED")


def delete_canary() -> None:
    require(token_state(expected_canary=True), "CI_CANARY_CHANGED_NO_DELETE")
    api = ctypes.WinDLL("Advapi32.dll", use_last_error=True)
    api.CredDeleteW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD]
    api.CredDeleteW.restype = wintypes.BOOL
    require(bool(api.CredDeleteW(TARGET, 1, 0)), "CI_CANARY_DELETE_FAILED")
    require(token_state(expected_canary=False), "CI_CANARY_DELETE_UNVERIFIED")


class LoopbackCounter:
    def __init__(self, port: int):
        self.port = port
        self.listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            self.listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            self.listener.bind(("127.0.0.1", port))
            self.listener.listen(8)
            self.listener.settimeout(0.1)
        except Exception:
            self.listener.close()
            raise
        self.stop = threading.Event()
        self.count = 0
        self.failure: Exception | None = None
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self) -> None:
        try:
            while not self.stop.is_set():
                try:
                    connection, _ = self.listener.accept()
                except TimeoutError:
                    continue
                except OSError:
                    if self.stop.is_set():
                        return
                    raise
                self.count += 1
                # A misrouted request must never reach any real service.
                connection.close()
        except Exception as error:
            self.failure = error

    def healthy(self) -> None:
        require(self.failure is None and self.thread.is_alive(), "CI_LISTENER_NOT_OBSERVING")

    def probe(self, expected_before: int) -> None:
        # Deliberate harness-only loopback probe, never production I/O.
        self.healthy()
        require(self.count == expected_before, "CI_UNEXPECTED_TCP_BEFORE_PROBE")
        with socket.create_connection(("127.0.0.1", self.port), timeout=2):
            pass
        deadline = time.monotonic() + 2
        while self.count == expected_before and time.monotonic() < deadline:
            self.healthy()
            time.sleep(0.02)
        self.healthy()
        require(self.count == expected_before + 1, "CI_LISTENER_PROBE_NOT_OBSERVED_EXACTLY_ONCE")

    def close(self) -> None:
        self.stop.set()
        self.listener.close()
        self.thread.join(timeout=2)
        require(not self.thread.is_alive() and self.failure is None, "CI_LISTENER_NOT_CLOSED")


def observe_window(pid: int, *, close: bool) -> None:
    # Inspect only the real process/window started from the verified payload.
    control_ids = "'OpenTimelineButton','OpenCompatibilityButton','OpenFeedbackButton'"
    if os.environ.get("GITHUB_REF") in (WORKLIST_REF, PREPARED_DIRECTOR_REF):
        control_ids += ",'OpenProjectWorklistButton'"
    query = (
        "$ErrorActionPreference='Stop';"
        "Add-Type -AssemblyName UIAutomationClient;Add-Type -AssemblyName UIAutomationTypes;"
        f"$p=Get-Process -Id {pid} -ErrorAction Stop;"
        "$deadline=[DateTime]::UtcNow.AddSeconds(15);"
        "do{$p.Refresh();if($p.MainWindowHandle.ToInt64() -ne 0){break};"
        "Start-Sleep -Milliseconds 100}while([DateTime]::UtcNow -lt $deadline);"
        f"if($p.MainWindowTitle -cne '{TITLE}'){{throw 'WRONG_REVIEW_WINDOW'}};"
        "$win=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle);"
        f"foreach($id in @({control_ids})){{"
        "$cond=[Windows.Automation.PropertyCondition]::new("
        "[Windows.Automation.AutomationElement]::AutomationIdProperty,$id);"
        "$el=$win.FindFirst([Windows.Automation.TreeScope]::Descendants,$cond);"
        "if($null -eq $el -or $el.Current.IsOffscreen){throw 'REVIEW_ACTION_ABSENT'};"
        "if($el.Current.IsEnabled -ne ($id -ne 'OpenFeedbackButton')){throw 'REVIEW_ACTION_STATE'}};"
        "$cond=[Windows.Automation.PropertyCondition]::new("
        "[Windows.Automation.AutomationElement]::AutomationIdProperty,'GoalObjectiveTextBox');"
        "if($null -ne $win.FindFirst([Windows.Automation.TreeScope]::Descendants,$cond)){throw 'PRODUCTION_SURFACE_PRESENT'};"
        + ("$win.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close();" if close else "")
    )
    code, _ = native(["powershell.exe", "-STA", "-NoProfile", "-NonInteractive", "-Command", query],
                     Path.cwd(), 25)
    require(code == 0, "ACTUAL_LOCAL_REVIEW_UI_OR_CLOSE_FAILED")


def children(pid: int) -> int:
    query = (
        "$ErrorActionPreference='Stop';"
        f"@((Get-CimInstance Win32_Process -Filter 'ParentProcessId = {pid}')).Count"
    )
    code, out = native(["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command", query], Path.cwd(), 15)
    require(code == 0, "PROCESS_TREE_QUERY_FAILED")
    return int(out.strip())


def snapshot(root: Path, *, settings: Path) -> dict:
    worker = root / "MediaWorker/v1"
    paths = [
        settings, root / "Desktop/logs/desktop.log", root / "Desktop/logs/media-worker.log",
        root / "DesktopApp/current_version.json", root / "DesktopApp/previous_version.json",
        root / "DesktopApp/maintenance-exit-policy.v1", worker / "three-shot-acceptance.json",
        worker / "three-shot-acceptance.json.armed",
    ]
    paths.extend(sorted(worker.glob("*.submission.json")))
    return {str(path): digest(path) for path in paths}


def run() -> None:
    require(os.environ.get("GITHUB_REF") in (REF, PLAYER_REF, WORKLIST_REF, PREPARED_DIRECTOR_REF),
            "EXACT_OFFLINE_CANDIDATE_ONLY")
    ime_gate = os.environ.get("GITHUB_REF") in (PLAYER_REF, WORKLIST_REF, PREPARED_DIRECTOR_REF)
    hosted()  # Genuine workflow, repo, ref, SHA and hosted OS before any OS operations.
    require(not processes(), "RUNNER_NOT_EMPTY")
    packages = [p for p in (Path(os.environ["RUNNER_TEMP"]) / "p0-packed-bootstrap-check").iterdir() if p.is_dir()]
    require(len(packages) == 1, "EXPECTED_ONE_UNPACKED_PREVIEW")
    package = packages[0]
    manifest = read_json(package / "release-manifest.json")
    require(
        manifest["source_head"] == os.environ["PICOTOO_SOURCE_HEAD_SHA"]
        and manifest["validation_scope"] == "windows-ui-preview"
        and manifest["p0_hold_aware"] is True and manifest["native_ci_verified"] is True
        and manifest["user_install_allowed"] is True and manifest["full_release"] is False,
        "UNQUALIFIED_REVIEW_PAYLOAD",
    )
    entries = [entry for entry in manifest["files"] if entry["path"] == APP]
    exe = (package / "payload" / APP).resolve()
    require(len(entries) == 1 and digest(exe) == entries[0]["sha256"], "EXACT_REVIEW_EXE_SHA_REQUIRED")
    root = Path(os.environ["LOCALAPPDATA"]) / "PicotooPetV2"
    settings = root / "Desktop/settings.json"
    gate = root / "MediaWorker/v1/three-shot-acceptance.json"
    require(read_json(gate)["mode"] == "hold" and Path(str(gate) + ".armed").stat().st_size > 0, "HOLD_REQUIRED")
    require(not settings.exists() and token_state(expected_canary=False), "DISPOSABLE_UNPAIRED_PROFILE_REQUIRED")
    settings.parent.mkdir(parents=True, exist_ok=True)
    # Exact synthetic fixture only. No private data, network service or actual worker.
    listeners: list[LoopbackCounter] = []
    created_token = False
    created_settings = False
    gui = None
    try:
        for port in (18766, 8188):
            listeners.append(LoopbackCounter(port))
        for listener in listeners:
            listener.probe(0)
        with settings.open("xb") as handle:
            handle.write(SETTINGS)
        created_settings = True
        write_canary()
        created_token = True
        require(token_state(expected_canary=True), "CI_CANARY_CREDENTIAL_NOT_SET")
        before = snapshot(root, settings=settings)
        bad_args = [
            ["--LOCAL-EDITORIAL-REVIEW"], ["--local-editorial-revie"], [FLAG + "=foo"],
            [FLAG, FLAG], [FLAG, "C:/synthetic/project"], ["--unknown"],
            ["--self-test", FLAG], [FLAG, "--self-test"], ["--p0-media-worker", FLAG],
            ["--maintenance-exit", FLAG], ["--p0-worker-key-init", FLAG],
            ["--p0-media-worker", "--unknown"],
        ]
        for args in bad_args:
            code, output = native([str(exe), *args], exe.parent, 15)
            require(code != 0 and output.strip() == b"PICOTOOPET_STARTUP=INVALID_ARGUMENTS", "INVALID_LAUNCH_NOT_REJECTED")
            require(not processes(), "INVALID_LAUNCH_STARTED_PRODUCTION")
        for listener in listeners:
            listener.healthy()
            require(listener.count == 1, "INVALID_LAUNCH_CONTACTED_LOCAL_PRODUCTION_ENDPOINT")
        gui = subprocess.Popen([str(exe), FLAG], cwd=exe.parent, stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE if ime_gate else subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        observe_window(gui.pid, close=False)
        deadline = time.monotonic() + 4
        observations = 0
        while time.monotonic() < deadline:
            require(gui.poll() is None, "REVIEW_GUI_EARLY_EXIT")
            rows = processes()
            require(len(rows) == 1 and rows[0]["ProcessId"] == gui.pid
                    and Path(rows[0]["ExecutablePath"]) == exe and not rows[0]["Worker"],
                    "NON_REVIEW_PROCESS_OBSERVED")
            require(children(gui.pid) == 0, "REVIEW_SPAWNED_CHILD")
            observations += 1
            for listener in listeners:
                listener.healthy()
                require(listener.count == 1, "REVIEW_CONTACTED_LOCAL_PRODUCTION_ENDPOINT")
            time.sleep(0.2)
        require(observations > 0, "PROCESS_OBSERVATION_MISSING")
        observe_window(gui.pid, close=True)
        if ime_gate:
            output, _ = gui.communicate(timeout=20)
            require(output.splitlines().count(b"PICOTOOPET_LOCAL_REVIEW_IME=DISABLED_CURRENT_UI_THREAD") == 1,
                    "REVIEW_CURRENT_UI_THREAD_IME_MARKER_REQUIRED")
        require(gui.wait(timeout=20) == 0 and not processes(), "REVIEW_DID_NOT_CLOSE_CLEANLY")
        if ime_gate:
            print("R7_PACKAGED_CURRENT_UI_THREAD_IME_ISOLATION=PASS; EXACT_ACTUAL_ENTRY")
        if os.environ.get("GITHUB_REF") in (WORKLIST_REF, PREPARED_DIRECTOR_REF):
            print("R8_PACKAGED_WORKLIST_EXPLICIT_SELECTION=PASS; ACTUAL_WINDOW; NO_PROJECT_OPENED")
        for listener in listeners:
            # Probe again after the app has exited; exactly the two harness probes are permitted.
            listener.probe(1)
        require(snapshot(root, settings=settings) == before and token_state(expected_canary=True),
                "REVIEW_CHANGED_PROTECTED_STATE")
        print(
            f"PACKAGED_LOCAL_EDITORIAL_REVIEW=PASS; SOURCE={manifest['source_head']}; "
            f"EXE_SHA256={entries[0]['sha256']}; GUI_ONLY=PASS; CORE_TCP=0; COMFY_TCP=0; LISTENER_PROBES=PASS; "
            "STATE_AND_SYNTHETIC_CREDENTIAL_UNCHANGED=PASS; PLAYBACK=UNVERIFIED"
        )
    finally:
        # These are disposable CI fixtures, not user configuration. Never force
        # close the application or erase fixtures while an unexpected host lives.
        for listener in listeners:
            listener.close()
        if not processes():
            if created_settings and settings.is_file() and settings.read_bytes() == SETTINGS:
                settings.unlink()
            if created_token and token_state(expected_canary=True):
                delete_canary()


if __name__ == "__main__":
    run()
